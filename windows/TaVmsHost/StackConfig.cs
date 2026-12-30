using System.Globalization;
using TaVms.Install;

namespace TaVmsHost;

// A slot of an installation described by the manifest v1 (plan 47a). Everything that used to be
// one per machine -- service name, control pipe, data/sets of ports, infrastructure instance -- is
// derived from the manifest's plan for this slot.
internal sealed class SlotContext
{
  public required string InstallationId { get; init; }
  public required string Slot { get; init; }
  public required string RoleName { get; init; }
  public required string InstallationRoot { get; init; }
  public required InstanceStatePlan Plan { get; init; }
  public required string RegistryDir { get; init; }
  public required IReadOnlyDictionary<string, string> AppEnvFiles { get; init; }
  public required IReadOnlyDictionary<string, string> DaprEnvFiles { get; init; }
  public required IReadOnlyDictionary<string, string> ServiceKeysByAppId { get; init; }
  public required string ComponentsDir { get; init; }
  public required string DaprConfigPath { get; init; }
  public required string PostgresAdminSecretPath { get; init; }
  public required string RabbitMqAdminSecretPath { get; init; }
  public required string KeycloakRealmPath { get; init; }
  public required string KeycloakMarkerPath { get; init; }
  public required string MediaMtxYmlPath { get; init; }
  public required string KeycloakEnvFile { get; init; }
  public required string MediaMtxEnvFile { get; init; }
  public required string ServiceName { get; init; }
  public required string PipeName { get; init; }
  public required string FirewallGroup { get; init; }
  public required string RegistryKey { get; init; }
  public required string RabbitMqUser { get; init; }
  public required string RabbitMqPassword { get; init; }
  public required string MediaMtxPublishPassword { get; init; }
  public required string MediaMtxReadPassword { get; init; }
  public required string KeycloakAdminPassword { get; init; }

  public string Absolute(string relative) =>
    Path.GetFullPath(Path.Combine(InstallationRoot, relative.Replace('/', Path.DirectorySeparatorChar)));

  public string ServiceKeyFor(string appId) =>
    ServiceKeysByAppId.TryGetValue(appId, out var key)
      ? key
      : throw new InvalidOperationException($"app id '{appId}' is not part of slot {Slot}");
}

internal sealed record ProcessSpec(
  string Name,
  string FileName,
  IReadOnlyList<string> Args,
  // Added on top of the host's own environment, which every child inherits.
  IReadOnlyDictionary<string, string> Env,
  string WorkingDirectory,
  // The TCP ports it listens on, for naming whoever else holds one when it exits (InfraProcess.Ports).
  IReadOnlyList<int>? Ports = null);

// Everything the host knows about the installation, resolved once at startup: where it lives, the
// merged environment, what this machine is (Role), what it runs, and the command line of each.
internal sealed class StackConfig
{
  public required string Home { get; init; }
  public required string Data { get; init; }
  public required IReadOnlyDictionary<string, string> Env { get; init; }
  public required Role Role { get; init; }
  // What this machine runs: Services for its role.
  public required Manifest Manifest { get; init; }
  // Every entry of services.json, for whatever role: the core mints tokens for a node's app ids.
  public required Manifest Services { get; init; }

  // Non-null when this host runs one slot of a manifest-defined installation (plan 47a).
  public SlotContext? Slot { get; init; }

  public string ServiceName => Slot?.ServiceName ?? "TaVmsHost";
  public string PipeName => Slot?.PipeName ?? "TaVmsHost.control";
  public int PlanPostgresPort => RequirePort("POSTGRES_PORT");
  public int PlanRabbitMqPort => RequirePort("RABBITMQ_PORT");

  // The host's own log and every child's console output. Not under VMS_LOG_PATH: VmsLogger takes
  // each folder there for an app id and would show these unstructured files as one more service.
  public static string HostLogDirOf(string data) => Path.Combine(data, "host-logs");
  public string HostLogDir => HostLogDirOf(Data);
  public string ComponentsDir => Slot?.ComponentsDir ?? Path.Combine(Data, "dapr", "components");
  public string DaprConfigPath => Slot?.DaprConfigPath ?? Path.Combine(Data, "dapr", "config.yaml");
  // In a deployment over several machines each sidecar has a configuration of its own: its Consul
  // health check names its own port.
  public string SidecarConfigPath(string appId) => Path.Combine(Data, "dapr", $"{appId}.yaml");

