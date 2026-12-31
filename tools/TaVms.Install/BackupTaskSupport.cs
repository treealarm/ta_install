using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

namespace TaVms.Install;

/// <summary>One database to export or restore as part of a backup bundle.</summary>
public sealed record BackupDatabaseTarget(string Key, string Database, string Role, string Password)
{
  public NpgsqlConnectionStringBuilder ConnectionString(string host, int port) => new()
  {
    Host = host, Port = port, Database = Database, Username = Role, Password = Password,
    Pooling = false, Timeout = 10,
  };
}

/// <summary>
/// Generic pieces shared by the Site and Node backup tasks: manifest loading, the recovery key,
/// database target resolution, streaming pg_dump/psql, settings parts, schema/extension helpers
/// and restore gate/cleanup primitives. Site-specific rules (realm, map, maintenance barrier) stay
/// in SiteBackupTask; Node-specific rules (owner marks, storage/clip verification) stay in
/// NodeBackupTask. Nothing here declares a bundle consistent on its own.
/// </summary>
public static class BackupTaskSupport
{
  public const string RecoveryKeySecret = "BACKUP_RECOVERY_KEY";
  public const string RecoveryKeyFileName = "backup-recovery.key";
  public const string PrivateTmpVariable = "TAVMS_BACKUP_PRIVATE_TMP";
  public const string RestoreGateFileName = "restore.pending";
  public const long MinimumFreeSpaceFloorBytes = 64L * 1024 * 1024;
  public const long MaxMetadataPartBytes = 64L * 1024 * 1024;
  private static readonly string[] UnixTemporaryRoots = ["/tmp", "/var/tmp", "/dev/shm", "/run"];
  private static readonly TimeSpan StaleTempAge = TimeSpan.FromDays(1);
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = true,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  /// <summary>Test seam for available free bytes at a target path.</summary>
  public static Func<string, long>? AvailableFreeBytesOverride;

  public static (ManifestDocument Manifest, ManifestInstance Instance) LoadInstance(
    string root, string installationId, string role, string what)
  {
    if (string.IsNullOrWhiteSpace(installationId))
      throw new ManifestException("installation id is required");
    var path = Path.Combine(root, "installations", installationId, "manifest.json");
    if (!File.Exists(path))
      throw new ManifestException($"installation '{installationId}' has no active manifest under {root}");
    var manifest = InstallationApplier.ReadManifestFile(path);
    var instance = manifest.Instances?.FirstOrDefault(i => i.Role == role && i.Resources is not null)
      ?? throw new ManifestException(
        $"installation '{installationId}' has no {what} instance with materialized resources");
    return (manifest, instance);
  }

  public static bool IsSafeInstallationId(string installationId) =>
    !string.IsNullOrWhiteSpace(installationId) &&
    installationId is not "." and not ".." &&
    installationId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
    installationId.IndexOfAny(['/', '\\']) < 0;

  public static bool IsSafeBundleIdentity(string value) =>
    value.Length is > 0 and <= 128 &&
    value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

  public static string? TargetPathProblem(string target, Func<string, string?> env)
  {
    if (string.IsNullOrWhiteSpace(target))
      return "target path is empty";
    if (!Path.IsPathFullyQualified(target))
      return $"target '{target}' is not an absolute path";
    if (File.Exists(target))
      return $"target '{target}' names a file, not a directory";
    var full = Path.GetFullPath(target);
    if (env(PrivateTmpVariable) == "1" && IsTemporaryPath(full))
      return $"target '{target}' is under a temporary directory, which the backup task isolates and does not keep as a persistent destination";
    return null;
  }

  public static bool IsTemporaryPath(string fullPath)
  {
    var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var temp = Path.GetFullPath(Path.GetTempPath())
      .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    if (string.Equals(fullPath, temp, comparison) ||
        fullPath.StartsWith(temp + Path.DirectorySeparatorChar, comparison))
      return true;
    if (OperatingSystem.IsWindows()) return false;
    foreach (var root in UnixTemporaryRoots)
    {
      if (fullPath == root || fullPath.StartsWith(root + "/", StringComparison.Ordinal)) return true;
    }
    return false;
  }

  public static byte[] ReadRecoveryKey(
    string root, IReadOnlyDictionary<string, string> refs, SecretStore store, Func<string, string?> env)
  {
    if (env("TAVMS_BACKUP_RECOVERY_KEY_FILE") is { Length: > 0 } explicitFile)
      return ReadRecoveryKeyFile(explicitFile);
    if (!refs.TryGetValue(RecoveryKeySecret, out var relative))
      throw new ManifestException($"{GetInstanceLabel(root, refs)} manifest has no {RecoveryKeySecret} secret reference");
    var path = store.Resolve(relative);
    if (!File.Exists(path))
      throw new ManifestException($"backup recovery key '{relative}' is missing under {root}");
    return ParseRecoveryKey(File.ReadAllText(path));
  }

