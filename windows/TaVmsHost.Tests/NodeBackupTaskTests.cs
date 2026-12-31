using System.Text;
using System.Text.Json;
using Npgsql;
using TaVms.Install;

namespace TaVmsHost.Tests;

/// <summary>
/// Live Node backup/restore against a real PostgreSQL: owner marks (configuration snapshot,
/// VmsFs journal tail, volume bindings and the ingest outbox), restore with journal replay,
/// disk/clip/outbox verification, the restore gate and the separate write admission.
/// </summary>
[Collection("BackupStaticHooks")]
public sealed class NodeBackupTaskTests : IDisposable
{
  private const string AdminDsnVariable = "TAVMS_BACKUP_TEST_ADMIN_DSN";
  private const string InstallationId = "node-a";
  private const string ServerId = "vms";
  private const string ManifestJson = """
    { "formatVersion": 1, "installationId": "node-a",
      "instances": [ { "role": "node", "localName": "main", "mediaMtx": false } ] }
    """;
  private const string OutboxLine = "{\"clip\":{\"file_path\":\"camera-1/seg1.mp4\",\"camera_id\":\"11111111-1111-1111-1111-111111111111\",\"size_bytes\":\"12\"}}\n";
  private const string RaceClipPath = "camera-1/race-segment.mp4";
  private const uint RaceRevision = 7;
  private const long RaceSize = 12;
  private static readonly string? AdminDsn = Environment.GetEnvironmentVariable(AdminDsnVariable);
  private static readonly Guid StorageId = Guid.Parse("33333333-3333-3333-3333-333333333333");
  private static readonly Guid SecondStorageId = Guid.Parse("55555555-5555-5555-5555-555555555555");
  private static readonly Guid LocalStorageId = Guid.Parse("44444444-4444-4444-4444-444444444444");
  private static readonly Guid CameraId = Guid.Parse("11111111-1111-1111-1111-111111111111");
  private static readonly Guid ExistingClip = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
  private static readonly Guid MissingClip = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
  private static readonly Guid TailClip = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");

  private readonly string _work = Directory.CreateTempSubdirectory("tavms-node-backup").FullName;
  private readonly List<string> _databases = [];
  private readonly List<string> _roles = [];

  public void Dispose()
  {
    if (AdminDsn is not null)
    {
      try { Cleanup(); } catch (Exception) { }
    }
    try { Directory.Delete(_work, true); } catch (IOException) { }
  }

  private static (string Host, int Port, string User, string Password) Admin()
  {
    var b = new NpgsqlConnectionStringBuilder(AdminDsn!);
    return (b.Host ?? "127.0.0.1", b.Port, b.Username ?? "postgres", b.Password ?? "");
  }

  private NpgsqlConnection AdminConnection()
  {
    var (host, port, user, password) = Admin();
    var builder = new NpgsqlConnectionStringBuilder
    {
      Host = host, Port = port, Username = user, Password = password, Database = "postgres", Pooling = false,
    };
    var conn = new NpgsqlConnection(builder.ConnectionString);
    conn.Open();
    return conn;
  }

  private static string SecretAt(string root, InstanceStatePlan node, string key) =>
    new SecretStore(root).ReadSecret(node.SecretRefs[key]);

  private static string ConnectionString(string root, InstanceStatePlan node, string dbKey, int port)
  {
    var password = SecretAt(root, node, $"POSTGRES_{dbKey.ToUpperInvariant()}_PASSWORD");
    return new NpgsqlConnectionStringBuilder
    {
      Host = "127.0.0.1", Port = port, Database = node.Databases[dbKey],
      Username = node.DatabaseRoles[dbKey], Password = password, Pooling = false,
    }.ConnectionString;
  }