  // A core's or node's own part of the deployment, laid out as data/distributed/ is on Linux
  // (scripts/distributed.sh), apart from where placement's token lives (Distributed.cs).
  public static string DistributedDirOf(string data) => Path.Combine(data, "distributed");
  public string DistributedDir => DistributedDirOf(Data);
  public string TokenPath(string appId) => Path.Combine(DistributedDir, "tokens", $"{appId}.token");
  // Consul's gossip key, in a configuration file of Consul's own rather than on its command line.
  public string ConsulConfigPath => Path.Combine(DistributedDir, "consul.json");
  public static string SiteEnvPath(string data) => Path.Combine(data, "config", "site.env");
  public static string ManifestPath(string home) => Path.Combine(home, "config", "services.json");

  // The layers, in order (EnvFile). The two distributed ones exist only on a core or a node.
  public static IReadOnlyList<string> EnvFilePaths(string home, string data) =>
  [
    Path.Combine(home, "config", "ta_vms.env"),
    Path.Combine(home, "config", "windows.env"),
    .. new[] { "shared.env", "core.env" }
      .Select(f => Path.Combine(DistributedDirOf(data), f))
      .Where(File.Exists),
    SiteEnvPath(data),
  ];

  // ignoreInstanceManifest is for `instances apply` itself: the file may be the one it was asked
  // to replace, written for another node, and refusing to load it would make the repair impossible.
  public static StackConfig Load(string home, string data, bool ignoreInstanceManifest = false)
  {
    var builtIns = new Dictionary<string, string>
    {
      ["TAVMS_HOME"] = home,
      ["TAVMS_DATA"] = data,
    };
    var env = EnvFile.Merge(builtIns, EnvFilePaths(home, data));
    if (env.ContainsKey("TAVMS_DAPR_NAME_RESOLUTION"))
      throw new InvalidOperationException(
        "TAVMS_DAPR_NAME_RESOLUTION is no longer read: the name resolver follows TAVMS_ROLE " +
        $"(sqlite for standalone, Consul for a core or a node). Remove it from {SiteEnvPath(data)}");
    var role = Roles.Parse(Value(env, "TAVMS_ROLE"), "TAVMS_ROLE");

    // Built in after the merge, so that no file can set it apart from TAVMS_NODE_NAME.
    env["TAVMS_NODE_SUFFIX"] = role == Role.Node
      ? "-" + Roles.RequireNodeName(Value(env, "TAVMS_NODE_NAME"), "TAVMS_NODE_NAME")
      : "";
    // A core made before VmsCfg kept the deployment's nodes lists here those it made packages for,
    // and VmsCfg takes them into its registry; a node that joins now is VmsCfg's alone.
    var nodes = Path.Combine(DistributedDirOf(data), "nodes");
    if (File.Exists(nodes))
    {
      var pairs = File.ReadAllLines(nodes)
        .Select(l => l.Trim())
        .Where(l => l.Length > 0)
        .Select(WithNodeAnalytics);
      env["MEDIA_SERVER_PAIRS"] = string.Join(',', [Value(env, "MEDIA_SERVER_PAIRS"), .. pairs]);
    }

    // Where VmsCfg on the core finds the key it signs joining nodes' tokens with, and shared.env.
    if (role == Role.Core) env["TAVMS_DISTRIBUTED_DIR"] = DistributedDirOf(data);

    var services = Manifest.Load(ManifestPath(home));
    // Administrator-defined integration instances placed on this machine (Instances.cs). They are
    // the machine's own, not part of the shipped manifest: services.json stays what every
    // installation of this version runs, and this file is what `instances apply` last wrote.
    var instancesPath = Instances.ManifestPath(data);
    if (!ignoreInstanceManifest && File.Exists(instancesPath))
    {
      var instances = Instances.InstanceManifest.Load(instancesPath);
      var node = role == Role.Node ? "vms" + env["TAVMS_NODE_SUFFIX"] : "vms";
      if (!string.Equals(instances.Node, node, StringComparison.Ordinal))
        throw new InvalidOperationException(
          $"{instancesPath} was written for deployment node '{instances.Node}', but this machine is '{node}': " +
          "run 'TaVmsHost instances apply'");
      services = services with { Apps = [.. services.Apps, .. instances.Apps] };
    }
    var config = new StackConfig
    {
      Home = home,
      Data = data,
      Env = env,
      Role = role,
      Services = services,
      Manifest = services.ForRole(role, env),
    };
    if (role != Role.Standalone) config.CheckDistributed();
    return config;
  }

