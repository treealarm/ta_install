using System.Text;

namespace TaVms.Install;

/// <summary>Writes the per-instance secret files, per-service env files, Dapr components and
/// sidecar configuration from a plan. Everything derived here is idempotent: secrets that already
/// exist are kept, and generated files are replaced atomically with owner-only permissions.</summary>
public static class ServiceMaterializer
{
  private static readonly Dictionary<string, string[]> ServiceDatabases = new(StringComparer.Ordinal)
  {
    ["vmscfg"] = ["cfg"],
    ["vmsmap"] = ["map"],
    ["vmsanalytics"] = ["analytics"],
    ["vmsfs"] = ["fs"],
  };

  public static void Materialize(InstallationPlan plan, SecretStore store, IReadOnlyDictionary<string, string>? baseEnv = null)
  {
    foreach (var instance in plan.Instances)
      MaterializeInstance(plan, instance, store, baseEnv);
  }

  /// <summary>Environment keys that are configuration, not credentials: a service may receive
  /// them from the shared defaults, while passwords, keys, tokens and broker/database credentials
  /// come only from the instance's own plan and secret references.</summary>
  public static bool IsShareableBaseVariable(string key)
  {
    if (key.StartsWith("POSTGRES_", StringComparison.Ordinal) ||
        key.StartsWith("RABBITMQ_", StringComparison.Ordinal) ||
        key.StartsWith("KEYCLOAK_", StringComparison.Ordinal) ||
        key.StartsWith("TAVMS_", StringComparison.Ordinal) ||
        key.StartsWith("VMS_MTX_", StringComparison.Ordinal))
      return false;
    if (key.StartsWith("DAPR_", StringComparison.Ordinal))
    {
      // App-id variables are configuration; tokens, ports and addresses are per instance/sidecar.
      return key is "DAPR_STATE_STORE_NAME" ||
             key.EndsWith("_APP_ID", StringComparison.Ordinal) ||
             key.EndsWith("_APP_IDS", StringComparison.Ordinal);
    }
    foreach (var secret in new[] { "PASS", "SECRET", "TOKEN", "_KEY", "SIGNING", "COOKIE" })
    {
      if (key.Contains(secret, StringComparison.OrdinalIgnoreCase)) return false;
    }
    return true;
  }

  /// <summary>
  /// Writes each Site's Keycloak realm import with the generated application-realm administrator
  /// password substituted. The secret-free render output stays placeholder-bearing; the deployed
  /// file under the instance's config directory is owner-only and holds the real value.
  /// </summary>
  public static void WriteKeycloakRealmFiles(InstallationPlan plan, SecretStore store, string assetsDir)
  {
    var templatePath = Path.Combine(assetsDir.Replace('/', Path.DirectorySeparatorChar), "keycloak", "realm.json");
    if (!File.Exists(templatePath))
      throw new ManifestException($"render asset 'keycloak/realm.json' is missing under '{assetsDir}'");
    var template = File.ReadAllText(templatePath).ReplaceLineEndings("\n");
    foreach (var instance in plan.Instances.Where(i =>
               i.Role == "site" && i.Databases.ContainsKey("keycloak")))
    {
      var secrets = ResolveSecrets(instance, store.ReadSecret);
      var realm = PlatformRenderers.RenderRealm(instance, template,
        secrets["KEYCLOAK_REALM_ADMIN_PASSWORD"]);
      store.WriteFile($"instances/{instance.Slot}/config/keycloak-realm.json", realm, secret: true);
    }
  }

  public static IReadOnlyList<string> DatabaseKeysFor(string serviceKey) =>
    ServiceDatabases.TryGetValue(serviceKey, out var keys) ? keys : [];

  public static void EnsureSecrets(InstallationPlan plan, SecretStore store)
  {
    foreach (var instance in plan.Instances)
    {
      foreach (var (_, relative) in instance.SecretRefs)
      {
        var kind = relative.EndsWith("whep-session.key", StringComparison.Ordinal) ||
                   relative.EndsWith("backup-recovery.key", StringComparison.Ordinal)
          ? SecretKind.Base64Key
          : SecretKind.Hex;
        store.EnsureSecret(relative, kind);
      }
    }
  }

