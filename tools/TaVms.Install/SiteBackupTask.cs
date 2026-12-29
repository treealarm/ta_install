using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace TaVms.Install;

public sealed record BackupCommandResult(bool Ok, string BundlePath, string Error);
public sealed record VerifyTargetCommandResult(bool Ok, string Error);
public sealed record RestoreCommandResult(bool Ok, bool Verified, string Error, string SiteId, string JournalPath);

/// <summary>
/// Local installer task with backup rights: exports the Site's owner databases, settings and
/// private secrets into an encrypted bundle, or restores a verified bundle into a clean Site
/// without activating the old service credentials.
/// </summary>
public static class SiteBackupTask
{
  public const string RecoveryKeySecret = "BACKUP_RECOVERY_KEY";
  public const string RecoveryKeyFileName = "backup-recovery.key";
  /// <summary>Set by the systemd task unit: its /tmp, /var/tmp and /dev/shm are private to the
  /// unit and disappear with it, so they are never accepted as a persistent backup destination.</summary>
  public const string PrivateTmpVariable = "TAVMS_BACKUP_PRIVATE_TMP";
  private static readonly string[] UnixTemporaryRoots = ["/tmp", "/var/tmp", "/dev/shm", "/run"];
  // Realm keys Keycloak created for a realm: each provider stores its private material in
  // component_config rows of the realm's component; a key counts as usable only when every
  // required setting is present and non-empty.
  private static readonly Dictionary<string, string[]> RequiredRealmKeySettings = new(StringComparer.Ordinal)
  {
    ["rsa-generated"] = ["privateKey", "certificate"],
    ["rsa-enc-generated"] = ["privateKey", "certificate"],
    ["ecdsa-generated"] = ["privateKey", "certificate"],
    ["hmac-generated"] = ["secret"],
    ["aes-generated"] = ["secret"],
  };
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = true,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  private sealed class DatabaseTarget(string key, string database, string role, string password)
  {
    public string Key { get; } = key;
    public string Database { get; } = database;
    public string Role { get; } = role;
    public string Password { get; } = password;

    public NpgsqlConnectionStringBuilder ConnectionString(string host, int port) => new()
    {
      Host = host, Port = port, Database = Database, Username = Role, Password = Password,
      Pooling = false, Timeout = 10,
    };
  }

  private sealed class VerificationSummary
  {
    public string SiteId { get; set; } = "";
    public CfgSummary Cfg { get; set; } = new();
    public MapSummary Map { get; set; } = new();
    public RealmSummary Realm { get; set; } = new();
  }

  private sealed class CfgSummary
  {
    public string SiteId { get; set; } = "";
    public long Devices { get; set; }
    public long Cameras { get; set; }
    public long Nodes { get; set; }
    public long ActiveNodes { get; set; }
    public long MediaMtxServers { get; set; }
  }

  private sealed class MapSummary
  {
    public long Objects { get; set; }
    public long Rights { get; set; }
    public long Spaces { get; set; }
    public long DeviceNodes { get; set; }
    public string ObjectsDigest { get; set; } = "";
    public string RightsDigest { get; set; } = "";
  }

  private sealed class RealmSummary
  {
    public string Realm { get; set; } = "";
    public long Users { get; set; }
    public long Credentials { get; set; }
    public long Roles { get; set; }
    public long Clients { get; set; }
    public long RealmKeys { get; set; }
    public long RealmKeysWithMaterial { get; set; }
  }

  private sealed class RestoreJournal
  {
    public List<RestoreJournalEntry> Entries { get; set; } = [];
  }

  private sealed class RestoreJournalEntry
  {
    public DateTime AtUtc { get; set; }
    public string OwnerId { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string PeriodKey { get; set; } = "";
    public string TargetInstallationId { get; set; } = "";
    public bool Success { get; set; }
    public string Detail { get; set; } = "";
  }