  /// <summary>Loads one manifest-defined slot from an applied installation: the plan's ports,
  /// paths, names and per-service environment files replace the machine-wide ones, so several
  /// slots can run on one Windows host without sharing a service, pipe, port, directory or
  /// credential.</summary>
  public static StackConfig LoadSlot(
    string home, string root, string installationId, string slot, string registryDir)
  {
    if (string.IsNullOrWhiteSpace(installationId) || string.IsNullOrWhiteSpace(slot))
      throw new InvalidOperationException("a slot needs both --installation and --slot");
    var paths = WindowsSlotPaths.Resolve(root, installationId, slot, registryDir);
    var registry = HostRegistry.Load(registryDir);
    // Every entry point of the slot (run, ready, isolation apply/remove, status) checks that the
    // pair belongs to one active manifest, the rendered instance.json/infrastructure.json and the
    // host registry before starting or touching anything.
    WindowsSlotGuard.Verify(paths, PhysicalWindowsSlotFileSystem.Instance, registry);
    var manifestPath = paths.ManifestPath;
    var manifest = InstallationApplier.ReadManifestFile(manifestPath);
    var planned = InstallationPlanner.Plan(manifest, registry, new PlannerOptions(
      Environment.MachineName,
      LegacyImport: manifest.Instances?.Any(i => i.Legacy == true) == true,
      AllowExistingInstallation: true,
      PortPolicy: PortPolicy.FromHost(),
      CheckHostPorts: false));
    var instance = planned.Plan.Instances.FirstOrDefault(i => i.Slot == slot)
      ?? throw new InvalidOperationException(
        $"{manifestPath} has no instance in slot '{slot}' (slots: {string.Join(", ", planned.Plan.Instances.Select(i => i.Slot))})");

    var installRoot = paths.Root;
    var instanceRoot = Path.GetFullPath(Path.Combine(installRoot, "instances", slot));
    var builtIns = new Dictionary<string, string>
    {
      ["TAVMS_HOME"] = home,
      ["TAVMS_DATA"] = instanceRoot,
      ["TAVMS_INSTANCE_ROOT"] = instanceRoot,
      ["TAVMS_INSTALLATION_ROOT"] = installRoot,
      ["TAVMS_INSTALLATION_ID"] = installationId,
      ["TAVMS_SLOT"] = slot,
    };
    var baseEnv = EnvFile.Merge(builtIns,
    [
      Path.Combine(home, "config", "ta_vms.env"),
      Path.Combine(home, "config", "windows.env"),
    ]);
    var env = new Dictionary<string, string>(baseEnv, StringComparer.Ordinal);
    env["TAVMS_NODE_SUFFIX"] = instance.Role == "node" && instance.LocalName != "main"
      ? "-" + instance.LocalName
      : "";
    var pathKeys = new HashSet<string>(StringComparer.Ordinal)
    {
      "TAVMS_INSTANCE_ROOT", "TAVMS_DATA_DIR", "VMS_LOG_PATH", "VMS_STORAGE_BASE_PATH",
      "VMS_EXPORT_BASE_PATH", "TAVMS_SECRETS_DIR", "TAVMS_DAPR_COMPONENTS", "TAVMS_DAPR_RESOLVER",
    };
    foreach (var (key, value) in instance.Env)
    {
      env[key] = pathKeys.Contains(key) ? ResolveUnder(installRoot, value) : value;
    }
    env["TAVMS_ROLE"] = "standalone";
    env["DAPR_HOST_IP"] = "127.0.0.1";
    env["POSTGRES_HOST"] = "127.0.0.1";
    env["POSTGRES_PORT"] = planned.Plan.Resources.Ports["postgres"].ToString(CultureInfo.InvariantCulture);
    env["RABBITMQ_HOST"] = "127.0.0.1";
    env["RABBITMQ_PORT"] = planned.Plan.Resources.Ports["rabbitmq"].ToString(CultureInfo.InvariantCulture);
    env["RABBITMQ_DEFAULT_USER"] = instance.Broker.GetValueOrDefault("user") ?? "";
    env["TAVMS_MEDIAMTX"] = instance.MediaMtx ? "1" : "0";
    if (instance.Ports.TryGetValue("keycloak.http", out var keycloakPort))
    {
      env["KEYCLOAK_PORT"] = keycloakPort.ToString(CultureInfo.InvariantCulture);
      env["KEYCLOAK_URL"] = $"http://127.0.0.1:{keycloakPort}";
      foreach (var (key, value) in instance.Keycloak) env[$"KEYCLOAK_{key.ToUpperInvariant()}"] = value;
    }
    if (instance.Ports.TryGetValue("placement.grpc", out var placementPort))
    {
      env["DAPR_PLACEMENT_PORT"] = placementPort.ToString(CultureInfo.InvariantCulture);
      env["DAPR_PLACEMENT_HEALTHZ_PORT"] = instance.Ports["placement.healthz"].ToString(CultureInfo.InvariantCulture);
      env["DAPR_PLACEMENT_METRICS_PORT"] = instance.Ports["placement.metrics"].ToString(CultureInfo.InvariantCulture);
    }
    foreach (var service in instance.Services)
    {
      if (!PlatformCatalog.TryFor(service.Key, out var platform)) continue;
      if (instance.Ports.TryGetValue($"{service.Key}.app", out var appPort))
        env[platform.PortVariable] = appPort.ToString(CultureInfo.InvariantCulture);
    }

    string Secret(string envKey)
    {
      if (!instance.SecretRefs.TryGetValue(envKey, out var relative))
        return "";
      var file = ResolveUnder(installRoot, relative);
      return File.Exists(file) ? File.ReadAllText(file).Trim() : "";
    }

    var servicesManifest = Manifest.Load(ManifestPath(home));
    var planServiceByApp = instance.Services.ToDictionary(s => s.AppId, StringComparer.OrdinalIgnoreCase);
    var apps = new List<DaprApp>();
    foreach (var service in instance.Services)
    {
      var source = servicesManifest.Apps.FirstOrDefault(a =>
        string.Equals(EnvFile.Expand(a.AppId, env, $"services.json {a.AppId}.appId"), service.AppId,
          StringComparison.OrdinalIgnoreCase));
      if (source is null) continue; // e.g. roitrc / analytics worker: no Windows build
      apps.Add(source with
      {
        AppId = service.AppId,
        AppPort = instance.Ports[$"{service.Key}.app"].ToString(CultureInfo.InvariantCulture),
        DaprHttpPort = instance.Ports[$"{service.Key}.dapr-http"],
        DaprGrpcPort = instance.Ports[$"{service.Key}.dapr-grpc"],
        DaprInternalGrpcPort = instance.Ports[$"{service.Key}.dapr-internal"],
        MetricsPort = instance.Ports[$"{service.Key}.metrics"],
      });
    }

    var infra = new List<InfraProcess>();
    foreach (var source in servicesManifest.Infrastructure)
    {
      var include =
        source.Name == "placement" && instance.Ports.ContainsKey("placement.grpc") &&
          source.Roles?.Contains("standalone") == true ||
        source.Name == "mediamtx" && instance.Role == "node" && instance.MediaMtx ||
        source.Name == "keycloak" && instance.Role == "site" && instance.Databases.ContainsKey("keycloak");
      if (!include) continue;
      infra.Add(source);
    }

    var appEnvFiles = new Dictionary<string, string>(StringComparer.Ordinal);
    var daprEnvFiles = new Dictionary<string, string>(StringComparer.Ordinal);
    var serviceKeysByAppId = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var service in instance.Services)
    {
      appEnvFiles[service.AppId] = ResolveUnder(installRoot, $"{instance.Paths["config"]}/{service.Key}.env");
      daprEnvFiles[service.AppId] = ResolveUnder(installRoot, $"{instance.Paths["config"]}/{service.Key}.dapr.env");
      serviceKeysByAppId[service.AppId] = service.Key;
    }

