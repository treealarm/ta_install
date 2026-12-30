using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using TaVms.Install;

namespace TaVmsHost.Tests;

/// <summary>
/// Live export/restore against a real PostgreSQL. Needs TAVMS_BACKUP_TEST_ADMIN_DSN pointing at an
/// administrative connection to a scratch server (database postgres); skipped otherwise.
/// </summary>
[Collection("BackupStaticHooks")]
public sealed class SiteBackupTaskTests : IDisposable
{
  private const string AdminDsnVariable = "TAVMS_BACKUP_TEST_ADMIN_DSN";
  private const string BarrierAttempt = "44444444-4444-4444-4444-444444444444";
  private const string BundleVersion = "1";
  private static BackupBarrierProof Barrier() => new(BarrierAttempt, 1);
  private static readonly string? AdminDsn = Environment.GetEnvironmentVariable(AdminDsnVariable);
  private readonly string _work = Directory.CreateTempSubdirectory("tavms-site-backup").FullName;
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

  private static string SecretAt(string root, InstanceStatePlan site, string key)
  {
    var path = site.SecretRefs[key];
    return new SecretStore(root).ReadSecret(path);
  }

  private static string ConnectionString(string root, InstanceStatePlan site, string dbKey, int port)
  {
    var password = SecretAt(root, site, $"POSTGRES_{dbKey.ToUpperInvariant()}_PASSWORD");
    return new NpgsqlConnectionStringBuilder
    {
      Host = "127.0.0.1",
      Port = port,
      Database = site.Databases[dbKey],
      Username = site.DatabaseRoles[dbKey],
      Password = password,
      Pooling = false,
    }.ConnectionString;
  }

