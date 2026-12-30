using System.Text.Json;
using System.Text.RegularExpressions;

namespace TaVms.Install;

/// <summary>
/// Explicit import of the pre-47a layout (site.env / .env + services.json) into manifest v1.
/// It never runs on its own: only `import-legacy` calls it, and it preserves the existing names,
/// ports and data locations. A legacy `core` is imported as Site + Node, never as a network core.
/// </summary>
public static partial class LegacyImporter
{
  [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant)]
  private static partial Regex Variable();

  private sealed class ServicesFile
  {
    public List<AppEntry>? Apps { get; set; }
  }

  private sealed class AppEntry
  {
    public string? AppId { get; set; }
    public JsonElement AppPort { get; set; }
    public int DaprHttpPort { get; set; }
    public int DaprGrpcPort { get; set; }
    public int DaprInternalGrpcPort { get; set; }
    public int MetricsPort { get; set; }
    public List<string>? Roles { get; set; }
  }

  private sealed record ResolvedApp(
    string AppId,
    int AppPort,
    int DaprHttpPort,
    int DaprGrpcPort,
    int DaprInternalGrpcPort,
    int MetricsPort);

  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
  };

  public static ManifestDocument Import(
    string home, string data, string installationId, string? hostRole = null, bool? mediaMtxOverride = null)
  {
    if (string.IsNullOrWhiteSpace(installationId))
      throw new ManifestException(
        "legacy import needs an explicit installationId: the old layout has none, and nothing may derive one silently");
    Slug.Require(installationId, "installationId");

    var env = ReadEnvironment(home, data, out var sourceFiles);
    var role = (hostRole ?? env.GetValueOrDefault("TAVMS_ROLE") ?? "standalone").Trim().ToLowerInvariant();
    if (role is not ("standalone" or "core" or "node"))
      throw new ManifestException($"legacy TAVMS_ROLE '{role}' is not standalone, core or node");
    var nodeName = env.GetValueOrDefault("TAVMS_NODE_NAME") ?? "";
    var suffix = role == "node" && nodeName.Length > 0 ? "-" + nodeName : "";
    env["TAVMS_NODE_SUFFIX"] = suffix;
    env["TAVMS_ROLE"] = role;
    env.TryAdd("TAVMS_HOME", home);
    env.TryAdd("TAVMS_DATA", data);

    var servicesPath = FirstExisting(
      Path.Combine(home, "config", "services.json"),
      Path.Combine(home, "windows", "config", "services.json"))
      ?? throw new ManifestException($"no services.json under {home}/config or {home}/windows/config");
    var services = JsonSerializer.Deserialize<ServicesFile>(File.ReadAllText(servicesPath), Json)
      ?? throw new ManifestException($"{servicesPath}: empty services.json");

    var apps = new List<ResolvedApp>();
    foreach (var entry in services.Apps ?? [])
    {
      if (string.IsNullOrWhiteSpace(entry.AppId)) continue;
      var roles = entry.Roles;
      var runs = role == "node"
        ? roles is null || roles.Count == 0
        : roles is null || roles.Count == 0 || roles.Contains(role);
      if (!runs) continue;
      var id = Expand(entry.AppId, env);
      var port = ParsePort(Expand(PortText(entry.AppPort), env), $"{id}.appPort");
      apps.Add(new ResolvedApp(id, port, entry.DaprHttpPort, entry.DaprGrpcPort,
        entry.DaprInternalGrpcPort, entry.MetricsPort));
    }
    if (apps.Count == 0)
      throw new ManifestException($"{servicesPath}: no apps for role {role}");

    var pairs = ParsePairs(env.GetValueOrDefault("MEDIA_SERVER_PAIRS")
      ?? "vms:vmsfs:vmsonvif:vmslogger::vmsanalytics");
    // Old Linux node environments list the base pair names ("vms:vmsfs:...") while their
    // services.json expands the app ids with TAVMS_NODE_SUFFIX ("vms-hall", "vmsfs-hall", ...).
    // Resolve the pair to the app ids that node actually ran; a suffix already present is kept.
    string WithNodeSuffix(string id) =>
      id.Length == 0 || suffix.Length == 0 || id.EndsWith(suffix, StringComparison.Ordinal)
        ? id
        : id + suffix;
    var firstPair = pairs[0].Select(WithNodeSuffix).ToArray();
    var serverId = firstPair[0];
    var fsId = firstPair[1];
    var onvifId = firstPair[2];
    var loggerId = firstPair[3];
    var roiId = firstPair.Length >= 5 && firstPair[4].Length > 0 ? firstPair[4] : null;
    var analyticsId = firstPair.Length >= 6 ? firstPair[5] : "";

    var nodeLocalName = role == "node"
      ? (nodeName.Length > 0 ? nodeName : serverId.StartsWith("vms-", StringComparison.Ordinal) ? serverId[4..] : "main")
      : serverId == "vms" ? "main" : serverId.StartsWith("vms-", StringComparison.Ordinal) ? serverId[4..] : "main";
    if (nodeLocalName.Length > 0) Slug.Require(nodeLocalName, "legacy node local name");

    var dataRoot = NormalizePath(data);
    var logPath = NormalizePath(FirstNonEmpty(env.GetValueOrDefault("VMS_LOG_PATH"), "/data/logs"));
    var storagePath = NormalizePath(FirstNonEmpty(env.GetValueOrDefault("VMS_STORAGE_BASE_PATH"), "/data/media_storage"));
    var exportPath = NormalizePath(FirstNonEmpty(env.GetValueOrDefault("VMS_EXPORT_BASE_PATH"), "/data/exports"));

    var catalogNode = ServiceCatalog.ServicesFor("node", nodeLocalName, includeLegacy: true)
      .ToDictionary(s => s.Key, s => s.AppId, StringComparer.Ordinal);
    var nodeAppIdSet = new HashSet<string>(StringComparer.Ordinal);
    var actorsId = onvifId.StartsWith("vmsonvif", StringComparison.Ordinal)
      ? "vmsonvif-actors" + onvifId["vmsonvif".Length..]
      : "vmsonvif-actors" + suffix;
    var candidateNodeIds = new[]
    {
      serverId, fsId, onvifId, loggerId, analyticsId, roiId ?? "", actorsId,
      "analytics-worker" + suffix,
    };
    foreach (var id in candidateNodeIds)
    {
      if (!string.IsNullOrEmpty(id) && apps.Any(a => a.AppId == id)) nodeAppIdSet.Add(id);
    }
    if (role == "node")
    {
      // The old joined node ran its own web under the node suffix; a core's node part runs the
      // unsuffixed web-vms as part of its Site contour.
      var legacyNodeWebId = "web-vms" + suffix;
      if (apps.Any(a => a.AppId == legacyNodeWebId)) nodeAppIdSet.Add(legacyNodeWebId);
    }

    var siteApps = role == "node"
      ? []
      : apps.Where(a => !nodeAppIdSet.Contains(a.AppId)).ToList();
    var nodeApps = apps.Where(a => nodeAppIdSet.Contains(a.AppId)).ToList();
    if (role == "node" && nodeApps.Count == 0) nodeApps = apps;

    var nodeMediaMtx = mediaMtxOverride ??
                       (role == "node" || role is "standalone" or "core")
                       && env.GetValueOrDefault("TAVMS_MEDIAMTX") != "0";

    var instances = new List<ManifestInstance>();
    if (role != "node")
    {
      var siteResources = BuildSiteResources(env, siteApps, dataRoot, logPath, storagePath, exportPath, sourceFiles);
      instances.Add(new ManifestInstance
      {
        Role = "site",
        LocalName = "main",
        MediaMtx = false,
        Legacy = true,
        Resources = siteResources,
        SecretRefs = new Dictionary<string, string>(siteResources.SecretRefs ?? [], StringComparer.Ordinal),
      });
    }

    var nodeKey = role == "node"
      ? $"{installationId}/node/{nodeLocalName}"
      : $"{installationId}/node/{nodeLocalName}";
    var nodeResources = BuildNodeResources(env, nodeApps, nodeLocalName, serverId, roiId, pair5(
      serverId, fsId, onvifId, loggerId, analyticsId), dataRoot, logPath, storagePath, exportPath,
      mediaMtx: nodeMediaMtx, hostWide: role == "node", installationId: installationId, instanceKey: nodeKey,
      sourceFiles);
    instances.Add(new ManifestInstance
    {
      Role = "node",
      LocalName = nodeLocalName,
      MediaMtx = nodeMediaMtx,
      ServerId = serverId,
      RoiId = roiId,
      Pair = pair5(serverId, fsId, onvifId, loggerId, analyticsId),
      Legacy = true,
      Resources = nodeResources,
      SecretRefs = new Dictionary<string, string>(nodeResources.SecretRefs ?? [], StringComparer.Ordinal),
    });

    // A joined node's own PostgreSQL is described by its POSTGRES_FS_* block, not by the core's
    // POSTGRES_* values in the shared .env; the imported layout keeps the node's local port.
    var postgresPort = role == "node"
      ? ReadPort(env, "POSTGRES_FS_PORT", ReadPort(env, "POSTGRES_PORT", 5432))
      : ReadPort(env, "POSTGRES_PORT", 5432);
    var rabbitPort = ReadPort(env, "RABBITMQ_PORT", 5672);
    var managementPort = ReadPort(env, "RABBITMQ_MANAGEMENT_PORT", 15672);
    var infraPorts = new Dictionary<string, int>(StringComparer.Ordinal)
    {
      ["postgres"] = postgresPort,
      ["rabbitmq"] = rabbitPort,
      ["rabbitmq-management"] = managementPort,
      ["erlang-distribution"] = rabbitPort + 20000,
      ["epmd"] = 4369,
    };
    var infraPaths = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["root"] = $"{dataRoot}/infrastructure",
      ["postgres"] = $"{dataRoot}/postgres",
      ["rabbitmq"] = $"{dataRoot}/rabbitmq",
      ["secrets"] = $"{dataRoot}/distributed",
      ["logs"] = $"{dataRoot}/logs",
    };
    var infraNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["postgresService"] = "TaVms.Postgres",
      ["rabbitmqService"] = "TaVms.RabbitMQ",
      ["rabbitNodename"] = "tavms@localhost",
      ["postgresOsUser"] = "NetworkService",
      ["rabbitmqOsUser"] = "LocalSystem",
    };

    foreach (var instance in instances)
    {
      if (instance.Resources?.Env is null) continue;
      instance.Resources.Env["TAVMS_INSTALLATION_ID"] = installationId;
      instance.Resources.Env["TAVMS_INSTANCE_KEY"] = $"{installationId}/{instance.Role}/{instance.LocalName}";
    }

    return new ManifestDocument
    {
      FormatVersion = ManifestDocument.CurrentFormatVersion,
      InstallationId = installationId,
      Instances = instances,
      Resources = new InstallationResources
      {
        Profile = role is "standalone" or "core" ? "standalone" : "node",
        Ports = infraPorts,
        Paths = infraPaths,
        Names = infraNames,
      },
    };
  }

  private static List<string> pair5(string a, string b, string c, string d, string e) => [a, b, c, d, e];

  private static InstanceResources BuildSiteResources(
    Dictionary<string, string> env, List<ResolvedApp> apps, string dataRoot,
    string logs, string storage, string exports, HashSet<string> sourceFiles)
  {
    var services = ServiceCatalog.ServicesFor("site", "main", includeLegacy: true);
    var appIds = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var ports = new SortedDictionary<string, int>(StringComparer.Ordinal);
    foreach (var service in services)
    {
      var app = apps.FirstOrDefault(a => a.AppId == service.AppId);
      if (app is null) continue;
      appIds[service.Key] = app.AppId;
      ports[$"{service.Key}.app"] = app.AppPort;
      ports[$"{service.Key}.dapr-http"] = app.DaprHttpPort;
      ports[$"{service.Key}.dapr-grpc"] = app.DaprGrpcPort;
      ports[$"{service.Key}.dapr-internal"] = app.DaprInternalGrpcPort;
      ports[$"{service.Key}.metrics"] = app.MetricsPort;
    }
    ports["keycloak.http"] = ReadPort(env, "KEYCLOAK_PORT", 8080);
    ports["placement.grpc"] = ReadPort(env, "DAPR_PLACEMENT_PORT", 6050);

    var databases = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var roles = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var pgUser = env.GetValueOrDefault("POSTGRES_USER") ?? "postgres";
    foreach (var (key, value) in env)
    {
      if (!key.StartsWith("POSTGRES_", StringComparison.Ordinal) || !key.EndsWith("_DB", StringComparison.Ordinal))
        continue;
      if (key == "POSTGRES_FS_DB") continue;
      if (string.IsNullOrWhiteSpace(value)) continue;
      var dbKey = key["POSTGRES_".Length..^"_DB".Length].ToLowerInvariant();
      databases[dbKey] = value;
      roles[dbKey] = pgUser;
    }

    var broker = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["vhost"] = "/",
      ["user"] = env.GetValueOrDefault("RABBITMQ_DEFAULT_USER") ?? "vms",
    };
    var keycloak = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["realm"] = env.GetValueOrDefault("KEYCLOAK_REALM_NAME") ?? "myrealm",
      ["client"] = env.GetValueOrDefault("KEYCLOAK_CLIENT_ID") ?? "pubclient",
      ["adminUsername"] = env.GetValueOrDefault("KEYCLOAK_ADMIN_USER") ?? "admin",
      ["issuerPath"] = "realms/" + (env.GetValueOrDefault("KEYCLOAK_REALM_NAME") ?? "myrealm"),
    };

    var paths = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["root"] = dataRoot,
      ["data"] = dataRoot,
      ["storage"] = storage,
      ["exports"] = exports,
      ["logs"] = logs,
      ["secrets"] = $"{dataRoot}/distributed",
      ["components"] = $"{dataRoot}/dapr/components",
      ["resolver"] = $"{dataRoot}/dapr/nameresolution.db",
      ["config"] = $"{dataRoot}/config",
      ["staging"] = $"{dataRoot}/staging",
    };
    var names = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["composeProject"] = "ta_install",
      ["systemdPrefix"] = "tavms",
      ["windowsService"] = "TaVmsHost",
      ["controlPipe"] = "TaVmsHost.control",
      ["firewallGroup"] = "TreeAlarm VMS",
      ["registryKey"] = @"SOFTWARE\TreeAlarm\VMS",
      ["osUser"] = "LocalService",
      ["contour"] = "legacy",
    };

    var envOut = BaseLegacyEnv(env, "site", "main", "legacy", paths, databases, roles, broker, keycloak);
    var secretRefs = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["POSTGRES_PASSWORD"] = "site.env:POSTGRES_PASSWORD",
      ["RABBITMQ_DEFAULT_PASS"] = "site.env:RABBITMQ_DEFAULT_PASS",
      ["KEYCLOAK_ADMIN_PASSWORD"] = "site.env:KEYCLOAK_ADMIN_PASSWORD",
      ["VMS_WHEP_SESSION_KEY"] = "site.env:VMS_WHEP_SESSION_KEY",
    };
    return new InstanceResources
    {
      Contour = "legacy",
      Ports = new Dictionary<string, int>(ports, StringComparer.Ordinal),
      Paths = new Dictionary<string, string>(paths, StringComparer.Ordinal),
      Names = new Dictionary<string, string>(names, StringComparer.Ordinal),
      Databases = new Dictionary<string, string>(databases, StringComparer.Ordinal),
      DatabaseRoles = new Dictionary<string, string>(roles, StringComparer.Ordinal),
      Broker = new Dictionary<string, string>(broker, StringComparer.Ordinal),
      Keycloak = new Dictionary<string, string>(keycloak, StringComparer.Ordinal),
      AppIds = new Dictionary<string, string>(appIds, StringComparer.Ordinal),
      Env = new Dictionary<string, string>(envOut, StringComparer.Ordinal),
      SecretRefs = new Dictionary<string, string>(secretRefs, StringComparer.Ordinal),
    };
  }

  private static InstanceResources BuildNodeResources(
    Dictionary<string, string> env, List<ResolvedApp> apps, string localName,
    string serverId, string? roiId, List<string> pair, string dataRoot, string logs,
    string storage, string exports, bool mediaMtx, bool hostWide, string installationId,
    string instanceKey, HashSet<string> sourceFiles)
  {
    var services = ServiceCatalog.ServicesFor("node", localName, includeLegacy: true);
    var appIds = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var ports = new SortedDictionary<string, int>(StringComparer.Ordinal);
    foreach (var service in services)
    {
      var app = apps.FirstOrDefault(a => a.AppId == service.AppId);
      if (app is null) continue;
      appIds[service.Key] = app.AppId;
      ports[$"{service.Key}.app"] = app.AppPort;
      ports[$"{service.Key}.dapr-http"] = app.DaprHttpPort;
      ports[$"{service.Key}.dapr-grpc"] = app.DaprGrpcPort;
      ports[$"{service.Key}.dapr-internal"] = app.DaprInternalGrpcPort;
      ports[$"{service.Key}.metrics"] = app.MetricsPort;
    }
    if (mediaMtx)
    {
      ports["mediamtx.rtsp"] = 8554;
      ports["mediamtx.webrtc"] = 8889;
      ports["mediamtx.api"] = 9997;
      ports["mediamtx.rtp-udp"] = 8000;
      ports["mediamtx.rtcp-udp"] = 8001;
      ports["mediamtx.ice-udp"] = 8189;
    }

    var databases = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var roles = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var fsDb = env.GetValueOrDefault("POSTGRES_FS_DB");
    if (!string.IsNullOrWhiteSpace(fsDb))
    {
      databases["fs"] = fsDb;
      roles["fs"] = env.GetValueOrDefault("POSTGRES_FS_USER") ?? env.GetValueOrDefault("POSTGRES_USER") ?? "postgres";
    }

    // The broker and Keycloak of the old layout are the Site's; a joined node used the core's.
    var broker = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var keycloak = new SortedDictionary<string, string>(StringComparer.Ordinal);

    var paths = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["root"] = dataRoot,
      ["data"] = dataRoot,
      ["storage"] = storage,
      ["exports"] = exports,
      ["logs"] = logs,
      ["secrets"] = $"{dataRoot}/distributed",
      ["components"] = $"{dataRoot}/dapr/components",
      ["resolver"] = $"{dataRoot}/dapr/nameresolution.db",
      ["config"] = $"{dataRoot}/config",
      ["staging"] = $"{dataRoot}/staging",
    };
    var names = new SortedDictionary<string, string>(StringComparer.Ordinal);
    if (hostWide)
    {
      names["composeProject"] = "ta_install";
      names["systemdPrefix"] = "tavms";
      names["windowsService"] = "TaVmsHost";
      names["controlPipe"] = "TaVmsHost.control";
      names["firewallGroup"] = "TreeAlarm VMS";
      names["registryKey"] = @"SOFTWARE\TreeAlarm\VMS";
      names["osUser"] = "LocalService";
      names["contour"] = "legacy";
    }

    var mediaPair = $"{pair[0]}:{pair[1]}:{pair[2]}:{pair[3]}:{roiId ?? ""}:{pair[4]}";
    var envOut = BaseLegacyEnv(env, "node", localName, "legacy", paths, databases, roles,
      broker.Count > 0 ? broker : new SortedDictionary<string, string>(StringComparer.Ordinal)
      {
        ["vhost"] = env.GetValueOrDefault("RABBITMQ_VHOST") ?? "/",
        ["user"] = env.GetValueOrDefault("RABBITMQ_DEFAULT_USER") ?? "vms",
      }, keycloak);
    envOut["MEDIA_SERVER_PAIRS"] = mediaPair;
    envOut["TAVMS_SERVER_ID"] = serverId;
    envOut["TAVMS_MEDIAMTX"] = mediaMtx ? "1" : "0";

    var secretRefs = new SortedDictionary<string, string>(StringComparer.Ordinal);
    if (databases.ContainsKey("fs"))
    {
      // Linux keeps the block in node.env, Windows in site.env; record the file it actually came
      // from so a later cutover reads the right saved block.
      var passwordFile = sourceFiles
        .Where(file => File.ReadAllLines(file).Any(line =>
          line.TrimStart().StartsWith("POSTGRES_FS_PASSWORD=", StringComparison.Ordinal)))
        .Select(Path.GetFileName)
        .FirstOrDefault() ?? "node.env";
      secretRefs["POSTGRES_FS_PASSWORD"] = $"{passwordFile}:POSTGRES_FS_PASSWORD";
      envOut["POSTGRES_FS_HOST"] = env.GetValueOrDefault("POSTGRES_FS_HOST") ?? "127.0.0.1";
      envOut["POSTGRES_FS_PORT"] = env.GetValueOrDefault("POSTGRES_FS_PORT") ?? "5432";
    }
    if (mediaMtx)
    {
      secretRefs["VMS_MEDIAMTX_PUBLISH_PASS"] = "site.env:VMS_MEDIAMTX_PUBLISH_PASS";
      secretRefs["VMS_MEDIAMTX_READ_PASS"] = "site.env:VMS_MEDIAMTX_READ_PASS";
    }

    return new InstanceResources
    {
      Contour = "legacy",
      Ports = new Dictionary<string, int>(ports, StringComparer.Ordinal),
      Paths = new Dictionary<string, string>(paths, StringComparer.Ordinal),
      Names = names.Count > 0 ? new Dictionary<string, string>(names, StringComparer.Ordinal) : new Dictionary<string, string>(),
      Databases = new Dictionary<string, string>(databases, StringComparer.Ordinal),
      DatabaseRoles = new Dictionary<string, string>(roles, StringComparer.Ordinal),
      Broker = new Dictionary<string, string>(broker, StringComparer.Ordinal),
      Keycloak = new Dictionary<string, string>(keycloak, StringComparer.Ordinal),
      AppIds = new Dictionary<string, string>(appIds, StringComparer.Ordinal),
      Env = new Dictionary<string, string>(envOut, StringComparer.Ordinal),
      SecretRefs = new Dictionary<string, string>(secretRefs, StringComparer.Ordinal),
    };
  }

  private static SortedDictionary<string, string> BaseLegacyEnv(
    Dictionary<string, string> env, string role, string localName, string contour,
    SortedDictionary<string, string> paths, SortedDictionary<string, string> databases,
    SortedDictionary<string, string> roles, SortedDictionary<string, string> broker,
    SortedDictionary<string, string> keycloak)
  {
    var result = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["TAVMS_INSTALLATION_ID"] = env.GetValueOrDefault("TAVMS_INSTALLATION_ID") ?? "",
      ["TAVMS_ROLE"] = role,
      ["TAVMS_CONTOUR"] = contour,
      ["TAVMS_INSTANCE_ROOT"] = paths["root"],
      ["TAVMS_DATA_DIR"] = paths["data"],
      ["VMS_LOG_PATH"] = paths["logs"],
      ["VMS_STORAGE_BASE_PATH"] = paths["storage"],
      ["VMS_EXPORT_BASE_PATH"] = paths["exports"],
      ["TAVMS_SECRETS_DIR"] = paths["secrets"],
      ["TAVMS_DAPR_COMPONENTS"] = paths["components"],
      ["TAVMS_DAPR_RESOLVER"] = paths["resolver"],
      ["DAPR_STATE_STORE_NAME"] = env.GetValueOrDefault("DAPR_STATE_STORE_NAME") ?? "statestore",
      ["PUBSUB_NAME"] = env.GetValueOrDefault("PUBSUB_NAME") ?? "orderpubsub",
      ["RABBITMQ_VHOST"] = broker.TryGetValue("vhost", out var vh) ? vh : "/",
      ["RABBITMQ_USER"] = broker.TryGetValue("user", out var bu) ? bu : "",
    };
    foreach (var (k, v) in databases)
    {
      var upper = k.ToUpperInvariant();
      result[$"POSTGRES_{upper}_DB"] = v;
      if (roles.TryGetValue(k, out var r)) result[$"POSTGRES_{upper}_USER"] = r;
    }
    if (role == "site")
    {
      if (keycloak.TryGetValue("realm", out var realm)) result["KEYCLOAK_REALM_NAME"] = realm;
      if (keycloak.TryGetValue("client", out var client)) result["KEYCLOAK_CLIENT_ID"] = client;
      if (env.TryGetValue("KEYCLOAK_PORT", out var kp)) result["KEYCLOAK_PORT"] = kp;
    }
    return result;
  }

  private static Dictionary<string, string> ReadEnvironment(
    string home, string data, out HashSet<string> sourceFiles)
  {
    var env = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["TAVMS_HOME"] = home,
      ["TAVMS_DATA"] = data,
    };
    sourceFiles = new HashSet<string>(StringComparer.Ordinal);
    var candidates = new[]
    {
      Path.Combine(home, "config", "ta_vms.env"),
      Path.Combine(home, ".env"),
      Path.Combine(home, "config", "windows.env"),
      Path.Combine(data, "distributed", "distributed.env"),
      Path.Combine(data, "config", "site.env"),
      Path.Combine(data, "distributed", "node.env"),
    };
    foreach (var path in candidates)
    {
      if (!File.Exists(path)) continue;
      sourceFiles.Add(path);
      foreach (var raw in File.ReadAllLines(path))
      {
        var line = raw.Trim();
        if (line.Length == 0 || line.StartsWith('#')) continue;
        var eq = line.IndexOf('=');
        if (eq <= 0) continue;
        var key = line[..eq].Trim();
        if (key.Length == 0 || !key.All(c => char.IsLetterOrDigit(c) || c == '_')) continue;
        var value = line[(eq + 1)..].Trim();
        if (value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'')
          value = value[1..^1];
        env[key] = value;
      }
    }
    // Expand ${NAME} in the values (windows.env uses ${TAVMS_DATA}\\logs, for example). Two passes
    // cover the common one-level chain without turning this into a second env-file implementation.
    for (var pass = 0; pass < 2; pass++)
    {
      foreach (var key in env.Keys.ToList())
        env[key] = Expand(env[key], env);
    }
    return env;
  }

  private static string Expand(string value, Dictionary<string, string> env) =>
    Variable().Replace(value, m => env.TryGetValue(m.Groups[1].Value, out var v) ? v : "");

  private static string PortText(JsonElement element) =>
    element.ValueKind == JsonValueKind.Number ? element.GetRawText() :
    element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : "";

  private static int ParsePort(string value, string what) =>
    int.TryParse(value, out var port) && port is > 0 and < 65536
      ? port
      : throw new ManifestException($"{what}: '{value}' is not a port number");

  private static int ReadPort(Dictionary<string, string> env, string key, int fallback) =>
    env.TryGetValue(key, out var raw) && int.TryParse(raw, out var port) && port is > 0 and < 65536
      ? port
      : fallback;

  private static string[][] ParsePairs(string raw)
  {
    var entries = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var result = new List<string[]>();
    foreach (var entry in entries)
    {
      var parts = entry.Split(':', StringSplitOptions.TrimEntries);
      if (parts.Length is 4 or 5 or 6 && parts.Take(4).All(p => p.Length > 0))
        result.Add(parts);
    }
    if (result.Count == 0)
      throw new ManifestException($"MEDIA_SERVER_PAIRS '{raw}' has no valid pair");
    return result.ToArray();
  }

  private static string NormalizePath(string path) => path.Replace('\\', '/').TrimEnd('/');

  private static string FirstNonEmpty(string? value, string fallback) =>
    string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

  private static string? FirstExisting(params string[] paths) =>
    paths.FirstOrDefault(File.Exists);
}