  public static BackupCommandResult Backup(
    string root, string installationId, string target, string periodKey, Func<string, string?>? environment = null)
  {
    var env = environment ?? Environment.GetEnvironmentVariable;
    try
    {
      var fullRoot = Path.GetFullPath(root);
      var (manifest, site) = LoadSite(fullRoot, installationId);
      if (site.Legacy == true)
        return new BackupCommandResult(false, "", "legacy imported layouts are backed up only after their explicit cutover");
      if (string.IsNullOrWhiteSpace(periodKey) ||
          periodKey.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        return new BackupCommandResult(false, "", "period key is empty or contains unsupported characters");
      var resources = site.Resources ?? throw new ManifestException("site instance has no resources");
      var refs = resources.SecretRefs ?? site.SecretRefs ?? [];
      var store = new SecretStore(fullRoot);
      var recoveryKey = ReadRecoveryKey(fullRoot, refs, store, env);
      if (TargetPathProblem(target, env) is { } targetProblem)
        return new BackupCommandResult(false, "", targetProblem);
      var targetDir = Path.GetFullPath(target);
      Directory.CreateDirectory(targetDir);

      var host = env("TAVMS_BACKUP_POSTGRES_HOST") ?? "127.0.0.1";
      var port = PostgresPort(manifest, resources, env);
      var dbTargets = ResolveDatabases(resources, refs, store);
      var pgDump = env("TAVMS_PG_DUMP") ?? "pg_dump";
      var started = DateTime.UtcNow;

      var parts = new List<BackupInputPart>();
      var schemaVersions = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
      var siteId = "";
      VerificationSummary? verification = null;
      RealmSummary realmSummary = new();
      foreach (var db in dbTargets.OrderBy(d => d.Key, StringComparer.Ordinal))
      {
        var dump = RunPgDump(pgDump, host, port, db);
        parts.Add(new BackupInputPart($"db/{db.Key}.sql", "database", db.Key, dump));
        using var connection = new NpgsqlConnection(db.ConnectionString(host, port).ConnectionString);
        connection.Open();
        schemaVersions[db.Key] = ReadSchemaVersions(connection);
        if (db.Key == "keycloak")
        {
          realmSummary = ReadRealmSummary(connection, resources.Keycloak?.GetValueOrDefault("realm") ?? "");
          var kcVersion = ReadKeycloakVersion(connection);
          if (kcVersion.Count > 0) schemaVersions["keycloak_version"] = kcVersion;
        }
        if (db.Key == "cfg")
        {
          using var siteCmd = new NpgsqlCommand("SELECT site_id::text FROM deployment WHERE id = 1;", connection);
          siteId = siteCmd.ExecuteScalar() as string ?? "";
        }
        connection.Close();
      }
      if (string.IsNullOrWhiteSpace(siteId))
        return new BackupCommandResult(false, "", "ta_cfg.deployment has no site_id; the bundle cannot identify its owner");

      verification = ComputeVerification(fullRoot, manifest, resources, refs, store, host, port, dbTargets);
      if (verification.SiteId != siteId)
        return new BackupCommandResult(false, "", "verification summary site_id disagrees with ta_cfg.deployment");

      // Settings and closed secrets: the deployed configuration is part of the backup, but the
      // recovery key that decrypts this bundle is never stored inside it.
      AddSettingsParts(fullRoot, site, parts);

      parts.Add(new BackupInputPart("metadata/manifest.json", "metadata", null,
        File.ReadAllBytes(Path.Combine(fullRoot, "installations", installationId, "manifest.json"))));
      parts.Add(new BackupInputPart("metadata/realm-summary.json", "metadata", null,
        JsonSerializer.SerializeToUtf8Bytes(realmSummary, Json)));
      parts.Add(new BackupInputPart("metadata/verification.json", "metadata", null,
        JsonSerializer.SerializeToUtf8Bytes(verification, Json)));
      parts.Add(new BackupInputPart("metadata/schema-versions.json", "metadata", null,
        JsonSerializer.SerializeToUtf8Bytes(schemaVersions, Json)));

      var now = DateTime.UtcNow;
      var backupManifest = new BackupManifest
      {
        OwnerId = siteId,
        SiteId = siteId,
        InstallationId = installationId,
        PeriodKey = periodKey,
        CreatedAtUtc = now,
        SchemaVersions = new Dictionary<string, List<string>>(schemaVersions, StringComparer.Ordinal),
        Consistency = new BackupConsistencyMarks
        {
          Complete = true,
          Source = "site-backup-task",
          SiteIdSource = "ta_cfg.deployment.site_id",
          StartedAtUtc = started,
          FinishedAtUtc = now,
        },
        RecoveryJournal =
        [
          new RecoveryJournalEntry
          {
            AtUtc = now,
            Action = "bundle-created",
            Success = true,
            Detail = $"period {periodKey}; {parts.Count} parts; site {siteId}",
          },
        ],
      };
      var stamp = now.ToString("yyyyMMdd'T'HHmmss'Z'");
      var bundlePath = Path.Combine(targetDir, $"site-{periodKey}-{stamp}.tvmb");
      BackupBundle.Write(bundlePath, recoveryKey, backupManifest, parts);

      // Verify what was written before declaring success: an unreadable or partial bundle must
      // never replace the previous successful copy as "last success".
      try
      {
        var readBack = BackupBundle.Read(bundlePath, recoveryKey);
        if (readBack.Manifest.SiteId != siteId || readBack.Parts.Count != parts.Count)
          throw new InvalidDataException("read-back verification disagreed with the written bundle");
      }
      catch
      {
        try { File.Delete(bundlePath); } catch (IOException) { }
        throw;
      }
      return new BackupCommandResult(true, bundlePath, "");
    }
    catch (Exception ex) when (ex is ManifestException or IOException or UnauthorizedAccessException or NpgsqlException or InvalidDataException)
    {
      return new BackupCommandResult(false, "", ex.Message);
    }
  }

  public static RestoreCommandResult Restore(
    string root, string bundlePath, string recoveryKeyFile, string targetInstallationId,
    Func<string, string?>? environment = null)
  {
    var env = environment ?? Environment.GetEnvironmentVariable;
    var journalPath = "";
    try
    {
      var fullRoot = Path.GetFullPath(root);
      var key = ReadRecoveryKeyFile(recoveryKeyFile);
      BackupBundleContent content;
      try
      {
        content = BackupBundle.Read(Path.GetFullPath(bundlePath), key);
      }
      catch (InvalidDataException ex)
      {
        return new RestoreCommandResult(false, false, ex.Message, "", "");
      }
      var bundle = content.Manifest;
      if (string.IsNullOrWhiteSpace(bundle.SiteId) || bundle.OwnerId != bundle.SiteId)
        return new RestoreCommandResult(false, false, "bundle owner/site identity is missing or inconsistent", "", "");

      var (manifest, site) = LoadSite(fullRoot, targetInstallationId);
      if (site.Legacy == true)
        return new RestoreCommandResult(false, false, "restore target must be a new Site profile layout", "", "");
      var resources = site.Resources ?? throw new ManifestException("target site instance has no resources");
      var refs = resources.SecretRefs ?? site.SecretRefs ?? [];
      var store = new SecretStore(fullRoot);
      var host = env("TAVMS_BACKUP_POSTGRES_HOST") ?? "127.0.0.1";
      var port = PostgresPort(manifest, resources, env);
      var targetDbs = ResolveDatabases(resources, refs, store);

      var expectedVerificationBytes = RequirePart(content, "metadata/verification.json");
      var expectedVerification = JsonSerializer.Deserialize<VerificationSummary>(
        expectedVerificationBytes, Json)
        ?? throw new InvalidDataException("bundle verification summary is empty");
      var expectedSchemas = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(
        RequirePart(content, "metadata/schema-versions.json"), Json)
        ?? throw new InvalidDataException("bundle schema versions are missing");

      // Isolation: only restore into databases that have no user tables yet, so an operator's
      // running installation is never overwritten and the target keeps its own fresh credentials.
      foreach (var db in targetDbs)
      {
        using var connection = new NpgsqlConnection(db.ConnectionString(host, port).ConnectionString);
        connection.Open();
        using var count = new NpgsqlCommand(
          "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public';", connection);
        var tables = Convert.ToInt64(count.ExecuteScalar());
        if (tables != 0)
          return new RestoreCommandResult(false, false,
            $"target database '{db.Database}' is not empty ({tables} tables): restore only into a clean Site", "", "");
      }

      var psql = env("TAVMS_PSQL") ?? "psql";
      foreach (var db in targetDbs.OrderBy(d => d.Key, StringComparer.Ordinal))
      {
        var partName = $"db/{db.Key}.sql";
        if (!content.Parts.TryGetValue(partName, out var dump))
          throw new InvalidDataException($"bundle has no database part '{partName}' for the target Site");
        RunPsql(psql, host, port, db, dump);
      }

      // Close legacy enrollment as part of the restored data; old service secrets from the bundle
      // are never copied into the target layout, and its fresh credentials stay in place.
      var cfg = targetDbs.SingleOrDefault(d => d.Key == "cfg")
        ?? throw new ManifestException("target Site has no cfg database");
      using (var connection = new NpgsqlConnection(cfg.ConnectionString(host, port).ConnectionString))
      {
        connection.Open();
        using var close = new NpgsqlCommand("UPDATE deployment SET enrollment_open = false;", connection);
        close.ExecuteNonQuery();
        connection.Close();
      }

      var verification = ComputeVerification(fullRoot, manifest, resources, refs, store, host, port, targetDbs);
      var actualJson = JsonSerializer.Serialize(verification, Json);
      var expectedJson = JsonSerializer.Serialize(expectedVerification, Json);
      if (!string.Equals(actualJson, expectedJson, StringComparison.Ordinal))
      {
        WriteJournal(fullRoot, targetInstallationId, bundle, false, "restored data did not match bundle summary", out journalPath);
        return new RestoreCommandResult(false, false,
          "restored data did not match the bundle verification summary (tree, rights, realm or site_id)", bundle.SiteId, journalPath);
      }
      if (verification.SiteId != bundle.SiteId)
      {
        WriteJournal(fullRoot, targetInstallationId, bundle, false, "site_id mismatch", out journalPath);
        return new RestoreCommandResult(false, false,
          $"restored site_id '{verification.SiteId}' differs from bundle owner '{bundle.SiteId}'", verification.SiteId, journalPath);
      }
      foreach (var db in targetDbs.OrderBy(d => d.Key, StringComparer.Ordinal))
      {
        using var connection = new NpgsqlConnection(db.ConnectionString(host, port).ConnectionString);
        connection.Open();
        var actual = ReadSchemaVersions(connection);
        var expected = expectedSchemas.GetValueOrDefault(db.Key) ?? [];
        if (!actual.SequenceEqual(expected, StringComparer.Ordinal))
        {
          WriteJournal(fullRoot, targetInstallationId, bundle, false, "schema version mismatch", out journalPath);
          return new RestoreCommandResult(false, false,
            $"restored schema versions of '{db.Key}' do not match the bundle", verification.SiteId, journalPath);
        }
        connection.Close();
      }
      // The realm was verified from the restored Keycloak database, not from the rendered
      // realm.json: users, credentials, roles, clients and realm keys must all be present as
      // they were in the source database.
      if (verification.Realm.Users != expectedVerification.Realm.Users ||
          verification.Realm.Credentials != expectedVerification.Realm.Credentials ||
          verification.Realm.Roles != expectedVerification.Realm.Roles ||
          verification.Realm.RealmKeysWithMaterial != expectedVerification.Realm.RealmKeysWithMaterial)
      {
        WriteJournal(fullRoot, targetInstallationId, bundle, false, "realm verification failed", out journalPath);
        return new RestoreCommandResult(false, false,
          "restored Keycloak realm does not match the database summary (users, credentials, roles or keys)", verification.SiteId, journalPath);
      }

      WriteJournal(fullRoot, targetInstallationId, bundle, true,
        $"restored and verified; parts={content.Parts.Count}; schemaVersions={expectedSchemas.Count}; realm={verification.Realm.Realm}",
        out journalPath);
      return new RestoreCommandResult(true, true, "", bundle.SiteId, journalPath);
    }
    catch (Exception ex) when (ex is ManifestException or IOException or UnauthorizedAccessException or NpgsqlException or InvalidDataException)
    {
      return new RestoreCommandResult(false, false, ex.Message, "", journalPath);
    }
  }

  /// <summary>
  /// Checks a candidate backup target with this task's own rights and paths: the installation
  /// manifest and recovery key must be readable, the target must be an absolute writable
  /// directory (probed with a file that is removed again). Never touches the target's contents.
  /// </summary>
  public static VerifyTargetCommandResult VerifyTarget(
    string root, string installationId, string target, Func<string, string?>? environment = null)
  {
    var env = environment ?? Environment.GetEnvironmentVariable;
    try
    {
      var fullRoot = Path.GetFullPath(root);
      var (_, site) = LoadSite(fullRoot, installationId);
      if (site.Legacy == true)
        return new VerifyTargetCommandResult(false, "legacy imported layouts are backed up only after their explicit cutover");
      var resources = site.Resources ?? throw new ManifestException("site instance has no resources");
      var refs = resources.SecretRefs ?? site.SecretRefs ?? [];
      var store = new SecretStore(fullRoot);
      _ = ReadRecoveryKey(fullRoot, refs, store, env);
      _ = ResolveDatabases(resources, refs, store);
      if (TargetPathProblem(target, env) is { } targetProblem)
        return new VerifyTargetCommandResult(false, targetProblem);
      try
      {
        Directory.CreateDirectory(target);
        var probe = Path.Combine(target, $".tavms-backup-verify-{Guid.NewGuid():N}");
        File.WriteAllText(probe, "ok");
        File.Delete(probe);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
      {
        return new VerifyTargetCommandResult(false, $"target '{target}' is not writable: {ex.Message}");
      }
      return new VerifyTargetCommandResult(true, "");
    }
    catch (Exception ex) when (ex is ManifestException or IOException or UnauthorizedAccessException or InvalidDataException)
    {
      return new VerifyTargetCommandResult(false, ex.Message);
    }
  }

  private static (ManifestDocument Manifest, ManifestInstance Site) LoadSite(string root, string installationId)
  {
    if (string.IsNullOrWhiteSpace(installationId))
      throw new ManifestException("installation id is required");
    var path = Path.Combine(root, "installations", installationId, "manifest.json");
    if (!File.Exists(path))
      throw new ManifestException($"installation '{installationId}' has no active manifest under {root}");
    var manifest = InstallationApplier.ReadManifestFile(path);
    var site = manifest.Instances?.FirstOrDefault(i => i.Role == "site" && i.Resources is not null)
      ?? throw new ManifestException($"installation '{installationId}' has no Site instance with materialized resources");
    return (manifest, site);
  }

  private static byte[] ReadRecoveryKey(
    string root, IReadOnlyDictionary<string, string> refs, SecretStore store, Func<string, string?> env)
  {
    if (env("TAVMS_BACKUP_RECOVERY_KEY_FILE") is { Length: > 0 } explicitFile)
      return ReadRecoveryKeyFile(explicitFile);
    if (!refs.TryGetValue(RecoveryKeySecret, out var relative))
      throw new ManifestException($"Site manifest has no {RecoveryKeySecret} secret reference");
    var path = store.Resolve(relative);
    if (!File.Exists(path))
      throw new ManifestException($"backup recovery key '{relative}' is missing under {root}");
    return ParseRecoveryKey(File.ReadAllText(path));
  }

  private static byte[] ReadRecoveryKeyFile(string path)
  {
    if (!File.Exists(path))
      throw new ManifestException($"recovery key file '{path}' is missing");
    return ParseRecoveryKey(File.ReadAllText(path));
  }

  private static byte[] ParseRecoveryKey(string text)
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

  private static int PostgresPort(
    ManifestDocument manifest, InstanceResources resources, Func<string, string?> env)
  {
    if (env("TAVMS_BACKUP_POSTGRES_PORT") is { Length: > 0 } raw &&
        int.TryParse(raw, out var overridden) && overridden is > 0 and < 65536)
      return overridden;
    if (manifest.Resources?.Ports is { } ports && ports.TryGetValue("postgres", out var port))
      return port;
    throw new ManifestException("installation manifest has no postgres port; set TAVMS_BACKUP_POSTGRES_PORT");
  }

  private static List<DatabaseTarget> ResolveDatabases(
    InstanceResources resources, IReadOnlyDictionary<string, string> refs, SecretStore store)
  {
    if (resources.Databases is null || resources.Databases.Count == 0)
      throw new ManifestException("Site instance names no databases");
    var result = new List<DatabaseTarget>();
    foreach (var (key, database) in resources.Databases.OrderBy(kv => kv.Key, StringComparer.Ordinal))
    {
      if (string.IsNullOrWhiteSpace(database)) continue;
      if (resources.DatabaseRoles?.GetValueOrDefault(key) is not { Length: > 0 } role)
        throw new ManifestException($"Site database '{key}' has no role in the manifest");
      var secretName = $"POSTGRES_{key.ToUpperInvariant()}_PASSWORD";
      if (!refs.TryGetValue(secretName, out var secretPath))
        throw new ManifestException($"Site manifest has no {secretName} secret reference");
      var password = store.ReadSecret(secretPath);
      result.Add(new DatabaseTarget(key, database, role, password));
    }
    return result;
  }

  private static byte[] RequirePart(BackupBundleContent content, string name) =>
    content.Parts.TryGetValue(name, out var value)
      ? value
      : throw new InvalidDataException($"bundle is missing required part '{name}'");

  private static void AddSettingsParts(string root, ManifestInstance site, List<BackupInputPart> parts)
  {
    var slot = site.Slot ?? throw new ManifestException("site has no slot");
    var installId = root.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
    AddDir(root, $"instances/{slot}/config", "settings", parts);
    AddDir(root, $"instances/{slot}/dapr/components", "settings", parts);
    AddDir(root, $"instances/{slot}/secrets", "secret", parts,
      skip: name => string.Equals(name, RecoveryKeyFileName, StringComparison.OrdinalIgnoreCase));
    // Infrastructure configuration (postgres/rabbit tuning) if materialized under the root.
    var installationsDir = Path.Combine(root, "installations");
    if (Directory.Exists(installationsDir))
    {
      foreach (var dir in Directory.EnumerateDirectories(installationsDir))
      {
        var config = Path.Combine(dir, "infrastructure", "config");
        if (File.Exists(Path.Combine(dir, "manifest.json")) && Directory.Exists(config))
        {
          var rel = Path.GetRelativePath(root, config).Replace('\\', '/');
          AddDir(root, rel, "settings", parts);
        }
      }
    }
    _ = installId;
  }

  private static void AddDir(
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
      parts.Add(new BackupInputPart($"{kind}/{rel}", kind, null, File.ReadAllBytes(file)));
    }
  }

  private static byte[] RunPgDump(string pgDump, string host, int port, DatabaseTarget db)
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
               "--format=plain", "--no-owner", "--no-privileges", "--encoding=UTF8",
               "--host", host, "--port", port.ToString(), "--username", db.Role, "--dbname", db.Database,
             })
      psi.ArgumentList.Add(arg);
    psi.Environment["PGPASSWORD"] = db.Password;
    using var process = Process.Start(psi)
      ?? throw new ManifestException($"could not start {pgDump}");
    using var output = new MemoryStream();
    var stderrTask = process.StandardError.ReadToEndAsync();
    process.StandardOutput.BaseStream.CopyTo(output);
    process.WaitForExit();
    var stderr = stderrTask.GetAwaiter().GetResult();
    if (process.ExitCode != 0)
      throw new ManifestException($"pg_dump of database '{db.Key}' failed: {stderr.Trim()}");
    return output.ToArray();
  }

  private static void RunPsql(string psql, string host, int port, DatabaseTarget db, byte[] dump)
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
    var stderrTask = process.StandardError.ReadToEndAsync();
    var stdoutTask = process.StandardOutput.ReadToEndAsync();
    process.StandardInput.BaseStream.Write(dump, 0, dump.Length);
    process.StandardInput.BaseStream.Flush();
    process.StandardInput.Close();
    process.WaitForExit();
    var stderr = stderrTask.GetAwaiter().GetResult();
    _ = stdoutTask.GetAwaiter().GetResult();
    if (process.ExitCode != 0)
      throw new ManifestException($"psql restore of database '{db.Key}' failed: {stderr.Trim()}");
  }

  private static List<string> ReadSchemaVersions(NpgsqlConnection connection)
  {
    using (var exists = new NpgsqlCommand(
      "SELECT to_regclass('public.schema_migrations') IS NOT NULL;", connection))
    {
      if (!(bool)(exists.ExecuteScalar() ?? false))
        return [];
    }
    var versions = new List<string>();
    using var command = new NpgsqlCommand(
      "SELECT name FROM schema_migrations ORDER BY name;", connection);
    using var reader = command.ExecuteReader();
    while (reader.Read()) versions.Add(reader.GetString(0));
    return versions;
  }

  private static List<string> ReadKeycloakVersion(NpgsqlConnection connection)
  {
    using (var exists = new NpgsqlCommand("""
      SELECT to_regclass('public."MIGRATION_MODEL"') IS NOT NULL
          OR to_regclass('public.migration_model') IS NOT NULL;
      """, connection))
    {
      if (!(bool)(exists.ExecuteScalar() ?? false))
        return [];
    }
    var table = "";
    using (var name = new NpgsqlCommand("""
      SELECT table_name FROM information_schema.tables
      WHERE table_schema='public' AND lower(table_name)='migration_model' LIMIT 1;
      """, connection))
      table = name.ExecuteScalar() as string ?? "";
    if (table.Length == 0) return [];
    using var cmd = new NpgsqlCommand($"SELECT version FROM \"{table}\" LIMIT 1;", connection);
    var version = cmd.ExecuteScalar()?.ToString();
    return string.IsNullOrWhiteSpace(version) ? [] : [version];
  }

  private static RealmSummary ReadRealmSummary(NpgsqlConnection connection, string expectedRealm)
  {
    if (string.IsNullOrWhiteSpace(expectedRealm))
      throw new ManifestException("Site manifest has no Keycloak realm name");
    if (!TableExists(connection, "realm"))
      throw new ManifestException($"Keycloak database has no realm table; expected realm '{expectedRealm}' is missing");
    string? realmId;
    using (var cmd = new NpgsqlCommand("SELECT id FROM realm WHERE name = @name LIMIT 1;", connection))
    {
      cmd.Parameters.AddWithValue("name", expectedRealm);
      realmId = cmd.ExecuteScalar()?.ToString();
    }
    if (string.IsNullOrEmpty(realmId))
      throw new ManifestException($"Keycloak realm '{expectedRealm}' is missing from the database");
    if (!TableExists(connection, "component") || !TableExists(connection, "component_config"))
      throw new ManifestException("Keycloak database has no component tables; the realm schema is not supported");
    var summary = new RealmSummary { Realm = expectedRealm };
    long Count(string sql)
    {
      using var cmd = new NpgsqlCommand(sql, connection);
      cmd.Parameters.AddWithValue("rid", realmId);
      return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }
    summary.Users = Count("SELECT count(*) FROM user_entity WHERE realm_id = @rid;");
    summary.Credentials = Count(
      "SELECT count(*) FROM credential c JOIN user_entity u ON u.id = c.user_id WHERE u.realm_id = @rid;");
    summary.Roles = Count("SELECT count(*) FROM keycloak_role WHERE realm_id = @rid;");
    summary.Clients = Count("SELECT count(*) FROM client WHERE realm_id = @rid;");
    foreach (var (provider, required) in RequiredRealmKeySettings)
    {
      var componentIds = new List<string>();
      using (var components = new NpgsqlCommand("""
        SELECT id FROM component
        WHERE parent_id = @rid AND realm_id = @rid AND provider_id = @provider;
        """, connection))
      {
        components.Parameters.AddWithValue("rid", realmId);
        components.Parameters.AddWithValue("provider", provider);
        using var reader = components.ExecuteReader();
        while (reader.Read()) componentIds.Add(reader.GetString(0));
      }
      foreach (var componentId in componentIds)
      {
        summary.RealmKeys++;
        long present;
        using (var config = new NpgsqlCommand("""
          SELECT count(DISTINCT name) FROM component_config
          WHERE component_id = @id AND name = ANY(@names)
            AND value IS NOT NULL AND value <> '';
          """, connection))
        {
          config.Parameters.AddWithValue("id", componentId);
          config.Parameters.AddWithValue("names", required);
          present = Convert.ToInt64(config.ExecuteScalar() ?? 0L);
        }
        if (present == required.Length) summary.RealmKeysWithMaterial++;
      }
    }
    return summary;
  }

  private static string? TargetPathProblem(string target, Func<string, string?> env)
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

  private static bool IsTemporaryPath(string fullPath)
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

  private static bool TableExists(NpgsqlConnection connection, string table)
  {
    using var cmd = new NpgsqlCommand("""
      SELECT EXISTS (
        SELECT 1 FROM information_schema.tables
        WHERE table_schema = 'public' AND lower(table_name) = lower(@name)
      );
      """, connection);
    cmd.Parameters.AddWithValue("name", table);
    return (bool)(cmd.ExecuteScalar() ?? false);
  }

  private static VerificationSummary ComputeVerification(
    string root, ManifestDocument manifest, InstanceResources resources,
    IReadOnlyDictionary<string, string> refs, SecretStore store, string host, int port,
    List<DatabaseTarget> databases)
  {
    var result = new VerificationSummary();
    var cfg = databases.SingleOrDefault(d => d.Key == "cfg")
      ?? throw new ManifestException("Site has no cfg database");
    using (var conn = new NpgsqlConnection(cfg.ConnectionString(host, port).ConnectionString))
    {
      conn.Open();
      using var cmd = new NpgsqlCommand("SELECT site_id::text FROM deployment WHERE id = 1;", conn);
      var siteId = cmd.ExecuteScalar() as string ?? "";
      result.SiteId = siteId;
      result.Cfg.SiteId = siteId;
      long Count(string table) => ScalarLong(conn, $"SELECT count(*) FROM {table};");
      result.Cfg.Devices = Count("device");
      result.Cfg.Cameras = Count("camera_setup");
      result.Cfg.Nodes = Count("media_server_node");
      result.Cfg.ActiveNodes = ScalarLong(conn, "SELECT count(*) FROM media_server_node WHERE active;");
      result.Cfg.MediaMtxServers = Count("media_mtx_server");
    }
    var map = databases.SingleOrDefault(d => d.Key == "map");
    if (map is not null)
    {
      using var conn = new NpgsqlConnection(map.ConnectionString(host, port).ConnectionString);
      conn.Open();
      result.Map.Objects = ScalarLong(conn, "SELECT count(*) FROM objects;");
      result.Map.Rights = ScalarLong(conn, "SELECT count(*) FROM rights;");
      result.Map.Spaces = ScalarLong(conn, "SELECT count(*) FROM spaces;");
      result.Map.DeviceNodes = ScalarLong(conn, "SELECT count(*) FROM device_node;");
      result.Map.ObjectsDigest = ScalarString(conn, """
        SELECT coalesce(md5(string_agg(id::text || ':' || coalesce(parent_id::text, '') || ':' || name, '|' ORDER BY id)), '') FROM objects;
        """);
      result.Map.RightsDigest = ScalarString(conn, """
        SELECT coalesce(md5(string_agg(object_id::text || ':' || subject || ':' || action, '|' ORDER BY object_id, subject, action)), '') FROM rights;
        """);
    }
    var keycloak = databases.SingleOrDefault(d => d.Key == "keycloak");
    if (keycloak is not null)
    {
      using var conn = new NpgsqlConnection(keycloak.ConnectionString(host, port).ConnectionString);
      conn.Open();
      result.Realm = ReadRealmSummary(conn, resources.Keycloak?.GetValueOrDefault("realm") ?? "");
    }
    return result;
  }

  private static long ScalarLong(NpgsqlConnection conn, string sql)
  {
    using var cmd = new NpgsqlCommand(sql, conn);
    return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
  }

  private static string ScalarString(NpgsqlConnection conn, string sql)
  {
    using var cmd = new NpgsqlCommand(sql, conn);
    return cmd.ExecuteScalar() as string ?? "";
  }

  private static void WriteJournal(
    string root, string installationId, BackupManifest bundle, bool success, string detail,
    out string journalPath)
  {
    journalPath = Path.Combine(root, "installations", installationId, "restore-journal.json");
    RestoreJournal journal;
    try
    {
      journal = File.Exists(journalPath)
        ? JsonSerializer.Deserialize<RestoreJournal>(File.ReadAllText(journalPath), Json) ?? new RestoreJournal()
        : new RestoreJournal();
    }
    catch (JsonException)
    {
      journal = new RestoreJournal();
    }
    journal.Entries.Add(new RestoreJournalEntry
    {
      AtUtc = DateTime.UtcNow,
      OwnerId = bundle.OwnerId,
      SiteId = bundle.SiteId,
      PeriodKey = bundle.PeriodKey,
      TargetInstallationId = installationId,
      Success = success,
      Detail = detail,
    });
    Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
    File.WriteAllText(journalPath, JsonSerializer.Serialize(journal, Json) + "\n");
  }
}