    var context = new SlotContext
    {
      InstallationId = installationId,
      Slot = slot,
      RoleName = instance.Role,
      InstallationRoot = installRoot,
      Plan = instance,
      RegistryDir = registryDir,
      AppEnvFiles = appEnvFiles,
      DaprEnvFiles = daprEnvFiles,
      ServiceKeysByAppId = serviceKeysByAppId,
      ComponentsDir = ResolveUnder(installRoot, instance.Paths["components"]),
      DaprConfigPath = ResolveUnder(installRoot,
        Path.GetDirectoryName(instance.Paths["components"])!.Replace('\\', '/') + "/config.yaml"),
      PostgresAdminSecretPath = ResolveUnder(installRoot,
        planned.Plan.Resources.Paths["secrets"] + "/postgres-admin.password"),
      RabbitMqAdminSecretPath = ResolveUnder(installRoot,
        planned.Plan.Resources.Paths["secrets"] + "/rabbitmq-admin.password"),
      KeycloakRealmPath = ResolveUnder(installRoot, $"instances/{slot}/config/keycloak-realm.json"),
      KeycloakMarkerPath = ResolveUnder(installRoot, $"instances/{slot}/keycloak/imported"),
      MediaMtxYmlPath = Path.Combine(home, "mediamtx", "mediamtx.yml"),
      KeycloakEnvFile = ResolveUnder(installRoot, instance.Paths["config"] + "/keycloak.env"),
      MediaMtxEnvFile = ResolveUnder(installRoot, instance.Paths["config"] + "/mediamtx.env"),
      ServiceName = instance.Names.GetValueOrDefault("windowsService") ?? $"TaVmsHost-{slot}",
      PipeName = instance.Names.GetValueOrDefault("controlPipe") ?? $"TaVmsHost-{slot}.control",
      FirewallGroup = instance.Names.GetValueOrDefault("firewallGroup") ?? $"TreeAlarm VMS {slot}",
      RegistryKey = instance.Names.GetValueOrDefault("registryKey") ?? $@"SOFTWARE\TreeAlarm\VMS\Instances\{slot}",
      RabbitMqUser = instance.Broker.GetValueOrDefault("user") ?? "",
      RabbitMqPassword = Secret("RABBITMQ_DEFAULT_PASS"),
      MediaMtxPublishPassword = Secret("VMS_MEDIAMTX_PUBLISH_PASS"),
      MediaMtxReadPassword = Secret("VMS_MEDIAMTX_READ_PASS"),
      KeycloakAdminPassword = Secret("KEYCLOAK_ADMIN_PASSWORD"),
    };
    env["RABBITMQ_DEFAULT_PASS"] = context.RabbitMqPassword;
    env["VMS_MEDIAMTX_PUBLISH_PASS"] = context.MediaMtxPublishPassword;
    env["VMS_MEDIAMTX_READ_PASS"] = context.MediaMtxReadPassword;
    env["KEYCLOAK_ADMIN_PASSWORD"] = context.KeycloakAdminPassword;
    env["VMS_MEDIAMTX_PUBLISH_USER"] = context.MediaMtxPublishPassword.Length > 0 ? $"publish-{slot}" : "";
    env["VMS_MEDIAMTX_READ_USER"] = context.MediaMtxReadPassword.Length > 0 ? $"read-{slot}" : "";