  // The standard administrative provisioner prepares both the source and the clean target:
  // unprivileged roles, their databases and the extensions their migrations expect (PostGIS in
  // the map database, pgcrypto/pg_trgm in cfg, pgvector in analytics).
  private void ProvisionWithProvisioner(ApplyResult applied, string root, int port)
  {
    var (host, _, user, password) = Admin();
    var site = applied.Plan.Instances.Single(i => i.Role == "site");
    using (var admin = AdminConnection())
    {
      foreach (var name in site.Databases.Values)
      {
        using var dropDb = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE);", admin);
        dropDb.ExecuteNonQuery();
      }
      foreach (var role in site.DatabaseRoles.Values)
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
    foreach (var name in site.Databases.Values) if (!_databases.Contains(name)) _databases.Add(name);
    foreach (var role in site.DatabaseRoles.Values) if (!_roles.Contains(role)) _roles.Add(role);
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

  private static string QueryString(string dsn, string sql)
  {
    using var conn = new NpgsqlConnection(dsn);
    conn.Open();
    using var cmd = new NpgsqlCommand(sql, conn);
    return cmd.ExecuteScalar()?.ToString() ?? "";
  }

  private static long QueryLong(string dsn, string sql) => long.Parse(QueryString(dsn, sql));

  private sealed record CliRun(int ExitCode, string Stdout, string Stderr);

  private static CliRun RunCli(params string[] arguments)
  {
    var dll = Path.Combine(AppContext.BaseDirectory, "ta-install.dll");
    Assert.True(File.Exists(dll), $"ta-install.dll is missing next to the tests: {dll}");
    var psi = new ProcessStartInfo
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
    foreach (var (key, value) in ExtraCliEnv)
      psi.Environment[key] = value;
    using var process = Process.Start(psi) ?? throw new InvalidOperationException("could not start the ta-install CLI");
    var stdout = process.StandardOutput.ReadToEnd();
    var stderr = process.StandardError.ReadToEnd();
    process.WaitForExit();
    return new CliRun(process.ExitCode, stdout, stderr);
  }

  private static readonly Dictionary<string, string> ExtraCliEnv = new(StringComparer.Ordinal);

  private static JsonElement ReadSingleJsonLine(CliRun run)
  {
    var lines = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    Assert.True(lines.Length == 1, $"expected one JSON line, got {lines.Length}: {run.Stdout}");
    Assert.DoesNotContain("Unhandled exception", run.Stderr);
    Assert.DoesNotContain("NullReferenceException", run.Stderr);
    using var document = JsonDocument.Parse(lines[0]);
    return document.RootElement.Clone();
  }

  [Fact]
  public void Verify_target_checks_the_manifest_recovery_key_and_target_with_the_tasks_own_paths()
  {
    var root = Path.Combine(_work, "verify-root");
    var registry = Path.Combine(_work, "verify-registry");
    InstallationApplier.Apply(
      ManifestReader.Parse("""{ "formatVersion": 1, "installationId": "verify-site", "profile": "site" }"""),
      new ApplyOptions(registry, root, "host-v", CheckHostPorts: false, Environment: _ => null));

    var target = Path.Combine(_work, "verify-target");
    var ok = SiteBackupTask.VerifyTarget(root, "verify-site", target, _ => null);
    Assert.True(ok.Ok, ok.Error);
    Assert.True(Directory.Exists(target));
    Assert.Empty(Directory.GetFiles(target));

    Assert.False(SiteBackupTask.VerifyTarget(root, "verify-site", "relative/target", _ => null).Ok);
    var file = Path.Combine(_work, "not-a-dir");
    File.WriteAllText(file, "x");
    var fileCheck = SiteBackupTask.VerifyTarget(root, "verify-site", file, _ => null);
    Assert.False(fileCheck.Ok);
    Assert.Contains("file", fileCheck.Error);
    var missing = SiteBackupTask.VerifyTarget(root, "missing-site", target, _ => null);
    Assert.False(missing.Ok);
    Assert.Contains("manifest", missing.Error);
  }

  [Fact]
  public void Verify_target_refuses_a_target_without_enough_free_space()
  {
    var root = Path.Combine(_work, "space-root");
    var registry = Path.Combine(_work, "space-registry");
    InstallationApplier.Apply(
      ManifestReader.Parse("""{ "formatVersion": 1, "installationId": "space-site", "profile": "site" }"""),
      new ApplyOptions(registry, root, "host-space", CheckHostPorts: false, Environment: _ => null));
    var target = Path.Combine(_work, "space-target");
    SiteBackupTask.AvailableFreeBytesOverride = _ => 1024;
    try
    {
      var refused = SiteBackupTask.VerifyTarget(root, "space-site", target, _ => null);
      Assert.False(refused.Ok);
      Assert.Contains("free space", refused.Error);
      Assert.False(Directory.Exists(target));
    }
    finally
    {
      SiteBackupTask.AvailableFreeBytesOverride = null;
    }
    var ok = SiteBackupTask.VerifyTarget(root, "space-site", target, _ => null);
    Assert.True(ok.Ok, ok.Error);
    Assert.True(Directory.Exists(target));
    Assert.Empty(Directory.GetFiles(target));
  }

  [Fact]
  public void Cli_verify_target_and_backup_return_one_json_line_with_clear_errors_without_an_env_delegate()
  {
    var root = Path.Combine(_work, "cli-root");
    var registry = Path.Combine(_work, "cli-registry");
    var applied = InstallationApplier.Apply(
      ManifestReader.Parse("""{ "formatVersion": 1, "installationId": "cli-site", "profile": "site" }"""),
      new ApplyOptions(registry, root, "host-cli", CheckHostPorts: false, Environment: _ => null));
    var site = applied.Plan.Instances.Single();
    var target = Path.Combine(_work, "cli-target");

    // A normal verify-target run resolves the recovery key from the manifest without any
    // injected environment reader and answers with exactly one JSON line.
    var okRun = RunCli("verify-target", "--root", root, "--installation", "cli-site", "--target", target);
    Assert.Equal(0, okRun.ExitCode);
    var ok = ReadSingleJsonLine(okRun);
    Assert.True(ok.GetProperty("ok").GetBoolean(), ok.ToString());

    // The task's private /tmp is never a persistent backup destination.
    ExtraCliEnv["TAVMS_BACKUP_PRIVATE_TMP"] = "1";
    try
    {
      var tmpTarget = Path.Combine(Path.GetTempPath(), $"tavms-private-tmp-{Guid.NewGuid():N}");
      var rejected = RunCli("verify-target", "--root", root, "--installation", "cli-site", "--target", tmpTarget);
      Assert.Equal(1, rejected.ExitCode);
      var rejectedJson = ReadSingleJsonLine(rejected);
      Assert.False(rejectedJson.GetProperty("ok").GetBoolean());
      Assert.Contains("temporary directory", rejectedJson.GetProperty("error").GetString());
      Assert.False(Directory.Exists(tmpTarget));
    }
    finally
    {
      ExtraCliEnv.Remove("TAVMS_BACKUP_PRIVATE_TMP");
    }

    // A missing recovery key is a clear JSON error from both commands, never an exception.
    var keyPath = new SecretStore(root).Resolve(site.SecretRefs[SiteBackupTask.RecoveryKeySecret]);
    var keyBackup = keyPath + ".bak";
    File.Move(keyPath, keyBackup);
    try
    {
      foreach (var command in new[]
      {
        new[] { "verify-target", "--root", root, "--installation", "cli-site", "--target", target },
        new[] { "backup", "--root", root, "--installation", "cli-site", "--target", target, "--period", "cli-1",
          "--attempt", BarrierAttempt, "--barrier-version", BundleVersion },
      })
      {
        var missing = RunCli(command);
        Assert.Equal(1, missing.ExitCode);
        var json = ReadSingleJsonLine(missing);
        Assert.False(json.GetProperty("ok").GetBoolean());
        Assert.Contains("recovery key", json.GetProperty("error").GetString());
      }
    }
    finally
    {
      File.Move(keyBackup, keyPath);
    }
  }

  [BackupPostgresFact]
  public void Site_backup_exports_an_encrypted_bundle_and_restore_verifies_tree_rights_realm_and_site_id()
  {
    BackupPostgresFactAttribute.RequireDsn();
    var (_, port, _, _) = Admin();
    var env = new Dictionary<string, string?>
    {
      ["TAVMS_BACKUP_POSTGRES_HOST"] = "127.0.0.1",
      ["TAVMS_BACKUP_POSTGRES_PORT"] = port.ToString(),
    };
    string? Env(string name) => env.GetValueOrDefault(name);

    var srcRoot = Path.Combine(_work, "src-root");
    var srcRegistry = Path.Combine(_work, "src-registry");
    var dstRoot = Path.Combine(_work, "dst-root");
    var dstRegistry = Path.Combine(_work, "dst-registry");
    var srcApply = InstallationApplier.Apply(
      ManifestReader.Parse("""{ "formatVersion": 1, "installationId": "src-site", "profile": "site" }"""),
      new ApplyOptions(srcRegistry, srcRoot, "host-a", CheckHostPorts: false, Environment: _ => null));
    var srcSite = srcApply.Plan.Instances.Single();
    ProvisionWithProvisioner(srcApply, srcRoot, port);

    // A clean stand restores the same Site identity: same installation/slot names and realm,
    // with its own freshly generated credentials under a separate root.
    var dstApply = InstallationApplier.Apply(
      ManifestReader.Parse("""{ "formatVersion": 1, "installationId": "src-site", "profile": "site" }"""),
      new ApplyOptions(dstRegistry, dstRoot, "host-b", CheckHostPorts: false, Environment: _ => null));
    var dstSite = dstApply.Plan.Instances.Single();
    Assert.Equal(srcSite.Slot, dstSite.Slot);

    const string SiteId = "22222222-2222-2222-2222-222222222222";
    const string ObjectRoot = "aaaaaaaa-0000-0000-0000-000000000001";
    const string ObjectChild = "aaaaaaaa-0000-0000-0000-000000000002";
    const string RealmName = "tavms-ta1";
    var cfgDsn = ConnectionString(srcRoot, srcSite, "cfg", port);
    Execute(cfgDsn, $"""
      CREATE TABLE schema_migrations (name text PRIMARY KEY);
      INSERT INTO schema_migrations VALUES ('0000_init.sql'), ('0014_site_backup_and_maintenance.sql');
      CREATE TABLE deployment (id int PRIMARY KEY, enrollment_open boolean NOT NULL DEFAULT true, site_id uuid NOT NULL, pairs_imported boolean NOT NULL DEFAULT false);
      INSERT INTO deployment VALUES (1, true, '{SiteId}', false);
      CREATE TABLE backup_settings (
        id int PRIMARY KEY CHECK (id = 1), enabled boolean NOT NULL DEFAULT false,
        period_days integer NOT NULL DEFAULT 7, target_path text NOT NULL DEFAULT '',
        target_verified_at timestamptz, updated_at timestamptz NOT NULL DEFAULT now(),
        executor_state text NOT NULL DEFAULT 'unknown', executor_detail text NOT NULL DEFAULT '',
        executor_checked_at timestamptz, target_state text NOT NULL DEFAULT 'not_configured',
        target_detail text NOT NULL DEFAULT '', target_checked_at timestamptz,
        verified_path text NOT NULL DEFAULT '');
      INSERT INTO backup_settings (id, enabled, period_days, target_path, target_verified_at,
        executor_state, target_state, verified_path)
      VALUES (1, true, 1, '/source/backups', now(), 'ready', 'verified', '/source/backups');
      CREATE TABLE backup_runs (
        period_key text PRIMARY KEY, state text NOT NULL, started_at timestamptz NOT NULL DEFAULT now(),
        finished_at timestamptz, bundle_path text NOT NULL DEFAULT '', error text NOT NULL DEFAULT '',
        attempt_id uuid NOT NULL, barrier_confirmed boolean NOT NULL DEFAULT false);
      INSERT INTO backup_runs (period_key, state, attempt_id, barrier_confirmed)
      VALUES ('p7-42', 'running', '33333333-3333-3333-3333-333333333333', true);
      CREATE TABLE maintenance_state (
        id int PRIMARY KEY CHECK (id = 1), active boolean NOT NULL DEFAULT false, token uuid,
        reason text NOT NULL DEFAULT '', started_at timestamptz, expires_at timestamptz,
        version bigint NOT NULL DEFAULT 0, attempt_id uuid, phase text NOT NULL DEFAULT 'released',
        confirmed_at timestamptz, confirmation_lost_at timestamptz);
      INSERT INTO maintenance_state (id, active, token, reason, started_at, expires_at, version,
        attempt_id, phase, confirmed_at)
      VALUES (1, true, '44444444-4444-4444-4444-444444444444', 'site backup p7-42', now(),
        now() + interval '5 minutes', 4, '33333333-3333-3333-3333-333333333333', 'active', now());
      CREATE TABLE media_server_node (server_id text PRIMARY KEY, active boolean NOT NULL DEFAULT true);
      INSERT INTO media_server_node VALUES ('imported-node', false);
      CREATE TABLE device (id uuid PRIMARY KEY);
      INSERT INTO device VALUES ('{ObjectRoot}');
      CREATE TABLE camera_setup (camera_id uuid PRIMARY KEY);
      INSERT INTO camera_setup VALUES ('{ObjectRoot}');
      CREATE TABLE media_mtx_server (id uuid PRIMARY KEY);
      """);
    Execute(ConnectionString(srcRoot, srcSite, "map", port), $"""
      CREATE TABLE schema_migrations (name text PRIMARY KEY);
      CREATE TABLE objects (id uuid PRIMARY KEY, parent_id uuid, owner_id uuid, name text NOT NULL);
      INSERT INTO objects VALUES ('{ObjectRoot}', NULL, NULL, 'Building'), ('{ObjectChild}', '{ObjectRoot}', '{ObjectRoot}', 'Hall');
      CREATE TABLE rights (object_id uuid NOT NULL, subject text NOT NULL, action text NOT NULL, PRIMARY KEY (object_id, subject, action));
      INSERT INTO rights VALUES ('{ObjectRoot}', 'alice', 'view_archive'), ('{ObjectChild}', 'bob', 'view_live');
      CREATE TABLE spaces (object_id uuid PRIMARY KEY);
      INSERT INTO spaces VALUES ('{ObjectRoot}');
      CREATE TABLE device_node (object_id uuid PRIMARY KEY);
      INSERT INTO device_node VALUES ('{ObjectChild}');
      """);
    Execute(ConnectionString(srcRoot, srcSite, "analytics", port),
      "CREATE TABLE marker (id int PRIMARY KEY); INSERT INTO marker VALUES (7);");
    Execute(ConnectionString(srcRoot, srcSite, "state", port),
      "CREATE TABLE marker (id int PRIMARY KEY); INSERT INTO marker VALUES (8);");
    // The Keycloak 26.8.1 schema: realm key providers are components of the realm and their
    // material lives in component_config rows joined to the component.
    Execute(ConnectionString(srcRoot, srcSite, "keycloak", port), $$"""
      CREATE TABLE realm (id text PRIMARY KEY, name text NOT NULL);
      CREATE TABLE user_entity (id text PRIMARY KEY, realm_id text NOT NULL, username text NOT NULL);
      CREATE TABLE credential (id text PRIMARY KEY, user_id text NOT NULL);
      CREATE TABLE keycloak_role (id text PRIMARY KEY, realm_id text NOT NULL, name text NOT NULL);
      CREATE TABLE client (id text PRIMARY KEY, realm_id text NOT NULL, client_id text NOT NULL);
      CREATE TABLE "MIGRATION_MODEL" (id text PRIMARY KEY, version text NOT NULL);
      INSERT INTO "MIGRATION_MODEL" VALUES ('1', '26.8.1');
      CREATE TABLE component (id text PRIMARY KEY, name text, parent_id text, provider_id text, provider_type text, realm_id text);
      CREATE TABLE component_config (id text PRIMARY KEY, component_id text NOT NULL, name text NOT NULL, value text);
      INSERT INTO realm VALUES ('realm-1', '{{RealmName}}');
      INSERT INTO user_entity VALUES ('u1', 'realm-1', 'admin');
      INSERT INTO credential VALUES ('c1', 'u1');
      INSERT INTO keycloak_role VALUES ('r1', 'realm-1', 'admin'), ('r2', 'realm-1', 'user');
      INSERT INTO client VALUES ('cl1', 'realm-1', 'web-ta1');
      INSERT INTO component VALUES
        ('k1', 'rsa-generated', 'realm-1', 'rsa-generated', 'org.keycloak.keys.KeyProvider', 'realm-1'),
        ('k2', 'aes-generated', 'realm-1', 'aes-generated', 'org.keycloak.keys.KeyProvider', 'realm-1'),
        ('k3', 'hmac-generated-hs512', 'realm-1', 'hmac-generated', 'org.keycloak.keys.KeyProvider', 'realm-1');
      INSERT INTO component_config VALUES
        ('cc1', 'k1', 'privateKey', 'generated-private'), ('cc2', 'k1', 'certificate', 'generated-cert'),
        ('cc3', 'k1', 'priority', '100'), ('cc4', 'k2', 'secret', 'generated-secret'),
        ('cc5', 'k3', 'secret', 'generated-secret');
      """);

    var ownConfig = Path.Combine(srcRoot, "installations", "src-site", "infrastructure", "config");
    Directory.CreateDirectory(ownConfig);
    File.WriteAllText(Path.Combine(ownConfig, "local.env"), "LOCAL=1\n");
    var otherConfig = Path.Combine(srcRoot, "installations", "other-site", "infrastructure", "config");
    Directory.CreateDirectory(otherConfig);
    File.WriteAllText(Path.Combine(srcRoot, "installations", "other-site", "manifest.json"), "{}");
    File.WriteAllText(Path.Combine(otherConfig, "other.env"), "OTHER=1\n");

    var targetDir = Path.Combine(_work, "backups");
    // A realm write racing the export: the task's PostgreSQL snapshot keeps the dump and its
    // summary at the same point, so the live write is absent from the bundle and restore matches.
    SiteBackupTask.OnAfterDatabaseDump = dbKey =>
    {
      if (dbKey != "keycloak") return;
      var liveKeycloak = ConnectionString(srcRoot, srcSite, "keycloak", port);
      Execute(liveKeycloak,
        "INSERT INTO user_entity VALUES ('u-concurrent', 'realm-1', 'concurrent');");
    };
    BackupCommandResult backup;
    try
    {
      backup = SiteBackupTask.Backup(srcRoot, "src-site", targetDir, "p7-42", Env, Barrier());
    }
    finally
    {
      SiteBackupTask.OnAfterDatabaseDump = null;
    }
    Assert.True(backup.Ok, backup.Error);
    Assert.True(File.Exists(backup.BundlePath));
    Assert.Equal(2L, QueryLong(ConnectionString(srcRoot, srcSite, "keycloak", port),
      "SELECT count(*) FROM user_entity;"));
    var backupBytesBeforeRetry = File.ReadAllBytes(backup.BundlePath);
    var raw = Encoding.Latin1.GetString(File.ReadAllBytes(backup.BundlePath));
    Assert.DoesNotContain("CREATE TABLE deployment", raw);
    Assert.DoesNotContain(SiteId, raw.Length > 0 ? raw[(Math.Min(raw.Length, 200))..] : raw);
    var cfgPassword = SecretAt(srcRoot, srcSite, "POSTGRES_CFG_PASSWORD");
    Assert.DoesNotContain(cfgPassword, raw);

    var srcRecoveryKey = SecretAt(srcRoot, srcSite, SiteBackupTask.RecoveryKeySecret);
    var key = Convert.FromBase64String(srcRecoveryKey);
    var content = BackupBundle.Read(backup.BundlePath, key);
    Assert.Equal(SiteId, content.Manifest.SiteId);
    Assert.Equal(SiteId, content.Manifest.OwnerId);
    Assert.Equal("src-site", content.Manifest.InstallationId);
    Assert.True(content.Manifest.Consistency.Complete);
    Assert.Equal(["0000_init.sql", "0014_site_backup_and_maintenance.sql"],
      content.Manifest.SchemaVersions["cfg"]);
    Assert.Contains(content.Manifest.Parts, p => p.Name == "db/cfg.sql" && p.Kind == "database");
    Assert.Contains(content.Manifest.Parts, p => p.Name == "db/keycloak.sql");
    Assert.Contains(content.Manifest.Parts, p => p.Name == "metadata/realm-summary.json");
    Assert.Contains(content.Manifest.Parts, p => p.Name == "metadata/verification.json");
    Assert.Contains(content.Manifest.Parts, p => p.Name.EndsWith("local.env", StringComparison.Ordinal));
    Assert.DoesNotContain(content.Manifest.Parts, p => p.Name.Contains("other.env", StringComparison.Ordinal));
    Assert.Contains(content.Manifest.Parts, p => p.Kind == "secret" && p.Name.Contains("db-cfg.password"));
    Assert.DoesNotContain(content.Manifest.Parts, p => p.Name.EndsWith("backup-recovery.key", StringComparison.Ordinal));
    Assert.Contains(content.Manifest.RecoveryJournal, e => e.Action == "bundle-created" && e.Success);
    Assert.True(content.Manifest.Consistency.BarrierConfirmed);
    Assert.Equal(BarrierAttempt, content.Manifest.Consistency.BarrierAttemptId);
    Assert.Equal(1UL, content.Manifest.Consistency.BarrierVersion);
    using (var verificationJson = JsonDocument.Parse(content.Parts["metadata/verification.json"]))
    {
      Assert.Equal(1L, verificationJson.RootElement.GetProperty("realm").GetProperty("users").GetInt64());
    }

    // The real CLI process (no injected environment delegate) produces the same JSON contract
    // and its bundle can be read back; a second period leaves the first bundle untouched.
    ExtraCliEnv["TAVMS_BACKUP_POSTGRES_HOST"] = "127.0.0.1";
    ExtraCliEnv["TAVMS_BACKUP_POSTGRES_PORT"] = port.ToString();
    try
    {
      // A new process retrying the same period finds and verifies the published bundle instead
      // of writing a second file, and registers its path without touching it.
      var retryRun = RunCli("backup", "--root", srcRoot, "--installation", "src-site",
        "--target", targetDir, "--period", "p7-42", "--attempt", Guid.NewGuid().ToString(),
        "--barrier-version", BundleVersion);
      Assert.Equal(0, retryRun.ExitCode);
      var retryJson = ReadSingleJsonLine(retryRun);
      Assert.True(retryJson.GetProperty("ok").GetBoolean(), retryJson.ToString());
      Assert.Equal(backup.BundlePath, retryJson.GetProperty("bundlePath").GetString());
      Assert.Equal(backupBytesBeforeRetry, File.ReadAllBytes(backup.BundlePath));
      Assert.Single(Directory.GetFiles(targetDir, $"site-{SiteId}-p7-42.tvmb"));

      var cliRun = RunCli("backup", "--root", srcRoot, "--installation", "src-site",
        "--target", targetDir, "--period", "p7-43", "--attempt", Guid.NewGuid().ToString(),
        "--barrier-version", BundleVersion);
      Assert.Equal(0, cliRun.ExitCode);
      var cliJson = ReadSingleJsonLine(cliRun);
      Assert.True(cliJson.GetProperty("ok").GetBoolean(), cliJson.ToString());
      var cliBundlePath = cliJson.GetProperty("bundlePath").GetString() ?? "";
      Assert.True(File.Exists(cliBundlePath));
      Assert.NotEqual(backup.BundlePath, cliBundlePath);
      var cliContent = BackupBundle.Read(cliBundlePath, key);
      Assert.Equal(SiteId, cliContent.Manifest.SiteId);
      Assert.Contains("db/cfg.sql", cliContent.Parts.Keys);
      Assert.Equal(2, Directory.GetFiles(targetDir, "*.tvmb").Length);
      File.Delete(cliBundlePath);
    }
    finally
    {
      ExtraCliEnv.Remove("TAVMS_BACKUP_POSTGRES_HOST");
      ExtraCliEnv.Remove("TAVMS_BACKUP_POSTGRES_PORT");
    }

    // A damaged file or a bundle belonging to another period in the publication slot is refused
    // and left untouched instead of being overwritten.
    var damagedPath = Path.Combine(targetDir, $"site-{SiteId}-p7-45.tvmb");
    File.WriteAllText(damagedPath, "not a bundle");
    var damagedBytes = File.ReadAllBytes(damagedPath);
    var damaged = SiteBackupTask.Backup(srcRoot, "src-site", targetDir, "p7-45", Env, Barrier());
    Assert.False(damaged.Ok);
    Assert.Contains("existing bundle", damaged.Error);
    Assert.Equal(damagedBytes, File.ReadAllBytes(damagedPath));
    File.Delete(damagedPath);

    var foreignPath = Path.Combine(targetDir, $"site-{SiteId}-p7-46.tvmb");
    File.Copy(backup.BundlePath, foreignPath);
    var foreignBytes = File.ReadAllBytes(foreignPath);
    var foreign = SiteBackupTask.Backup(srcRoot, "src-site", targetDir, "p7-46", Env, Barrier());
    Assert.False(foreign.Ok);
    Assert.Contains("existing bundle", foreign.Error);
    Assert.Equal(foreignBytes, File.ReadAllBytes(foreignPath));
    File.Delete(foreignPath);

    // ENOSPC while writing the bundle removes only this attempt's temporary file and work dir;
    // the previous successful period stays byte-identical.
    var originalTempFactory = BackupBundle.TempStreamFactory;
    BackupBundle.TempStreamFactory = path => new FailingWriteStream(
      new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None), 1024);
    try
    {
      var full = SiteBackupTask.Backup(srcRoot, "src-site", targetDir, "p7-47", Env, Barrier());
      Assert.False(full.Ok);
      Assert.Contains("No space left on device", full.Error);
    }
    finally
    {
      BackupBundle.TempStreamFactory = originalTempFactory;
    }
    Assert.Equal(backupBytesBeforeRetry, File.ReadAllBytes(backup.BundlePath));
    Assert.False(File.Exists(Path.Combine(targetDir, $"site-{SiteId}-p7-47.tvmb")));
    Assert.Empty(Directory.GetFiles(targetDir, "*.tmp"));
    Assert.Empty(Directory.GetDirectories(targetDir, ".tavms-backup-work-*"));

    // Cancellation during the export cleans the attempt's own work directory and publishes nothing.
    using (var cancel = new CancellationTokenSource())
    {
      SiteBackupTask.OnAfterDatabaseDump = dbKey =>
      {
        if (dbKey == "cfg") cancel.Cancel();
      };
      try
      {
        var cancelled = SiteBackupTask.Backup(srcRoot, "src-site", targetDir, "p7-48", Env, Barrier(),
          cancel.Token);
        Assert.False(cancelled.Ok);
        Assert.Contains("cancel", cancelled.Error);
      }
      finally
      {
        SiteBackupTask.OnAfterDatabaseDump = null;
      }
    }
    Assert.Equal(backupBytesBeforeRetry, File.ReadAllBytes(backup.BundlePath));
    Assert.False(File.Exists(Path.Combine(targetDir, $"site-{SiteId}-p7-48.tvmb")));
    Assert.Empty(Directory.GetFiles(targetDir, "*.tmp"));
    Assert.Empty(Directory.GetDirectories(targetDir, ".tavms-backup-work-*"));

    // A Keycloak database without the expected realm is an error, never a valid zero summary.
    var srcKeycloak = ConnectionString(srcRoot, srcSite, "keycloak", port);
    Execute(srcKeycloak, "UPDATE realm SET name = 'another-realm';");
    var missingRealm = SiteBackupTask.Backup(srcRoot, "src-site", targetDir, "p7-44", Env, Barrier());
    Assert.False(missingRealm.Ok);
    Assert.Contains("realm", missingRealm.Error);
    Assert.Contains(RealmName, missingRealm.Error);
    Assert.Single(Directory.GetFiles(targetDir, "*.tvmb"));
    Execute(srcKeycloak, $"UPDATE realm SET name = '{RealmName}';");

    // The clean stand is prepared after the source export: same database names and realm, but its
    // own newly generated credentials.
    var srcMapDsn = ConnectionString(srcRoot, srcSite, "map", port);
    var expectedObjectsDigest = QueryString(srcMapDsn,
      "SELECT md5(string_agg(id::text || ':' || coalesce(parent_id::text, '') || ':' || coalesce(owner_id::text, '') || ':' || name, '|' ORDER BY id)) FROM objects;");
    var expectedRightsDigest = QueryString(srcMapDsn,
      "SELECT md5(string_agg(object_id::text || ':' || subject || ':' || action, '|' ORDER BY object_id, subject, action)) FROM rights;");
    DropDatabases();
    ProvisionWithProvisioner(dstApply, dstRoot, port);

    // Restoring with the wrong key fails before touching the clean target.
    // The target map database was prepared with PostGIS by the standard provisioner: its
    // spatial_ref_sys table is extension-owned and must not make the clean target look non-empty.
    Assert.True(QueryLong(ConnectionString(dstRoot, dstSite, "map", port),
      "SELECT count(*) FROM pg_class WHERE relname = 'spatial_ref_sys';") > 0);

    // A wrong key, a truncated bundle and a non-empty target are all refused and journaled; the
    // journal never contains the key or another secret.
    var wrongKeyFile = Path.Combine(_work, "wrong.key");
    var wrongKeyText = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    File.WriteAllText(wrongKeyFile, wrongKeyText + "\n");
    var wrong = SiteBackupTask.Restore(dstRoot, backup.BundlePath, wrongKeyFile, "src-site", Env);
    Assert.False(wrong.Ok);
    Assert.False(wrong.Verified);
    Assert.Contains("recovery key or corrupted", wrong.Error);
    Assert.True(File.Exists(wrong.JournalPath));
    Assert.Contains("\"success\": false", File.ReadAllText(wrong.JournalPath));

    var srcKeyFile = Path.Combine(_work, "src-recovery.key");
    File.WriteAllText(srcKeyFile, srcRecoveryKey + "\n");
    var truncatedPath = Path.Combine(_work, "truncated.tvmb");
    File.WriteAllBytes(truncatedPath, File.ReadAllBytes(backup.BundlePath)[..16]);
    var truncated = SiteBackupTask.Restore(dstRoot, truncatedPath, srcKeyFile, "src-site", Env);
    Assert.False(truncated.Ok);
    Assert.Contains("truncated", truncated.Error);
    Assert.True(File.Exists(truncated.JournalPath));

    var dstState = ConnectionString(dstRoot, dstSite, "state", port);
    Execute(dstState, "CREATE TABLE leftover (id int);");
    var nonEmpty = SiteBackupTask.Restore(dstRoot, backup.BundlePath, srcKeyFile, "src-site", Env);
    Assert.False(nonEmpty.Ok);
    Assert.Contains("not empty", nonEmpty.Error);
    Assert.True(File.Exists(nonEmpty.JournalPath));
    Assert.Equal(1L, QueryLong(dstState,
      "SELECT count(*) FROM pg_class WHERE relname = 'leftover';"));
    Execute(dstState, "DROP TABLE leftover;");

    var dstKeyBefore = SecretAt(dstRoot, dstSite, SiteBackupTask.RecoveryKeySecret);
    var dstCfgSecretPath = Path.Combine(dstRoot, dstSite.SecretRefs["POSTGRES_CFG_PASSWORD"]);
    var dstCfgSecretBefore = File.ReadAllText(dstCfgSecretPath);
    var journalText = File.ReadAllText(wrong.JournalPath);
    Assert.DoesNotContain(wrongKeyText, journalText);
    Assert.DoesNotContain(srcRecoveryKey, journalText);
    Assert.DoesNotContain(SecretAt(srcRoot, srcSite, "POSTGRES_CFG_PASSWORD"), journalText);

    KeycloakAdminReconciler.Request? reconcileRequest = null;
    KeycloakAdminReconciler.ReconcileOverride = request => reconcileRequest = request;
    RestoreCommandResult restore;
    try
    {
      restore = SiteBackupTask.Restore(dstRoot, backup.BundlePath, srcKeyFile, "src-site", Env);
    }
    finally
    {
      KeycloakAdminReconciler.ReconcileOverride = null;
    }
    Assert.True(restore.Ok, restore.Error);
    Assert.True(restore.Verified);
    Assert.Equal(SiteId, restore.SiteId);
    Assert.True(File.Exists(restore.JournalPath));
    var dstAdminPassword = SecretAt(dstRoot, dstSite, "KEYCLOAK_ADMIN_PASSWORD");
    var dstRealmAdminPassword = SecretAt(dstRoot, dstSite, "KEYCLOAK_REALM_ADMIN_PASSWORD");
    var srcAdminPassword = SecretAt(srcRoot, srcSite, "KEYCLOAK_ADMIN_PASSWORD");
    var srcRealmAdminPassword = SecretAt(srcRoot, srcSite, "KEYCLOAK_REALM_ADMIN_PASSWORD");
    Assert.NotEqual(srcAdminPassword, dstAdminPassword);
    Assert.NotEqual(srcRealmAdminPassword, dstRealmAdminPassword);
    Assert.NotNull(reconcileRequest);
    Assert.Equal(dstAdminPassword, reconcileRequest!.MasterAdminPassword);
    Assert.NotEqual(srcAdminPassword, reconcileRequest.MasterAdminPassword);
    Assert.Equal(dstRealmAdminPassword, reconcileRequest.RealmAdminPassword);
    Assert.NotEqual(srcRealmAdminPassword, reconcileRequest.RealmAdminPassword);
    Assert.Equal(dstSite.Databases["keycloak"], reconcileRequest.Database);
    Assert.Equal(dstSite.DatabaseRoles["keycloak"], reconcileRequest.Role);
    Assert.Equal(RealmName, reconcileRequest.Realm);
    Assert.Equal(dstSite.Keycloak["client"], reconcileRequest.ClientId);
    Assert.Equal("admin", reconcileRequest.MasterAdminUsername);
    Assert.Equal(port, reconcileRequest.PostgresPort);

    // The attempt is journaled with its phase, per-database statuses and file markers; the
    // restore gate is released only after verification and the realm import marker is written.
    var restoredJournal = File.ReadAllText(restore.JournalPath);
    Assert.Contains("\"success\": true", restoredJournal);
    Assert.Contains("\"phase\": \"verified\"", restoredJournal);
    Assert.Contains("\"restore-gate\": \"released\"", restoredJournal);
    Assert.Contains("\"realm-import-marker\": \"written\"", restoredJournal);
    Assert.DoesNotContain(srcAdminPassword, restoredJournal);
    Assert.DoesNotContain(dstAdminPassword, restoredJournal);
    Assert.False(File.Exists(Path.Combine(dstRoot, "installations", "src-site", "restore.pending")));
    Assert.True(File.Exists(Path.Combine(dstRoot, "instances", dstSite.Slot!, "keycloak", "imported")));

    var dstCfg = ConnectionString(dstRoot, dstSite, "cfg", port);
    Assert.Equal(SiteId, QueryString(dstCfg, "SELECT site_id::text FROM deployment WHERE id = 1;"));
    Assert.Equal("false", QueryString(dstCfg, "SELECT enrollment_open::text FROM deployment WHERE id = 1;"));
    Assert.Equal(0L, QueryLong(dstCfg, "SELECT count(*) FROM media_server_node WHERE active;"));
    // The source's in-flight maintenance pause, running attempt and host-specific schedule target
    // are not true of the isolated target: the restored Site starts unpaused and with no schedule.
    Assert.Equal("false", QueryString(dstCfg, "SELECT active::text FROM maintenance_state WHERE id = 1;"));
    Assert.Equal("released", QueryString(dstCfg, "SELECT phase FROM maintenance_state WHERE id = 1;"));
    Assert.Equal("failed", QueryString(dstCfg, "SELECT state FROM backup_runs WHERE period_key = 'p7-42';"));
    Assert.Equal("false", QueryString(dstCfg, "SELECT enabled::text FROM backup_settings WHERE id = 1;"));
    Assert.Equal("", QueryString(dstCfg, "SELECT target_path FROM backup_settings WHERE id = 1;"));
    Assert.Equal("not_configured", QueryString(dstCfg, "SELECT target_state FROM backup_settings WHERE id = 1;"));
    Assert.Equal("", QueryString(dstCfg, "SELECT verified_path FROM backup_settings WHERE id = 1;"));
    var dstMap = ConnectionString(dstRoot, dstSite, "map", port);
    Assert.Equal(2L, QueryLong(dstMap, "SELECT count(*) FROM objects;"));
    Assert.Equal(2L, QueryLong(dstMap, "SELECT count(*) FROM rights;"));
    Assert.Equal(expectedObjectsDigest, QueryString(dstMap,
      "SELECT md5(string_agg(id::text || ':' || coalesce(parent_id::text, '') || ':' || coalesce(owner_id::text, '') || ':' || name, '|' ORDER BY id)) FROM objects;"));
    Assert.Equal(expectedRightsDigest, QueryString(dstMap,
      "SELECT md5(string_agg(object_id::text || ':' || subject || ':' || action, '|' ORDER BY object_id, subject, action)) FROM rights;"));
    var dstKc = ConnectionString(dstRoot, dstSite, "keycloak", port);
    Assert.Equal(RealmName, QueryString(dstKc, "SELECT name FROM realm;"));
    Assert.Equal(1L, QueryLong(dstKc, "SELECT count(*) FROM user_entity;"));
    Assert.Equal(1L, QueryLong(dstKc, "SELECT count(*) FROM credential;"));
    Assert.Equal(2L, QueryLong(dstKc, "SELECT count(*) FROM keycloak_role;"));
    Assert.Equal(3L, QueryLong(dstKc, """
      SELECT count(*) FROM component c
      JOIN realm r ON r.id = c.parent_id
      WHERE r.name = 'tavms-ta1' AND c.provider_id IN ('rsa-generated', 'aes-generated', 'hmac-generated');
      """));
    Assert.Equal(3L, QueryLong(dstKc, """
      SELECT count(*) FROM component c
      JOIN realm r ON r.id = c.parent_id
      WHERE r.name = 'tavms-ta1' AND (
        (c.provider_id IN ('rsa-generated', 'rsa-enc-generated', 'ecdsa-generated')
          AND EXISTS (SELECT 1 FROM component_config cc WHERE cc.component_id = c.id AND cc.name = 'privateKey' AND cc.value <> '')
          AND EXISTS (SELECT 1 FROM component_config cc WHERE cc.component_id = c.id AND cc.name = 'certificate' AND cc.value <> ''))
        OR (c.provider_id IN ('hmac-generated', 'aes-generated')
          AND EXISTS (SELECT 1 FROM component_config cc WHERE cc.component_id = c.id AND cc.name = 'secret' AND cc.value <> '')));
      """));
    Assert.Equal(7L, QueryLong(ConnectionString(dstRoot, dstSite, "analytics", port), "SELECT id FROM marker;"));

    // Restoring did not activate the source's old credentials or recovery key.
    Assert.Equal(dstKeyBefore, SecretAt(dstRoot, dstSite, SiteBackupTask.RecoveryKeySecret));
    Assert.NotEqual(srcRecoveryKey, dstKeyBefore);
    Assert.Equal(dstCfgSecretBefore, File.ReadAllText(dstCfgSecretPath));

    // The same target is no longer clean: a second restore is refused instead of overwriting it.
    var again = SiteBackupTask.Restore(dstRoot, backup.BundlePath, srcKeyFile, "src-site", Env);
    Assert.False(again.Ok);
    Assert.Contains("not empty", again.Error);

    // A bundle whose recorded verification summary disagrees with its database payload is
    // rejected, including a Keycloak user/role/key mismatch, and the failed attempt is journaled.
    DropDatabases();
    ProvisionWithProvisioner(dstApply, dstRoot, port);
    var parts = new List<BackupInputPart>();
    foreach (var part in content.Manifest.Parts)
    {
      var data = content.Parts[part.Name];
      if (part.Name == "metadata/verification.json")
      {
        var node = JsonNode.Parse(data)!.AsObject();
        var realm = node["realm"]!.AsObject();
        realm["users"] = realm["users"]!.GetValue<long>() + 1;
        data = JsonSerializer.SerializeToUtf8Bytes(node, new JsonSerializerOptions
        {
          PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        });
      }
      parts.Add(new BackupInputPart(part.Name, part.Kind, part.DbKey, data));
    }
    var badManifest = content.Manifest;
    var badPath = Path.Combine(_work, "mismatch.tvmb");
    BackupBundle.Write(badPath, key, badManifest, parts);
    var mismatch = SiteBackupTask.Restore(dstRoot, badPath, srcKeyFile, "src-site", Env);
    Assert.False(mismatch.Ok);
    Assert.False(mismatch.Verified);
    Assert.Contains("verification summary", mismatch.Error);
    Assert.True(File.Exists(mismatch.JournalPath));
    var journal = File.ReadAllText(mismatch.JournalPath);
    Assert.Contains("\"success\": false", journal);
  }

