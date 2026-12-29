using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace TaVms.Install;

public sealed record BackupCommandResult(bool Ok, string BundlePath, string Error);
public sealed record VerifyTargetCommandResult(bool Ok, string Error);
public sealed record RestoreCommandResult(bool Ok, bool Verified, string Error, string SiteId, string JournalPath);

/// <summary>Attestation from the scheduler that the shared maintenance barrier was confirmed for
/// this attempt and version; an export without it is not marked consistent.</summary>
public sealed record BackupBarrierProof(string AttemptId, ulong Version);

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
  private const long MinimumFreeSpaceFloorBytes = 64L * 1024 * 1024;
  private const long MaxMetadataPartBytes = 64L * 1024 * 1024;
  private static readonly TimeSpan StaleTempAge = TimeSpan.FromDays(1);
  private static readonly string[] RequiredMetadataParts =
  [
    "metadata/manifest.json", "metadata/realm-summary.json",
    "metadata/verification.json", "metadata/schema-versions.json",
  ];

  /// <summary>Test seam invoked after a database dump finished while its snapshot transaction is
  /// still open; production leaves it null.</summary>
  internal static Action<string>? OnAfterDatabaseDump;
  /// <summary>Test seam for available free bytes at the target path.</summary>
  internal static Func<string, long>? AvailableFreeBytesOverride;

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
    string root, string installationId, string target, string periodKey,
    Func<string, string?>? environment = null,
    BackupBarrierProof? barrier = null,
    CancellationToken cancellationToken = default)
  {
    var env = environment ?? Environment.GetEnvironmentVariable;
    string? workDir = null;
    string? publishedPath = null;
    string? tempPublishPath = null;
    try
    {
      cancellationToken.ThrowIfCancellationRequested();
      var fullRoot = Path.GetFullPath(root);
      var (manifest, site) = LoadSite(fullRoot, installationId);
      if (site.Legacy == true)
        return new BackupCommandResult(false, "", "legacy imported layouts are backed up only after their explicit cutover");
      if (string.IsNullOrWhiteSpace(periodKey) ||
          periodKey.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        return new BackupCommandResult(false, "", "period key is empty or contains unsupported characters");
      if (!TryParseBarrier(barrier, out var attemptId, out var barrierVersion, out var barrierError))
        return new BackupCommandResult(false, "", barrierError);
      var resources = site.Resources ?? throw new ManifestException("site instance has no resources");
      var refs = resources.SecretRefs ?? site.SecretRefs ?? [];
      var store = new SecretStore(fullRoot);
      var recoveryKey = ReadRecoveryKey(fullRoot, refs, store, env);
      if (TargetPathProblem(target, env) is { } targetProblem)
        return new BackupCommandResult(false, "", targetProblem);
      var targetDir = Path.GetFullPath(target);
      var host = env("TAVMS_BACKUP_POSTGRES_HOST") ?? "127.0.0.1";
      var port = PostgresPort(manifest, resources, env);
      var dbTargets = ResolveDatabases(resources, refs, store);
      var pgDump = env("TAVMS_PG_DUMP") ?? "pg_dump";

      // The publication key is (site_id, periodKey): retries of the same period look for the
      // already published bundle in this exact slot instead of writing a second file.
      var siteId = ReadSiteId(host, port, dbTargets);
      if (string.IsNullOrWhiteSpace(siteId))
        return new BackupCommandResult(false, "", "ta_cfg.deployment has no site_id; the bundle cannot identify its owner");
      if (!IsSafeBundleIdentity(siteId))
        return new BackupCommandResult(false, "", $"site_id '{siteId}' contains characters unsafe for a bundle file name");
      publishedPath = Path.Combine(targetDir, PublishedBundleName(siteId, periodKey));
      if (File.Exists(publishedPath))
        return VerifyExistingBundle(publishedPath, recoveryKey, siteId, periodKey, dbTargets);

      if (EnsureFreeSpace(fullRoot, site, host, port, dbTargets, targetDir, env) is { } spaceProblem)
        return new BackupCommandResult(false, "", spaceProblem);
      Directory.CreateDirectory(targetDir);
      CleanupStaleOwnTemps(targetDir);
      workDir = Path.Combine(targetDir,
        $".tavms-backup-work-{periodKey}-{Environment.ProcessId}-{Guid.NewGuid():N}");
      Directory.CreateDirectory(workDir);

      var started = DateTime.UtcNow;
      var parts = new List<BackupInputPart>();
      var schemaVersions = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
      var verification = new VerificationSummary();
      var realmSummary = new RealmSummary();
      var siteIdFromSnapshot = "";
      var expectedRealm = resources.Keycloak?.GetValueOrDefault("realm") ?? "";

      foreach (var db in dbTargets.OrderBy(d => d.Key, StringComparer.Ordinal))
      {
        cancellationToken.ThrowIfCancellationRequested();
        var dumpPath = Path.Combine(workDir, $"{db.Key}.sql");
        using (var connection = new NpgsqlConnection(db.ConnectionString(host, port).ConnectionString))
        {
          connection.Open();
          using var tx = connection.BeginTransaction(IsolationLevel.RepeatableRead);
          ExecuteNonQuery(connection, tx, "SET TRANSACTION READ ONLY;");
          var snapshotId = ScalarString(connection, tx, "SELECT pg_export_snapshot();");
          if (string.IsNullOrWhiteSpace(snapshotId))
            throw new ManifestException($"database '{db.Key}' did not export a PostgreSQL snapshot");
          // The dump and every summary query read the same exported snapshot: a write made while
          // this database is being exported is either wholly present or wholly absent.
          RunPgDump(pgDump, host, port, db, snapshotId, dumpPath, cancellationToken);
          OnAfterDatabaseDump?.Invoke(db.Key);
          cancellationToken.ThrowIfCancellationRequested();
          schemaVersions[db.Key] = ReadSchemaVersions(connection, tx);
          if (db.Key == "keycloak")
          {
            realmSummary = ReadRealmSummary(connection, tx, expectedRealm);
            verification.Realm = realmSummary;
            var kcVersion = ReadKeycloakVersion(connection, tx);
            if (kcVersion.Count > 0) schemaVersions["keycloak_version"] = kcVersion;
          }
          if (db.Key == "cfg")
          {
            FillCfgSummary(connection, tx, verification);
            siteIdFromSnapshot = verification.SiteId;
          }
          if (db.Key == "map")
            FillMapSummary(connection, tx, verification);
          tx.Commit();
        }
        parts.Add(BackupInputPart.FromFile($"db/{db.Key}.sql", "database", db.Key, dumpPath));
      }
      if (string.IsNullOrWhiteSpace(siteIdFromSnapshot))
        return new BackupCommandResult(false, "", "ta_cfg.deployment has no site_id; the bundle cannot identify its owner");
      if (!string.Equals(siteIdFromSnapshot, siteId, StringComparison.Ordinal))
        return new BackupCommandResult(false, "", "ta_cfg.deployment site_id changed while the backup was being prepared");
      if (verification.SiteId != siteId)
        return new BackupCommandResult(false, "", "verification summary site_id disagrees with ta_cfg.deployment");

      // Settings and closed secrets: the deployed configuration is part of the backup, but the
      // recovery key that decrypts this bundle is never stored inside it.
      AddSettingsParts(fullRoot, site, parts);

      var manifestPath = Path.Combine(fullRoot, "installations", installationId, "manifest.json");
      parts.Add(BackupInputPart.FromFile("metadata/manifest.json", "metadata", null, manifestPath));
      parts.Add(new BackupInputPart("metadata/realm-summary.json", "metadata", null,
        JsonSerializer.SerializeToUtf8Bytes(realmSummary, Json)));
      parts.Add(new BackupInputPart("metadata/verification.json", "metadata", null,
        JsonSerializer.SerializeToUtf8Bytes(verification, Json)));
      parts.Add(new BackupInputPart("metadata/schema-versions.json", "metadata", null,
        JsonSerializer.SerializeToUtf8Bytes(schemaVersions, Json)));
      var builtNames = parts.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
      foreach (var db in dbTargets)
      {
        if (!builtNames.Contains($"db/{db.Key}.sql"))
          throw new ManifestException($"backup composition has no database part for '{db.Key}'");
      }
      foreach (var required in RequiredMetadataParts)
      {
        if (!builtNames.Contains(required))
          throw new ManifestException($"backup composition has no required part '{required}'");
      }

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
          BarrierConfirmed = true,
          BarrierAttemptId = attemptId,
          BarrierVersion = barrierVersion,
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
            Detail = $"period {periodKey}; {parts.Count} parts; site {siteId}; attempt {attemptId}; barrier {barrierVersion}",
          },
        ],
      };
      // Write this attempt's temporary file, verify it read-back, then publish atomically under
      // the stable (site_id, periodKey) name. A crash leaves only an own .tmp file, never an
      // unverified bundle under the publication name, and a retry reuses a verified result.
      tempPublishPath = publishedPath + $".{attemptId}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
      try
      {
        BackupBundle.Write(tempPublishPath, recoveryKey, backupManifest, parts, cancellationToken);
        VerifyWrittenBundle(tempPublishPath, recoveryKey, siteId, periodKey, installationId,
          attemptId, barrierVersion, parts, dbTargets, cancellationToken);
      }
      catch (Exception ex) when (File.Exists(publishedPath) && IsBundleIoFailure(ex))
      {
        // Another retry of this period published first: accept only its verified result.
        return VerifyExistingBundle(publishedPath, recoveryKey, siteId, periodKey, dbTargets);
      }
      try
      {
        File.Move(tempPublishPath, publishedPath, overwrite: false);
        tempPublishPath = null;
      }
      catch (Exception ex) when (File.Exists(publishedPath) && IsBundleIoFailure(ex))
      {
        return VerifyExistingBundle(publishedPath, recoveryKey, siteId, periodKey, dbTargets);
      }
      return new BackupCommandResult(true, publishedPath, "");
    }
    catch (OperationCanceledException)
    {
      return new BackupCommandResult(false, "", "backup cancelled");
    }
    catch (Exception ex) when (ex is ManifestException or IOException or UnauthorizedAccessException or NpgsqlException or InvalidDataException)
    {
      return new BackupCommandResult(false, "", ex.Message);
    }
    finally
    {
      if (workDir is not null) TryDeleteDirectory(workDir);
      if (tempPublishPath is not null) TryDeleteFile(tempPublishPath);
    }
  }

  private static bool TryParseBarrier(
    BackupBarrierProof? barrier, out string attemptId, out ulong version, out string error)
  {
    attemptId = "";
    version = 0;
    error = "";
    if (barrier is null)
    {
      error = "a backup requires a confirmed maintenance barrier proof (attempt id and barrier version)";
      return false;
    }
    if (!Guid.TryParse(barrier.AttemptId, out var attempt) || attempt == Guid.Empty)
    {
      error = "maintenance barrier attempt id must be a non-empty UUID";
      return false;
    }
    if (barrier.Version == 0)
    {
      error = "maintenance barrier version must be non-zero";
      return false;
    }
    attemptId = attempt.ToString();
    version = barrier.Version;
    return true;
  }

  private static bool IsSafeBundleIdentity(string siteId) =>
    siteId.Length is > 0 and <= 128 &&
    siteId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

  private static string PublishedBundleName(string siteId, string periodKey) =>
    $"site-{siteId}-{periodKey}.tvmb";

  private static bool IsBundleIoFailure(Exception ex) => ex is ManifestException or IOException;

  private static BackupCommandResult VerifyExistingBundle(
    string path, byte[] recoveryKey, string siteId, string periodKey, List<DatabaseTarget> dbTargets)
  {
    try
    {
      using var reader = BackupBundleReader.Open(path, recoveryKey);
      var manifest = reader.Manifest;
      if (!string.Equals(manifest.SiteId, siteId, StringComparison.Ordinal) ||
          !string.Equals(manifest.OwnerId, siteId, StringComparison.Ordinal) ||
          !string.Equals(manifest.PeriodKey, periodKey, StringComparison.Ordinal))
      {
        return new BackupCommandResult(false, "",
          $"existing bundle '{path}' belongs to site '{manifest.SiteId}' period '{manifest.PeriodKey}', " +
          "not to this Site and period; it is not overwritten");
      }
      EnsureRequiredParts(manifest, dbTargets);
      reader.ValidateAll();
      return new BackupCommandResult(true, path, "");
    }
    catch (Exception ex) when (ex is InvalidDataException or ManifestException or IOException or UnauthorizedAccessException)
    {
      return new BackupCommandResult(false, "",
        $"existing bundle '{path}' is damaged or unreadable and is not overwritten: {ex.Message}");
    }
  }

  private static void VerifyWrittenBundle(
    string path, byte[] recoveryKey, string siteId, string periodKey, string installationId,
    string attemptId, ulong barrierVersion, List<BackupInputPart> parts,
    List<DatabaseTarget> dbTargets, CancellationToken ct)
  {
    using var reader = BackupBundleReader.Open(path, recoveryKey);
    var manifest = reader.Manifest;
    if (!string.Equals(manifest.SiteId, siteId, StringComparison.Ordinal) ||
        !string.Equals(manifest.OwnerId, siteId, StringComparison.Ordinal) ||
        !string.Equals(manifest.PeriodKey, periodKey, StringComparison.Ordinal) ||
        !string.Equals(manifest.InstallationId, installationId, StringComparison.Ordinal))
      throw new InvalidDataException("read-back verification disagreed with the written bundle identity");
    if (!manifest.Consistency.BarrierConfirmed || manifest.Consistency.BarrierVersion != barrierVersion ||
        !string.Equals(manifest.Consistency.BarrierAttemptId, attemptId, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("read-back verification disagreed with the written barrier mark");
    if (manifest.Parts.Count != parts.Count)
      throw new InvalidDataException("read-back verification disagreed with the written part count");
    for (var i = 0; i < parts.Count; i++)
    {
      if (!string.Equals(manifest.Parts[i].Name, parts[i].Name, StringComparison.Ordinal))
        throw new InvalidDataException("read-back verification disagreed with the written part list");
    }
    EnsureRequiredParts(manifest, dbTargets);
    reader.ValidateAll(ct);
  }

  private static void EnsureRequiredParts(BackupManifest manifest, List<DatabaseTarget> dbTargets)
  {
    var names = manifest.Parts.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
    foreach (var db in dbTargets)
    {
      if (!names.Contains($"db/{db.Key}.sql"))
        throw new InvalidDataException($"bundle has no database part 'db/{db.Key}.sql'");
    }
    foreach (var required in RequiredMetadataParts)
    {
      if (!names.Contains(required))
        throw new InvalidDataException($"bundle is missing required part '{required}'");
    }
  }

  private static string ReadSiteId(string host, int port, List<DatabaseTarget> databases)
  {
    var cfg = databases.SingleOrDefault(d => d.Key == "cfg")
      ?? throw new ManifestException("Site has no cfg database");
    using var connection = new NpgsqlConnection(cfg.ConnectionString(host, port).ConnectionString);
    connection.Open();
    using var cmd = new NpgsqlCommand("SELECT site_id::text FROM deployment WHERE id = 1;", connection);
    return cmd.ExecuteScalar() as string ?? "";
  }

  public static RestoreCommandResult Restore(
    string root, string bundlePath, string recoveryKeyFile, string targetInstallationId,
    Func<string, string?>? environment = null,
    CancellationToken cancellationToken = default)
  {
    var env = environment ?? Environment.GetEnvironmentVariable;
    var journalPath = "";
    try
    {
      cancellationToken.ThrowIfCancellationRequested();
      var fullRoot = Path.GetFullPath(root);
      var key = ReadRecoveryKeyFile(recoveryKeyFile);
      var fullBundlePath = Path.GetFullPath(bundlePath);
      var host = "";
      var port = 0;
      List<DatabaseTarget> targetDbs;
      BackupManifest bundle;
      // Pass 1: open the manifest and verify every part (decrypt, size, SHA-256) with bounded
      // memory before touching the target at all.
      using (var validator = BackupBundleReader.Open(fullBundlePath, key))
      {
        bundle = validator.Manifest;
        if (string.IsNullOrWhiteSpace(bundle.SiteId) || bundle.OwnerId != bundle.SiteId)
          return new RestoreCommandResult(false, false, "bundle owner/site identity is missing or inconsistent", "", "");
        var (manifestDoc, siteInstance) = LoadSite(fullRoot, targetInstallationId);
        if (siteInstance.Legacy == true)
          return new RestoreCommandResult(false, false, "restore target must be a new Site profile layout", "", "");
        var resources = siteInstance.Resources ?? throw new ManifestException("target site instance has no resources");
        var refs = resources.SecretRefs ?? siteInstance.SecretRefs ?? [];
        var store = new SecretStore(fullRoot);
        host = env("TAVMS_BACKUP_POSTGRES_HOST") ?? "127.0.0.1";
        port = PostgresPort(manifestDoc, resources, env);
        targetDbs = ResolveDatabases(resources, refs, store);
        EnsureRequiredParts(bundle, targetDbs);
        validator.ValidateAll(cancellationToken);
      }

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

      // Pass 2: stream the bundle parts in manifest order into psql; only the small metadata
      // parts are held in memory.
      var psql = env("TAVMS_PSQL") ?? "psql";
      byte[]? expectedVerificationBytes = null;
      byte[]? expectedSchemasBytes = null;
      var restoredDbKeys = new HashSet<string>(StringComparer.Ordinal);
      using (var reader = BackupBundleReader.Open(fullBundlePath, key))
      {
        foreach (var part in reader.Manifest.Parts)
        {
          cancellationToken.ThrowIfCancellationRequested();
          if (part.Name == "metadata/verification.json")
          {
            using var output = new MemoryStream();
            reader.CopyNextPart(output, MaxMetadataPartBytes, cancellationToken);
            expectedVerificationBytes = output.ToArray();
          }
          else if (part.Name == "metadata/schema-versions.json")
          {
            using var output = new MemoryStream();
            reader.CopyNextPart(output, MaxMetadataPartBytes, cancellationToken);
            expectedSchemasBytes = output.ToArray();
          }
          else if (part.Name.StartsWith("db/", StringComparison.Ordinal) &&
                   part.Name.EndsWith(".sql", StringComparison.Ordinal))
          {
            var keyName = part.Name[3..^4];
            var db = targetDbs.SingleOrDefault(d => string.Equals(d.Key, keyName, StringComparison.Ordinal));
            if (db is null)
            {
              reader.CopyNextPart(Stream.Null, null, cancellationToken);
            }
            else
            {
              RunPsqlPart(psql, host, port, db, reader, cancellationToken);
              restoredDbKeys.Add(db.Key);
            }
          }
          else
          {
            reader.CopyNextPart(Stream.Null, null, cancellationToken);
          }
        }
        reader.EnsureEnd();
      }
      if (expectedVerificationBytes is null)
        throw new InvalidDataException("bundle is missing required part 'metadata/verification.json'");
      if (expectedSchemasBytes is null)
        throw new InvalidDataException("bundle is missing required part 'metadata/schema-versions.json'");
      foreach (var db in targetDbs)
      {
        if (!restoredDbKeys.Contains(db.Key))
          throw new InvalidDataException($"bundle has no database part 'db/{db.Key}.sql' for the target Site");
      }

      var expectedVerification = JsonSerializer.Deserialize<VerificationSummary>(
        expectedVerificationBytes, Json)
        ?? throw new InvalidDataException("bundle verification summary is empty");
      var expectedSchemas = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(
        expectedSchemasBytes, Json)
        ?? throw new InvalidDataException("bundle schema versions are missing");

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

      var (manifestForVerification, siteForVerification) = LoadSite(fullRoot, targetInstallationId);
      var resourcesForVerification = siteForVerification.Resources
        ?? throw new ManifestException("target site instance has no resources");
      var refsForVerification = resourcesForVerification.SecretRefs ?? siteForVerification.SecretRefs ?? [];
      var storeForVerification = new SecretStore(fullRoot);
      var verification = ComputeVerification(fullRoot, manifestForVerification, resourcesForVerification,
        refsForVerification, storeForVerification, host, port, targetDbs);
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
        var actual = ReadSchemaVersions(connection, null);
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
        $"restored and verified; parts={bundle.Parts.Count}; schemaVersions={expectedSchemas.Count}; realm={verification.Realm.Realm}",
        out journalPath);
      return new RestoreCommandResult(true, true, "", bundle.SiteId, journalPath);
    }
    catch (OperationCanceledException)
    {
      return new RestoreCommandResult(false, false, "restore cancelled", "", journalPath);
    }
    catch (Exception ex) when (ex is ManifestException or IOException or UnauthorizedAccessException or NpgsqlException or InvalidDataException)
    {
      return new RestoreCommandResult(false, false, ex.Message, "", journalPath);
    }
  }

  /// <summary>
  /// Checks a candidate backup target with this task's own rights and paths: the installation
  /// manifest and recovery key must be readable, the target must be an absolute writable
  /// directory (probed with a file that is removed again) with enough free space for the export.
  /// Never touches the target's contents.
  /// </summary>
  public static VerifyTargetCommandResult VerifyTarget(
    string root, string installationId, string target, Func<string, string?>? environment = null)
  {
    var env = environment ?? Environment.GetEnvironmentVariable;
    try
    {
      var fullRoot = Path.GetFullPath(root);
      var (manifest, site) = LoadSite(fullRoot, installationId);
      if (site.Legacy == true)
        return new VerifyTargetCommandResult(false, "legacy imported layouts are backed up only after their explicit cutover");
      var resources = site.Resources ?? throw new ManifestException("site instance has no resources");
      var refs = resources.SecretRefs ?? site.SecretRefs ?? [];
      var store = new SecretStore(fullRoot);
      _ = ReadRecoveryKey(fullRoot, refs, store, env);
      var dbTargets = ResolveDatabases(resources, refs, store);
      if (TargetPathProblem(target, env) is { } targetProblem)
        return new VerifyTargetCommandResult(false, targetProblem);
      var host = env("TAVMS_BACKUP_POSTGRES_HOST") ?? "127.0.0.1";
      var port = PostgresPort(manifest, resources, env);
      var fullTarget = Path.GetFullPath(target);
      if (EnsureFreeSpace(fullRoot, site, host, port, dbTargets, fullTarget, env) is { } spaceProblem)
        return new VerifyTargetCommandResult(false, spaceProblem);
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

  private static string? EnsureFreeSpace(
    string root, ManifestInstance site, string host, int port,
    List<DatabaseTarget> dbTargets, string targetDir, Func<string, string?> env)
  {
    _ = env;
    long required = MinimumFreeSpaceFloorBytes;
    try
    {
      var settingsBytes = EstimateSettingsBytes(root, site);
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

  private static long GetAvailableFreeBytes(string path)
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

  private static long EstimateDatabaseBytes(string host, int port, List<DatabaseTarget> databases)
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

  private static long EstimateSettingsBytes(string root, ManifestInstance site)
  {
    var slot = site.Slot ?? throw new ManifestException("site has no slot");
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
    var installationsDir = Path.Combine(root, "installations");
    if (Directory.Exists(installationsDir))
    {
      foreach (var dir in Directory.EnumerateDirectories(installationsDir))
      {
        var config = Path.Combine(dir, "infrastructure", "config");
        if (File.Exists(Path.Combine(dir, "manifest.json")) && Directory.Exists(config))
          Add(Path.GetRelativePath(root, config).Replace('\\', '/'));
      }
    }
    return total;
  }

  private static void AddSettingsParts(string root, ManifestInstance site, List<BackupInputPart> parts)
  {
    var slot = site.Slot ?? throw new ManifestException("site has no slot");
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
      parts.Add(BackupInputPart.FromFile($"{kind}/{rel}", kind, null, file));
    }
  }

  private static void RunPgDump(
    string pgDump, string host, int port, DatabaseTarget db, string snapshotId, string dumpPath,
    CancellationToken ct)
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
               "--snapshot", snapshotId,
               "--host", host, "--port", port.ToString(), "--username", db.Role, "--dbname", db.Database,
             })
      psi.ArgumentList.Add(arg);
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

  private static void RunPsqlPart(
    string psql, string host, int port, DatabaseTarget db,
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

  private static List<string> ReadSchemaVersions(NpgsqlConnection connection, NpgsqlTransaction? tx)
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

  private static List<string> ReadKeycloakVersion(NpgsqlConnection connection, NpgsqlTransaction? tx)
  {
    using (var exists = Command(connection, tx, """
      SELECT to_regclass('public."MIGRATION_MODEL"') IS NOT NULL
          OR to_regclass('public.migration_model') IS NOT NULL;
      """))
    {
      if (!(bool)(exists.ExecuteScalar() ?? false))
        return [];
    }
    var table = "";
    using (var name = Command(connection, tx, """
      SELECT table_name FROM information_schema.tables
      WHERE table_schema='public' AND lower(table_name)='migration_model' LIMIT 1;
      """))
      table = name.ExecuteScalar() as string ?? "";
    if (table.Length == 0) return [];
    using var cmd = Command(connection, tx, $"SELECT version FROM \"{table}\" LIMIT 1;");
    var version = cmd.ExecuteScalar()?.ToString();
    return string.IsNullOrWhiteSpace(version) ? [] : [version];
  }

  private static RealmSummary ReadRealmSummary(
    NpgsqlConnection connection, NpgsqlTransaction? tx, string expectedRealm)
  {
    if (string.IsNullOrWhiteSpace(expectedRealm))
      throw new ManifestException("Site manifest has no Keycloak realm name");
    if (!TableExists(connection, tx, "realm"))
      throw new ManifestException($"Keycloak database has no realm table; expected realm '{expectedRealm}' is missing");
    string? realmId;
    using (var cmd = Command(connection, tx, "SELECT id FROM realm WHERE name = @name LIMIT 1;"))
    {
      cmd.Parameters.AddWithValue("name", expectedRealm);
      realmId = cmd.ExecuteScalar()?.ToString();
    }
    if (string.IsNullOrEmpty(realmId))
      throw new ManifestException($"Keycloak realm '{expectedRealm}' is missing from the database");
    if (!TableExists(connection, tx, "component") || !TableExists(connection, tx, "component_config"))
      throw new ManifestException("Keycloak database has no component tables; the realm schema is not supported");
    var summary = new RealmSummary { Realm = expectedRealm };
    long Count(string sql)
    {
      using var cmd = Command(connection, tx, sql);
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
      using (var components = Command(connection, tx, """
        SELECT id FROM component
        WHERE parent_id = @rid AND realm_id = @rid AND provider_id = @provider;
        """))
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
        using (var config = Command(connection, tx, """
          SELECT count(DISTINCT name) FROM component_config
          WHERE component_id = @id AND name = ANY(@names)
            AND value IS NOT NULL AND value <> '';
          """))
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

  private static bool TableExists(NpgsqlConnection connection, NpgsqlTransaction? tx, string table)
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

  private static VerificationSummary ComputeVerification(
    string root, ManifestDocument manifest, InstanceResources resources,
    IReadOnlyDictionary<string, string> refs, SecretStore store, string host, int port,
    List<DatabaseTarget> databases)
  {
    _ = root;
    _ = manifest;
    _ = refs;
    _ = store;
    var result = new VerificationSummary();
    var cfg = databases.SingleOrDefault(d => d.Key == "cfg")
      ?? throw new ManifestException("Site has no cfg database");
    using (var conn = new NpgsqlConnection(cfg.ConnectionString(host, port).ConnectionString))
    {
      conn.Open();
      FillCfgSummary(conn, null, result);
    }
    var map = databases.SingleOrDefault(d => d.Key == "map");
    if (map is not null)
    {
      using var conn = new NpgsqlConnection(map.ConnectionString(host, port).ConnectionString);
      conn.Open();
      FillMapSummary(conn, null, result);
    }
    var keycloak = databases.SingleOrDefault(d => d.Key == "keycloak");
    if (keycloak is not null)
    {
      using var conn = new NpgsqlConnection(keycloak.ConnectionString(host, port).ConnectionString);
      conn.Open();
      result.Realm = ReadRealmSummary(conn, null, resources.Keycloak?.GetValueOrDefault("realm") ?? "");
    }
    return result;
  }

  private static void FillCfgSummary(
    NpgsqlConnection conn, NpgsqlTransaction? tx, VerificationSummary result)
  {
    var siteId = ScalarString(conn, tx, "SELECT site_id::text FROM deployment WHERE id = 1;");
    result.SiteId = siteId;
    result.Cfg.SiteId = siteId;
    long Count(string table) => ScalarLong(conn, tx, $"SELECT count(*) FROM {table};");
    result.Cfg.Devices = Count("device");
    result.Cfg.Cameras = Count("camera_setup");
    result.Cfg.Nodes = Count("media_server_node");
    result.Cfg.ActiveNodes = ScalarLong(conn, tx, "SELECT count(*) FROM media_server_node WHERE active;");
    result.Cfg.MediaMtxServers = Count("media_mtx_server");
  }

  private static void FillMapSummary(
    NpgsqlConnection conn, NpgsqlTransaction? tx, VerificationSummary result)
  {
    result.Map.Objects = ScalarLong(conn, tx, "SELECT count(*) FROM objects;");
    result.Map.Rights = ScalarLong(conn, tx, "SELECT count(*) FROM rights;");
    result.Map.Spaces = ScalarLong(conn, tx, "SELECT count(*) FROM spaces;");
    result.Map.DeviceNodes = ScalarLong(conn, tx, "SELECT count(*) FROM device_node;");
    result.Map.ObjectsDigest = ScalarString(conn, tx, """
      SELECT coalesce(md5(string_agg(id::text || ':' || coalesce(parent_id::text, '') || ':' || name, '|' ORDER BY id)), '') FROM objects;
      """);
    result.Map.RightsDigest = ScalarString(conn, tx, """
      SELECT coalesce(md5(string_agg(object_id::text || ':' || subject || ':' || action, '|' ORDER BY object_id, subject, action)), '') FROM rights;
      """);
  }

  private static NpgsqlCommand Command(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql)
  {
    var command = new NpgsqlCommand(sql, conn);
    if (tx is not null) command.Transaction = tx;
    return command;
  }

  private static void ExecuteNonQuery(NpgsqlConnection conn, NpgsqlTransaction tx, string sql)
  {
    using var command = Command(conn, tx, sql);
    command.ExecuteNonQuery();
  }

  private static long ScalarLong(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql)
  {
    using var cmd = Command(conn, tx, sql);
    return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
  }

  private static string ScalarString(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql)
  {
    using var cmd = Command(conn, tx, sql);
    return cmd.ExecuteScalar() as string ?? "";
  }

  private static void CleanupStaleOwnTemps(string targetDir)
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
      foreach (var file in Directory.EnumerateFiles(targetDir, "site-*.tvmb.*.tmp"))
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

  private static void TryDeleteFile(string path)
  {
    try { if (File.Exists(path)) File.Delete(path); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
  }

  private static void TryDeleteDirectory(string path)
  {
    try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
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
