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

  private static readonly HashSet<string> KeysAllowedEmpty = new(StringComparer.Ordinal)
  {
    "MEDIA_SERVER_PAIRS",
    "DAPR_ANALYTICS_WORKER_APP_IDS",
  };

  // Worker-only settings from the shared defaults: kept in the saved snapshot, handed only to an
  // analytics-worker task and never copied into the environment of the other processes.
  private static readonly HashSet<string> WorkerBaseKeys = new(StringComparer.Ordinal)
  {
    "ANALYTICS_MODEL_PATH", "ANALYTICS_DEVICE", "ANALYTICS_VIDEO_DECODER",
    "ANALYTICS_REID_EMBED_INTERVAL_SEC", "ANALYTICS_STUB_SYNTHETIC_DETECTIONS",
    "ANALYTICS_MAX_FILE_JOBS",
  };

  // Addresses/ids derived from one instance's plan and task; a shared legacy value must never
  // reach a manifest contour.
  private static readonly HashSet<string> PlanOwnedBaseKeys = new(StringComparer.Ordinal)
  {
    "DAPR_ANALYTICS_WORKER_APP_IDS", "GRPC_ROI_BIND", "GRPC_ROI_PORT", "ROI_ALLOWED_ROOTS",
    "ANALYTICS_GRPC_BIND", "ANALYTICS_RTSP_BIND", "ANALYTICS_RTSP_PORT",
    "ANALYTICS_ADVERTISE_HOST", "ANALYTICS_GRPC_PORT",
  };

  // The variables each process throws on when absent, checked before a render/apply changes the
  // files processes switch to. Optional tuning knobs with code defaults are not listed here.
  private static readonly Dictionary<string, string[]> ServiceContract = new(StringComparer.Ordinal)
  {
    ["vmscfg"] =
      ["CFG_VMS_PORT", "POSTGRES_HOST", "POSTGRES_PORT", "POSTGRES_CFG_DB", "POSTGRES_USER",
       "POSTGRES_PASSWORD", "MEDIA_SERVER_PAIRS"],
    ["vmsmap"] =
      ["MAP_VMS_PORT", "DAPR_CFG_APP_ID", "PUBSUB_NAME", "DAPR_STATE_STORE_NAME", "POSTGRES_HOST",
       "POSTGRES_PORT", "POSTGRES_MAP_DB", "POSTGRES_USER", "POSTGRES_PASSWORD"],
    ["vmsutils"] = ["UTILS_VMS_PORT", "DAPR_CFG_APP_ID", "DAPR_STATE_STORE_NAME"],
    ["vmsptztrackingsingleton"] = ["PTZ_TRACKING_VMS_PORT", "DAPR_CFG_APP_ID", "DAPR_MAP_APP_ID"],
    ["vmslogger"] = ["LOGGER_VMS_PORT"],
    ["web-vms"] =
      ["WEB_VMS_PORT", "DAPR_LOGGER_APP_ID", "DAPR_CFG_APP_ID", "DAPR_MAP_APP_ID",
       "DAPR_SINGLETON_APP_ID", "DAPR_UTILS_APP_ID", "DAPR_PTZ_TRACKING_APP_ID",
       "VMS_WHEP_SESSION_KEY", "KEYCLOAK_URL", "KEYCLOAK_REALM_NAME", "KEYCLOAK_CLIENT_ID",
       "KEYCLOAK_ADMIN_USER", "KEYCLOAK_ADMIN_PASSWORD"],
    ["vms"] =
      ["GRPC_VMS_PORT", "DAPR_GRPC_PORT", "APP_ID", "DAPR_CFG_APP_ID", "DAPR_UTILS_APP_ID",
       "PUBSUB_NAME", "DAPR_STATE_STORE_NAME"],
    ["vmsfs"] =
      ["FS_VMS_PORT", "DAPR_CFG_APP_ID", "POSTGRES_FS_DB", "POSTGRES_FS_HOST", "POSTGRES_FS_PORT",
       "POSTGRES_FS_USER", "POSTGRES_FS_PASSWORD"],
    ["vmsonvif"] = ["ONVIF_SRV_PORT", "OWN_SERVER_ID", "DAPR_CFG_APP_ID", "PUBSUB_NAME", "APP_ID"],
    ["vmsonvif-actors"] = ["ONVIF_ACTORS_PORT", "OWN_SERVER_ID"],
    ["vmsanalytics"] =
      ["ANALYTICS_VMS_PORT", "OWN_SERVER_ID", "DAPR_CFG_APP_ID", "PUBSUB_NAME",
       "ANALYTICS_DEBOUNCE_SECONDS", "POSTGRES_HOST", "POSTGRES_PORT", "POSTGRES_ANALYTICS_DB",
       "POSTGRES_USER", "POSTGRES_PASSWORD", "DAPR_ANALYTICS_WORKER_APP_IDS"],
    ["roitrc"] = ["APP_ID", "GRPC_ROI_BIND", "GRPC_ROI_PORT", "ROI_ALLOWED_ROOTS", "DAPR_GRPC_PORT", "APP_API_TOKEN"],
    // The worker's own variables mirror ../video_a/main.cpp and watch_manager.cpp: its gRPC and
    // RTSP listeners, the model and device, the decoder and the re-id interval.
    ["analytics-worker"] =
      ["APP_ID", "ANALYTICS_GRPC_PORT", "ANALYTICS_GRPC_BIND", "ANALYTICS_RTSP_PORT",
       "ANALYTICS_RTSP_BIND", "ANALYTICS_ADVERTISE_HOST", "ANALYTICS_MODEL_PATH", "ANALYTICS_DEVICE",
       "ANALYTICS_VIDEO_DECODER", "ANALYTICS_REID_EMBED_INTERVAL_SEC", "APP_API_TOKEN"],
    ["vmsbacnet"] = ["BACNET_SRV_PORT", "APP_ID", "DAPR_CFG_APP_ID", "PUBSUB_NAME"],
  };

  public static void Materialize(
    InstallationPlan plan, SecretStore store,
    IReadOnlyDictionary<string, string>? baseEnv = null,
    string? root = null,
    string? platform = null,
    string? installPrefix = null,
    bool requireContracts = false)
  {
    var (effectiveBase, snapshot) = ResolveBaseEnv(plan, store, baseEnv, platform, installPrefix);
    var prepared = new List<PreparedInstance>();
    foreach (var instance in plan.Instances)
    {
      var secrets = ResolveSecrets(instance, store);
      var serviceEnvs = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
      foreach (var service in instance.Services)
      {
        serviceEnvs[service.Key] = BuildServiceEnv(
          plan, instance, service, secrets, effectiveBase, root, platform, installPrefix);
      }
      var sidecarEnvs = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
      foreach (var service in instance.Services)
        sidecarEnvs[service.Key] = BuildSidecarEnv(service, secrets);
      prepared.Add(new PreparedInstance(
        instance,
        secrets,
        serviceEnvs,
        sidecarEnvs,
        instance.Role == "site" ? BuildKeycloakEnv(plan, instance, secrets) : null,
        instance.Role == "node" && instance.MediaMtx ? BuildMediaMtxEnv(instance, secrets) : null));
    }

    if (requireContracts)
    {
      var problems = new List<string>();
      foreach (var item in prepared)
        problems.AddRange(ContractProblems(item));
      if (problems.Count > 0)
        throw new ManifestException(
          "service environment contract failed:\n  " + string.Join("\n  ", problems));
    }

    if (snapshot is not null)
      store.WriteFile(BaseEnvPath(plan.InstallationId), snapshot, secret: true);

    foreach (var item in prepared)
      WriteInstance(plan, item, store);
  }

  private sealed record PreparedInstance(
    InstanceStatePlan Instance,
    Dictionary<string, string> Secrets,
    SortedDictionary<string, SortedDictionary<string, string>> ServiceEnvs,
    SortedDictionary<string, SortedDictionary<string, string>> SidecarEnvs,
    SortedDictionary<string, string>? KeycloakEnv,
    SortedDictionary<string, string>? MediaMtxEnv);

  public static string BaseEnvPath(string installationId) => $"installations/{installationId}/base.env";

  /// <summary>Whether a stored shareable defaults snapshot exists for this installation.</summary>
  public static bool HasSavedBaseEnv(InstallationPlan plan, SecretStore store) =>
    store.TryReadSecret(BaseEnvPath(plan.InstallationId)) is not null;

  /// <summary>Resolves the effective shareable defaults: an explicit --base-env replaces the saved
  /// snapshot (only non-secret keys are persisted); a repeated apply or render without the flag
  /// reuses the saved snapshot instead of rewriting service envs with half their values missing.</summary>
  private static (IReadOnlyDictionary<string, string> Effective, string? Snapshot) ResolveBaseEnv(
    InstallationPlan plan, SecretStore store, IReadOnlyDictionary<string, string>? baseEnv,
    string? platform, string? installPrefix)
  {
    if (baseEnv is not null)
    {
      var filtered = new SortedDictionary<string, string>(StringComparer.Ordinal);
      foreach (var (key, value) in baseEnv)
      {
        if (IsSnapshotBaseVariable(key)) filtered[key] = value;
      }
      if (plan.Instances.Any(i => i.Services.Any(s => s.Key == "analytics-worker")))
      {
        if (platform == "systemd")
          filtered["ANALYTICS_MODEL_PATH"] =
            (installPrefix ?? "/opt/treealarm/vms").TrimEnd('/') + "/video_a/models";
        else if (platform is "compose" or "kubernetes" && !filtered.ContainsKey("ANALYTICS_MODEL_PATH"))
          filtered["ANALYTICS_MODEL_PATH"] = "/models";
      }
      return (filtered, FormatEnv(filtered));
    }
    var saved = store.TryReadSecret(BaseEnvPath(plan.InstallationId));
    if (saved is null) return (new SortedDictionary<string, string>(StringComparer.Ordinal), null);
    var parsed = new SortedDictionary<string, string>(StringComparer.Ordinal);
    foreach (var raw in saved.Split('\n'))
    {
      var line = raw.Trim();
      if (line.Length == 0 || line.StartsWith('#')) continue;
      var eq = line.IndexOf('=');
      if (eq <= 0) continue;
      var key = line[..eq].Trim();
      var value = line[(eq + 1)..];
      if (value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\''))
        value = value[1..^1];
      if (IsSnapshotBaseVariable(key)) parsed[key] = value;
    }
    return (parsed, null);
  }

  private static bool IsSnapshotBaseVariable(string key) =>
    !PlanOwnedBaseKeys.Contains(key) && IsSafeBaseVariable(key);

  private static IEnumerable<string> ContractProblems(PreparedInstance item)
  {
    var instance = item.Instance;
    foreach (var service in instance.Services)
    {
      if (!item.ServiceEnvs.TryGetValue(service.Key, out var env)) continue;
      var required = ContractFor(instance, service);
      var missing = required
        .Where(key => !env.TryGetValue(key, out var value) ||
          (string.IsNullOrEmpty(value) && !KeysAllowedEmpty.Contains(key)))
        .ToList();
      if (missing.Count > 0)
        yield return $"instance '{instance.Key}' service '{service.Key}' is missing required environment: " +
          string.Join(", ", missing);
      if (!env.TryGetValue("APP_API_TOKEN", out var appToken) || string.IsNullOrEmpty(appToken))
        yield return $"instance '{instance.Key}' service '{service.Key}' has no APP_API_TOKEN";
      if (!env.TryGetValue("DAPR_API_TOKEN", out var apiToken) || string.IsNullOrEmpty(apiToken))
        yield return $"instance '{instance.Key}' service '{service.Key}' has no DAPR_API_TOKEN";
      if (!item.SidecarEnvs.TryGetValue(service.Key, out var sidecar))
        yield return $"instance '{instance.Key}' service '{service.Key}' has no sidecar environment";
      else
      {
        foreach (var key in new[] { "DAPR_API_TOKEN", "APP_API_TOKEN", "DAPR_HOST_IP" })
        {
          if (!sidecar.TryGetValue(key, out var value) || string.IsNullOrEmpty(value))
            yield return $"instance '{instance.Key}' sidecar '{service.Key}' is missing {key}";
        }
      }
    }
  }

  private static string[] ContractFor(InstanceStatePlan instance, PlannedService service)
  {
    if (service.Key == "vmssingleton")
      return instance.Role == "node"
        ? ["SINGLETON_VMS_PORT"]
        : ["SINGLETON_VMS_PORT", "DAPR_CFG_APP_ID", "DAPR_MAP_APP_ID", "DAPR_STATE_STORE_NAME"];
    return ServiceContract.TryGetValue(service.Key, out var keys) ? keys : [];
  }

  /// <summary>Environment keys that are configuration, not credentials: a service may receive
  /// them from the shared defaults, while passwords, keys, tokens and broker/database credentials
  /// come only from the instance's own plan and secret references.</summary>
  public static bool IsShareableBaseVariable(string key) =>
    !WorkerBaseKeys.Contains(key) && IsSnapshotBaseVariable(key);

  private static bool IsSafeBaseVariable(string key)
  {
    if (PlanOwnedBaseKeys.Contains(key)) return false;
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

  private static void WriteInstance(InstallationPlan plan, PreparedInstance item, SecretStore store)
  {
    var instance = item.Instance;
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

    foreach (var service in instance.Services)
    {
      store.WriteFile($"{instance.Paths["config"]}/{service.Key}.env",
        FormatEnv(item.ServiceEnvs[service.Key]), secret: true);
    }
    WriteSidecars(plan, instance, item.SidecarEnvs, item.Secrets, store);
    WriteComponents(plan, instance, item.Secrets, store);
    if (item.KeycloakEnv is not null)
      store.WriteFile($"{instance.Paths["config"]}/keycloak.env", FormatEnv(item.KeycloakEnv), secret: true);
    if (item.MediaMtxEnv is not null)
      store.WriteFile($"{instance.Paths["config"]}/mediamtx.env", FormatEnv(item.MediaMtxEnv), secret: true);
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
    Dictionary<string, string> secrets, IReadOnlyDictionary<string, string>? baseEnv,
    string? root = null, string? platform = null, string? installPrefix = null)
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
    if (service.Key == "vmscfg")
    {
      // VmsCfg treats DAPR_MAP_APP_ID as the switch asking VmsMap for an executable map slice.
      // The real assembler is connected in plan 47e; until then the installer must not hand the
      // app id to VmsCfg, or every node configuration artifact fails on VmsMap's
      // FailedPrecondition.
      env.Remove("DAPR_MAP_APP_ID");
    }
    // The configuration authority is the VmsCfg inside the same contour: a Node reads its own
    // local VmsCfg (plan 47d), never the Site's. A shared legacy .env can name another machine's
    // app id, so the local service's planned id wins.
    var localCfg = instance.Services.FirstOrDefault(s => s.Key == "vmscfg");
    if (localCfg is not null)
      env["DAPR_CFG_APP_ID"] = localCfg.AppId;
    env["DAPR_GRPC_PORT"] = instance.Ports[$"{service.Key}.dapr-grpc"].ToString();
    env["DAPR_HTTP_PORT"] = instance.Ports[$"{service.Key}.dapr-http"].ToString();
    if (instance.Ports.TryGetValue($"{service.Key}.app", out var appPort) &&
        PlatformCatalog.TryFor(service.Key, out var platformService))
      env[platformService.PortVariable] = appPort.ToString();
    if (service.Key == "roitrc")
    {
      // The worker and ROI listen on the contour's loopback only; the sidecar runs beside them.
      env["GRPC_ROI_BIND"] = "127.0.0.1";
      if (root is null)
        throw new ManifestException($"instance '{instance.Key}': root is required for the roitrc environment");
      if (!instance.Paths.TryGetValue("storage", out var storage))
        throw new ManifestException($"instance '{instance.Key}' has no storage path for roitrc");
      env["ROI_ALLOWED_ROOTS"] =
        root.Replace('\\', '/').TrimEnd('/') + "/" + storage.Replace('\\', '/').TrimStart('/');
    }
    if (service.Key == "analytics-worker")
    {
      env["ANALYTICS_GRPC_BIND"] = "127.0.0.1";
      env["ANALYTICS_RTSP_BIND"] = "127.0.0.1";
      env["ANALYTICS_ADVERTISE_HOST"] = "127.0.0.1";
      if (!instance.Ports.TryGetValue("analytics-worker.rtsp", out var rtspPort))
        throw new ManifestException(
          $"instance '{instance.Key}' enables the analytics worker but has no analytics-worker.rtsp port");
      env["ANALYTICS_RTSP_PORT"] = rtspPort.ToString();
      if (baseEnv is not null)
      {
        foreach (var key in WorkerBaseKeys)
        {
          if (baseEnv.TryGetValue(key, out var value)) env[key] = value;
        }
      }
    }
    if (service.Key == "vmsanalytics")
    {
      var worker = instance.Services.FirstOrDefault(s => s.Key == "analytics-worker");
      env["DAPR_ANALYTICS_WORKER_APP_IDS"] = worker?.AppId ?? "";
    }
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

  private static void WriteSidecars(
    InstallationPlan plan, InstanceStatePlan instance,
    SortedDictionary<string, SortedDictionary<string, string>> sidecarEnvs,
    Dictionary<string, string> secrets, SecretStore store)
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
            # Every sidecar of the contour shares this file; WAL needs cross-process shared
            # memory the way SQLite expects it, and an unsupported mount may corrupt it.
            disableWAL: "true"

      """;
    store.WriteFile($"{daprDir}/config.yaml", configYaml, secret: true);

    foreach (var service in instance.Services)
    {
      var upperKey = service.Key.ToUpperInvariant().Replace('-', '_');
      store.WriteFile($"{instance.Paths["config"]}/{service.Key}.dapr.env",
        FormatEnv(sidecarEnvs[service.Key]), secret: true);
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
