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

  public static void Materialize(InstallationPlan plan, SecretStore store)
  {
    foreach (var instance in plan.Instances)
      MaterializeInstance(plan, instance, store);
  }

  public static void EnsureSecrets(InstallationPlan plan, SecretStore store)
  {
    foreach (var instance in plan.Instances)
    {
      foreach (var (_, relative) in instance.SecretRefs)
      {
        var kind = relative.EndsWith("whep-session.key", StringComparison.Ordinal)
          ? SecretKind.Base64Key
          : SecretKind.Hex;
        store.EnsureSecret(relative, kind);
      }
    }
  }

  private static void MaterializeInstance(
    InstallationPlan plan, InstanceStatePlan instance, SecretStore store)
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
      WriteServiceEnv(plan, instance, service, secrets, store);
    WriteSidecars(plan, instance, secrets, store);
    WriteComponents(plan, instance, secrets, store);
    if (instance.Role == "site")
      WriteKeycloakEnv(plan, instance, secrets, store);
    if (instance.Role == "node" && instance.MediaMtx)
      WriteMediaMtxEnv(instance, secrets, store);
  }

  private static Dictionary<string, string> ResolveSecrets(InstanceStatePlan instance, SecretStore store)
  {
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var (name, relative) in instance.SecretRefs)
      result[name] = store.ReadSecret(relative);
    return result;
  }

  private static void WriteServiceEnv(
    InstallationPlan plan, InstanceStatePlan instance, PlannedService service,
    Dictionary<string, string> secrets, SecretStore store)
  {
    var env = new SortedDictionary<string, string>(StringComparer.Ordinal);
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
    if (service.Key == "web-vms" && instance.Keycloak.TryGetValue("realm", out var realm) &&
        instance.Keycloak.TryGetValue("client", out var client))
    {
      env["KEYCLOAK_URL"] = $"http://127.0.0.1:{instance.Ports["keycloak.http"]}";
      env["KEYCLOAK_ADMIN_USER"] = instance.Keycloak["adminUsername"];
      env["KEYCLOAK_ADMIN_PASSWORD"] = secrets["KEYCLOAK_ADMIN_PASSWORD"];
      env["KEYCLOAK_REALM_NAME"] = realm;
      env["KEYCLOAK_CLIENT_ID"] = client;
    }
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
      var env = new SortedDictionary<string, string>(StringComparer.Ordinal)
      {
        ["DAPR_API_TOKEN"] = secrets[$"DAPR_API_TOKEN_{upperKey}"],
        ["APP_API_TOKEN"] = secrets[$"APP_API_TOKEN_{upperKey}"],
        ["DAPR_HOST_IP"] = "127.0.0.1",
      };
      store.WriteFile($"{instance.Paths["config"]}/{service.Key}.dapr.env", FormatEnv(env), secret: true);
      store.WriteFile($"{instance.Paths["secrets"]}/dapr/{service.Key}.api-token",
        secrets[$"DAPR_API_TOKEN_{upperKey}"] + "\n", secret: true);
      store.WriteFile($"{instance.Paths["secrets"]}/dapr/{service.Key}.app-token",
        secrets[$"APP_API_TOKEN_{upperKey}"] + "\n", secret: true);
    }
  }

  private static void WriteComponents(
    InstallationPlan plan, InstanceStatePlan instance, Dictionary<string, string> secrets, SecretStore store)
  {
    var postgresPort = plan.Resources.Ports["postgres"];
    var rabbitPort = plan.Resources.Ports["rabbitmq"];
    var components = instance.Paths["components"];

    if (instance.Databases.TryGetValue("state", out var stateDb))
    {
      var stateUser = instance.DatabaseRoles["state"];
      var statePass = secrets["POSTGRES_STATE_PASSWORD"];
      var conn = string.Join(' ',
        $"host={PgValue("127.0.0.1")}",
        $"port={postgresPort}",
        $"user={PgValue(stateUser)}",
        $"password={PgValue(statePass)}",
        $"database={PgValue(stateDb)}",
        "sslmode=disable");
      store.WriteFile($"{components}/statestore.yaml", $$"""
        apiVersion: dapr.io/v1alpha1
        kind: Component
        metadata:
          name: statestore
        spec:
          type: state.postgresql
          version: v1
          initTimeout: 30s
          metadata:
          - name: connectionString
            value: {{YamlString(conn)}}
          - name: actorStateStore
            value: "true"
          - name: keyPrefix
            value: "name"

        """, secret: true);
    }

    var brokerUser = instance.Broker["user"];
    var brokerPass = secrets["RABBITMQ_DEFAULT_PASS"];
    var vhost = instance.Broker["vhost"];
    var path = vhost is "" or "/" ? "/" : "/" + Uri.EscapeDataString(vhost);
    var url = $"amqp://{Uri.EscapeDataString(brokerUser)}:{Uri.EscapeDataString(brokerPass)}@127.0.0.1:{rabbitPort}{path}";
    store.WriteFile($"{components}/orderpubsub.yaml", $$"""
      apiVersion: dapr.io/v1alpha1
      kind: Component
      metadata:
        name: orderpubsub
      spec:
        type: pubsub.rabbitmq
        version: v1
        initTimeout: 30s
        metadata:
        - name: connectionString
          value: {{YamlString(url)}}
        - name: durable
          value: "true"
        - name: deletedWhenUnused
          value: "false"
        - name: maxLen
          value: "10000"
        - name: ttlInSeconds
          value: "3600"

      """, secret: true);
  }

  private static void WriteKeycloakEnv(
    InstallationPlan plan, InstanceStatePlan instance, Dictionary<string, string> secrets, SecretStore store)
  {
    if (!instance.Databases.TryGetValue("keycloak", out var db)) return;
    var env = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["KC_DB_URL"] = $"jdbc:postgresql://127.0.0.1:{plan.Resources.Ports["postgres"]}/{db}",
      ["KC_DB_USERNAME"] = instance.DatabaseRoles["keycloak"],
      ["KC_DB_PASSWORD"] = secrets["POSTGRES_KEYCLOAK_PASSWORD"],
      ["KC_HTTP_HOST"] = "127.0.0.1",
      ["KC_HTTP_PORT"] = instance.Ports["keycloak.http"].ToString(),
      ["KC_BOOTSTRAP_ADMIN_USERNAME"] = instance.Keycloak["adminUsername"],
      ["KC_BOOTSTRAP_ADMIN_PASSWORD"] = secrets["KEYCLOAK_ADMIN_PASSWORD"],
      ["KEYCLOAK_REALM_NAME"] = instance.Keycloak["realm"],
      ["KEYCLOAK_CLIENT_ID"] = instance.Keycloak["client"],
    };
    store.WriteFile($"{instance.Paths["config"]}/keycloak.env", FormatEnv(env), secret: true);
  }

  private static void WriteMediaMtxEnv(
    InstanceStatePlan instance, Dictionary<string, string> secrets, SecretStore store)
  {
    var env = new SortedDictionary<string, string>(StringComparer.Ordinal)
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
    };
    store.WriteFile($"{instance.Paths["config"]}/mediamtx.env", FormatEnv(env), secret: true);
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