    return new StackConfig
    {
      Home = home,
      Data = instanceRoot,
      Env = env,
      Role = Role.Standalone,
      Services = servicesManifest,
      Manifest = new Manifest(infra, apps),
      Slot = context,
    };
  }

  public static string ResolveUnder(string root, string relative) =>
    Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

  // An environment file written by ta-install (owner-only, KEY=VALUE). The same reader as the
  // layered env files, starting from an empty map so only that file's values are returned.
  public static Dictionary<string, string> ReadInstanceEnvFile(string path)
  {
    if (!File.Exists(path))
      throw new FileNotFoundException($"{path} is missing: run the installation's materialize/apply first");
    var env = new Dictionary<string, string>(StringComparer.Ordinal);
    EnvFile.Apply(env, path, File.ReadAllLines(path));
    return env;
  }

  // What a core or node cannot run without, said before anything starts: daprd would only exit,
  // and the supervisor would restart it for ever.
  private void CheckDistributed()
  {
    foreach (var key in new[] { "CORE_ADDRESS", "DAPR_TRUST_ANCHORS" })
    {
      if (string.IsNullOrWhiteSpace(Env.GetValueOrDefault(key)))
        throw new InvalidOperationException(
          $"TAVMS_ROLE={Role.Name()}, but {key} is not set: it comes from {Path.Combine(DistributedDir, "shared.env")}, " +
          "which 'TaVmsHost core' writes on a core and 'TaVmsHost join' brings to a node");
    }
    if (!File.Exists(ConsulConfigPath))
      throw new InvalidOperationException(
        $"TAVMS_ROLE={Role.Name()}, but {ConsulConfigPath} is missing: 'TaVmsHost core' and 'TaVmsHost join' write it");
    // Other machines reach this one's sidecars at the address they register with Consul.
    if (System.Net.IPAddress.TryParse(Require("DAPR_HOST_IP"), out var ip) && System.Net.IPAddress.IsLoopback(ip))
      throw new InvalidOperationException(
        $"TAVMS_ROLE={Role.Name()} needs DAPR_HOST_IP to be this machine's address on the network, not {ip}");
  }

  // A package entry from before per-node analytics has four (or five, with roi) parts; the sixth
  // is the node's agreed analytics id, so its configured row keeps analytics after the upgrade.
  private static string WithNodeAnalytics(string pair)
  {
    var parts = pair.Split(':');
    if (parts.Length is < 4 or >= 6)
      return pair;
    var name = parts[0].StartsWith("vms-", StringComparison.Ordinal) ? parts[0][4..] : parts[0];
    var roi = parts.Length == 5 ? parts[4] : string.Empty;
    return $"{parts[0]}:{parts[1]}:{parts[2]}:{parts[3]}:{roi}:vmsanalytics-{name}";
  }

  private static string Value(IReadOnlyDictionary<string, string> env, string key) =>
    env.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
      ? value
      : throw new InvalidOperationException($"Required environment variable '{key}' is not set");

  public string Require(string key) =>
    Env.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
      ? value
      : throw new InvalidOperationException(
          $"Required environment variable '{key}' is not set (see {string.Join(", ", EnvFilePaths(Home, Data))})");

  public int RequirePort(string key) => ParsePort(Require(key), key);

  public string Expand(string value, string where) => EnvFile.Expand(value, Env, where);

  public int? ReadyPort(InfraProcess p)
  {
    if (Slot is not null && p.Name == "mediamtx")
      return Slot.Plan.Ports["mediamtx.api"];
    return p.ReadyPort is null ? null : ParsePort(Expand(p.ReadyPort, $"services.json {p.Name}.readyPort"), $"{p.Name}.readyPort");
  }

  public string ReadyAddress(InfraProcess p) =>
    p.ReadyAddress is null ? "127.0.0.1" : Expand(p.ReadyAddress, $"services.json {p.Name}.readyAddress");

  public int AppPort(DaprApp a) => ParsePort(Expand(a.AppPort, $"services.json {a.AppId}.appPort"), $"{a.AppId}.appPort");

  public ProcessSpec Infra(InfraProcess p)
  {
    if (Slot is not null)
    {
      switch (p.Name)
      {
        case "placement":
          // Each slot's placement needs its own raft port: Dapr defaults to the fixed 8201, which
          // a second slot on the same host cannot bind.
          return new ProcessSpec(
            p.Name,
            ResolveExe(p.Exe),
            ["--port", Slot.Plan.Ports["placement.grpc"].ToString(CultureInfo.InvariantCulture),
             "--listen-address", "127.0.0.1",
             "--healthz-port", Slot.Plan.Ports["placement.healthz"].ToString(CultureInfo.InvariantCulture),
             "--healthz-listen-address", "127.0.0.1",
             "--metrics-port", Slot.Plan.Ports["placement.metrics"].ToString(CultureInfo.InvariantCulture),
             "--initial-cluster", $"dapr-placement-0=127.0.0.1:{Slot.Plan.Ports["placement.raft"].ToString(CultureInfo.InvariantCulture)}"],
            new Dictionary<string, string>(StringComparer.Ordinal),
            Path.GetDirectoryName(ResolveExe(p.Exe))!);
        case "mediamtx":
          return new ProcessSpec(
            p.Name,
            ResolveExe(p.Exe),
            [Slot.MediaMtxYmlPath],
            ReadInstanceEnvFile(Slot.MediaMtxEnvFile),
            Path.GetDirectoryName(ResolveExe(p.Exe))!,
            [
              Slot.Plan.Ports["mediamtx.rtsp"], Slot.Plan.Ports["mediamtx.webrtc"],
              Slot.Plan.Ports["mediamtx.api"],
            ]);
        case "keycloak":
        {
          var env = ReadInstanceEnvFile(Slot.KeycloakEnvFile);
          env["JAVA_HOME"] = Path.Combine(Home, "jre");
          env["JAVA_OPTS_KC_HEAP"] = "-Xms64m -Xmx512m";
          env["KEYCLOAK_REALM_NAME"] = Slot.Plan.Keycloak["realm"];
          env["KEYCLOAK_CLIENT_ID"] = Slot.Plan.Keycloak["client"];
          return new ProcessSpec(
            p.Name,
            ResolveExe(p.Exe),
            ["start", "--optimized"],
            env,
            Path.GetDirectoryName(ResolveExe(p.Exe))!);
        }
      }
    }
    return new ProcessSpec(
      p.Name,
      ResolveExe(p.Exe),
      (p.Args ?? []).Select(arg => Expand(arg, $"services.json {p.Name}.args")).ToList(),
      ExpandAll(p.Env, $"services.json {p.Name}.env"),
      Path.GetDirectoryName(ResolveExe(p.Exe))!,
      (p.Ports ?? []).Select(port => ParsePort(Expand(port, $"services.json {p.Name}.ports"), $"{p.Name}.ports")).ToList());
  }

  // The same flags compose gives every sidecar, except that here all of them share one localhost,
  // so each needs ports of its own. daprd listens on every address unless told otherwise: its API
  // and metrics are for its own app and nobody else, so the loopback; the internal port is how
  // other sidecars reach it, so the address it registers at, which is the loopback on one machine.
  //
  // On a core or a node, as in docker-compose.distributed.yml: a configuration of its own (Consul),
  // mutual TLS with a certificate Sentry on the core signs against this app id's token, and the
  // core's placement.
  public ProcessSpec Sidecar(DaprApp a)
  {
    var hostIp = Require("DAPR_HOST_IP");
    var distributed = Role != Role.Standalone;
    var args = new List<string>
    {
      "--app-id", a.AppId,
      "--app-port", Num(AppPort(a)),
      "--app-protocol", a.Protocol,
      "--dapr-http-port", Num(a.DaprHttpPort),
      "--dapr-grpc-port", Num(a.DaprGrpcPort),
      "--dapr-listen-addresses", "127.0.0.1",
      "--dapr-internal-grpc-port", Num(a.DaprInternalGrpcPort),
      "--dapr-internal-grpc-listen-address", hostIp,
      "--metrics-port", Num(a.MetricsPort),
      "--metrics-listen-address", "127.0.0.1",
      "--resources-path", ComponentsDir,
      "--config", distributed ? SidecarConfigPath(a.AppId) : DaprConfigPath,
      "--log-level", "info",
    };
    var env = new Dictionary<string, string> { ["DAPR_HOST_IP"] = hostIp };
    if (Slot is not null)
    {
      var sidecarEnv = ReadInstanceEnvFile(Slot.DaprEnvFiles[a.AppId]);
      foreach (var (key, value) in sidecarEnv) env[key] = value;
      env["DAPR_HOST_IP"] = "127.0.0.1";
    }
    else if (distributed)
    {
      var token = TokenPath(a.AppId);
      if (!File.Exists(token))
        throw new InvalidOperationException(
          $"No Sentry token for app id '{a.AppId}' at {token}: the core mints one per app id ('TaVmsHost core', " +
          "and for a node's app ids into its package)");
      args.AddRange(["--enable-mtls", "--sentry-address", $"{Require("CORE_ADDRESS")}:{RequirePort("DAPR_SENTRY_PORT")}"]);
      env["DAPR_TRUST_ANCHORS"] = Require("DAPR_TRUST_ANCHORS");
      env["DAPR_SENTRY_TOKEN_FILE"] = token;
    }
    if (a.Placement)
    {
      // 127.0.0.1 rather than localhost, which may resolve to ::1 first: placement listens on
      // the IPv4 loopback only (services.json) — on one machine; on several, on the core's address.
      var host = distributed ? Require("CORE_ADDRESS") : "127.0.0.1";
      var placementPort = Slot is not null
        ? Slot.Plan.Ports["placement.grpc"]
        : RequirePort("DAPR_PLACEMENT_PORT");
      args.AddRange(["--placement-host-address", $"{host}:{placementPort}"]);
    }
    var daprd = ResolveExe(@"dapr\daprd.exe");
    return new ProcessSpec(a.SidecarName, daprd, args, env, Path.GetDirectoryName(daprd)!);
  }

  // The whole merged environment, as env_file gives it to every container, plus what is this
  // process's own: its app id and where its sidecar listens (the Dapr SDK reads both ports).
  // In slot mode a service gets only the shareable defaults and its own materialized env file:
  // no other service's or contour's credentials.
  public ProcessSpec App(DaprApp a)
  {
    Dictionary<string, string> env;
    if (Slot is null)
    {
      env = new Dictionary<string, string>(Env);
    }
    else
    {
      env = new Dictionary<string, string>(StringComparer.Ordinal);
      foreach (var (key, value) in Env)
      {
        if (TaVms.Install.ServiceMaterializer.IsShareableBaseVariable(key)) env[key] = value;
      }
      var file = Slot.AppEnvFiles[a.AppId];
      foreach (var (key, value) in ReadInstanceEnvFile(file))
      {
        env[key] = IsPathVariable(key) && !Path.IsPathRooted(value) && value.Length > 0
          ? Path.GetFullPath(Path.Combine(Slot.InstallationRoot,
            value.Replace('/', Path.DirectorySeparatorChar)))
          : value;
      }
    }
    foreach (var (key, value) in ExpandAll(a.Env, $"services.json {a.AppId}.env"))
    {
      env[key] = value;
    }
    env["APP_ID"] = a.AppId;
    env["DAPR_GRPC_PORT"] = Num(a.DaprGrpcPort);
    env["DAPR_HTTP_PORT"] = Num(a.DaprHttpPort);
    var exe = ResolveExe(a.Exe);
    return new ProcessSpec(a.AppId, exe, [], env, Path.GetDirectoryName(exe)!);
  }

  private static bool IsPathVariable(string key) =>
    key is "TAVMS_INSTANCE_ROOT" or "TAVMS_DATA_DIR" or "VMS_LOG_PATH" or "VMS_STORAGE_BASE_PATH" or
      "VMS_EXPORT_BASE_PATH" or "TAVMS_SECRETS_DIR" or "TAVMS_DAPR_COMPONENTS" or "TAVMS_DAPR_RESOLVER" or
      "ROI_ALLOWED_ROOTS";

  private string ResolveExe(string exe) => Path.GetFullPath(Path.Combine(Home, Expand(exe, "services.json exe")));

  private Dictionary<string, string> ExpandAll(IReadOnlyDictionary<string, string>? env, string where) =>
    (env ?? new Dictionary<string, string>()).ToDictionary(kv => kv.Key, kv => Expand(kv.Value, where));

  private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

  private static int ParsePort(string raw, string what) =>
    int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536
      ? port
      : throw new FormatException($"{what}: '{raw}' is not a port number");
}