  private void ProvisionWithProvisioner(ApplyResult applied, string root, int port)
  {
    var (host, _, user, password) = Admin();
    var node = applied.Plan.Instances.Single(i => i.Role == "node");
    using (var admin = AdminConnection())
    {
      foreach (var name in node.Databases.Values)
      {
        using var dropDb = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE);", admin);
        dropDb.ExecuteNonQuery();
      }
      foreach (var role in node.DatabaseRoles.Values)
      {
        using var dropRole = new NpgsqlCommand($"DROP ROLE IF EXISTS \"{role.Replace("\"", "\"\"")}\";", admin);
        dropRole.ExecuteNonQuery();
      }
    }
    var env = new Dictionary<string, string?>
    {
      ["TAVMS_PROVISION_POSTGRES_HOST"] = host,
      ["TAVMS_PROVISION_POSTGRES_PORT"] = port.ToString(),
      ["TAVMS_PROVISION_POSTGRES_USER"] = user,
      ["TAVMS_PROVISION_POSTGRES_PASSWORD"] = password,
    };
    InfrastructureProvisioner.ProvisionPostgres(applied.Plan, new SecretStore(root),
      name => env.GetValueOrDefault(name));
    foreach (var name in node.Databases.Values) if (!_databases.Contains(name)) _databases.Add(name);
    foreach (var role in node.DatabaseRoles.Values) if (!_roles.Contains(role)) _roles.Add(role);
  }

  private void DropDatabases()
  {
    using var admin = AdminConnection();
    foreach (var name in _databases)
    {
      using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE);", admin);
      drop.ExecuteNonQuery();
    }
  }

  private void Cleanup()
  {
    DropDatabases();
    using var admin = AdminConnection();
    foreach (var role in _roles)
    {
      using var drop = new NpgsqlCommand($"DROP ROLE IF EXISTS \"{role.Replace("\"", "\"\"")}\";", admin);
      drop.ExecuteNonQuery();
    }
  }

  private static void Execute(string dsn, string sql)
  {
    using var conn = new NpgsqlConnection(dsn);
    conn.Open();
    using var cmd = new NpgsqlCommand(sql, conn);
    cmd.ExecuteNonQuery();
  }

  private static long QueryLong(string dsn, string sql)
  {
    using var conn = new NpgsqlConnection(dsn);
    conn.Open();
    using var cmd = new NpgsqlCommand(sql, conn);
    return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
  }

  private static string QueryString(string dsn, string sql)
  {
    using var conn = new NpgsqlConnection(dsn);
    conn.Open();
    using var cmd = new NpgsqlCommand(sql, conn);
    return cmd.ExecuteScalar()?.ToString() ?? "";
  }

  private static void CreateNodeSchema(string root, InstanceStatePlan node, int port, string storageRoot,
    (Guid StorageId, string RootPath)? secondStorage = null)
  {
    var cfg = ConnectionString(root, node, "cfg", port);
    Execute(cfg, $$"""
      CREATE TABLE schema_migrations (name text PRIMARY KEY);
      INSERT INTO schema_migrations VALUES ('0000_init.sql'), ('0025_node_config_apply.sql');
      CREATE TABLE node_config_state (
        id int PRIMARY KEY CHECK (id = 1), status text NOT NULL, detail text NOT NULL DEFAULT '',
        active_server_id text, active_generation bigint, active_sha256 text, applied_at timestamptz);
      INSERT INTO node_config_state VALUES (1, 'applied', '', '{{ServerId}}', 5,
        'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', now());
      CREATE TABLE node_config_copy (
        server_id text NOT NULL, generation bigint NOT NULL, authority_id text NOT NULL,
        membership_id text NOT NULL, schema_version int NOT NULL, length bigint NOT NULL,
        sha256 text NOT NULL, PRIMARY KEY (server_id, generation));
      INSERT INTO node_config_copy VALUES ('{{ServerId}}', 5, 'authority-1', 'membership-1', 1,
        512, 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa');
      CREATE TABLE node_config_consumer (
        consumer_id text PRIMARY KEY, generation bigint NOT NULL, error text NOT NULL DEFAULT '',
        updated_at timestamptz NOT NULL DEFAULT now());
      INSERT INTO node_config_consumer VALUES ('vmsfs', 5, '', now());
      CREATE TABLE device (id uuid PRIMARY KEY);
      INSERT INTO device VALUES ('aaaaaaaa-1111-0000-0000-000000000001'),
        ('aaaaaaaa-1111-0000-0000-000000000002');
      CREATE TABLE camera_setup (camera_id uuid PRIMARY KEY);
      INSERT INTO camera_setup VALUES ('{{CameraId}}'), ('aaaaaaaa-1111-0000-0000-000000000003'),
        ('aaaaaaaa-1111-0000-0000-000000000004');
      CREATE TABLE storage (
        storage_id uuid PRIMARY KEY, root_path text NOT NULL, reserved_bytes bigint NOT NULL DEFAULT 0,
        disabled boolean NOT NULL DEFAULT false, owner_server_id text NOT NULL DEFAULT '',
        local_storage_id uuid NOT NULL);
      INSERT INTO storage VALUES ('{{StorageId}}', '{{storageRoot.Replace("'", "''")}}', 1024, false,
        '{{ServerId}}', '{{LocalStorageId}}');
      CREATE TABLE node_write_admission (
        id integer PRIMARY KEY CHECK (id = 1),
        state text NOT NULL DEFAULT 'admitted' CHECK (state IN ('admitted', 'read_only')),
        detail text NOT NULL DEFAULT '', restore_attempt_id text NOT NULL DEFAULT '',
        bundle_owner_id text NOT NULL DEFAULT '', bundle_period_key text NOT NULL DEFAULT '',
        active_generation bigint NULL, active_sha256 text NOT NULL DEFAULT '',
        updated_at timestamptz NOT NULL DEFAULT now());
      INSERT INTO node_write_admission (id, state) VALUES (1, 'admitted');
      """);
    if (secondStorage is { } second)
    {
      Execute(cfg, $$"""
        INSERT INTO storage VALUES ('{{second.StorageId}}', '{{second.RootPath.Replace("'", "''")}}', 1024, false,
          '{{ServerId}}', '{{Guid.NewGuid()}}');
        """);
    }

    var fs = ConnectionString(root, node, "fs", port);
    Execute(fs, $$"""
      CREATE TABLE schema_migrations (name text PRIMARY KEY);
      INSERT INTO schema_migrations VALUES ('0000_init.sql'), ('0005_node_backup_journal.sql');
      CREATE TABLE node_backup_mark (
        owner text PRIMARY KEY, seq bigint NOT NULL DEFAULT 0, updated_at timestamptz NOT NULL DEFAULT now());
      INSERT INTO node_backup_mark VALUES ('vmsfs', 0, now());
      CREATE TABLE node_backup_journal (
        seq bigint PRIMARY KEY, table_name text NOT NULL, op text NOT NULL, row_data jsonb NOT NULL,
        at timestamptz NOT NULL DEFAULT now());
      CREATE TABLE clips (
        clip_uid uuid PRIMARY KEY, file_path text NOT NULL, camera_id uuid NOT NULL,
        stream_name text NOT NULL DEFAULT '', storage_id uuid, start_ts timestamptz NOT NULL,
        end_ts timestamptz, size_bytes bigint NOT NULL DEFAULT 0, retained boolean NOT NULL DEFAULT true,
        origin text NOT NULL DEFAULT 'live', assignment_revision bigint NOT NULL DEFAULT 1,
        frag_index text, roi_state text NOT NULL DEFAULT 'pending', roi_attempts int NOT NULL DEFAULT 0,
        roi_next_attempt_ts timestamptz, roi_coverage real);
      CREATE TABLE retention_events (
        event_uuid uuid PRIMARY KEY, event_id text NOT NULL, camera_id uuid NOT NULL,
        stream_name text, alarm_start_ts timestamptz NOT NULL, alarm_end_ts timestamptz NOT NULL,
        object_id text, trigger text, raise_alarm boolean NOT NULL DEFAULT true);
      CREATE TABLE source_outages (
        outage_uid uuid PRIMARY KEY, camera_id uuid NOT NULL, stream_name text NOT NULL DEFAULT '',
        started_ts timestamptz NOT NULL, ended_ts timestamptz, cause text NOT NULL,
        state text NOT NULL DEFAULT 'open', filled_ms bigint NOT NULL DEFAULT 0,
        attempts int NOT NULL DEFAULT 0, next_retry_ts timestamptz, message text NOT NULL DEFAULT '');
      CREATE TABLE edge_import_jobs (
        job_uid uuid PRIMARY KEY, camera_id uuid NOT NULL, stream_name text NOT NULL DEFAULT '',
        range_start_ts timestamptz NOT NULL, range_end_ts timestamptz NOT NULL, outage_uid uuid,
        state text NOT NULL DEFAULT 'queued', attempts int NOT NULL DEFAULT 0,
        message text NOT NULL DEFAULT '', lease_until timestamptz, media_job_id text NOT NULL DEFAULT '',
        updated_ts timestamptz NOT NULL DEFAULT now());
      INSERT INTO clips (clip_uid, file_path, camera_id, stream_name, storage_id, start_ts, end_ts, size_bytes)
      VALUES ('{{ExistingClip}}', 'camera-1/seg1.mp4', '{{CameraId}}', '', '{{StorageId}}',
          now() - interval '10 minutes', now() - interval '5 minutes', 12),
        ('{{MissingClip}}', 'camera-1/missing.mp4', '{{CameraId}}', '', '{{StorageId}}',
          now() - interval '20 minutes', now() - interval '15 minutes', 12);
      """);
    Execute(ConnectionString(root, node, "state", port), """
      CREATE TABLE schema_migrations (name text PRIMARY KEY);
      INSERT INTO schema_migrations VALUES ('0000_init.sql');
      CREATE TABLE marker (id int PRIMARY KEY);
      INSERT INTO marker VALUES (8);
      """);
    Execute(ConnectionString(root, node, "analytics", port), """
      CREATE TABLE schema_migrations (name text PRIMARY KEY);
      INSERT INTO schema_migrations VALUES ('0000_init.sql');
      CREATE TABLE marker (id int PRIMARY KEY);
      INSERT INTO marker VALUES (7);
      """);
  }

  private (Dictionary<string, string?> Env, Func<string, string?> Reader) BackupEnv(int port)
  {
    var env = new Dictionary<string, string?>
    {
      ["TAVMS_BACKUP_POSTGRES_HOST"] = "127.0.0.1",
      ["TAVMS_BACKUP_POSTGRES_PORT"] = port.ToString(),
    };
    return (env, name => env.GetValueOrDefault(name));
  }

  private static string StorageBase(string root, InstanceStatePlan node)
  {
    var relative = node.Paths["storage"].Replace('/', Path.DirectorySeparatorChar);
    return Path.IsPathFullyQualified(relative)
      ? Path.GetFullPath(relative)
      : Path.GetFullPath(Path.Combine(root, relative));
  }

  [BackupPostgresFact]
  public void Node_backup_coordinates_owner_marks_saves_journal_tail_and_restore_verifies_disks_and_admission()
  {
    BackupPostgresFactAttribute.RequireDsn();
    var (_, port, _, _) = Admin();
    var (_, Env) = BackupEnv(port);
    var srcRoot = Path.Combine(_work, "src-root");
    var dstRoot = Path.Combine(_work, "dst-root");
    var srcApply = InstallationApplier.Apply(
      ManifestReader.Parse(ManifestJson),
      new ApplyOptions(Path.Combine(_work, "src-registry"), srcRoot, "host-a",
        CheckHostPorts: false, Environment: _ => null));
    var dstApply = InstallationApplier.Apply(
      ManifestReader.Parse(ManifestJson),
      new ApplyOptions(Path.Combine(_work, "dst-registry"), dstRoot, "host-b",
        CheckHostPorts: false, Environment: _ => null));
    var srcNode = srcApply.Plan.Instances.Single(i => i.Role == "node");
    var dstNode = dstApply.Plan.Instances.Single(i => i.Role == "node");
    Assert.Equal(srcNode.Slot, dstNode.Slot);
    ProvisionWithProvisioner(srcApply, srcRoot, port);

    var storageRoot = Path.Combine(_work, "storage");
    Directory.CreateDirectory(storageRoot);
    var srcStorageBase = StorageBase(srcRoot, srcNode);
    Directory.CreateDirectory(srcStorageBase);
    Directory.CreateDirectory(Path.Combine(storageRoot, "camera-1"));
    File.WriteAllText(Path.Combine(storageRoot, "camera-1", "seg1.mp4"), "video-1");
    File.WriteAllText(Path.Combine(storageRoot, "camera-1", "seg2.mp4"), "video-2");
    File.WriteAllText(Path.Combine(srcStorageBase, NodeBackupTask.OutboxFileName), OutboxLine);
    CreateNodeSchema(srcRoot, srcNode, port, storageRoot);
    Directory.CreateDirectory(Path.Combine(srcRoot, "installations", InstallationId, "infrastructure", "config"));
    File.WriteAllText(
      Path.Combine(srcRoot, "installations", InstallationId, "infrastructure", "config", "local.env"),
      "LOCAL=1\n");

    var targetDir = Path.Combine(_work, "backups");
    NodeBackupTask.OnAfterDatabaseDump = dbKey =>
    {
      if (dbKey != "fs") return;
      // A clip committed after the ta_fs snapshot: its journal row is the tail the bundle must
      // carry so restore can replay it to the coordinated final mark.
      var fs = ConnectionString(srcRoot, srcNode, "fs", port);
      Execute(fs, $"""
        INSERT INTO clips (clip_uid, file_path, camera_id, stream_name, storage_id, start_ts, end_ts, size_bytes)
        VALUES ('{TailClip}', 'camera-1/seg2.mp4', '{CameraId}', '', '{StorageId}',
          now() - interval '2 minutes', now() - interval '1 minute', 12);
        UPDATE node_backup_mark SET seq = 1 WHERE owner = 'vmsfs';
        INSERT INTO node_backup_journal (seq, table_name, op, row_data)
        SELECT 1, 'clips', 'I', to_jsonb(c) FROM clips c WHERE c.clip_uid = '{TailClip}';
        """);
    };
    BackupCommandResult backup;
    try
    {
      backup = NodeBackupTask.Backup(srcRoot, InstallationId, targetDir, "p7-1", Env);
    }
    finally
    {
      NodeBackupTask.OnAfterDatabaseDump = null;
    }
    Assert.True(backup.Ok, backup.Error);
    Assert.True(File.Exists(backup.BundlePath));
    var backupBytesBeforeRetry = File.ReadAllBytes(backup.BundlePath);

    var recoveryKey = SecretAt(srcRoot, srcNode, NodeBackupTask.RecoveryKeySecret);
    var content = BackupBundle.Read(backup.BundlePath, Convert.FromBase64String(recoveryKey));
    Assert.Equal("node", content.Manifest.OwnerKind);
    Assert.Equal(ServerId, content.Manifest.OwnerId);
    Assert.Equal("", content.Manifest.SiteId);
    Assert.Equal(InstallationId, content.Manifest.InstallationId);
    Assert.True(content.Manifest.Consistency.Complete);
    Assert.True(content.Manifest.Consistency.OwnersCoordinated);
    Assert.False(content.Manifest.Consistency.BarrierConfirmed);
    var cfgMark = Assert.Single(content.Manifest.Consistency.OwnerMarks, m => m.Owner == "vmscfg");
    Assert.Equal("snapshot", cfgMark.Kind);
    Assert.Equal(cfgMark.SnapshotMark, cfgMark.FinalMark);
    var fsMark = Assert.Single(content.Manifest.Consistency.OwnerMarks, m => m.Owner == "vmsfs");
    Assert.Equal("journal", fsMark.Kind);
    Assert.Equal("0", fsMark.SnapshotMark);
    Assert.Equal("1", fsMark.FinalMark);
    var volumesMark = Assert.Single(content.Manifest.Consistency.OwnerMarks, m => m.Owner == "volumes");
    Assert.Equal("snapshot", volumesMark.Kind);
    Assert.Contains(content.Manifest.Consistency.OwnerMarks, m => m.Owner == "state" && m.Kind == "replaceable");
    Assert.Contains(content.Manifest.Parts, p => p.Name == "db/fs.sql" && p.Kind == "database");
    Assert.Contains(content.Manifest.Parts, p => p.Name == "db/cfg.sql" && p.Kind == "database");
    Assert.Contains(content.Manifest.Parts, p => p.Name == "metadata/node-copy.json");
    Assert.Contains(content.Manifest.Parts, p => p.Name == "metadata/volumes.json");
    Assert.Contains(content.Manifest.Parts, p => p.Name == NodeBackupTask.FsTailPartName);
    Assert.Contains(content.Manifest.Parts, p => p.Name == NodeBackupTask.FsOutboxPartName);
    Assert.Contains(content.Manifest.Parts, p => p.Kind == "secret" && p.Name.Contains("db-cfg.password"));
    Assert.DoesNotContain(content.Manifest.Parts, p => p.Name.EndsWith("backup-recovery.key", StringComparison.Ordinal));
    Assert.Contains(content.Manifest.Parts, p => p.Name.EndsWith("local.env", StringComparison.Ordinal));
    Assert.Contains("camera-1/seg2.mp4", Encoding.UTF8.GetString(content.Parts[NodeBackupTask.FsTailPartName]));
    var copyJson = JsonDocument.Parse(content.Parts["metadata/node-copy.json"]);
    Assert.Equal(5, copyJson.RootElement.GetProperty("activeGeneration").GetInt64());
    Assert.Equal(1, copyJson.RootElement.GetProperty("copyCount").GetInt32());
    using (var volumesJson = JsonDocument.Parse(content.Parts["metadata/volumes.json"]))
    {
      Assert.Equal(StorageId.ToString(),
        volumesJson.RootElement.GetProperty("storages")[0].GetProperty("storageId").GetString());
    }

    // A retry of the same period finds and verifies the published bundle without rewriting it.
    var retry = NodeBackupTask.Backup(srcRoot, InstallationId, targetDir, "p7-1", Env);
    Assert.True(retry.Ok, retry.Error);
    Assert.Equal(backup.BundlePath, retry.BundlePath);
    Assert.Equal(backupBytesBeforeRetry, File.ReadAllBytes(backup.BundlePath));

    // A configuration change during the export aborts the backup (no fake pause, recording is
    // never touched) and writes no bundle for that period.
    NodeBackupTask.OnAfterDatabaseDump = dbKey =>
    {
      if (dbKey != "cfg") return;
      Execute(ConnectionString(srcRoot, srcNode, "cfg", port),
        "UPDATE node_config_state SET active_generation = 6;");
    };
    BackupCommandResult aborted;
    try
    {
      aborted = NodeBackupTask.Backup(srcRoot, InstallationId, targetDir, "p7-2", Env);
    }
    finally
    {
      NodeBackupTask.OnAfterDatabaseDump = null;
    }
    Assert.False(aborted.Ok);
    Assert.Contains("could not be coordinated", aborted.Error);
    Assert.False(File.Exists(Path.Combine(targetDir, NodeBackupTask.PublishedBundleName(ServerId, "p7-2"))));
    Execute(ConnectionString(srcRoot, srcNode, "cfg", port),
      "UPDATE node_config_state SET active_generation = 5;");

    // The clean target has the same installation identity and a freshly provisioned database set.
    var srcKeyFile = Path.Combine(_work, "src-recovery.key");
    File.WriteAllText(srcKeyFile, recoveryKey + "\n");
    DropDatabases();
    ProvisionWithProvisioner(dstApply, dstRoot, port);

    // Wrong key and a truncated bundle fail before touching the target and are journaled.
    var wrongKeyFile = Path.Combine(_work, "wrong.key");
    File.WriteAllText(wrongKeyFile,
      Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) + "\n");
    var wrong = NodeBackupTask.Restore(dstRoot, backup.BundlePath, wrongKeyFile, InstallationId, Env);
    Assert.False(wrong.Ok);
    Assert.Contains("recovery key or corrupted", wrong.Error);
    var truncatedPath = Path.Combine(_work, "truncated.tvmb");
    File.WriteAllBytes(truncatedPath, File.ReadAllBytes(backup.BundlePath)[..16]);
    var truncated = NodeBackupTask.Restore(dstRoot, truncatedPath, srcKeyFile, InstallationId, Env);
    Assert.False(truncated.Ok);
    Assert.Contains("truncated", truncated.Error);

    var restoreJournal = Path.Combine(dstRoot, "installations", InstallationId, "restore-journal.json");
    var restore = NodeBackupTask.Restore(dstRoot, backup.BundlePath, srcKeyFile, InstallationId, Env);
    Assert.True(restore.Ok, restore.Error);
    Assert.True(restore.Verified);
    Assert.Equal(ServerId, restore.SiteId);
    Assert.Contains(restore.MissingFiles, f => f.Contains("camera-1/missing.mp4"));
    Assert.False(File.Exists(Path.Combine(dstRoot, "installations", InstallationId, "restore.pending")));
    // A second restore of the same bundle sees a non-empty target and is refused.
    var again = NodeBackupTask.Restore(dstRoot, backup.BundlePath, srcKeyFile, InstallationId, Env);
    Assert.False(again.Ok);
    Assert.Contains("not empty", again.Error);

    var journal = JsonDocument.Parse(File.ReadAllText(Path.Combine(dstRoot, "installations", InstallationId, "restore-journal.json")));
    var entries = journal.RootElement.GetProperty("entries").EnumerateArray().ToList();
    var success = entries.First(e => e.GetProperty("success").GetBoolean());
    Assert.Equal("verified", success.GetProperty("phase").GetString());
    Assert.Equal(ServerId, success.GetProperty("ownerId").GetString());
    Assert.Contains(success.GetProperty("missingFiles").EnumerateArray().Select(e => e.GetString()!),
      f => f.Contains("camera-1/missing.mp4"));
    Assert.Equal("released", success.GetProperty("files").GetProperty("restore-gate").GetString());
    Assert.Equal("read_only", success.GetProperty("files").GetProperty("write-admission").GetString());

    var dstFs = ConnectionString(dstRoot, dstNode, "fs", port);
    Assert.Equal(3L, QueryLong(dstFs, "SELECT count(*) FROM clips;"));
    Assert.Equal(1L, QueryLong(dstFs, "SELECT coalesce(max(seq), 0) FROM node_backup_journal;"));
    Assert.Equal(1L, QueryLong(dstFs, "SELECT seq FROM node_backup_mark WHERE owner = 'vmsfs';"));
    Assert.Equal(1L, QueryLong(dstFs,
      $"SELECT count(*) FROM clips WHERE clip_uid = '{TailClip}';"));
    var dstStorageBase = StorageBase(dstRoot, dstNode);
    Assert.True(File.Exists(Path.Combine(dstStorageBase, NodeBackupTask.OutboxFileName)));
    Assert.Equal(OutboxLine, File.ReadAllText(Path.Combine(dstStorageBase, NodeBackupTask.OutboxFileName)));

    // Restore.pending is gone, but write admission is a separate decision: the restored Node
    // stays read-only until the operator confirms isolation and assignment freshness.
    var admission = NodeBackupTask.ReadWriteAdmission(dstRoot, InstallationId);
    Assert.NotNull(admission);
    Assert.Equal("read_only", admission!.State);
    var dstCfg = ConnectionString(dstRoot, dstNode, "cfg", port);
    Assert.Equal("read_only", QueryString(dstCfg,
      "SELECT state FROM node_write_admission WHERE id = 1;"));
    var refused = NodeBackupTask.AdmitRestore(dstRoot, InstallationId, confirmIsolation: true, confirmAssignments: false);
    Assert.False(refused.Ok);
    Assert.Equal("read_only", NodeBackupTask.ReadWriteAdmission(dstRoot, InstallationId)!.State);
    var admitted = NodeBackupTask.AdmitRestore(
      dstRoot, InstallationId, confirmIsolation: true, confirmAssignments: true, Env);
    Assert.True(admitted.Ok, admitted.Error);
    Assert.Equal("admitted", NodeBackupTask.ReadWriteAdmission(dstRoot, InstallationId)!.State);
    Assert.Equal("admitted", QueryString(dstCfg, "SELECT state FROM node_write_admission WHERE id = 1;"));
    Assert.True(File.Exists(restoreJournal));
  }

  [BackupPostgresFact]
  public void Node_backup_captures_ingest_tail_before_final_fs_mark_and_restores_one_clip()
  {
    BackupPostgresFactAttribute.RequireDsn();
    var (_, port, _, _) = Admin();
    var (_, Env) = BackupEnv(port);
    var srcRoot = Path.Combine(_work, "race-src-root");
    var dstRoot = Path.Combine(_work, "race-dst-root");
    var srcApply = InstallationApplier.Apply(
      ManifestReader.Parse(ManifestJson),
      new ApplyOptions(Path.Combine(_work, "race-src-registry"), srcRoot, "host-race-a",
        CheckHostPorts: false, Environment: _ => null));
    var dstApply = InstallationApplier.Apply(
      ManifestReader.Parse(ManifestJson),
      new ApplyOptions(Path.Combine(_work, "race-dst-registry"), dstRoot, "host-race-b",
        CheckHostPorts: false, Environment: _ => null));
    var srcNode = srcApply.Plan.Instances.Single(i => i.Role == "node");
    var dstNode = dstApply.Plan.Instances.Single(i => i.Role == "node");
    ProvisionWithProvisioner(srcApply, srcRoot, port);

    var srcStorageBase = StorageBase(srcRoot, srcNode);
    var volumeA = Path.Combine(srcStorageBase, "volume-a");
    var volumeB = Path.Combine(srcStorageBase, "volume-b");
    Directory.CreateDirectory(Path.Combine(volumeA, "camera-1"));
    Directory.CreateDirectory(volumeB);
    File.WriteAllText(Path.Combine(volumeA, RaceClipPath), "race-video");
    File.WriteAllText(Path.Combine(volumeA, "camera-1", "seg1.mp4"), "video-1");
    var raceUid = Guid.NewGuid();
    var raceOutboxLine =
      "{\"clip\":{\"file_path\":\"" + RaceClipPath + "\",\"camera_id\":\"" + CameraId +
      "\",\"storage_id\":\"" + StorageId + "\",\"start_ts\":\"2026-12-31T10:00:00Z\"," +
      "\"end_ts\":\"2026-12-31T10:01:00Z\",\"size_bytes\":\"" + RaceSize +
      "\",\"assignment_revision\":\"" + RaceRevision + "\"}}\n";
    const string permanentLine = "{\"reason\":\"test\",\"request\":{\"clip\":{}}}\n";
    var srcOutbox = Path.Combine(srcStorageBase, NodeBackupTask.OutboxFileName);
    File.WriteAllText(srcOutbox, raceOutboxLine);
    File.WriteAllText(Path.Combine(srcStorageBase, NodeBackupTask.PermanentFailuresFileName), permanentLine);
    CreateNodeSchema(srcRoot, srcNode, port, volumeA, (SecondStorageId, volumeB));
    Directory.CreateDirectory(Path.Combine(srcRoot, "installations", InstallationId, "infrastructure", "config"));
    File.WriteAllText(
      Path.Combine(srcRoot, "installations", InstallationId, "infrastructure", "config", "local.env"),
      "LOCAL=1\n");

    using var boundaryReached = new ManualResetEventSlim(false);
    using var ackDone = new ManualResetEventSlim(false);
    var hookFired = 0;
    NodeBackupTask.OnAfterIngestTailsCaptured = () =>
    {
      if (Interlocked.Exchange(ref hookFired, 1) != 0) return;
      boundaryReached.Set();
      if (!ackDone.Wait(TimeSpan.FromSeconds(15)))
        throw new InvalidOperationException("the test did not acknowledge the queued clip at the tail boundary");
    };
    var targetDir = Path.Combine(_work, "race-backups");
    var backupTask = Task.Run(() =>
      NodeBackupTask.Backup(srcRoot, InstallationId, targetDir, "p7-race", Env));
    BackupCommandResult backup;
    try
    {
      Assert.True(boundaryReached.Wait(TimeSpan.FromSeconds(15)),
        "backup did not reach the ingest tail boundary");
      // The outbox copy is already taken. VmsFs now accepts the queued close and video_srv
      // removes its record from the live outbox before the final VmsFs mark is read.
      var srcFs = ConnectionString(srcRoot, srcNode, "fs", port);
      Execute(srcFs, $"""
        INSERT INTO clips (clip_uid, file_path, camera_id, stream_name, storage_id, start_ts, end_ts,
                           size_bytes, assignment_revision)
        VALUES ('{raceUid}', '{RaceClipPath}', '{CameraId}', '', '{StorageId}',
          now() - interval '2 minutes', now() - interval '1 minute', {RaceSize}, {RaceRevision});
        UPDATE node_backup_mark SET seq = 1 WHERE owner = 'vmsfs';
        INSERT INTO node_backup_journal (seq, table_name, op, row_data)
        SELECT 1, 'clips', 'I', to_jsonb(c) FROM clips c WHERE c.clip_uid = '{raceUid}';
        """);
      File.Delete(srcOutbox);
      ackDone.Set();
      backup = backupTask.GetAwaiter().GetResult();
    }
    finally
    {
      NodeBackupTask.OnAfterIngestTailsCaptured = null;
      ackDone.Set();
      if (!backupTask.IsCompleted)
      {
        try { backupTask.Wait(TimeSpan.FromSeconds(15)); } catch (Exception) { }
      }
    }
    Assert.True(backup.Ok, backup.Error);

    var recoveryKey = SecretAt(srcRoot, srcNode, NodeBackupTask.RecoveryKeySecret);
    var content = BackupBundle.Read(backup.BundlePath, Convert.FromBase64String(recoveryKey));
    Assert.Contains(content.Manifest.Parts, p => p.Name == NodeBackupTask.FsOutboxPartName);
    Assert.Contains(content.Manifest.Parts, p => p.Name == NodeBackupTask.FsPermanentFailuresPartName);
    Assert.Equal(raceOutboxLine, Encoding.UTF8.GetString(content.Parts[NodeBackupTask.FsOutboxPartName]));
    Assert.Equal(permanentLine, Encoding.UTF8.GetString(content.Parts[NodeBackupTask.FsPermanentFailuresPartName]));
    var fsTail = Encoding.UTF8.GetString(content.Parts[NodeBackupTask.FsTailPartName]);
    Assert.Contains(raceUid.ToString(), fsTail);
    Assert.Contains(RaceClipPath, fsTail);
    using (var volumesJson = JsonDocument.Parse(content.Parts["metadata/volumes.json"]))
    {
      Assert.Equal(srcStorageBase, volumesJson.RootElement.GetProperty("storageBasePath").GetString());
      Assert.Equal(NodeBackupTask.FsOutboxPartName,
        volumesJson.RootElement.GetProperty("outboxPart").GetString());
      Assert.Equal(NodeBackupTask.FsPermanentFailuresPartName,
        volumesJson.RootElement.GetProperty("permanentFailuresPart").GetString());
    }

    var srcKeyFile = Path.Combine(_work, "race-recovery.key");
    File.WriteAllText(srcKeyFile, recoveryKey + "\n");
    DropDatabases();
    ProvisionWithProvisioner(dstApply, dstRoot, port);
    var dstStorageBase = StorageBase(dstRoot, dstNode);
    Assert.True(Directory.Exists(dstStorageBase));

    var restore = NodeBackupTask.Restore(dstRoot, backup.BundlePath, srcKeyFile, InstallationId, Env);
    Assert.True(restore.Ok, restore.Error);
    Assert.True(restore.Verified);

    var dstFs = ConnectionString(dstRoot, dstNode, "fs", port);
    Assert.Equal(1L, QueryLong(dstFs,
      $"SELECT count(*) FROM clips WHERE file_path = '{RaceClipPath}';"));
    Assert.Equal(raceUid.ToString(), QueryString(dstFs,
      $"SELECT clip_uid::text FROM clips WHERE file_path = '{RaceClipPath}';"));
    Assert.Equal((long)RaceRevision, QueryLong(dstFs,
      $"SELECT assignment_revision FROM clips WHERE file_path = '{RaceClipPath}';"));
    Assert.Equal(1L, QueryLong(dstFs,
      $"SELECT count(*) FROM clips WHERE file_path = '{RaceClipPath}' AND end_ts IS NOT NULL;"));
    Assert.Equal(raceOutboxLine,
      File.ReadAllText(Path.Combine(dstStorageBase, NodeBackupTask.OutboxFileName)));
    Assert.Equal(permanentLine,
      File.ReadAllText(Path.Combine(dstStorageBase, NodeBackupTask.PermanentFailuresFileName)));
  }

  private static (int ExitCode, string Stdout, string Stderr) RunCli(params string[] arguments)
  {
    var dll = Path.Combine(AppContext.BaseDirectory, "ta-install.dll");
    Assert.True(File.Exists(dll), $"ta-install.dll is missing next to the tests: {dll}");
    var psi = new System.Diagnostics.ProcessStartInfo
    {
      FileName = "dotnet",
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    psi.ArgumentList.Add(dll);
    foreach (var arg in arguments) psi.ArgumentList.Add(arg);
    psi.Environment.Remove("TAVMS_BACKUP_RECOVERY_KEY_FILE");
    psi.Environment.Remove("TAVMS_BACKUP_PRIVATE_TMP");
    psi.Environment.Remove("TAVMS_BACKUP_POSTGRES_HOST");
    psi.Environment.Remove("TAVMS_BACKUP_POSTGRES_PORT");
    using var process = System.Diagnostics.Process.Start(psi)
      ?? throw new InvalidOperationException("could not start ta-install CLI");
    var stdout = process.StandardOutput.ReadToEnd();
    var stderr = process.StandardError.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, stdout, stderr);
  }

  [Fact]
  public void Cli_verify_target_detects_a_node_and_restore_admit_requires_both_confirmations()
  {
    var root = Path.Combine(_work, "cli-root");
    InstallationApplier.Apply(
      ManifestReader.Parse(ManifestJson),
      new ApplyOptions(Path.Combine(_work, "cli-registry"), root, "host-cli",
        CheckHostPorts: false, Environment: _ => null));
    var target = Path.Combine(_work, "cli-target");
    var verify = RunCli("verify-target", "--root", root, "--installation", InstallationId, "--target", target);
    Assert.Equal(0, verify.ExitCode);
    Assert.Contains("\"ok\":true", verify.Stdout);
    var verifyExplicit = RunCli("verify-target", "--root", root, "--installation", InstallationId,
      "--target", target, "--role", "node");
    Assert.Equal(0, verifyExplicit.ExitCode);

    var noAdmission = RunCli("restore-admit", "--root", root, "--installation", InstallationId,
      "--confirm-isolation", "--confirm-assignments");
    Assert.Equal(1, noAdmission.ExitCode);
    Assert.Contains("no restored Node write admission", noAdmission.Stdout);

    var admissionPath = NodeBackupTask.WriteAdmissionPath(root, InstallationId);
    Directory.CreateDirectory(Path.GetDirectoryName(admissionPath)!);
    File.WriteAllText(admissionPath, "{\"state\":\"read_only\",\"serverId\":\"vms\"}");
    var oneFlag = RunCli("restore-admit", "--root", root, "--installation", InstallationId, "--confirm-isolation");
    Assert.Equal(1, oneFlag.ExitCode);
    Assert.Contains("\"state\":\"read_only\"", oneFlag.Stdout);
  }

  [BackupPostgresFact]
  public void Node_backup_aborts_when_a_storage_volume_is_missing()
  {
    BackupPostgresFactAttribute.RequireDsn();
    var (_, port, _, _) = Admin();
    var (_, Env) = BackupEnv(port);
    var root = Path.Combine(_work, "missing-root");
    var applied = InstallationApplier.Apply(
      ManifestReader.Parse(ManifestJson),
      new ApplyOptions(Path.Combine(_work, "missing-registry"), root, "host-m",
        CheckHostPorts: false, Environment: _ => null));
    var node = applied.Plan.Instances.Single(i => i.Role == "node");
    ProvisionWithProvisioner(applied, root, port);
    var missingRoot = Path.Combine(_work, "unmounted-volume");
    CreateNodeSchema(root, node, port, missingRoot);

    var result = NodeBackupTask.Backup(root, InstallationId, Path.Combine(_work, "missing-backups"), "p7-1", Env);
    Assert.False(result.Ok);
    Assert.Contains("unavailable", result.Error);
  }
}