  private static string GetInstanceLabel(string root, IReadOnlyDictionary<string, string> refs) =>
    refs.ContainsKey("KEYCLOAK_ADMIN_PASSWORD") ? "Site" : "Instance";

  public static byte[] ReadRecoveryKeyFile(string path)
  {
    if (!File.Exists(path))
      throw new ManifestException($"recovery key file '{path}' is missing");
    return ParseRecoveryKey(File.ReadAllText(path));
  }

  public static byte[] ParseRecoveryKey(string text)
  {
    var raw = text.Trim();
    try
    {
      var base64 = Convert.FromBase64String(raw);
      if (base64.Length == 32) return base64;
    }
    catch (FormatException) { }
    try
    {
      var hex = Convert.FromHexString(raw);
      if (hex.Length == 32) return hex;
    }
    catch (FormatException) { }
    throw new ManifestException("recovery key must be a 32-byte base64 or hex value");
  }

  public static int PostgresPort(
    ManifestDocument manifest, InstanceResources resources, Func<string, string?> env)
  {
    if (env("TAVMS_BACKUP_POSTGRES_PORT") is { Length: > 0 } raw &&
        int.TryParse(raw, out var overridden) && overridden is > 0 and < 65536)
      return overridden;
    if (manifest.Resources?.Ports is { } ports && ports.TryGetValue("postgres", out var port))
      return port;
    throw new ManifestException("installation manifest has no postgres port; set TAVMS_BACKUP_POSTGRES_PORT");
  }

  public static List<BackupDatabaseTarget> ResolveDatabases(
    InstanceResources resources, IReadOnlyDictionary<string, string> refs, SecretStore store, string label)
  {
    if (resources.Databases is null || resources.Databases.Count == 0)
      throw new ManifestException($"{label} instance names no databases");
    var result = new List<BackupDatabaseTarget>();
    foreach (var (key, database) in resources.Databases.OrderBy(kv => kv.Key, StringComparer.Ordinal))
    {
      if (string.IsNullOrWhiteSpace(database)) continue;
      if (resources.DatabaseRoles?.GetValueOrDefault(key) is not { Length: > 0 } role)
        throw new ManifestException($"{label} database '{key}' has no role in the manifest");
      var secretName = $"POSTGRES_{key.ToUpperInvariant()}_PASSWORD";
      if (!refs.TryGetValue(secretName, out var secretPath))
        throw new ManifestException($"{label} manifest has no {secretName} secret reference");
      var password = store.ReadSecret(secretPath);
      result.Add(new BackupDatabaseTarget(key, database, role, password));
    }
    return result;
  }

  public static string? EnsureFreeSpace(
    string root, string installationId, ManifestInstance instance, string host, int port,
    List<BackupDatabaseTarget> dbTargets, string targetDir)
  {
    long required = MinimumFreeSpaceFloorBytes;
    try
    {
      var settingsBytes = EstimateSettingsBytes(root, installationId, instance);
      var dbBytes = EstimateDatabaseBytes(host, port, dbTargets);
      if (dbBytes >= 0)
        required = Math.Max((dbBytes + settingsBytes) * 2, MinimumFreeSpaceFloorBytes);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ManifestException)
    {
      required = MinimumFreeSpaceFloorBytes;
    }
    var available = GetAvailableFreeBytes(targetDir);
    if (available < required)
      return $"target '{targetDir}' does not have enough free space: {available} bytes available, about {required} bytes required";
    return null;
  }

  public static long GetAvailableFreeBytes(string path)
  {
    var full = Path.GetFullPath(path);
    if (AvailableFreeBytesOverride is { } probe) return probe(full);
    var existing = full;
    while (!Directory.Exists(existing) && !File.Exists(existing))
    {
      var parent = Path.GetDirectoryName(existing);
      if (string.IsNullOrEmpty(parent) || string.Equals(parent, existing, StringComparison.Ordinal)) break;
      existing = parent;
    }
    var root = Path.GetPathRoot(existing);
    if (string.IsNullOrEmpty(root)) root = existing;
    return new DriveInfo(root).AvailableFreeSpace;
  }

