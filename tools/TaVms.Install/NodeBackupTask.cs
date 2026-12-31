using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace TaVms.Install;

/// <summary>One storage binding recorded in the Node bundle: the canonical root of the volume and
/// the ingest retry tail found on it at export time.</summary>
public sealed class NodeVolumeBinding
{
  public string StorageId { get; set; } = "";
  public string OwnerServerId { get; set; } = "";
  public string LocalStorageId { get; set; } = "";
  public string RootPath { get; set; } = "";
  public long ReservedBytes { get; set; }
  public bool Disabled { get; set; }
  public bool RootExists { get; set; }
  public bool Writable { get; set; }
}

public sealed class NodeVolumeSnapshot
{
  public string BindingsDigest { get; set; } = "";
  /// <summary>Node storage base (VMS_STORAGE_BASE_PATH) where the ingest tails live.</summary>
  public string StorageBasePath { get; set; } = "";
  public string OutboxPart { get; set; } = "";
  public string OutboxSha256 { get; set; } = "";
  public int OutboxRecords { get; set; }
  public long OutboxBytes { get; set; }
  public string PermanentFailuresPart { get; set; } = "";
  public string PermanentFailuresSha256 { get; set; } = "";
  public int PermanentFailures { get; set; }
  public long PermanentFailuresBytes { get; set; }
  public List<NodeVolumeBinding> Storages { get; set; } = [];
}

public sealed class NodeCopyDescriptor
{
  public string Status { get; set; } = "";
  public string Detail { get; set; } = "";
  public string? ActiveServerId { get; set; }
  public long? ActiveGeneration { get; set; }
  public string? ActiveSha256 { get; set; }
  public DateTime? AppliedAt { get; set; }
  public int CopyCount { get; set; }
  public List<NodeCopyRow> Copies { get; set; } = [];
  public List<NodeConsumerRow> Consumers { get; set; } = [];
}

public sealed class NodeCopyRow
{
  public string ServerId { get; set; } = "";
  public long Generation { get; set; }
  public string AuthorityId { get; set; } = "";
  public string MembershipId { get; set; } = "";
  public int SchemaVersion { get; set; }
  public long Length { get; set; }
  public string Sha256 { get; set; } = "";
}

public sealed class NodeConsumerRow
{
  public string ConsumerId { get; set; } = "";
  public long Generation { get; set; }
  public string Error { get; set; } = "";
  public DateTime UpdatedAt { get; set; }
}

public sealed class NodeVerificationSummary
{
  public string ServerId { get; set; } = "";
  public string InstallationId { get; set; } = "";
  public string ConfigStatus { get; set; } = "";
  public long? ActiveGeneration { get; set; }
  public string ActiveSha256 { get; set; } = "";
  public int CopyCount { get; set; }
  public long Devices { get; set; }
  public long Cameras { get; set; }
  public long Storages { get; set; }
  public long Clips { get; set; }
  public long RetentionEvents { get; set; }
  public long SourceOutages { get; set; }
  public long EdgeImportJobs { get; set; }
}

public sealed class NodeRestoreJournal
{
  public List<NodeRestoreJournalEntry> Entries { get; set; } = [];
}

public sealed class NodeRestoreJournalEntry
{
  public string AttemptId { get; set; } = "";
  public string OwnerKind { get; set; } = "node";
  public string OwnerId { get; set; } = "";
  public string InstallationId { get; set; } = "";
  public string PeriodKey { get; set; } = "";
  public string TargetInstallationId { get; set; } = "";
  public string TargetServerId { get; set; } = "";
  public DateTime StartedAtUtc { get; set; }
  public DateTime? FinishedAtUtc { get; set; }
  public DateTime AtUtc { get; set; }
  public bool Success { get; set; }
  public string Phase { get; set; } = "";
  public string Detail { get; set; } = "";
  public Dictionary<string, string> Databases { get; set; } = new(StringComparer.Ordinal);
  public Dictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);
  public List<string> MissingFiles { get; set; } = [];
  public List<string> MissingVolumes { get; set; } = [];
  public List<string> UnindexedFiles { get; set; } = [];
  public List<string> UnclosedSegments { get; set; } = [];
}

public sealed class NodeWriteAdmission
{
  public string State { get; set; } = "read_only";
  public string RestoredAtUtc { get; set; } = "";
  public string RestoreAttemptId { get; set; } = "";
  public string BundleOwnerId { get; set; } = "";
  public string BundlePeriodKey { get; set; } = "";
  public string ServerId { get; set; } = "";
  public string InstallationId { get; set; } = "";
  public long? ActiveGeneration { get; set; }
  public string ActiveSha256 { get; set; } = "";
  public bool ConfirmedIsolation { get; set; }
  public bool ConfirmedAssignments { get; set; }
  public string Detail { get; set; } = "";
  public string? AdmittedAtUtc { get; set; }
}

public sealed record RestoreAdmissionResult(bool Ok, string Error, NodeWriteAdmission? Admission);

