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
public sealed class SiteBackupTaskTests : IDisposable
{
  private const string AdminDsnVariable = "TAVMS_BACKUP_TEST_ADMIN_DSN";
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

  private void ProvisionFreshDatabases(string root, InstanceStatePlan site, int port)
  {
    _ = port;
    using var admin = AdminConnection();
    foreach (var (key, name) in site.Databases.OrderBy(kv => kv.Key, StringComparer.Ordinal))
    {
      var role = site.DatabaseRoles[key];
      var password = SecretAt(root, site, $"POSTGRES_{key.ToUpperInvariant()}_PASSWORD");
      using (var roleExists = new NpgsqlCommand("SELECT 1 FROM pg_roles WHERE rolname = @role;", admin))
      {
        roleExists.Parameters.AddWithValue("role", role);
        if (roleExists.ExecuteScalar() is null)
        {
          using var createRole = new NpgsqlCommand(
            $"CREATE ROLE \"{role.Replace("\"", "\"\"")}\" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE;", admin);
          createRole.ExecuteNonQuery();
        }
      }
      using (var pw = new NpgsqlCommand(
        $"ALTER ROLE \"{role.Replace("\"", "\"\"")}\" LOGIN PASSWORD '{password.Replace("'", "''")}';", admin))
        pw.ExecuteNonQuery();
      using (var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE);", admin))
        drop.ExecuteNonQuery();
      using (var create = new NpgsqlCommand(
        $"CREATE DATABASE \"{name}\" OWNER \"{role.Replace("\"", "\"\"")}\";", admin))
        create.ExecuteNonQuery();
      if (!_databases.Contains(name)) _databases.Add(name);
      if (!_roles.Contains(role)) _roles.Add(role);
    }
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
  public void Site_backup_exports_an_encrypted_bundle_and_restore_verifies_tree_rights_realm_and_site_id()
  {
    if (string.IsNullOrWhiteSpace(AdminDsn))
      return;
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
    ProvisionFreshDatabases(srcRoot, srcSite, port);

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
      CREATE TABLE objects (id uuid PRIMARY KEY, parent_id uuid, name text NOT NULL);
      INSERT INTO objects VALUES ('{ObjectRoot}', NULL, 'Building'), ('{ObjectChild}', '{ObjectRoot}', 'Hall');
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
    Execute(ConnectionString(srcRoot, srcSite, "keycloak", port), $$"""
      CREATE TABLE realm (id text PRIMARY KEY, name text NOT NULL);
      CREATE TABLE user_entity (id text PRIMARY KEY, realm_id text NOT NULL, username text NOT NULL);
      CREATE TABLE credential (id text PRIMARY KEY, user_id text NOT NULL);
      CREATE TABLE keycloak_role (id text PRIMARY KEY, realm_id text NOT NULL, name text NOT NULL);
      CREATE TABLE client (id text PRIMARY KEY, realm_id text NOT NULL, client_id text NOT NULL);
      CREATE TABLE component (id text PRIMARY KEY, parent_id text NOT NULL, provider_id text NOT NULL, config text NOT NULL);
      INSERT INTO realm VALUES ('realm-1', '{{RealmName}}');
      INSERT INTO user_entity VALUES ('u1', 'realm-1', 'admin');
      INSERT INTO credential VALUES ('c1', 'u1');
      INSERT INTO keycloak_role VALUES ('r1', 'realm-1', 'admin'), ('r2', 'realm-1', 'user');
      INSERT INTO client VALUES ('cl1', 'realm-1', 'web-ta1');
      INSERT INTO component VALUES ('k1', 'realm-1', 'rsa-generated', '{"privateKey":"abc"}'),
                                   ('k2', 'realm-1', 'aes-generated', '{"secret":"xyz"}');
      """);

    var targetDir = Path.Combine(_work, "backups");
    var backup = SiteBackupTask.Backup(srcRoot, "src-site", targetDir, "p7-42", Env);
    Assert.True(backup.Ok, backup.Error);
    Assert.True(File.Exists(backup.BundlePath));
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
    Assert.Contains(content.Manifest.Parts, p => p.Kind == "secret" && p.Name.Contains("db-cfg.password"));
    Assert.DoesNotContain(content.Manifest.Parts, p => p.Name.EndsWith("backup-recovery.key", StringComparison.Ordinal));
    Assert.Contains(content.Manifest.RecoveryJournal, e => e.Action == "bundle-created" && e.Success);

    // The clean stand is prepared after the source export: same database names and realm, but its
    // own newly generated credentials.
    var srcMapDsn = ConnectionString(srcRoot, srcSite, "map", port);
    var expectedObjectsDigest = QueryString(srcMapDsn,
      "SELECT md5(string_agg(id::text || ':' || coalesce(parent_id::text, '') || ':' || name, '|' ORDER BY id)) FROM objects;");
    var expectedRightsDigest = QueryString(srcMapDsn,
      "SELECT md5(string_agg(object_id::text || ':' || subject || ':' || action, '|' ORDER BY object_id, subject, action)) FROM rights;");
    DropDatabases();
    ProvisionFreshDatabases(dstRoot, dstSite, port);

    // Restoring with the wrong key fails before touching the clean target.
    var wrongKeyFile = Path.Combine(_work, "wrong.key");
    File.WriteAllText(wrongKeyFile, Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) + "\n");
    var wrong = SiteBackupTask.Restore(dstRoot, backup.BundlePath, wrongKeyFile, "src-site", Env);
    Assert.False(wrong.Ok);
    Assert.False(wrong.Verified);
    Assert.Contains("recovery key or corrupted", wrong.Error);

    var srcKeyFile = Path.Combine(_work, "src-recovery.key");
    File.WriteAllText(srcKeyFile, srcRecoveryKey + "\n");
    var dstKeyBefore = SecretAt(dstRoot, dstSite, SiteBackupTask.RecoveryKeySecret);
    var dstCfgSecretPath = Path.Combine(dstRoot, dstSite.SecretRefs["POSTGRES_CFG_PASSWORD"]);
    var dstCfgSecretBefore = File.ReadAllText(dstCfgSecretPath);

    var restore = SiteBackupTask.Restore(dstRoot, backup.BundlePath, srcKeyFile, "src-site", Env);
    Assert.True(restore.Ok, restore.Error);
    Assert.True(restore.Verified);
    Assert.Equal(SiteId, restore.SiteId);
    Assert.True(File.Exists(restore.JournalPath));

    var dstCfg = ConnectionString(dstRoot, dstSite, "cfg", port);
    Assert.Equal(SiteId, QueryString(dstCfg, "SELECT site_id::text FROM deployment WHERE id = 1;"));
    Assert.Equal("false", QueryString(dstCfg, "SELECT enrollment_open::text FROM deployment WHERE id = 1;"));
    Assert.Equal(0L, QueryLong(dstCfg, "SELECT count(*) FROM media_server_node WHERE active;"));
    var dstMap = ConnectionString(dstRoot, dstSite, "map", port);
    Assert.Equal(2L, QueryLong(dstMap, "SELECT count(*) FROM objects;"));
    Assert.Equal(2L, QueryLong(dstMap, "SELECT count(*) FROM rights;"));
    Assert.Equal(expectedObjectsDigest, QueryString(dstMap,
      "SELECT md5(string_agg(id::text || ':' || coalesce(parent_id::text, '') || ':' || name, '|' ORDER BY id)) FROM objects;"));
    Assert.Equal(expectedRightsDigest, QueryString(dstMap,
      "SELECT md5(string_agg(object_id::text || ':' || subject || ':' || action, '|' ORDER BY object_id, subject, action)) FROM rights;"));
    var dstKc = ConnectionString(dstRoot, dstSite, "keycloak", port);
    Assert.Equal(RealmName, QueryString(dstKc, "SELECT name FROM realm;"));
    Assert.Equal(1L, QueryLong(dstKc, "SELECT count(*) FROM user_entity;"));
    Assert.Equal(1L, QueryLong(dstKc, "SELECT count(*) FROM credential;"));
    Assert.Equal(2L, QueryLong(dstKc, "SELECT count(*) FROM keycloak_role;"));
    Assert.Equal(2L, QueryLong(dstKc,
      "SELECT count(*) FROM component WHERE config LIKE '%privateKey%' OR config LIKE '%secret%';"));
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
    ProvisionFreshDatabases(dstRoot, dstSite, port);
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
}