  public static long EstimateDatabaseBytes(string host, int port, List<BackupDatabaseTarget> databases)
  {
    long total = 0;
    foreach (var db in databases)
    {
      try
      {
        var builder = db.ConnectionString(host, port);
        builder.Timeout = 5;
        using var connection = new NpgsqlConnection(builder.ConnectionString);
        connection.Open();
        using var command = new NpgsqlCommand("SELECT pg_database_size(current_database());", connection)
        {
          CommandTimeout = 5,
        };
        total += Convert.ToInt64(command.ExecuteScalar() ?? 0L);
      }
      catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException or System.Net.Sockets.SocketException)
      {
        return -1;
      }
    }
    return total;
  }

  public static long EstimateSettingsBytes(
    string root, string installationId, ManifestInstance instance)
  {
    var slot = instance.Slot ?? throw new ManifestException("instance has no slot");
    long total = 0;
    void Add(string relative, Func<string, bool>? skip = null)
    {
      var directory = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
      if (!Directory.Exists(directory)) return;
      foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
      {
        if (skip is not null && skip(Path.GetFileName(file))) continue;
        try { total += new FileInfo(file).Length; } catch (IOException) { }
      }
    }
    Add($"instances/{slot}/config");
    Add($"instances/{slot}/dapr/components");
    Add($"instances/{slot}/secrets",
      name => string.Equals(name, RecoveryKeyFileName, StringComparison.OrdinalIgnoreCase));
    Add($"instances/{slot}/dapr/config");
    Add($"installations/{installationId}/infrastructure/config");
    return total;
  }

  public static void AddSettingsParts(
    string root, string installationId, ManifestInstance instance, List<BackupInputPart> parts)
  {
    var slot = instance.Slot ?? throw new ManifestException("instance has no slot");
    AddDir(root, $"instances/{slot}/config", "settings", parts);
    AddDir(root, $"instances/{slot}/dapr/components", "settings", parts);
    AddDir(root, $"instances/{slot}/dapr/config", "settings", parts);
    AddDir(root, $"instances/{slot}/secrets", "secret", parts,
      skip: name => string.Equals(name, RecoveryKeyFileName, StringComparison.OrdinalIgnoreCase));
    AddDir(root, $"installations/{installationId}/infrastructure/config", "settings", parts);
  }

  public static void AddDir(
    string root, string relativeDir, string kind, List<BackupInputPart> parts,
    Func<string, bool>? skip = null)
  {
    var directory = Path.Combine(root, relativeDir.Replace('/', Path.DirectorySeparatorChar));
    if (!Directory.Exists(directory)) return;
    foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
               .OrderBy(f => f, StringComparer.Ordinal))
    {
      if (skip is not null && skip(Path.GetFileName(file))) continue;
      var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
      parts.Add(BackupInputPart.FromFile($"{kind}/{rel}", kind, null, file));
    }
  }

  public static void RunPgDump(
    string pgDump, string host, int port, BackupDatabaseTarget db, string snapshotId, string dumpPath,
    IReadOnlyList<string> excludedTables, CancellationToken ct)
  {
    var psi = new ProcessStartInfo
    {
      FileName = pgDump,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var arg in new[]
             {
               "--format=plain", "--no-owner", "--no-privileges", "--no-comments", "--encoding=UTF8",
               "--snapshot", snapshotId,
               "--host", host, "--port", port.ToString(), "--username", db.Role, "--dbname", db.Database,
             })
      psi.ArgumentList.Add(arg);
    foreach (var table in excludedTables)
    {
      psi.ArgumentList.Add("--exclude-table");
      psi.ArgumentList.Add(table);
    }
    psi.Environment["PGPASSWORD"] = db.Password;
    using var process = Process.Start(psi)
      ?? throw new ManifestException($"could not start {pgDump}");
    using var registration = ct.Register(() =>
    {
      try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { }
    });
    var stderrTask = process.StandardError.ReadToEndAsync();
    try
    {
      using var output = new FileStream(dumpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024);
      var buffer = new byte[64 * 1024];
      var input = process.StandardOutput.BaseStream;
      while (true)
      {
        ct.ThrowIfCancellationRequested();
        var read = input.Read(buffer, 0, buffer.Length);
        if (read <= 0) break;
        output.Write(buffer, 0, read);
      }
      output.Flush(flushToDisk: true);
    }
    catch (Exception ex) when (ex is IOException or OperationCanceledException)
    {
      try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { }
      try { process.WaitForExit(5000); } catch (Exception) { }
      TryDeleteFile(dumpPath);
      if (ex is OperationCanceledException && ct.IsCancellationRequested)
        throw new OperationCanceledException(ct);
      throw;
    }
    process.WaitForExit();
    var stderr = stderrTask.GetAwaiter().GetResult();
    if (ct.IsCancellationRequested)
    {
      TryDeleteFile(dumpPath);
      throw new OperationCanceledException(ct);
    }
    if (process.ExitCode != 0)
    {
      TryDeleteFile(dumpPath);
      throw new ManifestException($"pg_dump of database '{db.Key}' failed: {stderr.Trim()}");
    }
  }

  public static void RunPsqlPart(
    string psql, string host, int port, BackupDatabaseTarget db,
    BackupBundleReader reader, CancellationToken ct)
  {
    var psi = new ProcessStartInfo
    {
      FileName = psql,
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var arg in new[]
             {
               "--host", host, "--port", port.ToString(), "--username", db.Role,
               "--dbname", db.Database, "--set", "ON_ERROR_STOP=1", "--single-transaction", "--quiet",
             })
      psi.ArgumentList.Add(arg);
    psi.Environment["PGPASSWORD"] = db.Password;
    using var process = Process.Start(psi)
      ?? throw new ManifestException($"could not start {psql}");
    using var registration = ct.Register(() =>
    {
      try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { }
    });
    var stderrTask = process.StandardError.ReadToEndAsync();
    var stdoutTask = process.StandardOutput.ReadToEndAsync();
    string? pipeError = null;
    try
    {
      try
      {
        reader.CopyNextPart(process.StandardInput.BaseStream, null, ct);
        process.StandardInput.BaseStream.Flush();
        process.StandardInput.Close();
      }
      catch (IOException ex)
      {
        pipeError = ex.Message;
        try { process.StandardInput.Close(); } catch (Exception) { }
      }
      catch (OperationCanceledException)
      {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { }
        try { process.WaitForExit(5000); } catch (Exception) { }
        throw;
      }
      if (ct.IsCancellationRequested)
      {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { }
      }
      process.WaitForExit();
      var stderr = stderrTask.GetAwaiter().GetResult();
      _ = stdoutTask.GetAwaiter().GetResult();
      if (ct.IsCancellationRequested)
        throw new OperationCanceledException(ct);
      if (process.ExitCode != 0)
        throw new ManifestException($"psql restore of database '{db.Key}' failed: {stderr.Trim()}");
      if (pipeError is not null)
        throw new ManifestException($"psql restore of database '{db.Key}' failed: {pipeError}");
    }
    finally
    {
      if (!process.HasExited)
      {
        try { process.Kill(entireProcessTree: true); } catch (Exception) { }
        try { process.WaitForExit(5000); } catch (Exception) { }
      }
    }
  }

  public static List<string> ReadSchemaVersions(NpgsqlConnection connection, NpgsqlTransaction? tx)
  {
    using (var exists = Command(connection, tx,
      "SELECT to_regclass('public.schema_migrations') IS NOT NULL;"))
    {
      if (!(bool)(exists.ExecuteScalar() ?? false))
        return [];
    }
    var versions = new List<string>();
    using var command = Command(connection, tx,
      "SELECT name FROM schema_migrations ORDER BY name;");
    using var reader = command.ExecuteReader();
    while (reader.Read()) versions.Add(reader.GetString(0));
    return versions;
  }

  public static List<string> ReadExtensionConfigTables(
    NpgsqlConnection connection, NpgsqlTransaction? tx)
  {
    var tables = new List<string>();
    using var cmd = Command(connection, tx, """
      SELECT quote_ident(n.nspname) || '.' || quote_ident(c.relname)
      FROM pg_extension e
      JOIN LATERAL unnest(e.extconfig) AS cfg(oid) ON true
      JOIN pg_class c ON c.oid = cfg.oid
      JOIN pg_namespace n ON n.oid = c.relnamespace
      WHERE e.extconfig IS NOT NULL
      ORDER BY 1;
      """);
    using var reader = cmd.ExecuteReader();
    while (reader.Read()) tables.Add(reader.GetString(0));
    return tables;
  }

  public static long CountUserObjects(NpgsqlConnection connection)
  {
    return ScalarLong(connection, null, """
      SELECT count(*) FROM pg_class c
      JOIN pg_namespace n ON n.oid = c.relnamespace
      WHERE n.nspname = 'public'
        AND c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f')
        AND NOT EXISTS (
          SELECT 1 FROM pg_depend d
          WHERE d.classid = 'pg_class'::regclass
            AND d.objid = c.oid
            AND d.deptype = 'e');
      """);
  }

  public static void CleanupOwnRestoreObjects(NpgsqlConnection connection)
  {
    using var command = new NpgsqlCommand("""
      DO $cleanup$
      DECLARE item record;
      BEGIN
        FOR item IN
          SELECT c.relname, c.relkind
          FROM pg_class c
          JOIN pg_namespace n ON n.oid = c.relnamespace
          WHERE n.nspname = 'public'
            AND c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f')
            AND NOT EXISTS (
              SELECT 1 FROM pg_depend d
              WHERE d.classid = 'pg_class'::regclass
                AND d.objid = c.oid
                AND d.deptype = 'e')
          ORDER BY CASE c.relkind
            WHEN 'v' THEN 0 WHEN 'm' THEN 1 WHEN 'r' THEN 2 WHEN 'p' THEN 3
            WHEN 'f' THEN 4 ELSE 5 END
        LOOP
          EXECUTE format('DROP %s IF EXISTS public.%I CASCADE',
            CASE item.relkind
              WHEN 'v' THEN 'VIEW'
              WHEN 'm' THEN 'MATERIALIZED VIEW'
              WHEN 'S' THEN 'SEQUENCE'
              WHEN 'f' THEN 'FOREIGN TABLE'
              ELSE 'TABLE'
            END, item.relname);
        END LOOP;
      END
      $cleanup$;
      """, connection);
    command.ExecuteNonQuery();
  }

  public static T LoadJournal<T>(string path) where T : new()
  {
    try
    {
      if (!File.Exists(path)) return new T();
      return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? new T();
    }
    catch (JsonException)
    {
      return new T();
    }
  }

  public static void SaveJournal<T>(string path, T journal)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    try
    {
      File.WriteAllText(temp, JsonSerializer.Serialize(journal, Json) + "\n");
      File.Move(temp, path, overwrite: true);
    }
    finally
    {
      TryDeleteFile(temp);
    }
  }

  public static void TrySaveJournal<T>(string path, T journal)
  {
    if (string.IsNullOrEmpty(path)) return;
    try { SaveJournal(path, journal); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
  }

  public static InstallationPlan PlanRestoreLayout(ManifestDocument doc, string root, string what)
  {
    try
    {
      ManifestValidation.ValidateDeclaration(doc);
      return InstallationPlanner.Plan(doc, new HostRegistryDocument(),
        new PlannerOptions("restore", Root: root)).Plan;
    }
    catch (ManifestException ex)
    {
      throw new ManifestException($"{what} installation layout is invalid: {ex.Message}");
    }
  }

  public static string RestoreGatePath(string root, string installationId) =>
    Path.Combine(Path.GetFullPath(root), "installations", installationId, RestoreGateFileName);

  public static void CleanupStaleOwnTemps(string targetDir, string filePattern)
  {
    var cutoff = DateTime.UtcNow - StaleTempAge;
    try
    {
      foreach (var dir in Directory.EnumerateDirectories(targetDir, ".tavms-backup-work-*"))
      {
        try
        {
          if (Directory.GetLastWriteTimeUtc(dir) < cutoff) Directory.Delete(dir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
      }
      foreach (var file in Directory.EnumerateFiles(targetDir, filePattern))
      {
        try
        {
          if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
      }
    }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
  }

  public static NpgsqlCommand Command(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql)
  {
    var command = new NpgsqlCommand(sql, conn);
    if (tx is not null) command.Transaction = tx;
    return command;
  }

  public static void ExecuteNonQuery(NpgsqlConnection conn, NpgsqlTransaction tx, string sql)
  {
    using var command = Command(conn, tx, sql);
    command.ExecuteNonQuery();
  }

  public static long ScalarLong(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql)
  {
    using var cmd = Command(conn, tx, sql);
    return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
  }

  public static string ScalarString(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql)
  {
    using var cmd = Command(conn, tx, sql);
    return cmd.ExecuteScalar() as string ?? "";
  }

  public static bool TableExists(NpgsqlConnection connection, NpgsqlTransaction? tx, string table)
  {
    using var cmd = Command(connection, tx, """
      SELECT EXISTS (
        SELECT 1 FROM information_schema.tables
        WHERE table_schema = 'public' AND lower(table_name) = lower(@name)
      );
      """);
    cmd.Parameters.AddWithValue("name", table);
    return (bool)(cmd.ExecuteScalar() ?? false);
  }

  public static void TryDeleteFile(string path)
  {
    try { if (File.Exists(path)) File.Delete(path); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
  }

  public static void TryDeleteDirectory(string path)
  {
    try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
  }
}