  private static void MaterializeInstance(
    InstallationPlan plan, InstanceStatePlan instance, SecretStore store,
    IReadOnlyDictionary<string, string>? baseEnv)
  {
    foreach (var (key, path) in instance.Paths)
    {
      if (key == "resolver") continue; // a SQLite file, not a directory
      var secret = key is "secrets" or "config" or "components" or "staging" or "root";
      store.EnsureDirectory(path, secret: secret);
    }
    if (instance.Paths.TryGetValue("resolver", out var resolver))
      store.EnsureDirectory(Path.GetDirectoryName(resolver)!.Replace('\\', '/'), secret: true);
    if (instance.Paths.TryGetValue("components", out var components) &&
        Path.GetDirectoryName(components) is { Length: > 0 } daprDir)
      store.EnsureDirectory(daprDir.Replace('\\', '/'), secret: true);
    foreach (var path in plan.Resources.Paths.Values)
      store.EnsureDirectory(path, secret: path.EndsWith("/secrets", StringComparison.Ordinal));

    var secrets = ResolveSecrets(instance, store);
    foreach (var service in instance.Services)
      WriteServiceEnv(plan, instance, service, secrets, store, baseEnv);
    WriteSidecars(plan, instance, secrets, store);
    WriteComponents(plan, instance, secrets, store);
    if (instance.Role == "site")
      WriteKeycloakEnv(plan, instance, secrets, store);
    if (instance.Role == "node" && instance.MediaMtx)
      WriteMediaMtxEnv(instance, secrets, store);
  }

  private static Dictionary<string, string> ResolveSecrets(InstanceStatePlan instance, SecretStore store) =>
    ResolveSecrets(instance, store.ReadSecret);