/// <summary>
/// Local Node backup and restore in the shared 47b bundle format. A Node has no Site maintenance
/// pause, no Keycloak realm and no map database: the slice is coordinated by each owner's durable
/// checkpoint (the applied configuration copy, the ta_fs change journal, the volume bindings and
/// the ingest retry outbox tail), and the bundle is refused unless every owner's mark is
/// coordinated. Recording is never paused. Restore runs with stopped writers, verifies disks,
/// clips, outbox tails and schema versions before any cleanup is allowed, keeps restore.pending
/// until verified and leaves a separate write-admission marker that only an explicit operator
/// confirmation (physical isolation of the previous executor + fresh assignments) turns into a
/// writable restore.
/// </summary>
public static class NodeBackupTask
{
  public const string OwnerKind = "node";
  public const string ConsistencySource = "node-backup-task";
  public const string RecoveryKeySecret = BackupTaskSupport.RecoveryKeySecret;
  public const string WriteAdmissionFileName = "node-write-admission.json";
  public const string OutboxFileName = ".fs_ingest_outbox.jsonl";
  public const string PermanentFailuresFileName = ".fs_ingest_permanent_failures.jsonl";
  public const string FsTailPartName = "journal/vmsfs-tail.jsonl";
  public const string FsOutboxPartName = "journal/fs-outbox.jsonl";
  public const string FsPermanentFailuresPartName = "journal/fs-permanent-failures.jsonl";
  private const long BackupLockKey = 0x4E424B50; // "NBKP"
  private const int MaxCopyAttempts = 4;
  private static readonly string[] RequiredMetadataParts =
  [
    "metadata/manifest.json", "metadata/node-copy.json", "metadata/volumes.json",
    "metadata/verification.json", "metadata/schema-versions.json", "metadata/owner-marks.json",
  ];
  private static readonly Dictionary<string, string> JournalPrimaryKeys = new(StringComparer.Ordinal)
  {
    ["clips"] = "clip_uid",
    ["retention_events"] = "event_uuid",
    ["source_outages"] = "outage_uid",
    ["edge_import_jobs"] = "job_uid",
  };
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = true,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };
  private static readonly JsonSerializerOptions LineJson = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = false,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  /// <summary>Test seam invoked after a database dump finished while its snapshot is still open.</summary>
  internal static Action<string>? OnAfterDatabaseDump;

  /// <summary>Test seam invoked after the Node ingest tails were captured and before the final VmsFs mark is read.</summary>
  internal static Action? OnAfterIngestTailsCaptured;

  public static string PublishedBundleName(string serverId, string periodKey) =>
    $"node-{serverId}-{periodKey}.tvmb";

  public static string WriteAdmissionPath(string root, string installationId) =>
    Path.Combine(Path.GetFullPath(root), "installations", installationId, WriteAdmissionFileName);

  public static BackupCommandResult Backup(
    string root, string installationId, string target, string periodKey,
    Func<string, string?>? environment = null,
    CancellationToken cancellationToken = default)
  {
    var env = environment ?? Environment.GetEnvironmentVariable;
    string? workDir = null;
    string? tempPublishPath = null;
    NpgsqlConnection? lockConnection = null;
    try
    {
      cancellationToken.ThrowIfCancellationRequested();
      var fullRoot = Path.GetFullPath(root);
      var (manifestDoc, node) = BackupTaskSupport.LoadInstance(fullRoot, installationId, "node", "Node");
      if (node.Legacy == true)
        return new BackupCommandResult(false, "", "legacy imported layouts are backed up only after their explicit cutover");
      if (string.IsNullOrWhiteSpace(periodKey) ||
          periodKey.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        return new BackupCommandResult(false, "", "period key is empty or contains unsupported characters");
      var serverId = node.ServerId ?? "";
      if (string.IsNullOrWhiteSpace(serverId) || !BackupTaskSupport.IsSafeBundleIdentity(serverId))
        return new BackupCommandResult(false, "", $"node has no usable server_id ('{serverId}')");
      var resources = node.Resources ?? throw new ManifestException("node instance has no resources");
      var nodeStorageBase = ResolveNodeStorageBase(fullRoot, resources.Paths, resources.Env);
      var refs = resources.SecretRefs ?? node.SecretRefs ?? [];
      var store = new SecretStore(fullRoot);
      var recoveryKey = BackupTaskSupport.ReadRecoveryKey(fullRoot, refs, store, env);
      if (BackupTaskSupport.TargetPathProblem(target, env) is { } targetProblem)
        return new BackupCommandResult(false, "", targetProblem);
      var targetDir = Path.GetFullPath(target);
      var host = env("TAVMS_BACKUP_POSTGRES_HOST") ?? "127.0.0.1";
      var port = BackupTaskSupport.PostgresPort(manifestDoc, resources, env);
      var dbTargets = BackupTaskSupport.ResolveDatabases(resources, refs, store, "Node");
      var cfgDb = dbTargets.SingleOrDefault(d => d.Key == "cfg")
        ?? throw new ManifestException("Node has no cfg database");
      var fsDb = dbTargets.SingleOrDefault(d => d.Key == "fs");
      var pgDump = env("TAVMS_PG_DUMP") ?? "pg_dump";

      var publishedPath = Path.Combine(targetDir, PublishedBundleName(serverId, periodKey));
      if (File.Exists(publishedPath))
        return VerifyExistingBundle(publishedPath, recoveryKey, serverId, installationId, periodKey, dbTargets);

      if (BackupTaskSupport.EnsureFreeSpace(
            fullRoot, installationId, node, host, port, dbTargets, targetDir) is { } spaceProblem)
        return new BackupCommandResult(false, "", spaceProblem);
      Directory.CreateDirectory(targetDir);
      BackupTaskSupport.CleanupStaleOwnTemps(targetDir, "node-*.tvmb.*.tmp");
      workDir = Path.Combine(targetDir,
        $".tavms-backup-work-{periodKey}-{Environment.ProcessId}-{Guid.NewGuid():N}");
      Directory.CreateDirectory(workDir);

      // Serialize Node backups on this Node (the advisory lock lives in the local cfg database).
      lockConnection = new NpgsqlConnection(cfgDb.ConnectionString(host, port).ConnectionString);
      lockConnection.Open();
      if (!TryAdvisoryLock(lockConnection, BackupLockKey))
        return new BackupCommandResult(false, "", "another Node backup is already running on this node");

      var started = DateTime.UtcNow;
      var parts = new List<BackupInputPart>();
      var schemaVersions = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
      var verification = new NodeVerificationSummary
      {
        ServerId = serverId,
        InstallationId = installationId,
      };
      NodeCopyDescriptor? copy = null;
      NodeVolumeSnapshot? volumes = null;
      long? fsSnapshotSeq = null;
      var ownerMarks = new List<BackupOwnerMark>();

      foreach (var db in dbTargets.OrderBy(d => d.Key, StringComparer.Ordinal))
      {
        cancellationToken.ThrowIfCancellationRequested();
        var dumpPath = Path.Combine(workDir, $"{db.Key}.sql");
        using (var connection = new NpgsqlConnection(db.ConnectionString(host, port).ConnectionString))
        {
          connection.Open();
          using var tx = connection.BeginTransaction(IsolationLevel.RepeatableRead);
          BackupTaskSupport.ExecuteNonQuery(connection, tx, "SET TRANSACTION READ ONLY;");
          var snapshotId = BackupTaskSupport.ScalarString(connection, tx, "SELECT pg_export_snapshot();");
          if (string.IsNullOrWhiteSpace(snapshotId))
            throw new ManifestException($"database '{db.Key}' did not export a PostgreSQL snapshot");
          var excludedTables = BackupTaskSupport.ReadExtensionConfigTables(connection, tx);
          BackupTaskSupport.RunPgDump(
            pgDump, host, port, db, snapshotId, dumpPath, excludedTables, cancellationToken);
          OnAfterDatabaseDump?.Invoke(db.Key);
          cancellationToken.ThrowIfCancellationRequested();
          schemaVersions[db.Key] = BackupTaskSupport.ReadSchemaVersions(connection, tx);
          if (db.Key == "cfg")
          {
            copy = ReadCopyDescriptor(connection, tx);
            volumes = ReadVolumeBindings(connection, tx);
            FillCfgVerification(connection, tx, verification);
          }
          else if (db.Key == "fs")
          {
            fsSnapshotSeq = ReadFsMark(connection, tx);
            FillFsVerification(connection, tx, verification);
          }
          tx.Commit();
        }
        parts.Add(BackupInputPart.FromFile($"db/{db.Key}.sql", "database", db.Key, dumpPath));
      }
      if (copy is null || volumes is null)
        throw new ManifestException("Node backup has no cfg snapshot");

      // Owner mark: the applied configuration copy (and its storage bindings) must not move while
      // the export runs. A configuration apply during the backup makes the slice inconsistent;
      // the backup is aborted and recording is never touched.
      var finalCopy = ReadCopyDescriptorFresh(cfgDb, host, port);
      var finalBindings = ReadVolumeBindingsFresh(cfgDb, host, port);
      var cfgMark = ConfigMark(copy, volumes);
      var finalCfgMark = ConfigMark(finalCopy, finalBindings);
      if (!string.Equals(cfgMark, finalCfgMark, StringComparison.Ordinal))
        return new BackupCommandResult(false, "",
          "node configuration or volume bindings changed during the backup; the slice could not be coordinated");
      ownerMarks.Add(new BackupOwnerMark
      {
        Owner = "vmscfg",
        Kind = "snapshot",
        Coordinated = true,
        SnapshotMark = cfgMark,
        FinalMark = finalCfgMark,
        Detail = $"status={copy.Status} generation={copy.ActiveGeneration} copies={copy.CopyCount}",
      });

      // The ingest tails live once at the Node storage base (where video_srv writes them), not at
      // a storage volume root. Capture them before the final VmsFs mark: a queued close that VmsFs
      // accepts after this copy is in the journal tail below; if video_srv removes it from the
      // outbox before the copy, the journal still carries it. Both copies together are allowed to
      // overlap because replaying the same path does not create a second clip.
      if (!Directory.Exists(nodeStorageBase))
        return new BackupCommandResult(false, "",
          $"node storage base '{nodeStorageBase}' is unavailable; the slice could not be coordinated");
      volumes.StorageBasePath = nodeStorageBase;
      var outboxPath = Path.Combine(nodeStorageBase, OutboxFileName);
      var permanentPath = Path.Combine(nodeStorageBase, PermanentFailuresFileName);
      var outboxCopy = TryCopyStable(outboxPath, workDir, "fs-outbox.jsonl", cancellationToken);
      var permanentCopy = TryCopyStable(permanentPath, workDir, "fs-permanent-failures.jsonl", cancellationToken);
      if (outboxCopy is null && File.Exists(outboxPath))
        return new BackupCommandResult(false, "",
          $"ingest outbox tail '{outboxPath}' changed repeatedly during the backup");
      if (permanentCopy is null && File.Exists(permanentPath))
        return new BackupCommandResult(false, "",
          $"permanent ingest failure tail '{permanentPath}' changed during the backup");
      if (outboxCopy is { } oc)
      {
        volumes.OutboxPart = FsOutboxPartName;
        volumes.OutboxSha256 = oc.Sha256;
        volumes.OutboxBytes = oc.Bytes;
        volumes.OutboxRecords = CountLines(oc.Path);
        parts.Add(BackupInputPart.FromFile(volumes.OutboxPart, "journal", null, oc.Path));
      }
      if (permanentCopy is { } pc)
      {
        volumes.PermanentFailuresPart = FsPermanentFailuresPartName;
        volumes.PermanentFailuresSha256 = pc.Sha256;
        volumes.PermanentFailuresBytes = pc.Bytes;
        volumes.PermanentFailures = CountLines(pc.Path);
        parts.Add(BackupInputPart.FromFile(volumes.PermanentFailuresPart, "journal", null, pc.Path));
      }
      OnAfterIngestTailsCaptured?.Invoke();

      // Owner mark: VmsFs changes continuously (recording must not stop). The bundle carries the
      // snapshot plus the change journal tail between the snapshot mark and the coordinated final
      // mark; a gap in that tail aborts the backup.
      if (fsDb is not null)
      {
        var snapshotSeq = fsSnapshotSeq ?? throw new ManifestException("VmsFs has no backup owner mark");
        var tailPath = Path.Combine(workDir, "vmsfs-tail.jsonl");
        var (finalSeq, tailCount) = WriteFsTail(fsDb, host, port, snapshotSeq, tailPath);
        if (tailCount != finalSeq - snapshotSeq)
          return new BackupCommandResult(false, "",
            $"VmsFs backup journal tail is incomplete: snapshot={snapshotSeq}, final={finalSeq}, " +
            $"tail={tailCount}; the slice could not be coordinated");
        ownerMarks.Add(new BackupOwnerMark
        {
          Owner = "vmsfs",
          Kind = "journal",
          Coordinated = true,
          SnapshotMark = snapshotSeq.ToString(),
          FinalMark = finalSeq.ToString(),
          Detail = $"tail={tailCount} part={FsTailPartName}",
        });
        parts.Add(BackupInputPart.FromFile(FsTailPartName, "journal", "fs", tailPath));
      }

      foreach (var replaceableKey in dbTargets.Select(d => d.Key)
                 .Where(k => k is "state" or "analytics").OrderBy(k => k, StringComparer.Ordinal))
      {
        ownerMarks.Add(new BackupOwnerMark
        {
          Owner = replaceableKey,
          Kind = "replaceable",
          Coordinated = true,
          SnapshotMark = "snapshot",
          FinalMark = "final",
          Detail = "replaceable runtime/analytics state; the database snapshot is the cut",
        });
      }

      // Owner mark: after the final VmsFs mark, re-check both the applied configuration generation
      // and the volume bindings, and probe every enabled volume root. Any movement aborts the backup.
      var postTailCopy = ReadCopyDescriptorFresh(cfgDb, host, port);
      var postTailBindings = ReadVolumeBindingsFresh(cfgDb, host, port);
      var postTailCfgMark = ConfigMark(postTailCopy, postTailBindings);
      if (!string.Equals(cfgMark, postTailCfgMark, StringComparison.Ordinal))
        return new BackupCommandResult(false, "",
          "node configuration or volume bindings changed during the backup; the slice could not be coordinated");
      var volumeFinal = postTailBindings;
      foreach (var storage in volumes.Storages)
      {
        if (storage.Disabled) continue;
        if (!Directory.Exists(storage.RootPath) || !ProbeWritable(storage.RootPath))
          return new BackupCommandResult(false, "",
            $"storage '{storage.StorageId}' root '{storage.RootPath}' is unavailable; the slice could not be coordinated");
        storage.RootExists = true;
        storage.Writable = true;
      }
      ownerMarks.Add(new BackupOwnerMark
      {
        Owner = "volumes",
        Kind = "snapshot",
        Coordinated = true,
        SnapshotMark = volumes.BindingsDigest,
        FinalMark = volumeFinal.BindingsDigest,
        Detail = $"storages={volumes.Storages.Count}",
      });

      // Settings, secrets (never the recovery key itself) and the manifest.
      BackupTaskSupport.AddSettingsParts(fullRoot, installationId, node, parts);
      var manifestPath = Path.Combine(fullRoot, "installations", installationId, "manifest.json");
      parts.Add(BackupInputPart.FromFile("metadata/manifest.json", "metadata", null, manifestPath));
      parts.Add(new BackupInputPart("metadata/node-copy.json", "metadata", null,
        JsonSerializer.SerializeToUtf8Bytes(copy, Json)));
      parts.Add(new BackupInputPart("metadata/volumes.json", "metadata", null,
        JsonSerializer.SerializeToUtf8Bytes(volumes, Json)));
      parts.Add(new BackupInputPart("metadata/verification.json", "metadata", null,
        JsonSerializer.SerializeToUtf8Bytes(verification, Json)));
      parts.Add(new BackupInputPart("metadata/schema-versions.json", "metadata", null,
        JsonSerializer.SerializeToUtf8Bytes(schemaVersions, Json)));
      parts.Add(new BackupInputPart("metadata/owner-marks.json", "metadata", null,
        JsonSerializer.SerializeToUtf8Bytes(ownerMarks, Json)));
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
        OwnerKind = OwnerKind,
        OwnerId = serverId,
        SiteId = "",
        InstallationId = installationId,
        PeriodKey = periodKey,
        CreatedAtUtc = now,
        SchemaVersions = new Dictionary<string, List<string>>(schemaVersions, StringComparer.Ordinal),
        Consistency = new BackupConsistencyMarks
        {
          Complete = true,
          BarrierConfirmed = false,
          OwnersCoordinated = true,
          OwnerMarks = ownerMarks,
          Source = ConsistencySource,
          SiteIdSource = "node.manifest.server_id",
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
            Detail = $"period {periodKey}; {parts.Count} parts; node {serverId}; owners {ownerMarks.Count}",
          },
        ],
      };
      tempPublishPath = publishedPath + $".{periodKey}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
      try
      {
        BackupBundle.Write(tempPublishPath, recoveryKey, backupManifest, parts, cancellationToken);
        VerifyWrittenBundle(tempPublishPath, recoveryKey, serverId, installationId, periodKey, parts, dbTargets);
      }
      catch (Exception ex) when (File.Exists(publishedPath) && IsBundleIoFailure(ex))
      {
        return VerifyExistingBundle(publishedPath, recoveryKey, serverId, installationId, periodKey, dbTargets);
      }
      try
      {
        File.Move(tempPublishPath, publishedPath, overwrite: false);
        tempPublishPath = null;
      }
      catch (Exception ex) when (File.Exists(publishedPath) && IsBundleIoFailure(ex))
      {
        return VerifyExistingBundle(publishedPath, recoveryKey, serverId, installationId, periodKey, dbTargets);
      }

      // The published bundle now carries the journal tail; entries up to the final mark are no
      // longer needed for a later backup. Prune is best-effort and never invalidates the bundle.
      if (fsDb is not null && ownerMarks.FirstOrDefault(m => m.Owner == "vmsfs") is { } fsMark &&
          long.TryParse(fsMark.FinalMark, out var finalFsMark))
      {
        TryPruneFsJournal(fsDb, host, port, finalFsMark);
      }
      return new BackupCommandResult(true, publishedPath, "");
    }
    catch (OperationCanceledException)
    {
      return new BackupCommandResult(false, "", "backup cancelled");
    }
    catch (Exception ex) when (ex is ManifestException or IOException or UnauthorizedAccessException or NpgsqlException or InvalidDataException or JsonException)
    {
      return new BackupCommandResult(false, "", ex.Message);
    }
    finally
    {
      if (lockConnection is not null)
      {
        try { ReleaseAdvisoryLock(lockConnection, BackupLockKey); } catch (Exception) { }
        lockConnection.Dispose();
      }
      if (workDir is not null) BackupTaskSupport.TryDeleteDirectory(workDir);
      if (tempPublishPath is not null) BackupTaskSupport.TryDeleteFile(tempPublishPath);
    }
  }

  private static bool TryAdvisoryLock(NpgsqlConnection connection, long key)
  {
    using var cmd = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key);", connection);
    cmd.Parameters.AddWithValue("key", key);
    return (bool)(cmd.ExecuteScalar() ?? false);
  }

  private static void ReleaseAdvisoryLock(NpgsqlConnection connection, long key)
  {
    using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@key);", connection);
    cmd.Parameters.AddWithValue("key", key);
    cmd.ExecuteNonQuery();
  }

  private static bool IsBundleIoFailure(Exception ex) => ex is ManifestException or IOException;

  private static BackupCommandResult VerifyExistingBundle(
    string path, byte[] recoveryKey, string serverId, string installationId, string periodKey,
    List<BackupDatabaseTarget> dbTargets)
  {
    try
    {
      using var reader = BackupBundleReader.Open(path, recoveryKey);
      var manifest = reader.Manifest;
      if (manifest.OwnerKind != OwnerKind ||
          !string.Equals(manifest.OwnerId, serverId, StringComparison.Ordinal) ||
          !string.Equals(manifest.InstallationId, installationId, StringComparison.Ordinal) ||
          !string.Equals(manifest.PeriodKey, periodKey, StringComparison.Ordinal))
      {
        return new BackupCommandResult(false, "",
          $"existing bundle '{path}' belongs to node '{manifest.OwnerId}' installation '{manifest.InstallationId}' " +
          $"period '{manifest.PeriodKey}', not to this Node and period; it is not overwritten");
      }
      EnsureRequiredParts(manifest, dbTargets, installationId);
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
    string path, byte[] recoveryKey, string serverId, string installationId, string periodKey,
    List<BackupInputPart> parts, List<BackupDatabaseTarget> dbTargets)
  {
    using var reader = BackupBundleReader.Open(path, recoveryKey);
    var manifest = reader.Manifest;
    if (manifest.OwnerKind != OwnerKind ||
        !string.Equals(manifest.OwnerId, serverId, StringComparison.Ordinal) ||
        !string.Equals(manifest.InstallationId, installationId, StringComparison.Ordinal) ||
        !string.Equals(manifest.PeriodKey, periodKey, StringComparison.Ordinal))
      throw new InvalidDataException("read-back verification disagreed with the written bundle identity");
    if (!manifest.Consistency.OwnersCoordinated || !manifest.Consistency.Complete ||
        manifest.Consistency.OwnerMarks.Any(m => !m.Coordinated))
      throw new InvalidDataException("read-back verification disagreed with the written owner marks");
    if (manifest.Parts.Count != parts.Count)
      throw new InvalidDataException("read-back verification disagreed with the written part count");
    for (var i = 0; i < parts.Count; i++)
    {
      if (!string.Equals(manifest.Parts[i].Name, parts[i].Name, StringComparison.Ordinal))
        throw new InvalidDataException("read-back verification disagreed with the written part list");
    }
    EnsureRequiredParts(manifest, dbTargets, installationId);
    reader.ValidateAll();
  }

  private static void EnsureRequiredParts(
    BackupManifest manifest, List<BackupDatabaseTarget> dbTargets, string installationId)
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
    _ = installationId;
  }

  // ── Snapshot readers ───────────────────────────────────────────────────────────────────────

  private static NodeCopyDescriptor ReadCopyDescriptor(NpgsqlConnection conn, NpgsqlTransaction? tx)
  {
    var result = new NodeCopyDescriptor();
    using (var cmd = BackupTaskSupport.Command(conn, tx, """
      SELECT status, detail, active_server_id, active_generation, active_sha256, applied_at
      FROM node_config_state WHERE id = 1;
      """))
    using (var reader = cmd.ExecuteReader())
    {
      if (reader.Read())
      {
        result.Status = reader.GetString(0);
        result.Detail = reader.GetString(1);
        result.ActiveServerId = reader.IsDBNull(2) ? null : reader.GetString(2);
        result.ActiveGeneration = reader.IsDBNull(3) ? null : reader.GetInt64(3);
        result.ActiveSha256 = reader.IsDBNull(4) ? null : reader.GetString(4);
        result.AppliedAt = reader.IsDBNull(5) ? null : reader.GetDateTime(5);
      }
    }
    using (var cmd = BackupTaskSupport.Command(conn, tx, """
      SELECT server_id, generation, authority_id, membership_id, schema_version, length, sha256
      FROM node_config_copy ORDER BY server_id, generation;
      """))
    using (var reader = cmd.ExecuteReader())
    {
      while (reader.Read())
      {
        result.Copies.Add(new NodeCopyRow
        {
          ServerId = reader.GetString(0),
          Generation = reader.GetInt64(1),
          AuthorityId = reader.GetString(2),
          MembershipId = reader.GetString(3),
          SchemaVersion = reader.GetInt32(4),
          Length = reader.GetInt64(5),
          Sha256 = reader.GetString(6),
        });
      }
    }
    result.CopyCount = result.Copies.Count;
    using (var cmd = BackupTaskSupport.Command(conn, tx, """
      SELECT consumer_id, generation, error, updated_at
      FROM node_config_consumer ORDER BY consumer_id;
      """))
    using (var reader = cmd.ExecuteReader())
    {
      while (reader.Read())
      {
        result.Consumers.Add(new NodeConsumerRow
        {
          ConsumerId = reader.GetString(0),
          Generation = reader.GetInt64(1),
          Error = reader.GetString(2),
          UpdatedAt = reader.GetDateTime(3),
        });
      }
    }
    return result;
  }

  private static NodeCopyDescriptor ReadCopyDescriptorFresh(BackupDatabaseTarget cfgDb, string host, int port)
  {
    using var connection = new NpgsqlConnection(cfgDb.ConnectionString(host, port).ConnectionString);
    connection.Open();
    return ReadCopyDescriptor(connection, null);
  }

  private static NodeVolumeSnapshot ReadVolumeBindings(NpgsqlConnection conn, NpgsqlTransaction? tx)
  {
    var snapshot = new NodeVolumeSnapshot();
    using (var cmd = BackupTaskSupport.Command(conn, tx, """
      SELECT storage_id::text, owner_server_id, local_storage_id::text, root_path,
             reserved_bytes, disabled
      FROM storage ORDER BY storage_id;
      """))
    using (var reader = cmd.ExecuteReader())
    {
      while (reader.Read())
      {
        snapshot.Storages.Add(new NodeVolumeBinding
        {
          StorageId = reader.GetString(0),
          OwnerServerId = reader.GetString(1),
          LocalStorageId = reader.GetString(2),
          RootPath = reader.GetString(3),
          ReservedBytes = reader.GetInt64(4),
          Disabled = reader.GetBoolean(5),
        });
      }
    }
    snapshot.BindingsDigest = ComputeBindingsDigest(snapshot.Storages);
    return snapshot;
  }

  private static NodeVolumeSnapshot ReadVolumeBindingsFresh(BackupDatabaseTarget cfgDb, string host, int port)
  {
    using var connection = new NpgsqlConnection(cfgDb.ConnectionString(host, port).ConnectionString);
    connection.Open();
    return ReadVolumeBindings(connection, null);
  }

  private static string ComputeBindingsDigest(IEnumerable<NodeVolumeBinding> storages)
  {
    var canonical = string.Join("\n", storages.Select(s =>
      $"{s.StorageId}|{s.OwnerServerId}|{s.LocalStorageId}|{s.RootPath}|{s.ReservedBytes}|{s.Disabled}"));
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
  }

  private static string ConfigMark(NodeCopyDescriptor copy, NodeVolumeSnapshot volumes)
  {
    var canonical = string.Join("|",
      copy.Status, copy.ActiveServerId ?? "", copy.ActiveGeneration?.ToString() ?? "",
      copy.ActiveSha256 ?? "", copy.CopyCount.ToString(), volumes.BindingsDigest);
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
  }

  private static string ResolveNodeStorageBase(
    string root, IReadOnlyDictionary<string, string>? paths, IReadOnlyDictionary<string, string>? env)
  {
    var configured = paths is not null && paths.TryGetValue("storage", out var storagePath)
      ? storagePath
      : null;
    if (string.IsNullOrWhiteSpace(configured) && env is not null)
      configured = env.TryGetValue("VMS_STORAGE_BASE_PATH", out var envPath) ? envPath : null;
    if (string.IsNullOrWhiteSpace(configured))
      throw new ManifestException("node manifest has no storage base path");
    var normalized = configured.Replace('/', Path.DirectorySeparatorChar);
    var full = Path.IsPathFullyQualified(normalized)
      ? Path.GetFullPath(normalized)
      : Path.GetFullPath(Path.Combine(root, normalized));
    return Path.TrimEndingDirectorySeparator(full);
  }

  private static void FillCfgVerification(
    NpgsqlConnection conn, NpgsqlTransaction? tx, NodeVerificationSummary verification)
  {
    var copy = ReadCopyDescriptor(conn, tx);
    verification.ConfigStatus = copy.Status;
    verification.ActiveGeneration = copy.ActiveGeneration;
    verification.ActiveSha256 = copy.ActiveSha256 ?? "";
    verification.CopyCount = copy.CopyCount;
    verification.Devices = BackupTaskSupport.ScalarLong(conn, tx, "SELECT count(*) FROM device;");
    verification.Cameras = BackupTaskSupport.ScalarLong(conn, tx, "SELECT count(*) FROM camera_setup;");
    verification.Storages = BackupTaskSupport.ScalarLong(conn, tx, "SELECT count(*) FROM storage;");
  }

  private static void FillFsVerification(
    NpgsqlConnection conn, NpgsqlTransaction? tx, NodeVerificationSummary verification)
  {
    verification.Clips = BackupTaskSupport.ScalarLong(conn, tx, "SELECT count(*) FROM clips;");
    verification.RetentionEvents = BackupTaskSupport.ScalarLong(conn, tx, "SELECT count(*) FROM retention_events;");
    verification.SourceOutages = BackupTaskSupport.ScalarLong(conn, tx, "SELECT count(*) FROM source_outages;");
    verification.EdgeImportJobs = BackupTaskSupport.ScalarLong(conn, tx, "SELECT count(*) FROM edge_import_jobs;");
  }

  private static long ReadFsMark(NpgsqlConnection conn, NpgsqlTransaction? tx)
  {
    if (!BackupTaskSupport.TableExists(conn, tx, "node_backup_mark"))
      throw new ManifestException("VmsFs database has no backup owner mark; upgrade the VmsFs schema before backing up a Node");
    using var cmd = BackupTaskSupport.Command(conn, tx,
      "SELECT seq FROM node_backup_mark WHERE owner = 'vmsfs';");
    var value = cmd.ExecuteScalar();
    return value is null or DBNull
      ? throw new ManifestException("VmsFs backup owner mark 'vmsfs' is missing")
      : Convert.ToInt64(value);
  }

  private static long ReadFsMarkFresh(BackupDatabaseTarget fsDb, string host, int port)
  {
    using var connection = new NpgsqlConnection(fsDb.ConnectionString(host, port).ConnectionString);
    connection.Open();
    return ReadFsMark(connection, null);
  }

  private static (long FinalSeq, int TailCount) WriteFsTail(
    BackupDatabaseTarget fsDb, string host, int port, long snapshotSeq, string tailPath)
  {
    using var connection = new NpgsqlConnection(fsDb.ConnectionString(host, port).ConnectionString);
    connection.Open();
    var finalSeq = ReadFsMark(connection, null);
    if (finalSeq < snapshotSeq)
      throw new ManifestException($"VmsFs owner mark moved backwards: snapshot={snapshotSeq}, final={finalSeq}");
    var count = 0;
    using (var output = new StreamWriter(tailPath, append: false, new UTF8Encoding(false)))
    using (var cmd = BackupTaskSupport.Command(connection, null, """
      SELECT seq, table_name, op, row_data::text, at
      FROM node_backup_journal
      WHERE seq > @from AND seq <= @to
      ORDER BY seq;
      """))
    {
      cmd.Parameters.AddWithValue("from", snapshotSeq);
      cmd.Parameters.AddWithValue("to", finalSeq);
      using var reader = cmd.ExecuteReader();
      while (reader.Read())
      {
        var seq = reader.GetInt64(0);
        if (seq != snapshotSeq + count + 1)
          throw new ManifestException(
            $"VmsFs backup journal has a gap at {seq} (expected {snapshotSeq + count + 1}); the slice could not be coordinated");
        using var rowDoc = JsonDocument.Parse(reader.GetString(3));
        var entry = new
        {
          seq,
          table = reader.GetString(1),
          op = reader.GetString(2),
          row = rowDoc.RootElement.Clone(),
          at = reader.GetDateTime(4),
        };
        output.WriteLine(JsonSerializer.Serialize(entry, LineJson));
        count++;
      }
    }
    return (finalSeq, count);
  }

  private static void TryPruneFsJournal(BackupDatabaseTarget fsDb, string host, int port, long finalSeq)
  {
    try
    {
      using var connection = new NpgsqlConnection(fsDb.ConnectionString(host, port).ConnectionString);
      connection.Open();
      using var cmd = BackupTaskSupport.Command(connection, null,
        "DELETE FROM node_backup_journal WHERE seq <= @seq;");
      cmd.Parameters.AddWithValue("seq", finalSeq);
      cmd.ExecuteNonQuery();
    }
    catch (Exception ex) when (ex is NpgsqlException or IOException)
    {
      // The bundle is already published with its tail; leftover journal rows are harmless and
      // will be pruned by the next successful backup.
      _ = ex;
    }
  }

  private sealed record StableCopy(string Path, string Sha256, long Bytes);

  private static StableCopy? TryCopyStable(
    string sourcePath, string workDir, string fileName, CancellationToken cancellationToken)
  {
    if (!File.Exists(sourcePath)) return null;
    var destination = Path.Combine(workDir, fileName);
    for (var attempt = 0; attempt < MaxCopyAttempts; attempt++)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var before = new FileInfo(sourcePath);
      if (!before.Exists) return null;
      var length = before.Length;
      var modified = before.LastWriteTimeUtc;
      using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
      long copied = 0;
      using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024))
      using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
      {
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
          hash.AppendData(buffer, 0, read);
          output.Write(buffer, 0, read);
          copied += read;
        }
      }
      var after = new FileInfo(sourcePath);
      if (!after.Exists) return null;
      if (after.Length == length && after.LastWriteTimeUtc == modified && copied == length)
      {
        return new StableCopy(destination, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), copied);
      }
      Thread.Sleep(50);
    }
    return null;
  }

  private static int CountLines(string path)
  {
    var count = 0;
    foreach (var line in File.ReadLines(path))
      if (!string.IsNullOrWhiteSpace(line)) count++;
    return count;
  }

  private static bool ProbeWritable(string root)
  {
    try
    {
      var probe = Path.Combine(root, $".tavms-backup-probe-{Guid.NewGuid():N}");
      File.WriteAllText(probe, "ok");
      File.Delete(probe);
      return true;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
    {
      return false;
    }
  }

  // ── Restore ────────────────────────────────────────────────────────────────────────────────

  public static RestoreCommandResult Restore(
    string root, string bundlePath, string recoveryKeyFile, string targetInstallationId,
    Func<string, string?>? environment = null,
    CancellationToken cancellationToken = default)
  {
    var env = environment ?? Environment.GetEnvironmentVariable;
    var fullRoot = Path.GetFullPath(root);
    var journalPath = "";
    FileStream? attemptLock = null;
    NodeRestoreJournal? journal = null;
    NodeRestoreJournalEntry? entry = null;
    var attemptId = Guid.NewGuid().ToString();
    var gatePath = "";

    RestoreCommandResult PersistFailure(string error)
    {
      if (entry is not null)
      {
        var phase = entry.Phase;
        entry.Success = false;
        entry.Phase = "failed";
        entry.FinishedAtUtc = DateTime.UtcNow;
        entry.AtUtc = DateTime.UtcNow;
        entry.Detail = $"{phase}: {error}";
        BackupTaskSupport.TrySaveJournal(journalPath, journal!);
      }
      return new RestoreCommandResult(false, false, error, entry?.OwnerId ?? "", journalPath)
      {
        MissingFiles = entry?.MissingFiles.ToArray() ?? [],
      };
    }

    try
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (!BackupTaskSupport.IsSafeInstallationId(targetInstallationId))
        return new RestoreCommandResult(false, false, "installation id is invalid", "", "");
      var installDir = Path.Combine(fullRoot, "installations", targetInstallationId);
      if (!Directory.Exists(installDir))
        return new RestoreCommandResult(false, false,
          $"installation '{targetInstallationId}' has no active manifest under {fullRoot}", "", "");
      journalPath = Path.Combine(installDir, "restore-journal.json");
      gatePath = BackupTaskSupport.RestoreGatePath(fullRoot, targetInstallationId);
      try
      {
        attemptLock = new FileStream(Path.Combine(installDir, "restore.lock"),
          FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      }
      catch (IOException)
      {
        return new RestoreCommandResult(false, false,
          $"another restore is already in progress for installation '{targetInstallationId}'", "", journalPath);
      }
      journal = BackupTaskSupport.LoadJournal<NodeRestoreJournal>(journalPath);
      var now = DateTime.UtcNow;
      entry = new NodeRestoreJournalEntry
      {
        AttemptId = attemptId,
        OwnerKind = OwnerKind,
        StartedAtUtc = now,
        AtUtc = now,
        TargetInstallationId = targetInstallationId,
        Success = false,
        Phase = "started",
        Detail = "node restore attempt started",
      };
      journal.Entries.Add(entry);
      BackupTaskSupport.SaveJournal(journalPath, journal);

      var (manifestDoc, nodeInstance) = BackupTaskSupport.LoadInstance(fullRoot, targetInstallationId, "node", "Node");
      if (nodeInstance.Legacy == true)
        throw new ManifestException("restore target must be a new Node profile layout");
      if (!string.Equals(manifestDoc.InstallationId, targetInstallationId, StringComparison.Ordinal))
        throw new ManifestException(
          $"target manifest belongs to installation '{manifestDoc.InstallationId}', not '{targetInstallationId}'");
      var targetServerId = nodeInstance.ServerId ?? "";
      if (string.IsNullOrWhiteSpace(targetServerId))
        throw new ManifestException("target Node manifest has no server_id");
      entry.TargetServerId = targetServerId;
      var targetPlan = BackupTaskSupport.PlanRestoreLayout(manifestDoc, fullRoot, "target");
      var targetNode = targetPlan.Instances.SingleOrDefault(i => i.Role == "node")
        ?? throw new ManifestException("target installation has no Node instance");
      var resources = nodeInstance.Resources ?? throw new ManifestException("target node instance has no resources");
      var refs = resources.SecretRefs ?? nodeInstance.SecretRefs ?? [];
      var store = new SecretStore(fullRoot);
      var host = env("TAVMS_BACKUP_POSTGRES_HOST") ?? "127.0.0.1";
      var port = BackupTaskSupport.PostgresPort(manifestDoc, resources, env);
      var targetDbs = BackupTaskSupport.ResolveDatabases(resources, refs, store, "Node");
      var slot = targetNode.Slot ?? throw new ManifestException("target Node instance has no slot");
      var targetStorageBase = ResolveNodeStorageBase(fullRoot, targetNode.Paths, targetNode.Env);

      var key = BackupTaskSupport.ReadRecoveryKeyFile(recoveryKeyFile);
      var fullBundlePath = Path.GetFullPath(bundlePath);

      // Pass 1: verify every part before touching the target and keep the metadata parts.
      BackupManifest bundle;
      NodeVerificationSummary expectedVerification;
      Dictionary<string, List<string>> expectedSchemas;
      ManifestDocument sourceManifestDoc;
      List<BackupOwnerMark> bundleMarks;
      using (var reader = BackupBundleReader.Open(fullBundlePath, key))
      {
        bundle = reader.Manifest;
        entry.OwnerId = bundle.OwnerId;
        entry.PeriodKey = bundle.PeriodKey;
        entry.Phase = "validating";
        BackupTaskSupport.SaveJournal(journalPath, journal);
        if (bundle.OwnerKind != OwnerKind)
          throw new ManifestException(
            $"bundle owner kind is '{bundle.OwnerKind}', not a Node backup");
        if (!string.Equals(bundle.OwnerId, targetServerId, StringComparison.Ordinal))
          throw new ManifestException(
            $"bundle belongs to node '{bundle.OwnerId}', not to target node '{targetServerId}'");
        if (!string.Equals(bundle.InstallationId, targetInstallationId, StringComparison.Ordinal))
          throw new ManifestException(
            $"bundle belongs to installation '{bundle.InstallationId}', not to target installation '{targetInstallationId}'");
        var names = bundle.Parts.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var db in targetDbs)
          if (!names.Contains($"db/{db.Key}.sql"))
            throw new InvalidDataException($"bundle has no database part 'db/{db.Key}.sql'");
        foreach (var required in RequiredMetadataParts)
          if (!names.Contains(required))
            throw new InvalidDataException($"bundle is missing required part '{required}'");
        var captured = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var part in bundle.Parts)
        {
          cancellationToken.ThrowIfCancellationRequested();
          if (part.Name is "metadata/verification.json" or "metadata/schema-versions.json" or
              "metadata/manifest.json" or "metadata/node-copy.json" or "metadata/volumes.json" or
              "metadata/owner-marks.json" or FsTailPartName)
          {
            using var output = new MemoryStream();
            reader.CopyNextPart(output, BackupTaskSupport.MaxMetadataPartBytes, cancellationToken);
            captured[part.Name] = output.ToArray();
          }
          else if (part.Name is FsOutboxPartName or FsPermanentFailuresPartName)
          {
            // Ingest tails are verified again in the second pass when written to the Node storage
            // base; validate their hash now with bounded memory.
            reader.CopyNextPart(Stream.Null, null, cancellationToken);
          }
          else
          {
            reader.CopyNextPart(Stream.Null, null, cancellationToken);
          }
        }
        reader.EnsureEnd();
        expectedVerification = JsonSerializer.Deserialize<NodeVerificationSummary>(
          captured["metadata/verification.json"], Json)
          ?? throw new InvalidDataException("bundle verification summary is empty");
        expectedSchemas = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(
          captured["metadata/schema-versions.json"], Json)
          ?? throw new InvalidDataException("bundle schema versions are missing");
        sourceManifestDoc = ManifestReader.Parse(captured["metadata/manifest.json"]);
        bundleMarks = JsonSerializer.Deserialize<List<BackupOwnerMark>>(
          captured["metadata/owner-marks.json"], Json)
          ?? throw new InvalidDataException("bundle owner marks are missing");
      }
      if (!string.Equals(expectedVerification.ServerId, bundle.OwnerId, StringComparison.Ordinal) ||
          !string.Equals(expectedVerification.InstallationId, bundle.InstallationId, StringComparison.Ordinal))
        throw new ManifestException("bundle verification summary disagrees with the bundle owner");
      if (!string.Equals(sourceManifestDoc.InstallationId, bundle.InstallationId, StringComparison.Ordinal))
        throw new ManifestException("bundle metadata manifest names another installation than the bundle");
      var sourcePlan = BackupTaskSupport.PlanRestoreLayout(sourceManifestDoc, fullRoot, "bundle");
      CompareNodeLayout(sourcePlan, targetPlan, targetServerId);
      foreach (var db in targetDbs)
      {
        if (!expectedSchemas.TryGetValue(db.Key, out var versions) || versions is null)
          throw new ManifestException($"bundle schema versions are missing database '{db.Key}'");
      }
      entry.Phase = "validated";
      BackupTaskSupport.SaveJournal(journalPath, journal);

      var previous = journal.Entries.LastOrDefault(e =>
        !ReferenceEquals(e, entry) && !e.Success &&
        (e.Databases.Values.Any(IsUnfinishedDatabaseStatus) ||
         e.Files.GetValueOrDefault("restore-gate") == "active"));
      if (previous is not null)
      {
        if (!string.Equals(previous.OwnerId, bundle.OwnerId, StringComparison.Ordinal) ||
            !string.Equals(previous.PeriodKey, bundle.PeriodKey, StringComparison.Ordinal) ||
            !string.Equals(previous.TargetInstallationId, targetInstallationId, StringComparison.Ordinal))
          throw new ManifestException(
            $"unfinished restore attempt of node '{previous.OwnerId}' period '{previous.PeriodKey}' exists for this installation; rerun that restore before another bundle");
        if (File.Exists(gatePath))
        {
          var markerAttempt = File.ReadAllText(gatePath).Trim();
          if (markerAttempt.Length > 0 &&
              !string.Equals(markerAttempt, previous.AttemptId, StringComparison.Ordinal))
            throw new ManifestException(
              "the restore marker names another attempt; refusing to clean objects that are not this restore's own");
        }
        foreach (var db in targetDbs)
        {
          if (!previous.Databases.TryGetValue(db.Key, out var status) ||
              !IsUnfinishedDatabaseStatus(status)) continue;
          using var connection = new NpgsqlConnection(db.ConnectionString(host, port).ConnectionString);
          connection.Open();
          BackupTaskSupport.CleanupOwnRestoreObjects(connection);
          previous.Databases[db.Key] = "cleaned";
        }
        previous.Detail = $"{previous.Detail} (own unfinished objects cleaned by retry {attemptId})";
        entry.Detail = $"retry after attempt {previous.AttemptId}";
        BackupTaskSupport.SaveJournal(journalPath, journal);
      }
      else if (File.Exists(gatePath))
      {
        var markerAttempt = File.ReadAllText(gatePath).Trim();
        var known = journal.Entries.Any(e =>
          !e.Success && string.Equals(e.AttemptId, markerAttempt, StringComparison.Ordinal));
        if (!known)
          throw new ManifestException(
            "an unfinished restore marker exists for this installation without an attempt record; refusing to overwrite it");
      }

      foreach (var db in targetDbs)
      {
        using var connection = new NpgsqlConnection(db.ConnectionString(host, port).ConnectionString);
        connection.Open();
        var objects = BackupTaskSupport.CountUserObjects(connection);
        if (objects != 0)
          throw new ManifestException(
            $"target database '{db.Database}' is not empty ({objects} objects): restore only into a clean Node");
      }

      entry.Files["restore-gate"] = "active";
      foreach (var db in targetDbs) entry.Databases[db.Key] = "pending";
      entry.Phase = "loading";
      BackupTaskSupport.SaveJournal(journalPath, journal);
      Directory.CreateDirectory(Path.GetDirectoryName(gatePath)!);
      File.WriteAllText(gatePath, attemptId + "\n");

      // Pass 2: stream database parts into psql, restore ingest tail files beside their roots.
      var psql = env("TAVMS_PSQL") ?? "psql";
      var restoredDbKeys = new HashSet<string>(StringComparer.Ordinal);
      using (var reader = BackupBundleReader.Open(fullBundlePath, key))
      {
        foreach (var part in reader.Manifest.Parts)
        {
          cancellationToken.ThrowIfCancellationRequested();
          if (part.Name.StartsWith("db/", StringComparison.Ordinal) &&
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
              entry.Databases[db.Key] = "loading";
              BackupTaskSupport.SaveJournal(journalPath, journal);
              try
              {
                BackupTaskSupport.RunPsqlPart(psql, host, port, db, reader, cancellationToken);
              }
              catch
              {
                entry.Databases[db.Key] = "failed";
                BackupTaskSupport.SaveJournal(journalPath, journal);
                throw;
              }
              restoredDbKeys.Add(db.Key);
              entry.Databases[db.Key] = "loaded";
              BackupTaskSupport.SaveJournal(journalPath, journal);
            }
          }
          else
          {
            reader.CopyNextPart(Stream.Null, null, cancellationToken);
          }
        }
        reader.EnsureEnd();
      }
      foreach (var db in targetDbs)
      {
        if (!restoredDbKeys.Contains(db.Key))
          throw new InvalidDataException($"bundle has no database part 'db/{db.Key}.sql' for the target Node");
      }

      entry.Phase = "verifying";
      BackupTaskSupport.SaveJournal(journalPath, journal);

      // Snapshot verification happens before the journal tail replay: the dump is the snapshot
      // state, and the tail is the exact set of changes after it.
      var actualVerification = ComputeNodeVerification(
        host, port, targetDbs, bundle.OwnerId, targetInstallationId);
      if (!string.Equals(JsonSerializer.Serialize(actualVerification, Json),
                          JsonSerializer.Serialize(expectedVerification, Json), StringComparison.Ordinal))
        throw new ManifestException(
          "restored Node data did not match the bundle verification summary (copy, devices, cameras or clips)");
      foreach (var db in targetDbs.OrderBy(d => d.Key, StringComparer.Ordinal))
      {
        using var connection = new NpgsqlConnection(db.ConnectionString(host, port).ConnectionString);
        connection.Open();
        var actual = BackupTaskSupport.ReadSchemaVersions(connection, null);
        var expected = expectedSchemas.GetValueOrDefault(db.Key) ?? [];
        if (!actual.SequenceEqual(expected, StringComparer.Ordinal))
          throw new ManifestException($"restored schema versions of '{db.Key}' do not match the bundle");
      }

      // Replay the VmsFs journal tail between the snapshot mark and the coordinated final mark,
      // then advance the owner mark exactly to the final mark.
      var fsDb = targetDbs.SingleOrDefault(d => d.Key == "fs");
      var fsMark = bundleMarks.FirstOrDefault(m => m.Owner == "vmsfs");
      entry.Phase = "replaying-fs-tail";
      BackupTaskSupport.SaveJournal(journalPath, journal);
      if (fsDb is not null && fsMark is not null)
      {
        using var reader = BackupBundleReader.Open(fullBundlePath, key);
        byte[]? tailBytes = null;
        foreach (var part in reader.Manifest.Parts)
        {
          if (part.Name == FsTailPartName)
          {
            using var output = new MemoryStream();
            reader.CopyNextPart(output, BackupTaskSupport.MaxMetadataPartBytes, cancellationToken);
            tailBytes = output.ToArray();
          }
          else
          {
            reader.CopyNextPart(Stream.Null, null, cancellationToken);
          }
        }
        reader.EnsureEnd();
        if (tailBytes is null)
          throw new InvalidDataException("bundle has no VmsFs journal tail part");
        var snapshotSeq = long.Parse(fsMark.SnapshotMark);
        var finalSeq = long.Parse(fsMark.FinalMark);
        ReplayFsTail(fsDb, host, port, snapshotSeq, finalSeq, tailBytes);
        entry.Files["fs-journal-tail"] = $"replayed:{snapshotSeq}..{finalSeq}";
      }
      else if (fsDb is not null)
      {
        throw new ManifestException("bundle has no VmsFs owner mark");
      }

      // Volumes, clips and the ingest tail: compare disks with the restored index, restore the
      // retry outbox files into their storage roots and record every missing file for the
      // operator. Nothing is cleaned or deleted here.
      entry.Phase = "reading-volumes";
      BackupTaskSupport.SaveJournal(journalPath, journal);
      var volumes = JsonSerializer.Deserialize<NodeVolumeSnapshot>(
        ReadMetadataPart(fullBundlePath, key, "metadata/volumes.json"), Json)
        ?? throw new InvalidDataException("bundle volumes metadata is missing");
      entry.Phase = "verifying-files";
      BackupTaskSupport.SaveJournal(journalPath, journal);
      RestoreIngestTails(fullBundlePath, key, volumes, targetStorageBase, entry, cancellationToken);
      VerifyRestoredDisksAndClips(host, port, targetDbs, volumes, entry);

      // Write admission is a separate marker from restore.pending: releasing the start gate does
      // not confirm that the previous executor is isolated or that the restored assignments are
      // still current. The Node stays read-only until an operator admits it explicitly.
      var admission = new NodeWriteAdmission
      {
        State = "read_only",
        RestoredAtUtc = DateTime.UtcNow.ToString("O"),
        RestoreAttemptId = attemptId,
        BundleOwnerId = bundle.OwnerId,
        BundlePeriodKey = bundle.PeriodKey,
        ServerId = bundle.OwnerId,
        InstallationId = targetInstallationId,
        ActiveGeneration = actualVerification.ActiveGeneration,
        ActiveSha256 = actualVerification.ActiveSha256,
        Detail = entry.MissingFiles.Count + entry.MissingVolumes.Count > 0
          ? "restored copy verified; missing files or volumes were reported; operator confirmation required before writes"
          : "restored copy verified; operator confirmation of executor isolation and current assignments required before writes",
      };
      BackupTaskSupport.SaveJournal(WriteAdmissionPath(fullRoot, targetInstallationId), admission);
      UpdateNodeWriteAdmissionRow(
        targetDbs.Single(d => d.Key == "cfg"), host, port, admission);
      entry.Files["write-admission"] = "read_only";

      if (File.Exists(gatePath)) File.Delete(gatePath);
      entry.Files["restore-gate"] = "released";
      entry.Success = true;
      entry.Phase = "verified";
      entry.FinishedAtUtc = DateTime.UtcNow;
      entry.AtUtc = DateTime.UtcNow;
      entry.Detail =
        $"restored and verified; parts={bundle.Parts.Count}; databases={targetDbs.Count}; " +
        $"missingFiles={entry.MissingFiles.Count}; missingVolumes={entry.MissingVolumes.Count}; " +
        $"unindexed={entry.UnindexedFiles.Count}; unclosed={entry.UnclosedSegments.Count}; " +
        $"admission=read_only";
      BackupTaskSupport.SaveJournal(journalPath, journal);
      return new RestoreCommandResult(true, true, "", bundle.OwnerId, journalPath)
      {
        MissingFiles = entry.MissingFiles.ToArray(),
      };
    }
    catch (OperationCanceledException)
    {
      return PersistFailure("restore cancelled");
    }
    catch (Exception ex)
    {
      return PersistFailure(ex.Message);
    }
    finally
    {
      attemptLock?.Dispose();
    }
  }

  /// <summary>
  /// Turns a verified read-only Node restore into a writable one only when the operator confirms
  /// both that the previous executor is physically isolated and that the restored assignments are
  /// current. Without both confirmations the admission stays read-only.
  /// </summary>
  public static RestoreAdmissionResult AdmitRestore(
    string root, string installationId, bool confirmIsolation, bool confirmAssignments,
    Func<string, string?>? environment = null)
  {
    var env = environment ?? Environment.GetEnvironmentVariable;
    try
    {
      if (!BackupTaskSupport.IsSafeInstallationId(installationId))
        return new RestoreAdmissionResult(false, "installation id is invalid", null);
      var path = WriteAdmissionPath(root, installationId);
      if (!File.Exists(path))
        return new RestoreAdmissionResult(false,
          "no restored Node write admission exists for this installation; restore a verified Node bundle first", null);
      var admission = BackupTaskSupport.LoadJournal<NodeWriteAdmission>(path);
      if (!confirmIsolation || !confirmAssignments)
        return new RestoreAdmissionResult(false,
          "write admission requires explicit confirmation of physical isolation of the previous executor " +
          "and of the current assignments (--confirm-isolation and --confirm-assignments)", admission);
      admission.State = "admitted";
      admission.ConfirmedIsolation = true;
      admission.ConfirmedAssignments = true;
      admission.AdmittedAtUtc = DateTime.UtcNow.ToString("O");
      admission.Detail = "operator confirmed executor isolation and assignment freshness";
      var fullRoot = Path.GetFullPath(root);
      var (manifestDoc, node) = BackupTaskSupport.LoadInstance(fullRoot, installationId, "node", "Node");
      var resources = node.Resources ?? throw new ManifestException("node instance has no resources");
      var refs = resources.SecretRefs ?? node.SecretRefs ?? [];
      var store = new SecretStore(fullRoot);
      var host = env("TAVMS_BACKUP_POSTGRES_HOST") ?? "127.0.0.1";
      var port = BackupTaskSupport.PostgresPort(manifestDoc, resources, env);
      var cfgDb = BackupTaskSupport.ResolveDatabases(resources, refs, store, "Node")
        .SingleOrDefault(d => d.Key == "cfg")
        ?? throw new ManifestException("Node has no cfg database");
      // The local VmsCfg database is the authoritative admission state every service reads;
      // the JSON marker is the operator-facing audit copy.
      UpdateNodeWriteAdmissionRow(cfgDb, host, port, admission);
      BackupTaskSupport.SaveJournal(path, admission);
      return new RestoreAdmissionResult(true, "", admission);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ManifestException or NpgsqlException)
    {
      return new RestoreAdmissionResult(false, ex.Message, null);
    }
  }

  private static void UpdateNodeWriteAdmissionRow(
    BackupDatabaseTarget cfgDb, string host, int port, NodeWriteAdmission admission)
  {
    using var connection = new NpgsqlConnection(cfgDb.ConnectionString(host, port).ConnectionString);
    connection.Open();
    if (!BackupTaskSupport.TableExists(connection, null, "node_write_admission"))
    {
      using var create = BackupTaskSupport.Command(connection, null, """
        CREATE TABLE node_write_admission (
          id integer PRIMARY KEY CHECK (id = 1),
          state text NOT NULL DEFAULT 'admitted' CHECK (state IN ('admitted', 'read_only')),
          detail text NOT NULL DEFAULT '',
          restore_attempt_id text NOT NULL DEFAULT '',
          bundle_owner_id text NOT NULL DEFAULT '',
          bundle_period_key text NOT NULL DEFAULT '',
          active_generation bigint NULL,
          active_sha256 text NOT NULL DEFAULT '',
          updated_at timestamptz NOT NULL DEFAULT now());
        INSERT INTO node_write_admission (id, state) VALUES (1, 'admitted') ON CONFLICT (id) DO NOTHING;
        """);
      create.ExecuteNonQuery();
    }
    using var cmd = BackupTaskSupport.Command(connection, null, """
      UPDATE node_write_admission
         SET state = @state, detail = @detail, restore_attempt_id = @attempt,
             bundle_owner_id = @owner, bundle_period_key = @period,
             active_generation = @generation, active_sha256 = @sha, updated_at = now()
       WHERE id = 1;
      """);
    cmd.Parameters.AddWithValue("state", admission.State);
    cmd.Parameters.AddWithValue("detail", admission.Detail ?? string.Empty);
    cmd.Parameters.AddWithValue("attempt", admission.RestoreAttemptId ?? string.Empty);
    cmd.Parameters.AddWithValue("owner", admission.BundleOwnerId ?? string.Empty);
    cmd.Parameters.AddWithValue("period", admission.BundlePeriodKey ?? string.Empty);
    cmd.Parameters.AddWithValue("generation", (object?)admission.ActiveGeneration ?? DBNull.Value);
    cmd.Parameters.AddWithValue("sha", admission.ActiveSha256 ?? string.Empty);
    if (cmd.ExecuteNonQuery() == 0)
      throw new ManifestException("node_write_admission row is missing in the Node cfg database");
  }

  public static NodeWriteAdmission? ReadWriteAdmission(string root, string installationId)
  {
    var path = WriteAdmissionPath(root, installationId);
    if (!File.Exists(path)) return null;
    try
    {
      return BackupTaskSupport.LoadJournal<NodeWriteAdmission>(path);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      _ = ex;
      return null;
    }
  }

  public static VerifyTargetCommandResult VerifyTarget(
    string root, string installationId, string target, Func<string, string?>? environment = null)
  {
    var env = environment ?? Environment.GetEnvironmentVariable;
    try
    {
      var fullRoot = Path.GetFullPath(root);
      var (manifest, node) = BackupTaskSupport.LoadInstance(fullRoot, installationId, "node", "Node");
      if (node.Legacy == true)
        return new VerifyTargetCommandResult(false, "legacy imported layouts are backed up only after their explicit cutover");
      var resources = node.Resources ?? throw new ManifestException("node instance has no resources");
      var refs = resources.SecretRefs ?? node.SecretRefs ?? [];
      var store = new SecretStore(fullRoot);
      _ = BackupTaskSupport.ReadRecoveryKey(fullRoot, refs, store, env);
      var dbTargets = BackupTaskSupport.ResolveDatabases(resources, refs, store, "Node");
      if (BackupTaskSupport.TargetPathProblem(target, env) is { } targetProblem)
        return new VerifyTargetCommandResult(false, targetProblem);
      var host = env("TAVMS_BACKUP_POSTGRES_HOST") ?? "127.0.0.1";
      var port = BackupTaskSupport.PostgresPort(manifest, resources, env);
      var fullTarget = Path.GetFullPath(target);
      if (BackupTaskSupport.EnsureFreeSpace(
            fullRoot, installationId, node, host, port, dbTargets, fullTarget) is { } spaceProblem)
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

  private static void CompareNodeLayout(InstallationPlan source, InstallationPlan target, string serverId)
  {
    if (!string.Equals(source.InstallationId, target.InstallationId, StringComparison.Ordinal))
      throw new ManifestException(
        $"bundle installation '{source.InstallationId}' differs from target installation '{target.InstallationId}'");
    if (!string.Equals(source.Profile, target.Profile, StringComparison.Ordinal))
      throw new ManifestException(
        $"bundle profile '{source.Profile}' differs from target profile '{target.Profile}'");
    var sourceNode = source.Instances.SingleOrDefault(i => i.Role == "node")
      ?? throw new ManifestException("bundle has no Node instance");
    var targetNode = target.Instances.SingleOrDefault(i => i.Role == "node")
      ?? throw new ManifestException("target installation has no Node instance");
    if (!string.Equals(sourceNode.Slot, targetNode.Slot, StringComparison.Ordinal))
      throw new ManifestException(
        $"bundle Node slot '{sourceNode.Slot}' differs from target slot '{targetNode.Slot}'");
    if (!string.Equals(sourceNode.ServerId, targetNode.ServerId, StringComparison.Ordinal) ||
        !string.Equals(targetNode.ServerId, serverId, StringComparison.Ordinal))
      throw new ManifestException(
        $"bundle Node id '{sourceNode.ServerId}' differs from target '{targetNode.ServerId}'");
    if (sourceNode.Databases.Count != targetNode.Databases.Count ||
        sourceNode.Databases.Any(kv =>
          !targetNode.Databases.TryGetValue(kv.Key, out var name) ||
          !string.Equals(name, kv.Value, StringComparison.Ordinal)))
      throw new ManifestException("bundle Node database names differ from the target Node layout");
    if (sourceNode.Pair is not null && targetNode.Pair is not null &&
        !sourceNode.Pair.SequenceEqual(targetNode.Pair, StringComparer.Ordinal))
      throw new ManifestException("bundle Node app-id pair differs from the target Node layout");
  }

  private static bool IsUnfinishedDatabaseStatus(string status) =>
    status is "loading" or "loaded" or "verified";

  private static byte[] ReadMetadataPart(string bundlePath, byte[] key, string partName)
  {
    using var reader = BackupBundleReader.Open(bundlePath, key);
    foreach (var part in reader.Manifest.Parts)
    {
      if (part.Name == partName)
      {
        using var output = new MemoryStream();
        reader.CopyNextPart(output, BackupTaskSupport.MaxMetadataPartBytes);
        return output.ToArray();
      }
      reader.CopyNextPart(Stream.Null, null);
    }
    throw new InvalidDataException($"bundle has no part '{partName}'");
  }

  private static NodeVerificationSummary ComputeNodeVerification(
    string host, int port, List<BackupDatabaseTarget> databases, string serverId, string installationId)
  {
    var result = new NodeVerificationSummary
    {
      ServerId = serverId,
      InstallationId = installationId,
    };
    var cfg = databases.SingleOrDefault(d => d.Key == "cfg")
      ?? throw new ManifestException("Node has no cfg database");
    using (var conn = new NpgsqlConnection(cfg.ConnectionString(host, port).ConnectionString))
    {
      conn.Open();
      FillCfgVerification(conn, null, result);
    }
    var fs = databases.SingleOrDefault(d => d.Key == "fs");
    if (fs is not null)
    {
      using var conn = new NpgsqlConnection(fs.ConnectionString(host, port).ConnectionString);
      conn.Open();
      FillFsVerification(conn, null, result);
    }
    return result;
  }

  private static void ReplayFsTail(
    BackupDatabaseTarget fsDb, string host, int port, long snapshotSeq, long finalSeq, byte[] tailBytes)
  {
    using var connection = new NpgsqlConnection(fsDb.ConnectionString(host, port).ConnectionString);
    connection.Open();
    if (!BackupTaskSupport.TableExists(connection, null, "node_backup_journal") ||
        !BackupTaskSupport.TableExists(connection, null, "node_backup_mark"))
      throw new ManifestException("restored ta_fs has no backup journal schema; the bundle cannot be reconciled");
    using var tx = connection.BeginTransaction();
    var currentSeq = ReadFsMark(connection, tx);
    if (currentSeq != snapshotSeq)
      throw new ManifestException(
        $"restored ta_fs backup mark is {currentSeq}, expected the bundle snapshot mark {snapshotSeq}");
    var expectedSeq = snapshotSeq;
    var lines = Encoding.UTF8.GetString(tailBytes)
      .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    foreach (var line in lines)
    {
      using var doc = JsonDocument.Parse(line);
      var root = doc.RootElement;
      var seq = root.GetProperty("seq").GetInt64();
      if (seq != expectedSeq + 1)
        throw new ManifestException(
          $"VmsFs journal tail has a gap or duplicate at {seq} (expected {expectedSeq + 1})");
      expectedSeq = seq;
      var table = root.GetProperty("table").GetString() ?? "";
      var op = root.GetProperty("op").GetString() ?? "";
      var row = root.GetProperty("row").GetRawText();
      var at = root.GetProperty("at").GetDateTime();
      ApplyFsJournalRow(connection, tx, table, op, row, seq, at);
    }
    if (expectedSeq != finalSeq)
      throw new ManifestException(
        $"VmsFs journal tail ends at {expectedSeq}, the coordinated final mark is {finalSeq}");
    using (var update = BackupTaskSupport.Command(connection, tx, """
      UPDATE node_backup_mark SET seq = @seq, updated_at = now() WHERE owner = 'vmsfs';
      """))
    {
      update.Parameters.AddWithValue("seq", finalSeq);
      update.ExecuteNonQuery();
    }
    tx.Commit();
  }

  private static void ApplyFsJournalRow(
    NpgsqlConnection connection, NpgsqlTransaction tx, string table, string op,
    string rowJson, long seq, DateTime at)
  {
    if (!JournalPrimaryKeys.TryGetValue(table, out var pk))
      throw new ManifestException($"VmsFs journal tail references an unknown table '{table}'");
    var quotedTable = "\"" + table.Replace("\"", "\"\"") + "\"";
    var quotedPk = "\"" + pk + "\"";
    switch (op)
    {
      case "D":
        using (var delete = BackupTaskSupport.Command(connection, tx,
          $"DELETE FROM public.{quotedTable} WHERE {quotedPk}::text = @value;"))
        {
          delete.Parameters.AddWithValue("value", JsonDocument.Parse(rowJson).RootElement.GetProperty(pk).GetString() ?? "");
          delete.ExecuteNonQuery();
        }
        break;
      case "I":
      case "U":
        var columns = ReadColumnNames(connection, tx, table);
        if (columns.Count == 0)
          throw new ManifestException($"restored ta_fs has no table '{table}' for the journal replay");
        var updates = string.Join(", ", columns
          .Where(c => !string.Equals(c, pk, StringComparison.Ordinal))
          .Select(c => $"\"{c.Replace("\"", "\"\"")}\" = EXCLUDED.\"{c.Replace("\"", "\"\"")}\""));
        var sql = $"INSERT INTO public.{quotedTable} SELECT * FROM jsonb_populate_record(NULL::public.{quotedTable}, @row::jsonb) " +
                  $"ON CONFLICT ({quotedPk}) DO UPDATE SET {updates};";
        using (var upsert = BackupTaskSupport.Command(connection, tx, sql))
        {
          upsert.Parameters.AddWithValue("row", rowJson);
          upsert.ExecuteNonQuery();
        }
        break;
      default:
        throw new ManifestException($"VmsFs journal tail has an unknown operation '{op}'");
    }
    using (var journalRow = BackupTaskSupport.Command(connection, tx, """
      INSERT INTO node_backup_journal (seq, table_name, op, row_data, at)
      VALUES (@seq, @table, @op, @row::jsonb, @at)
      ON CONFLICT (seq) DO NOTHING;
      """))
    {
      journalRow.Parameters.AddWithValue("seq", seq);
      journalRow.Parameters.AddWithValue("table", table);
      journalRow.Parameters.AddWithValue("op", op);
      journalRow.Parameters.AddWithValue("row", rowJson);
      journalRow.Parameters.AddWithValue("at", at);
      journalRow.ExecuteNonQuery();
    }
  }

  private static List<string> ReadColumnNames(
    NpgsqlConnection connection, NpgsqlTransaction tx, string table)
  {
    var columns = new List<string>();
    using var cmd = BackupTaskSupport.Command(connection, tx, """
      SELECT column_name FROM information_schema.columns
      WHERE table_schema = 'public' AND table_name = @table
      ORDER BY ordinal_position;
      """);
    cmd.Parameters.AddWithValue("table", table);
    using var reader = cmd.ExecuteReader();
    while (reader.Read()) columns.Add(reader.GetString(0));
    return columns;
  }

  private static void RestoreIngestTails(
    string bundlePath, byte[] key, NodeVolumeSnapshot volumes, string targetBasePath,
    NodeRestoreJournalEntry entry, CancellationToken ct)
  {
    var needed = new HashSet<string>(StringComparer.Ordinal);
    if (!string.IsNullOrEmpty(volumes.OutboxPart)) needed.Add(volumes.OutboxPart);
    if (!string.IsNullOrEmpty(volumes.PermanentFailuresPart)) needed.Add(volumes.PermanentFailuresPart);
    if (needed.Count == 0)
    {
      entry.Files["ingest-tails"] = "none";
      return;
    }

    // Scan the bundle once and capture the Node-level outbox/permanent-failure parts.
    var partsByName = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    using (var reader = BackupBundleReader.Open(bundlePath, key))
    {
      foreach (var part in reader.Manifest.Parts)
      {
        if (needed.Contains(part.Name))
        {
          using var output = new MemoryStream();
          reader.CopyNextPart(output, BackupTaskSupport.MaxMetadataPartBytes, ct);
          partsByName[part.Name] = output.ToArray();
        }
        else
        {
          reader.CopyNextPart(Stream.Null, null, ct);
        }
      }
      reader.EnsureEnd();
    }

    if (!Directory.Exists(targetBasePath))
      throw new ManifestException(
        $"node storage base '{targetBasePath}' is unavailable; ingest tails cannot be restored");
    RestoreTailFile(targetBasePath, OutboxFileName, volumes.OutboxPart, volumes.OutboxSha256, partsByName);
    RestoreTailFile(targetBasePath, PermanentFailuresFileName,
      volumes.PermanentFailuresPart, volumes.PermanentFailuresSha256, partsByName);
    entry.Files["ingest-tails"] = "restored";
  }

  private static void RestoreTailFile(
    string root, string fileName, string partName, string expectedSha,
    Dictionary<string, byte[]> partsByName)
  {
    if (string.IsNullOrEmpty(partName)) return;
    if (!partsByName.TryGetValue(partName, out var content))
      throw new InvalidDataException($"bundle is missing ingest tail part '{partName}'");
    var actualSha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
    if (!string.Equals(actualSha, expectedSha, StringComparison.Ordinal))
      throw new InvalidDataException($"ingest tail part '{partName}' does not match its recorded hash");
    var path = Path.Combine(root, fileName);
    if (File.Exists(path))
    {
      var existing = File.ReadAllBytes(path);
      if (existing.AsSpan().SequenceEqual(content))
        return;
      throw new ManifestException(
        $"target storage root '{root}' already has a different '{fileName}'; refusing to overwrite an existing ingest tail");
    }
    File.WriteAllBytes(path, content);
    var writtenSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    if (!string.Equals(writtenSha, expectedSha, StringComparison.Ordinal))
      throw new InvalidDataException($"ingest tail '{path}' did not verify after restore");
  }

  private static void VerifyRestoredDisksAndClips(
    string host, int port, List<BackupDatabaseTarget> databases, NodeVolumeSnapshot volumes,
    NodeRestoreJournalEntry entry)
  {
    var cfg = databases.SingleOrDefault(d => d.Key == "cfg")
      ?? throw new ManifestException("Node has no cfg database");
    var storages = new Dictionary<string, (string RootPath, bool Disabled)>(StringComparer.Ordinal);
    using (var connection = new NpgsqlConnection(cfg.ConnectionString(host, port).ConnectionString))
    {
      connection.Open();
      using var cmd = BackupTaskSupport.Command(connection, null,
        "SELECT storage_id::text, root_path, disabled FROM storage ORDER BY storage_id;");
      using var reader = cmd.ExecuteReader();
      while (reader.Read())
        storages[reader.GetString(0)] = (reader.GetString(1), reader.GetBoolean(2));
    }
    foreach (var (storageId, (rootPath, _)) in storages)
    {
      if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
      {
        var label = $"{storageId} {rootPath}";
        if (!entry.MissingVolumes.Contains(label)) entry.MissingVolumes.Add(label);
      }
    }
    var fs = databases.SingleOrDefault(d => d.Key == "fs");
    if (fs is null) return;

    var indexed = new HashSet<(string StorageId, string Relative)>();
    using (var connection = new NpgsqlConnection(fs.ConnectionString(host, port).ConnectionString))
    {
      connection.Open();
      using (var cmd = BackupTaskSupport.Command(connection, null,
        "SELECT clip_uid::text, file_path, storage_id::text, start_ts, end_ts FROM clips ORDER BY start_ts, clip_uid;"))
      using (var reader = cmd.ExecuteReader())
      {
        while (reader.Read())
        {
          var uid = reader.GetString(0);
          var filePath = reader.GetString(1);
          var storageId = reader.IsDBNull(2) ? null : reader.GetString(2);
          var startTs = reader.GetDateTime(3);
          var unclosed = reader.IsDBNull(4);
          var normalized = NormalizeRelative(filePath);
          if (!string.IsNullOrEmpty(storageId))
            indexed.Add((storageId, normalized));
          if (unclosed)
            entry.UnclosedSegments.Add($"{uid} {filePath} start={startTs:O}");
          if (string.IsNullOrEmpty(storageId) || !storages.TryGetValue(storageId, out var storage))
          {
            entry.MissingFiles.Add($"{uid} {filePath} (unknown storage '{storageId}')");
            continue;
          }
          if (string.IsNullOrWhiteSpace(storage.RootPath) || !Directory.Exists(storage.RootPath))
            continue; // volume already reported as missing
          var full = Path.Combine(Path.GetFullPath(storage.RootPath),
            normalized.Replace('/', Path.DirectorySeparatorChar));
          if (!File.Exists(full))
            entry.MissingFiles.Add($"{uid} {filePath} storage={storageId}");
        }
      }
    }

    foreach (var (storageId, (rootPath, _)) in storages)
    {
      if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath)) continue;
      var root = Path.GetFullPath(rootPath);
      var options = new EnumerationOptions
      {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.System,
      };
      foreach (var file in Directory.EnumerateFiles(root, "*", options)
                 .Where(f => string.Equals(Path.GetExtension(f), ".mp4", StringComparison.OrdinalIgnoreCase))
                 .OrderBy(f => f, StringComparer.Ordinal))
      {
        var relative = NormalizeRelative(Path.GetRelativePath(root, file));
        if (!indexed.Contains((storageId, relative)))
          entry.UnindexedFiles.Add($"{relative} storage={storageId}");
      }
    }
  }

  private static string NormalizeRelative(string path) =>
    path.Replace('\\', '/').TrimStart('/');
}