  [BackupPostgresFact]
  public void Restore_journals_incompatible_and_failed_attempts_and_retries_only_its_own_unfinished_objects()
  {
    BackupPostgresFactAttribute.RequireDsn();
    const string InstallationId = "r10-site";
    const string SiteId = "44444444-4444-4444-4444-444444444444";
    const string ObjectRoot = "bbbbbbbb-0000-0000-0000-000000000001";
    const string ObjectChild = "bbbbbbbb-0000-0000-0000-000000000002";
    const string RealmName = "tavms-ta1";
    const string AdminUsername = "admin";
    const string PeriodMain = "r10-1";
    const string PeriodBroken = "r10-broken";
    const string PeriodOther = "r10-other";
    const string OtherInstallation = "other-site";
    var (_, port, _, _) = Admin();
    var env = new Dictionary<string, string?>
    {
      ["TAVMS_BACKUP_POSTGRES_HOST"] = "127.0.0.1",
      ["TAVMS_BACKUP_POSTGRES_PORT"] = port.ToString(),
    };
    string? Env(string name) => env.GetValueOrDefault(name);

    var siteManifest = $$"""{ "formatVersion": 1, "installationId": "{{InstallationId}}", "profile": "site" }""";
    var srcRoot = Path.Combine(_work, "r10-src-root");
    var srcApply = InstallationApplier.Apply(ManifestReader.Parse(siteManifest),
      new ApplyOptions(Path.Combine(_work, "r10-src-registry"), srcRoot, "host-a",
        CheckHostPorts: false, Environment: _ => null));
    var srcSite = srcApply.Plan.Instances.Single();
    ProvisionWithProvisioner(srcApply, srcRoot, port);

    Execute(ConnectionString(srcRoot, srcSite, "cfg", port), $"""
      CREATE TABLE schema_migrations (name text PRIMARY KEY);
      INSERT INTO schema_migrations VALUES ('0000_init.sql'), ('0014_site_backup_and_maintenance.sql');
      CREATE TABLE deployment (id int PRIMARY KEY, enrollment_open boolean NOT NULL DEFAULT true, site_id uuid NOT NULL, pairs_imported boolean NOT NULL DEFAULT false);
      INSERT INTO deployment VALUES (1, true, '{SiteId}', false);
      CREATE TABLE backup_settings (
        id int PRIMARY KEY CHECK (id = 1), enabled boolean NOT NULL DEFAULT false,
        period_days integer NOT NULL DEFAULT 7, target_path text NOT NULL DEFAULT '',
        target_verified_at timestamptz, updated_at timestamptz NOT NULL DEFAULT now(),
        executor_state text NOT NULL DEFAULT 'unknown', executor_detail text NOT NULL DEFAULT '',
        executor_checked_at timestamptz, target_state text NOT NULL DEFAULT 'not_configured',
        target_detail text NOT NULL DEFAULT '', target_checked_at timestamptz,
        verified_path text NOT NULL DEFAULT '');
      INSERT INTO backup_settings (id, enabled, period_days, target_path, target_verified_at,
        executor_state, target_state, verified_path)
      VALUES (1, true, 1, '/source/backups', now(), 'ready', 'verified', '/source/backups');
      CREATE TABLE backup_runs (
        period_key text PRIMARY KEY, state text NOT NULL, started_at timestamptz NOT NULL DEFAULT now(),
        finished_at timestamptz, bundle_path text NOT NULL DEFAULT '', error text NOT NULL DEFAULT '',
        attempt_id uuid NOT NULL, barrier_confirmed boolean NOT NULL DEFAULT false);
      INSERT INTO backup_runs (period_key, state, attempt_id, barrier_confirmed)
      VALUES ('p7-42', 'running', '33333333-3333-3333-3333-333333333333', true);
      CREATE TABLE maintenance_state (
        id int PRIMARY KEY CHECK (id = 1), active boolean NOT NULL DEFAULT false, token uuid,
        reason text NOT NULL DEFAULT '', started_at timestamptz, expires_at timestamptz,
        version bigint NOT NULL DEFAULT 0, attempt_id uuid, phase text NOT NULL DEFAULT 'released',
        confirmed_at timestamptz, confirmation_lost_at timestamptz);
      INSERT INTO maintenance_state (id, active, token, reason, started_at, expires_at, version,
        attempt_id, phase, confirmed_at)
      VALUES (1, true, '44444444-4444-4444-4444-444444444444', 'site backup p7-42', now(),
        now() + interval '5 minutes', 4, '33333333-3333-3333-3333-333333333333', 'active', now());
      CREATE TABLE media_server_node (server_id text PRIMARY KEY, active boolean NOT NULL DEFAULT true);
      CREATE TABLE device (id uuid PRIMARY KEY);
      CREATE TABLE camera_setup (camera_id uuid PRIMARY KEY);
      CREATE TABLE media_mtx_server (id uuid PRIMARY KEY);
      """);
    Execute(ConnectionString(srcRoot, srcSite, "map", port), $"""
      CREATE TABLE schema_migrations (name text PRIMARY KEY);
      INSERT INTO schema_migrations VALUES ('0000_init.sql'), ('0007_maintenance_barrier.sql');
      CREATE TABLE objects (id uuid PRIMARY KEY, parent_id uuid, owner_id uuid, name text NOT NULL);
      INSERT INTO objects VALUES ('{ObjectRoot}', NULL, NULL, 'Building'), ('{ObjectChild}', '{ObjectRoot}', '{ObjectRoot}', 'Hall');
      CREATE TABLE rights (object_id uuid NOT NULL, subject text NOT NULL, action text NOT NULL, PRIMARY KEY (object_id, subject, action));
      INSERT INTO rights VALUES ('{ObjectRoot}', 'alice', 'view_archive');
      CREATE TABLE spaces (object_id uuid PRIMARY KEY);
      CREATE TABLE device_node (object_id uuid PRIMARY KEY);
      """);
    Execute(ConnectionString(srcRoot, srcSite, "analytics", port),
      "CREATE TABLE schema_migrations (name text PRIMARY KEY); INSERT INTO schema_migrations VALUES ('0000_init.sql'); CREATE TABLE marker (id int PRIMARY KEY); INSERT INTO marker VALUES (7);");
    Execute(ConnectionString(srcRoot, srcSite, "state", port),
      "CREATE TABLE schema_migrations (name text PRIMARY KEY); INSERT INTO schema_migrations VALUES ('0000_init.sql'); CREATE TABLE marker (id int PRIMARY KEY); INSERT INTO marker VALUES (8);");
    Execute(ConnectionString(srcRoot, srcSite, "keycloak", port), $$"""
      CREATE TABLE schema_migrations (name text PRIMARY KEY);
      CREATE TABLE realm (id text PRIMARY KEY, name text NOT NULL);
      CREATE TABLE user_entity (id text PRIMARY KEY, realm_id text NOT NULL, username text NOT NULL);
      CREATE TABLE credential (id text PRIMARY KEY, user_id text NOT NULL);
      CREATE TABLE keycloak_role (id text PRIMARY KEY, realm_id text NOT NULL, name text NOT NULL);
      CREATE TABLE client (id text PRIMARY KEY, realm_id text NOT NULL, client_id text NOT NULL);
      CREATE TABLE "MIGRATION_MODEL" (id text PRIMARY KEY, version text NOT NULL);
      INSERT INTO "MIGRATION_MODEL" VALUES ('1', '26.8.1');
      CREATE TABLE component (id text PRIMARY KEY, name text, parent_id text, provider_id text, provider_type text, realm_id text);
      CREATE TABLE component_config (id text PRIMARY KEY, component_id text NOT NULL, name text NOT NULL, value text);
      INSERT INTO realm VALUES ('realm-1', '{{RealmName}}');
      INSERT INTO user_entity VALUES ('u1', 'realm-1', '{{AdminUsername}}');
      INSERT INTO credential VALUES ('c1', 'u1');
      INSERT INTO keycloak_role VALUES ('r1', 'realm-1', 'admin'), ('r2', 'realm-1', 'user');
      INSERT INTO client VALUES ('cl1', 'realm-1', 'web-ta1');
      INSERT INTO component VALUES
        ('k1', 'rsa-generated', 'realm-1', 'rsa-generated', 'org.keycloak.keys.KeyProvider', 'realm-1'),
        ('k2', 'aes-generated', 'realm-1', 'aes-generated', 'org.keycloak.keys.KeyProvider', 'realm-1');
      INSERT INTO component_config VALUES
        ('cc1', 'k1', 'privateKey', 'generated-private'), ('cc2', 'k1', 'certificate', 'generated-cert'),
        ('cc3', 'k2', 'secret', 'generated-secret');
      """);

    var backups = Path.Combine(_work, "r10-backups");
    var backup = SiteBackupTask.Backup(srcRoot, InstallationId, backups, PeriodMain, Env, Barrier());
    Assert.True(backup.Ok, backup.Error);
    var srcRecoveryKey = SecretAt(srcRoot, srcSite, SiteBackupTask.RecoveryKeySecret);
    var key = Convert.FromBase64String(srcRecoveryKey);
    var content = BackupBundle.Read(backup.BundlePath, key);
    var srcKeyFile = Path.Combine(_work, "r10-recovery.key");
    File.WriteAllText(srcKeyFile, srcRecoveryKey + "\n");

    // A bundle of the same Site whose own summary matches a map with a broken owner_id link:
    // row counts and digests agree, so only the explicit reference check can refuse it.
    var srcMap = ConnectionString(srcRoot, srcSite, "map", port);
    Execute(srcMap,
      $"UPDATE objects SET owner_id = 'bbbbbbbb-0000-0000-0000-000000000099' WHERE id = '{ObjectChild}';");
    var brokenBackup = SiteBackupTask.Backup(srcRoot, InstallationId, backups, PeriodBroken, Env, Barrier());
    Assert.True(brokenBackup.Ok, brokenBackup.Error);

    var dstRoot = Path.Combine(_work, "r10-dst-root");
    var dstApply = InstallationApplier.Apply(ManifestReader.Parse(siteManifest),
      new ApplyOptions(Path.Combine(_work, "r10-dst-registry"), dstRoot, "host-b",
        CheckHostPorts: false, Environment: _ => null));
    var dstSite = dstApply.Plan.Instances.Single();
    ProvisionWithProvisioner(dstApply, dstRoot, port);

    BackupManifest FreshManifest() => new()
    {
      OwnerId = content.Manifest.OwnerId,
      SiteId = content.Manifest.SiteId,
      InstallationId = content.Manifest.InstallationId,
      PeriodKey = content.Manifest.PeriodKey,
      CreatedAtUtc = content.Manifest.CreatedAtUtc,
      SchemaVersions = content.Manifest.SchemaVersions,
      Consistency = content.Manifest.Consistency,
      RecoveryJournal = content.Manifest.RecoveryJournal,
    };

    string WriteTampered(
      string fileName, Func<string, byte[], byte[]> transform, Action<BackupManifest>? change = null)
    {
      var manifest = FreshManifest();
      change?.Invoke(manifest);
      var parts = new List<BackupInputPart>();
      foreach (var part in content.Manifest.Parts)
      {
        var data = content.Parts[part.Name];
        parts.Add(new BackupInputPart(part.Name, part.Kind, part.DbKey, transform(part.Name, data)));
      }
      var path = Path.Combine(_work, fileName);
      BackupBundle.Write(path, key, manifest, parts);
      return path;
    }

    RestoreCommandResult DoRestore(string root, string bundlePath)
    {
      KeycloakAdminReconciler.ReconcileOverride = _ => { };
      try
      {
        return SiteBackupTask.Restore(root, bundlePath, srcKeyFile, InstallationId, Env);
      }
      finally
      {
        KeycloakAdminReconciler.ReconcileOverride = null;
      }
    }

    var failing = WriteTampered("failing-keycloak.tvmb",
      (name, data) => name == "db/keycloak.sql" ? Encoding.UTF8.GetBytes("THIS IS NOT SQL;\n") : data);
    var failedAttempt = DoRestore(dstRoot, failing);
    Assert.False(failedAttempt.Ok);
    Assert.Contains("psql restore of database 'keycloak'", failedAttempt.Error);
    var gatePath = Path.Combine(dstRoot, "installations", InstallationId, "restore.pending");
    Assert.True(File.Exists(gatePath));
    using (var journalDoc = JsonDocument.Parse(File.ReadAllText(failedAttempt.JournalPath)))
    {
      var entry = journalDoc.RootElement.GetProperty("entries").EnumerateArray().Last();
      Assert.False(entry.GetProperty("success").GetBoolean());
      Assert.Equal("failed", entry.GetProperty("phase").GetString());
      Assert.Equal("loaded", entry.GetProperty("databases").GetProperty("cfg").GetString());
      Assert.Equal("failed", entry.GetProperty("databases").GetProperty("keycloak").GetString());
      Assert.Equal("pending", entry.GetProperty("databases").GetProperty("map").GetString());
      Assert.Equal("active", entry.GetProperty("files").GetProperty("restore-gate").GetString());
    }

    // A different bundle cannot clean the unfinished attempt's own objects.
    var otherPeriod = WriteTampered("other-period.tvmb", (_, data) => data,
      manifest => manifest.PeriodKey = PeriodOther);
    var foreignAttempt = DoRestore(dstRoot, otherPeriod);
    Assert.False(foreignAttempt.Ok);
    Assert.Contains("unfinished restore attempt", foreignAttempt.Error);

    // Retry of the same bundle cleans only its own unfinished databases and succeeds without
    // any manual database cleanup.
    var retried = DoRestore(dstRoot, backup.BundlePath);
    Assert.True(retried.Ok, retried.Error);
    Assert.True(retried.Verified);
    Assert.False(File.Exists(gatePath));
    Assert.Equal(2L, QueryLong(ConnectionString(dstRoot, dstSite, "map", port),
      "SELECT count(*) FROM objects;"));

    // A restored map whose link changed without changing the row count is refused by digest.
    ProvisionWithProvisioner(dstApply, dstRoot, port);
    var linkTampered = WriteTampered("link-tampered.tvmb", (name, data) =>
    {
      if (name != "db/map.sql") return data;
      var text = Encoding.UTF8.GetString(data);
      var original = $"{ObjectChild}\t{ObjectRoot}\t{ObjectRoot}\tHall";
      Assert.Contains(original, text);
      return Encoding.UTF8.GetBytes(text.Replace(original, $"{ObjectChild}\t{ObjectRoot}\t\\N\tHall"));
    });
    var linkAttempt = DoRestore(dstRoot, linkTampered);
    Assert.False(linkAttempt.Ok);
    Assert.Contains("verification summary", linkAttempt.Error);

    // An incompatible Keycloak migration model version is refused and journaled.
    ProvisionWithProvisioner(dstApply, dstRoot, port);
    var modelTampered = WriteTampered("model-tampered.tvmb", (name, data) =>
    {
      if (name != "db/keycloak.sql") return data;
      var text = Encoding.UTF8.GetString(data);
      Assert.Contains("26.8.1", text);
      return Encoding.UTF8.GetBytes(text.Replace("26.8.1", "99.0.0"));
    });
    var modelAttempt = DoRestore(dstRoot, modelTampered);
    Assert.False(modelAttempt.Ok);
    Assert.Contains("migration model version", modelAttempt.Error);

    // A bundle naming another installation is refused by identity before any load.
    var wrongInstallation = WriteTampered("wrong-installation.tvmb", (_, data) => data,
      manifest => manifest.InstallationId = OtherInstallation);
    var wrongInstallationAttempt = DoRestore(dstRoot, wrongInstallation);
    Assert.False(wrongInstallationAttempt.Ok);
    Assert.Contains("installation", wrongInstallationAttempt.Error);

    // The target layout (bundle layout is compared before connecting) must match the bundle.
    var layoutRoot = Path.Combine(_work, "r10-layout-root");
    InstallationApplier.Apply(ManifestReader.Parse(siteManifest),
      new ApplyOptions(Path.Combine(_work, "r10-layout-registry"), layoutRoot, "host-c",
        CheckHostPorts: false, Environment: _ => null));
    var layoutManifestPath = Path.Combine(layoutRoot, "installations", InstallationId, "manifest.json");
    var layoutJson = File.ReadAllText(layoutManifestPath);
    var mapDatabase = dstSite.Databases["map"];
    Assert.Contains(mapDatabase, layoutJson);
    File.WriteAllText(layoutManifestPath, layoutJson.Replace(mapDatabase, mapDatabase + "_other"));
    var layoutAttempt = DoRestore(layoutRoot, backup.BundlePath);
    Assert.False(layoutAttempt.Ok);
    Assert.Contains("database names differ", layoutAttempt.Error);
    Assert.True(File.Exists(layoutAttempt.JournalPath));
    Assert.False(File.Exists(Path.Combine(layoutRoot, "installations", InstallationId, "restore.pending")));

    // A broken owner_id reference is refused even though the bundle's own summary matches it.
    var brokenRoot = Path.Combine(_work, "r10-broken-root");
    var brokenApply = InstallationApplier.Apply(ManifestReader.Parse(siteManifest),
      new ApplyOptions(Path.Combine(_work, "r10-broken-registry"), brokenRoot, "host-d",
        CheckHostPorts: false, Environment: _ => null));
    ProvisionWithProvisioner(brokenApply, brokenRoot, port);
    var brokenAttempt = DoRestore(brokenRoot, brokenBackup.BundlePath);
    Assert.False(brokenAttempt.Ok);
    Assert.Contains("broken references", brokenAttempt.Error);
    Assert.Contains("owner_id", brokenAttempt.Error);
    Assert.True(File.Exists(Path.Combine(brokenRoot, "installations", InstallationId, "restore.pending")));
    Assert.Contains("\"success\": false", File.ReadAllText(brokenAttempt.JournalPath));

    // Every attempt on the target root is in the journal, with phases and no secrets.
    var dstJournalText = File.ReadAllText(retried.JournalPath);
    using (var journalDoc = JsonDocument.Parse(dstJournalText))
    {
      var entries = journalDoc.RootElement.GetProperty("entries").EnumerateArray().ToList();
      Assert.Equal(6, entries.Count);
      Assert.Contains(entries, e => e.GetProperty("success").GetBoolean());
      Assert.Contains(entries, e => e.GetProperty("databases").TryGetProperty("cfg", out var s) && s.GetString() == "cleaned");
      Assert.Contains(entries, e =>
        e.GetProperty("phase").GetString() == "failed" &&
        e.GetProperty("databases").TryGetProperty("keycloak", out var k) && k.GetString() == "failed");
    }
    Assert.DoesNotContain(srcRecoveryKey, dstJournalText);
    Assert.DoesNotContain(SecretAt(dstRoot, dstSite, "KEYCLOAK_ADMIN_PASSWORD"), dstJournalText);
    Assert.DoesNotContain(SecretAt(dstRoot, dstSite, "POSTGRES_CFG_PASSWORD"), dstJournalText);
  }

  private sealed class FailingWriteStream(Stream inner, long failAfter) : Stream
  {
    private long _written;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => inner.SetLength(value);
    public override void Flush() => inner.Flush();
    public override void Write(byte[] buffer, int offset, int count)
    {
      if (_written + count > failAfter) throw new IOException("No space left on device (ENOSPC)");
      inner.Write(buffer, offset, count);
      _written += count;
    }
    protected override void Dispose(bool disposing)
    {
      if (disposing) inner.Dispose();
      base.Dispose(disposing);
    }
  }
}