  /// <summary>Resolves every secret reference of an instance through the caller's reader, so that
  /// platform renderers use the same names and files as the materialized configuration.</summary>
  public static Dictionary<string, string> ResolveSecrets(
    InstanceStatePlan instance, Func<string, string> readSecret)
  {
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var (name, relative) in instance.SecretRefs)
      result[name] = readSecret(relative);
    return result;
  }

  /// <summary>The exact environment one service receives: shareable base settings, the instance's
  /// own non-credential variables, its own database block, ports and tokens, and nothing of its
  /// neighbours (no other database, broker or contour credential).</summary>
  public static SortedDictionary<string, string> BuildServiceEnv(
    InstallationPlan plan, InstanceStatePlan instance, PlannedService service,
    Dictionary<string, string> secrets, IReadOnlyDictionary<string, string>? baseEnv)
  {
    var env = new SortedDictionary<string, string>(StringComparer.Ordinal);
    if (baseEnv is not null)
    {
      foreach (var (key, value) in baseEnv)
      {
        if (IsShareableBaseVariable(key)) env[key] = value;
      }
    }
    foreach (var (key, value) in instance.Env)
    {
      if (key.EndsWith("_DB", StringComparison.Ordinal) || key.EndsWith("_USER", StringComparison.Ordinal))
        continue;
      if (key is "RABBITMQ_VHOST" or "RABBITMQ_USER" or "KEYCLOAK_REALM_NAME" or
          "KEYCLOAK_CLIENT_ID" or "KEYCLOAK_PORT")
      {
        if (service.Key != "web-vms") continue;
      }
      env[key] = value;
    }
    env["APP_ID"] = service.AppId;
    env["DAPR_GRPC_PORT"] = instance.Ports[$"{service.Key}.dapr-grpc"].ToString();
    env["DAPR_HTTP_PORT"] = instance.Ports[$"{service.Key}.dapr-http"].ToString();
    if (instance.Ports.TryGetValue($"{service.Key}.app", out var appPort) &&
        PlatformCatalog.TryFor(service.Key, out var platformService))
      env[platformService.PortVariable] = appPort.ToString();
    if (service.Key == "roitrc" && instance.Paths.TryGetValue("root", out var instanceRoot))
      env["ROI_ALLOWED_ROOTS"] = instanceRoot;
    if (instance.Role == "node" && !string.IsNullOrEmpty(instance.ServerId) &&
        service.Key is "vmsonvif" or "vmsonvif-actors" or "vmsanalytics")
      env["OWN_SERVER_ID"] = instance.ServerId;

    // Only the service that seeds the MediaMTX row gets its credentials; every other service
    // reads the row from VmsCfg. A site without a local MediaMTX has none.
    if (service.Key == "vmscfg" && instance.MediaMtx &&
        secrets.TryGetValue("VMS_MEDIAMTX_PUBLISH_PASS", out var publishPass) &&
        secrets.TryGetValue("VMS_MEDIAMTX_READ_PASS", out var readPass))
    {
      env["VMS_MTX_HOST"] = "127.0.0.1";
      env["VMS_MTX_RTSP_PORT"] = instance.Ports["mediamtx.rtsp"].ToString();
      env["VMS_MTX_WEBRTC_PORT"] = instance.Ports["mediamtx.webrtc"].ToString();
      env["VMS_MTX_API_PORT"] = instance.Ports["mediamtx.api"].ToString();
      env["VMS_MEDIAMTX_PUBLISH_USER"] = $"publish-{instance.Slot}";
      env["VMS_MEDIAMTX_PUBLISH_PASS"] = publishPass;
      env["VMS_MEDIAMTX_READ_USER"] = $"read-{instance.Slot}";
      env["VMS_MEDIAMTX_READ_PASS"] = readPass;
    }

    var upperKey = service.Key.ToUpperInvariant().Replace('-', '_');
    env["DAPR_API_TOKEN"] = secrets[$"DAPR_API_TOKEN_{upperKey}"];
    env["APP_API_TOKEN"] = secrets[$"APP_API_TOKEN_{upperKey}"];

    if (ServiceDatabases.TryGetValue(service.Key, out var dbKeys))
    {
      var postgresPort = plan.Resources.Ports["postgres"].ToString();
      env["POSTGRES_HOST"] = "127.0.0.1";
      env["POSTGRES_PORT"] = postgresPort;
      foreach (var dbKey in dbKeys)
      {
        if (!instance.Databases.TryGetValue(dbKey, out var dbName)) continue;
        var upper = dbKey.ToUpperInvariant();
        var role = instance.DatabaseRoles[dbKey];
        var password = secrets[$"POSTGRES_{upper}_PASSWORD"];
        env[$"POSTGRES_{upper}_HOST"] = "127.0.0.1";
        env[$"POSTGRES_{upper}_PORT"] = postgresPort;
        env[$"POSTGRES_{upper}_USER"] = role;
        env[$"POSTGRES_{upper}_PASSWORD"] = password;
        env[$"POSTGRES_{upper}_DB"] = dbName;
        if (dbKey == dbKeys[0])
        {
          env["POSTGRES_USER"] = role;
          env["POSTGRES_PASSWORD"] = password;
          env[$"POSTGRES_{upper}_DB"] = dbName;
        }
      }
    }
    if (service.Key == "web-vms" && secrets.TryGetValue("VMS_WHEP_SESSION_KEY", out var whepKey))
      env["VMS_WHEP_SESSION_KEY"] = whepKey;
    if (service.Key == "web-vms" && instance.Keycloak.TryGetValue("realm", out var realm) &&
        instance.Keycloak.TryGetValue("client", out var client))
    {
      env["KEYCLOAK_URL"] = $"http://127.0.0.1:{instance.Ports["keycloak.http"]}";
      env["KEYCLOAK_ADMIN_USER"] = instance.Keycloak["adminUsername"];
      env["KEYCLOAK_ADMIN_PASSWORD"] = secrets["KEYCLOAK_ADMIN_PASSWORD"];
      env["KEYCLOAK_REALM_NAME"] = realm;
      env["KEYCLOAK_CLIENT_ID"] = client;
    }
    return env;
  }

  private static void WriteServiceEnv(
    InstallationPlan plan, InstanceStatePlan instance, PlannedService service,
    Dictionary<string, string> secrets, SecretStore store,
    IReadOnlyDictionary<string, string>? baseEnv)
  {
    var env = BuildServiceEnv(plan, instance, service, secrets, baseEnv);
    store.WriteFile($"{instance.Paths["config"]}/{service.Key}.env", FormatEnv(env), secret: true);
  }

  private static void WriteSidecars(
    InstallationPlan plan, InstanceStatePlan instance, Dictionary<string, string> secrets, SecretStore store)
  {
    var daprDir = Path.GetDirectoryName(instance.Paths["components"])!.Replace('\\', '/');
    var configYaml = $$"""
      apiVersion: dapr.io/v1alpha1
      kind: Configuration
      metadata:
        name: {{instance.Slot}}
      spec:
        nameResolution:
          component: "sqlite"
          version: "v1"
          configuration:
            connectionString: {{YamlString(Path.GetFullPath(store.Resolve(instance.Paths["resolver"]))) }}

      """;
    store.WriteFile($"{daprDir}/config.yaml", configYaml, secret: true);

    foreach (var service in instance.Services)
    {
      var upperKey = service.Key.ToUpperInvariant().Replace('-', '_');
      var env = BuildSidecarEnv(service, secrets);
      store.WriteFile($"{instance.Paths["config"]}/{service.Key}.dapr.env", FormatEnv(env), secret: true);
      store.WriteFile($"{instance.Paths["secrets"]}/dapr/{service.Key}.api-token",
        secrets[$"DAPR_API_TOKEN_{upperKey}"] + "\n", secret: true);
      store.WriteFile($"{instance.Paths["secrets"]}/dapr/{service.Key}.app-token",
        secrets[$"APP_API_TOKEN_{upperKey}"] + "\n", secret: true);
    }
  }

  public static SortedDictionary<string, string> BuildSidecarEnv(
    PlannedService service, Dictionary<string, string> secrets)
  {
    var upperKey = service.Key.ToUpperInvariant().Replace('-', '_');
    return new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["DAPR_API_TOKEN"] = secrets[$"DAPR_API_TOKEN_{upperKey}"],
      ["APP_API_TOKEN"] = secrets[$"APP_API_TOKEN_{upperKey}"],
      ["DAPR_HOST_IP"] = "127.0.0.1",
    };
  }

  private static void WriteComponents(
    InstallationPlan plan, InstanceStatePlan instance, Dictionary<string, string> secrets, SecretStore store)
  {
    var postgresPort = plan.Resources.Ports["postgres"];
    var rabbitPort = plan.Resources.Ports["rabbitmq"];
    var components = instance.Paths["components"];

    var stateStore = RenderStateStoreYaml(instance, secrets, "127.0.0.1", postgresPort, literal: true);
    if (stateStore is not null)
      store.WriteFile($"{components}/statestore.yaml", stateStore, secret: true);
    store.WriteFile($"{components}/orderpubsub.yaml",
      RenderPubSubYaml(instance, secrets, "127.0.0.1", rabbitPort, literal: true), secret: true);
  }

  public static string? RenderStateStoreYaml(
    InstanceStatePlan instance, Dictionary<string, string> secrets, string host, int port,
    bool literal = true, string? secretName = null, string? secretKey = null)
  {
    if (!instance.Databases.TryGetValue("state", out var stateDb)) return null;
    var stateUser = instance.DatabaseRoles["state"];
    var statePass = secrets["POSTGRES_STATE_PASSWORD"];
    var lines = new List<string>
    {
      "apiVersion: dapr.io/v1alpha1",
      "kind: Component",
      "metadata:",
      "  name: statestore",
      "spec:",
      "  type: state.postgresql",
      "  version: v1",
      "  initTimeout: 30s",
      "  metadata:",
      "  - name: connectionString",
    };
    if (literal)
    {
      var conn = StateStoreConnectionString(instance, secrets, host, port);
      lines.Add($"    value: {YamlString(conn)}");
    }
    else
    {
      lines.Add("    secretKeyRef:");
      lines.Add($"      name: {YamlString(secretName ?? throw new ArgumentNullException(nameof(secretName)))}");
      lines.Add($"      key: {YamlString(secretKey ?? throw new ArgumentNullException(nameof(secretKey)))}");
    }
    lines.AddRange([
      "  - name: actorStateStore",
      "    value: \"true\"",
      "  - name: keyPrefix",
      "    value: \"name\"",
      "",
    ]);
    return string.Join('\n', lines);
  }

  public static string StateStoreConnectionString(
    InstanceStatePlan instance, Dictionary<string, string> secrets, string host, int port)
  {
    var stateDb = instance.Databases["state"];
    var stateUser = instance.DatabaseRoles["state"];
    var statePass = secrets["POSTGRES_STATE_PASSWORD"];
    return string.Join(' ',
      $"host={PgValue(host)}",
      $"port={port}",
      $"user={PgValue(stateUser)}",
      $"password={PgValue(statePass)}",
      $"database={PgValue(stateDb)}",
      "sslmode=disable");
  }

  public static string PubSubUrl(
    InstanceStatePlan instance, Dictionary<string, string> secrets, string host, int port)
  {
    var brokerUser = instance.Broker["user"];
    var brokerPass = secrets["RABBITMQ_DEFAULT_PASS"];
    var vhost = instance.Broker["vhost"];
    var path = vhost is "" or "/" ? "/" : "/" + Uri.EscapeDataString(vhost);
    return $"amqp://{Uri.EscapeDataString(brokerUser)}:{Uri.EscapeDataString(brokerPass)}@{host}:{port}{path}";
  }

  public static string RenderPubSubYaml(
    InstanceStatePlan instance, Dictionary<string, string> secrets, string host, int port,
    bool literal = true, string? secretName = null, string? secretKey = null)
  {
    var url = PubSubUrl(instance, secrets, host, port);
    var lines = new List<string>
    {
      "apiVersion: dapr.io/v1alpha1",
      "kind: Component",
      "metadata:",
      "  name: orderpubsub",
      "spec:",
      "  type: pubsub.rabbitmq",
      "  version: v1",
      "  initTimeout: 30s",
      "  metadata:",
      "  - name: connectionString",
    };
    if (literal)
    {
      lines.Add($"    value: {YamlString(url)}");
    }
    else
    {
      lines.Add("    secretKeyRef:");
      lines.Add($"      name: {YamlString(secretName ?? throw new ArgumentNullException(nameof(secretName)))}");
      lines.Add($"      key: {YamlString(secretKey ?? throw new ArgumentNullException(nameof(secretKey)))}");
    }
    lines.AddRange([
      "  - name: durable",
      "    value: \"true\"",
      "  - name: deletedWhenUnused",
      "    value: \"false\"",
      "  - name: maxLen",
      "    value: \"10000\"",
      "  - name: ttlInSeconds",
      "    value: \"3600\"",
      "",
    ]);
    return string.Join('\n', lines);
  }

  public static SortedDictionary<string, string>? BuildKeycloakEnv(
    InstallationPlan plan, InstanceStatePlan instance, Dictionary<string, string> secrets)
  {
    if (!instance.Databases.TryGetValue("keycloak", out var db)) return null;
    return new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["KC_DB"] = "postgres",
      ["KC_DB_URL"] = $"jdbc:postgresql://127.0.0.1:{plan.Resources.Ports["postgres"]}/{db}",
      ["KC_DB_USERNAME"] = instance.DatabaseRoles["keycloak"],
      ["KC_DB_PASSWORD"] = secrets["POSTGRES_KEYCLOAK_PASSWORD"],
      ["KC_HTTP_ENABLED"] = "true",
      ["KC_HTTP_HOST"] = "127.0.0.1",
      ["KC_HTTP_PORT"] = instance.Ports["keycloak.http"].ToString(),
      ["KC_HOSTNAME_STRICT"] = "false",
      ["KC_CACHE"] = "local",
      ["JAVA_OPTS_KC_HEAP"] = "-Xms64m -Xmx512m",
      ["KC_BOOTSTRAP_ADMIN_USERNAME"] = instance.Keycloak["adminUsername"],
      ["KC_BOOTSTRAP_ADMIN_PASSWORD"] = secrets["KEYCLOAK_ADMIN_PASSWORD"],
      ["KEYCLOAK_REALM_NAME"] = instance.Keycloak["realm"],
      ["KEYCLOAK_CLIENT_ID"] = instance.Keycloak["client"],
    };
  }

  private static void WriteKeycloakEnv(
    InstallationPlan plan, InstanceStatePlan instance, Dictionary<string, string> secrets, SecretStore store)
  {
    var env = BuildKeycloakEnv(plan, instance, secrets);
    if (env is null) return;
    store.WriteFile($"{instance.Paths["config"]}/keycloak.env", FormatEnv(env), secret: true);
  }

  public static SortedDictionary<string, string> BuildMediaMtxEnv(
    InstanceStatePlan instance, Dictionary<string, string> secrets) =>
    new(StringComparer.Ordinal)
    {
      ["MTX_AUTHINTERNALUSERS_0_USER"] = $"publish-{instance.Slot}",
      ["MTX_AUTHINTERNALUSERS_0_PASS"] = secrets["VMS_MEDIAMTX_PUBLISH_PASS"],
      ["MTX_AUTHINTERNALUSERS_1_USER"] = $"read-{instance.Slot}",
      ["MTX_AUTHINTERNALUSERS_1_PASS"] = secrets["VMS_MEDIAMTX_READ_PASS"],
      ["MTX_RTSPADDRESS"] = $"127.0.0.1:{instance.Ports["mediamtx.rtsp"]}",
      ["MTX_WEBRTCADDRESS"] = $"127.0.0.1:{instance.Ports["mediamtx.webrtc"]}",
      ["MTX_APIADDRESS"] = $"127.0.0.1:{instance.Ports["mediamtx.api"]}",
      ["MTX_RTPADDRESS"] = $"127.0.0.1:{instance.Ports["mediamtx.rtp-udp"]}",
      ["MTX_RTCPADDRESS"] = $"127.0.0.1:{instance.Ports["mediamtx.rtcp-udp"]}",
      ["MTX_WEBRTCLOCALUDPADDRESS"] = $"127.0.0.1:{instance.Ports["mediamtx.ice-udp"]}",
      ["MTX_RTMP"] = "no",
      ["MTX_HLS"] = "no",
      ["MTX_SRT"] = "no",
      ["MTX_MOQ"] = "no",
    };

  private static void WriteMediaMtxEnv(
    InstanceStatePlan instance, Dictionary<string, string> secrets, SecretStore store)
  {
    store.WriteFile($"{instance.Paths["config"]}/mediamtx.env",
      FormatEnv(BuildMediaMtxEnv(instance, secrets)), secret: true);
  }

  public static string FormatEnv(SortedDictionary<string, string> env)
  {
    var builder = new StringBuilder();
    foreach (var (key, value) in env)
    {
      if (value.Contains('\n'))
        throw new ManifestException($"the value of {key} would span lines");
      builder.Append(key).Append('=').Append(Quote(value)).Append('\n');
    }
    return builder.ToString();
  }

  private static string Quote(string value)
  {
    if (value.Length == 0) return "";
    if (!value.Any(c => char.IsWhiteSpace(c) || c is '#' or '"' or '\''))
      return value;
    if (!value.Contains('"')) return $"\"{value}\"";
    if (!value.Contains('\'')) return $"'{value}'";
    throw new ManifestException("a value holding both quote kinds cannot be written to an env file");
  }

  private static string PgValue(string value) =>
    "'" + value.Replace(@"\", @"\\").Replace("'", @"\'") + "'";

  private static string YamlString(string value)
  {
    var builder = new StringBuilder("\"");
    foreach (var ch in value)
    {
      builder.Append(ch switch
      {
        '\\' => @"\\",
        '"' => "\\\"",
        _ => ch.ToString(),
      });
    }
    return builder.Append('"').ToString();
  }
}
