using System.Diagnostics;
using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class InstallationRuntimeTests : IDisposable
{
  private const string HostName = "pc-01";
  private const string InstallationId = "pc-1";
  private const string NodeName = "east";
  private const string WorkerKey = "analytics-worker";
  private const string RoiKey = "roitrc";
  private const string WorkerAppId = "analytics-worker-east";
  private const string RoiAppId = "roitrc-east";
  private const string AnalyticsServiceKey = "vmsanalytics";
  private const string VideoServiceKey = "vms";
  private const string WebServiceKey = "web-vms";
  private const string Loopback = "127.0.0.1";
  private const string ContainerModelPath = "/models";
  private const string InstallPrefix = "/opt/treealarm/vms";
  private const string SystemdRoot = "/srv/treealarm";
  private const string WindowsRoot = @"C:\ProgramData\TreeAlarm\Instances";
  private const string PostgreSQLPasswordKey = "POSTGRES_PASSWORD";
  private const string RabbitMqPasswordKey = "RABBITMQ_DEFAULT_PASS";
  private const string KeycloakPasswordKey = "KEYCLOAK_ADMIN_PASSWORD";
  private const string WhepKeyName = "VMS_WHEP_SESSION_KEY";
  private const string MediaMtxPublishKey = "VMS_MEDIAMTX_PUBLISH_PASS";
  private const string LoggerAppIdKey = "DAPR_LOGGER_APP_ID";
  private const string WorkerIdsKey = "DAPR_ANALYTICS_WORKER_APP_IDS";
  private const string ModelPathKey = "ANALYTICS_MODEL_PATH";
  private const string DeviceKey = "ANALYTICS_DEVICE";
  private const string DecoderKey = "ANALYTICS_VIDEO_DECODER";
  private const string GrpcPortKey = "ANALYTICS_GRPC_PORT";
  private const string GrpcBindKey = "ANALYTICS_GRPC_BIND";
  private const string RtspPortKey = "ANALYTICS_RTSP_PORT";
  private const string RtspBindKey = "ANALYTICS_RTSP_BIND";
  private const string AdvertiseHostKey = "ANALYTICS_ADVERTISE_HOST";
  private const string RoiBindKey = "GRPC_ROI_BIND";
  private const string RoiPortKey = "GRPC_ROI_PORT";
  private const string RoiRootsKey = "ROI_ALLOWED_ROOTS";
  private const string ApiTokenKey = "APP_API_TOKEN";
  private const string TraverseCommand = "grant_traverse";
  private const string SetFaclCommand = "setfacl";
  private const string PostgresInitInstalled = "/etc/treealarm/postgres-init-pc-1.sh";
  private const string RabbitMqInitInstalled = "/etc/treealarm/rabbitmq-init-pc-1.sh";

  private readonly string _work = Directory.CreateTempSubdirectory("tavms-runtime").FullName;

  public void Dispose()
  {
    try { Directory.Delete(_work, true); } catch (IOException) { }
  }

  private static string FindRepoRoot()
  {
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
    {
      if (File.Exists(Path.Combine(dir.FullName, "tools", "TaVms.Install", "TaVms.Install.csproj")))
        return dir.FullName;
    }
    throw new DirectoryNotFoundException("ta_install repository root not found");
  }

  private static Dictionary<string, string> ReadEnvFile(string path)
  {
    var env = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var raw in File.ReadAllLines(path))
    {
      var line = raw.Trim();
      if (line.Length == 0 || line.StartsWith('#')) continue;
      var eq = line.IndexOf('=');
      if (eq <= 0) continue;
      var key = line[..eq].Trim();
      var value = line[(eq + 1)..].Trim();
      if (value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\''))
        value = value[1..^1];
      env[key] = value;
    }
    return env;
  }

  private static Dictionary<string, string> ShippedBaseEnv() =>
    ReadEnvFile(Path.Combine(FindRepoRoot(), ".env"));

  private static ManifestDocument Manifest(string json) => ManifestReader.Parse(json);

  private static string NodeTasksManifest => """
    { "formatVersion": 1, "installationId": "pc-1", "instances": [
      { "role": "site", "localName": "main" },
      { "role": "node", "localName": "east", "mediaMtx": false,
        "tasks": ["analytics", "roi"] }
    ] }
    """;

  private static ApplyOptions Options(
    string registry, string root, Dictionary<string, string>? baseEnv = null) =>
    new(registry, root, HostName, CheckHostPorts: false, Environment: _ => null, BaseEnv: baseEnv);

  private static string ReadEnvLine(string path, string key)
  {
    var line = File.ReadAllLines(path).Single(l => l.StartsWith(key + "=", StringComparison.Ordinal));
    return line[(key.Length + 1)..].Trim('"', '\'');
  }

  private static RenderContext RenderContext(string platform, string root) => new()
  {
    Root = root,
    InstallPrefix = InstallPrefix,
    AssetsDir = Path.Combine(FindRepoRoot(), "init_files"),
    ReadSecret = relative => "golden-" + Path.GetFileName(relative),
  };

  [Fact]
  public void Every_service_reads_its_own_contours_vmscfg_and_a_node_fs_uses_its_fs_id()
  {
    const string cfgAppIdKey = "DAPR_CFG_APP_ID";
    const string cfgServiceKey = "vmscfg";
    const string fsServiceKey = "vmsfs";
    const string videoServiceAppId = "vms";
    const string foreignCfgAppId = "vmscfg-elsewhere";
    var registry = Path.Combine(_work, "cfg-registry");
    var root = Path.Combine(_work, "cfg-root");
    var baseEnv = ShippedBaseEnv();
    // A shared legacy environment naming another machine's VmsCfg must not redirect a Node.
    baseEnv[cfgAppIdKey] = foreignCfgAppId;
    var result = InstallationApplier.Apply(Manifest(NodeTasksManifest), Options(registry, root, baseEnv));
    var store = new SecretStore(root);
    ServiceMaterializer.Materialize(result.Plan, store, baseEnv, root, "compose", requireContracts: true);

    var node = result.Plan.Instances.Single(i => i.Role == "node");
    var localCfgAppId = node.Services.Single(s => s.Key == cfgServiceKey).AppId;
    Assert.NotEqual(foreignCfgAppId, localCfgAppId);
    var config = Path.Combine(root, "instances", node.Slot, "config");
    foreach (var service in node.Services)
    {
      Assert.Equal(localCfgAppId, ReadEnvLine(Path.Combine(config, $"{service.Key}.env"), cfgAppIdKey));
    }

    // A Node's VmsFs resolves its pairing by APP_ID against fs_id, not against the video server id.
    var fsAppId = ReadEnvLine(Path.Combine(config, $"{fsServiceKey}.env"), "APP_ID");
    var videoAppId = ReadEnvLine(Path.Combine(config, $"{VideoServiceKey}.env"), "APP_ID");
    Assert.Equal(node.ServerId, videoAppId);
    Assert.Equal(videoServiceAppId + "-" + NodeName, videoAppId);
    Assert.Equal(node.Pair![1], fsAppId);
    Assert.NotEqual(videoAppId, fsAppId);
    Assert.StartsWith(node.ServerId + ":" + fsAppId + ":", ReadEnvLine(
      Path.Combine(config, $"{fsServiceKey}.env"), "MEDIA_SERVER_PAIRS"));

    // The Site's own services still read the Site's VmsCfg, not the foreign base value.
    var site = result.Plan.Instances.Single(i => i.Role == "site");
    var siteCfgAppId = site.Services.Single(s => s.Key == cfgServiceKey).AppId;
    Assert.Equal(siteCfgAppId, ReadEnvLine(
      Path.Combine(root, "instances", site.Slot, "config", $"{WebServiceKey}.env"), cfgAppIdKey));
  }

  [Fact]
  public void Vmscfg_does_not_receive_the_map_slice_source_before_47e()
  {
    const string mapAppIdKey = "DAPR_MAP_APP_ID";
    const string cfgServiceKey = "vmscfg";
    const string singletonServiceKey = "vmssingleton";
    var registry = Path.Combine(_work, "map-registry");
    var root = Path.Combine(_work, "map-root");
    var baseEnv = ShippedBaseEnv();
    Assert.Equal("vmsmap", baseEnv[mapAppIdKey]);
    var result = InstallationApplier.Apply(Manifest(NodeTasksManifest), Options(registry, root, baseEnv));
    ServiceMaterializer.Materialize(
      result.Plan, new SecretStore(root), baseEnv, root, "compose", requireContracts: true);
    var site = result.Plan.Instances.Single(i => i.Role == "site");
    var config = Path.Combine(root, "instances", site.Slot, "config");
    Assert.False(ReadEnvFile(Path.Combine(config, $"{cfgServiceKey}.env")).ContainsKey(mapAppIdKey));
    Assert.Equal("vmsmap", ReadEnvLine(Path.Combine(config, $"{singletonServiceKey}.env"), mapAppIdKey));
    // The Node's VmsCfg verifies storage roots against the local base before applying a slice.
    var node = result.Plan.Instances.Single(i => i.Role == "node");
    Assert.Contains(node.Mounts, m =>
      m.Service == cfgServiceKey && m.Target == "/var/lib/ta-vms/media_storage");
  }

  [Fact]
  public void Empty_node_renders_no_worker_or_roi_processes_sidecars_or_targets()
  {
    var registry = Path.Combine(_work, "empty-registry");
    var root = Path.Combine(_work, "empty-root");
    var result = InstallationApplier.Apply(
      Manifest("""{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }"""),
      Options(registry, root, ShippedBaseEnv()));
    var node = result.Plan.Instances.Single(i => i.Role == "node");
    Assert.DoesNotContain(node.Services, s => s.Key is WorkerKey or RoiKey);
    Assert.DoesNotContain(node.Ports.Keys, k =>
      k.StartsWith(WorkerKey + ".", StringComparison.Ordinal) || k.StartsWith(RoiKey + ".", StringComparison.Ordinal));
    Assert.Equal("vms:vmsfs:vmsonvif:vmslogger::vmsanalytics", node.MediaServerPair);

    var config = Path.Combine(root, node.Paths["config"].Replace('/', Path.DirectorySeparatorChar));
    Assert.False(File.Exists(Path.Combine(config, $"{WorkerKey}.env")));
    Assert.False(File.Exists(Path.Combine(config, $"{RoiKey}.env")));
    Assert.Equal("", ReadEnvLine(Path.Combine(config, $"{AnalyticsServiceKey}.env"), WorkerIdsKey));
    Assert.DoesNotContain(ModelPathKey,
      File.ReadAllText(Path.Combine(config, $"{VideoServiceKey}.env")));

    var compose = PlatformRenderers.For("compose")
      .Render(result.Plan, RenderContext("compose", SystemdRoot)).ToDictionary(f => f.RelativePath);
    var nodeCompose = compose[$"instances/{node.Slot}/compose.yml"].Content;
    Assert.DoesNotContain(WorkerKey, nodeCompose);
    Assert.DoesNotContain(RoiKey, nodeCompose);
    var systemd = PlatformRenderers.For("systemd")
      .Render(result.Plan, RenderContext("systemd", SystemdRoot)).ToDictionary(f => f.RelativePath);
    Assert.DoesNotContain(systemd.Keys, k =>
      k.StartsWith($"instances/{node.Slot}/", StringComparison.Ordinal) &&
      (k.Contains(WorkerKey, StringComparison.Ordinal) || k.Contains(RoiKey, StringComparison.Ordinal)));
    var windows = PlatformRenderers.For("windows")
      .Render(result.Plan, RenderContext("windows", WindowsRoot)).ToDictionary(f => f.RelativePath);
    var nodeJson = windows[WindowsRenderer.InstanceJsonPath(node.Slot)].Content;
    Assert.DoesNotContain(WorkerKey, nodeJson);
    Assert.DoesNotContain(RoiKey, nodeJson);
  }

  [Fact]
  public void Node_tasks_materialize_real_worker_and_roi_settings_from_one_plan()
  {
    var registry = Path.Combine(_work, "tasks-registry");
    var root = Path.Combine(_work, "tasks-root");
    var baseEnv = ShippedBaseEnv();
    var result = InstallationApplier.Apply(Manifest(NodeTasksManifest), Options(registry, root, baseEnv));
    var node = result.Plan.Instances.Single(i => i.Role == "node");
    var config = Path.Combine(root, node.Paths["config"].Replace('/', Path.DirectorySeparatorChar));

    var workerPath = Path.Combine(config, $"{WorkerKey}.env");
    Assert.Equal(WorkerAppId, ReadEnvLine(workerPath, "APP_ID"));
    Assert.Equal(node.Ports[$"{WorkerKey}.app"].ToString(), ReadEnvLine(workerPath, GrpcPortKey));
    Assert.Equal(Loopback, ReadEnvLine(workerPath, GrpcBindKey));
    Assert.Equal(node.Ports[$"{WorkerKey}.rtsp"].ToString(), ReadEnvLine(workerPath, RtspPortKey));
    Assert.NotEqual(ReadEnvLine(workerPath, GrpcPortKey), ReadEnvLine(workerPath, RtspPortKey));
    Assert.Equal(Loopback, ReadEnvLine(workerPath, RtspBindKey));
    Assert.Equal(Loopback, ReadEnvLine(workerPath, AdvertiseHostKey));
    Assert.Equal(ContainerModelPath, ReadEnvLine(workerPath, ModelPathKey));
    Assert.Equal(baseEnv[DeviceKey], ReadEnvLine(workerPath, DeviceKey));
    Assert.Equal(baseEnv[DecoderKey], ReadEnvLine(workerPath, DecoderKey));
    var appToken = File.ReadAllText(Path.Combine(
      root, "instances", node.Slot, "secrets", "dapr", $"{WorkerKey}.app-token")).Trim();
    Assert.Equal(appToken, ReadEnvLine(workerPath, ApiTokenKey));

    var roiPath = Path.Combine(config, $"{RoiKey}.env");
    Assert.Equal(RoiAppId, ReadEnvLine(roiPath, "APP_ID"));
    Assert.Equal(node.Ports[$"{RoiKey}.app"].ToString(), ReadEnvLine(roiPath, RoiPortKey));
    Assert.Equal(Loopback, ReadEnvLine(roiPath, RoiBindKey));
    var storage = root.Replace('\\', '/') + "/" + node.Paths["storage"];
    var allowedRoots = ReadEnvLine(roiPath, RoiRootsKey);
    Assert.Equal(storage, allowedRoots);
    Assert.True(Path.IsPathRooted(allowedRoots));
    Assert.DoesNotContain("/instances/" + result.Plan.Instances.Single(i => i.Role == "site").Slot + "/",
      ReadEnvLine(roiPath, RoiRootsKey));

    var analyticsEnv = Path.Combine(config, $"{AnalyticsServiceKey}.env");
    Assert.Equal(WorkerAppId, ReadEnvLine(analyticsEnv, WorkerIdsKey));
    Assert.Equal(node.ServerId, ReadEnvLine(analyticsEnv, "OWN_SERVER_ID"));

    // The optional services receive only their own slot volumes: the worker logs, ROI the clip
    // storage and logs, never the slot's data/exports and never a neighbour's path.
    var workerMounts = node.Mounts.Where(m => m.Service == WorkerKey).Select(m => m.Target).ToList();
    Assert.Contains("/var/lib/ta-vms/logs", workerMounts);
    Assert.DoesNotContain("/var/lib/ta-vms/media_storage", workerMounts);
    Assert.DoesNotContain("/var/lib/ta-vms/data", workerMounts);
    var roiMounts = node.Mounts.Where(m => m.Service == RoiKey).Select(m => m.Target).ToList();
    Assert.Contains("/var/lib/ta-vms/logs", roiMounts);
    Assert.Contains("/var/lib/ta-vms/media_storage", roiMounts);
    Assert.DoesNotContain("/var/lib/ta-vms/data", roiMounts);
    Assert.DoesNotContain("/var/lib/ta-vms/exports", roiMounts);
    Assert.All(node.Mounts, m => Assert.Contains($"instances/{node.Slot}/", m.Source));

    // Worker-only defaults and plan-owned addresses never leak into the other services.
    var videoEnv = File.ReadAllText(Path.Combine(config, $"{VideoServiceKey}.env"));
    Assert.DoesNotContain(ModelPathKey, videoEnv);
    Assert.DoesNotContain(GrpcPortKey, videoEnv);
    Assert.DoesNotContain(RtspPortKey, videoEnv);
    Assert.DoesNotContain(WorkerIdsKey, videoEnv);

    var compose = PlatformRenderers.For("compose")
      .Render(result.Plan, RenderContext("compose", SystemdRoot)).ToDictionary(f => f.RelativePath);
    var nodeCompose = compose[$"instances/{node.Slot}/compose.yml"].Content;
    Assert.Contains($"  {WorkerKey}:", nodeCompose);
    Assert.Contains($"  {WorkerKey}-dapr:", nodeCompose);
    Assert.Contains($"  {RoiKey}:", nodeCompose);
    Assert.Contains($"  {RoiKey}-dapr:", nodeCompose);
    Assert.Contains($"\"{node.Ports[$"{WorkerKey}.app"]}\"", nodeCompose);

    var systemd = PlatformRenderers.For("systemd")
      .Render(result.Plan, RenderContext("systemd", SystemdRoot)).ToDictionary(f => f.RelativePath);
    Assert.Contains($"instances/{node.Slot}/systemd/tavms-{node.Slot}-{WorkerKey}.service", systemd.Keys);
    Assert.Contains($"instances/{node.Slot}/systemd/tavms-{node.Slot}-{WorkerKey}-dapr.service", systemd.Keys);
    Assert.Contains($"instances/{node.Slot}/systemd/tavms-{node.Slot}-{RoiKey}.service", systemd.Keys);
    Assert.Contains(node.Ports[$"{WorkerKey}.rtsp"].ToString(),
      systemd[$"instances/{node.Slot}/systemd/firewall.nft"].Content);
  }

  [Fact]
  public void Systemd_render_uses_the_install_prefix_model_path_and_repeat_apply_keeps_it()
  {
    var registry = Path.Combine(_work, "prefix-registry");
    var root = Path.Combine(_work, "prefix-root");
    var baseEnv = ShippedBaseEnv();
    var result = InstallationApplier.Apply(Manifest(NodeTasksManifest), Options(registry, root, baseEnv));
    var node = result.Plan.Instances.Single(i => i.Role == "node");
    var store = new SecretStore(root);
    ServiceMaterializer.Materialize(result.Plan, store, baseEnv, root,
      "systemd", InstallPrefix, requireContracts: true);
    var workerEnv = Path.Combine(root, "instances", node.Slot, "config", $"{WorkerKey}.env");
    var systemdModelPath = InstallPrefix + "/video_a/models";
    Assert.Equal(systemdModelPath, ReadEnvLine(workerEnv, ModelPathKey));

    // A repeat apply without --base-env (for example apply --provision) reuses the saved effective
    // settings instead of dropping the platform-adjusted path or the shareable values.
    var repeat = InstallationApplier.Apply(Manifest(NodeTasksManifest), Options(registry, root));
    Assert.True(repeat.ReusedExisting);
    Assert.Equal(systemdModelPath, ReadEnvLine(workerEnv, ModelPathKey));
    Assert.Equal(baseEnv[LoggerAppIdKey], ReadEnvLine(
      Path.Combine(root, "instances", result.Plan.Instances.Single(i => i.Role == "site").Slot,
        "config", $"{WebServiceKey}.env"), LoggerAppIdKey));
  }

  [Fact]
  public void Worker_and_roi_platform_support_is_refused_before_writing_process_files()
  {
    var planResult = InstallationPlanner.Plan(Manifest(NodeTasksManifest),
      new HostRegistryDocument(), new PlannerOptions(HostName));
    var plan = planResult.Plan;
    var windows = Assert.Throws<ManifestException>(() =>
      PlatformRenderers.For("windows").Render(plan, RenderContext("windows", WindowsRoot)));
    Assert.Contains("not supported on platform 'windows'", windows.Message);
    var kubernetes = Assert.Throws<ManifestException>(() =>
      PlatformRenderers.For("kubernetes").Render(plan, RenderContext("kubernetes", SystemdRoot)));
    Assert.Contains("not supported on platform 'kubernetes'", kubernetes.Message);

    var preflight = Assert.Throws<ManifestException>(() => HostPreflight.Check(
      plan, planResult.Manifest,
      new PreflightOptions(Root: _work, Platform: "windows", CheckRootWritable: false)));
    Assert.Contains(WorkerKey, preflight.Message);
    Assert.Contains(RoiKey, preflight.Message);

    Assert.NotEmpty(PlatformRenderers.For("compose").Render(plan, RenderContext("compose", SystemdRoot)));
    Assert.NotEmpty(PlatformRenderers.For("systemd").Render(plan, RenderContext("systemd", SystemdRoot)));
  }

  [Fact]
  public void Missing_required_worker_settings_fail_before_any_service_environment_is_written()
  {
    var registry = Path.Combine(_work, "contract-registry");
    var root = Path.Combine(_work, "contract-root");
    var baseEnv = ShippedBaseEnv();
    baseEnv.Remove(DeviceKey);

    var error = Assert.Throws<ManifestException>(() => InstallationApplier.Apply(
      Manifest(NodeTasksManifest), Options(registry, root, baseEnv)));
    Assert.Contains($"service '{WorkerKey}'", error.Message);
    Assert.Contains(DeviceKey, error.Message);
    Assert.True(!Directory.Exists(Path.Combine(root, "instances")) ||
      Directory.GetFiles(root, $"{WorkerKey}.env", SearchOption.AllDirectories).Length == 0);
    Assert.False(File.Exists(Path.Combine(root, "installations", InstallationId, "base.env")));
  }

  [Fact]
  public void Missing_web_logger_app_id_is_refused_and_repeat_apply_keeps_all_env_keys()
  {
    var registry = Path.Combine(_work, "web-registry");
    var root = Path.Combine(_work, "web-root");
    var baseEnv = ShippedBaseEnv();
    baseEnv.Remove(LoggerAppIdKey);
    var error = Assert.Throws<ManifestException>(() => InstallationApplier.Apply(
      Manifest(NodeTasksManifest), Options(registry, root, baseEnv)));
    Assert.Contains($"service '{WebServiceKey}'", error.Message);
    Assert.Contains(LoggerAppIdKey, error.Message);

    var okRegistry = Path.Combine(_work, "keys-registry");
    var okRoot = Path.Combine(_work, "keys-root");
    var shipped = ShippedBaseEnv();
    InstallationApplier.Apply(Manifest(NodeTasksManifest), Options(okRegistry, okRoot, shipped));
    var configDirs = Directory.GetDirectories(Path.Combine(okRoot, "instances"), "ta*")
      .Select(slot => Path.Combine(slot, "config")).ToList();
    var before = configDirs.ToDictionary(
      dir => dir,
      dir => Directory.GetFiles(dir, "*.env")
        .ToDictionary(f => Path.GetFileName(f)!, f => File.ReadAllText(f), StringComparer.Ordinal));
    var snapshotPath = Path.Combine(okRoot, "installations", InstallationId, "base.env");
    Assert.True(File.Exists(snapshotPath));
    var snapshot = File.ReadAllText(snapshotPath);
    foreach (var secret in new[] { PostgreSQLPasswordKey, RabbitMqPasswordKey, KeycloakPasswordKey,
               WhepKeyName, MediaMtxPublishKey })
      Assert.DoesNotContain(secret + "=", snapshot);

    var repeat = InstallationApplier.Apply(Manifest(NodeTasksManifest), Options(okRegistry, okRoot));
    Assert.True(repeat.ReusedExisting);
    foreach (var (dir, expected) in before)
    {
      var actual = Directory.GetFiles(dir, "*.env")
        .ToDictionary(f => Path.GetFileName(f)!, f => File.ReadAllText(f), StringComparer.Ordinal);
      Assert.Equal(expected.Keys.OrderBy(k => k, StringComparer.Ordinal),
        actual.Keys.OrderBy(k => k, StringComparer.Ordinal));
      foreach (var (name, content) in expected)
        Assert.Equal(content, actual[name]);
    }
  }

  [Fact]
  public void Systemd_install_scripts_grant_minimal_traverse_and_bootstrap_the_broker_admin()
  {
    var planResult = InstallationPlanner.Plan(Manifest(
      """{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }"""),
      new HostRegistryDocument(), new PlannerOptions(HostName));
    var plan = planResult.Plan;
    var files = PlatformRenderers.For("systemd")
      .Render(plan, RenderContext("systemd", SystemdRoot)).ToDictionary(f => f.RelativePath);
    var infraInstall = files[$"installations/{InstallationId}/infrastructure/systemd/install.sh"].Content;
    var postgresUnit = files[$"installations/{InstallationId}/infrastructure/systemd/tavms-infra-{InstallationId}-postgres.service"].Content;
    var rabbitUnit = files[$"installations/{InstallationId}/infrastructure/systemd/tavms-infra-{InstallationId}-rabbitmq.service"].Content;
    var rabbitInit = files[SystemdRenderer.InfraRabbitMqInitPath(InstallationId)].Content;
    var postgresInit = files[SystemdRenderer.InfraPostgresInitPath(InstallationId)].Content;

    Assert.DoesNotContain("chmod 0755", infraInstall);
    Assert.Contains($"chmod 0700 '{SystemdRoot}'", infraInstall);
    Assert.Contains(TraverseCommand, infraInstall);
    Assert.Contains(SetFaclCommand, infraInstall);
    Assert.Contains("chmod 0640", infraInstall);
    Assert.Contains("rabbitmq-admin.env", infraInstall);
    Assert.Contains(PostgresInitInstalled, infraInstall);
    Assert.Contains(RabbitMqInitInstalled, infraInstall);

    foreach (var slot in plan.Instances.Select(i => i.Slot))
    {
      var slotInstall = files[$"instances/{slot}/systemd/install.sh"].Content;
      Assert.DoesNotContain("chmod 0755", slotInstall);
      Assert.Contains(TraverseCommand, slotInstall);
      Assert.Contains($"chmod 0700 '{SystemdRoot}'", slotInstall);
      Assert.Contains(SetFaclCommand, slotInstall);
      // Every slot (Site and Node) has its own local backup task user and needs read access to
      // its own config, components and installation infrastructure config.
      Assert.Contains($"grant_traverse \"$BACKUP_USER\" '{SystemdRoot}/instances'", slotInstall);
      Assert.Contains($"grant_traverse \"$BACKUP_USER\" '{SystemdRoot}/installations/{InstallationId}'", slotInstall);
      Assert.Contains($"setfacl -R -m \"u:\"$BACKUP_USER\":rX\" '{SystemdRoot}/instances/{slot}/config'", slotInstall);
      Assert.Contains($"setfacl -R -m \"u:\"$BACKUP_USER\":rX\" '{SystemdRoot}/installations/{InstallationId}/infrastructure/config'", slotInstall);
    }

    Assert.Contains($"ExecStartPre=/bin/sh {PostgresInitInstalled}", postgresUnit);
    Assert.DoesNotContain("/installations/", postgresUnit.Split("ExecStartPre=")[1].Split('\n')[0]);
    Assert.Contains($"ExecStartPre=/bin/sh {RabbitMqInitInstalled}", rabbitUnit);
    Assert.Contains("default_user", rabbitInit);
    Assert.Contains("default_pass", rabbitInit);
    Assert.Contains("default_permissions.configure", rabbitInit);
    Assert.Contains("rabbitmq-admin.env", rabbitInit);
    Assert.Contains("BASE=", rabbitInit);

    // The rendered settings file stays secret-free; the broker bootstrap builds the effective one.
    var renderedConfig = files[$"installations/{InstallationId}/infrastructure/config/rabbitmq.conf"].Content;
    Assert.DoesNotContain("default_pass", renderedConfig);
    Assert.Contains("default_user", rabbitInit);

    if (OperatingSystem.IsWindows()) return;
    var tempRoot = Path.Combine(_work, "systemd-root");
    var store = new SecretStore(tempRoot);
    ServiceMaterializer.EnsureSecrets(plan, store);
    var tempContext = new RenderContext
    {
      Root = tempRoot,
      InstallPrefix = InstallPrefix,
      AssetsDir = Path.Combine(FindRepoRoot(), "init_files"),
      ReadSecret = store.TryReadSecret,
    };
    var tempFiles = PlatformRenderers.For("systemd").Render(plan, tempContext)
      .ToDictionary(f => f.RelativePath, f => f.Content);
    foreach (var file in tempFiles.Where(f => f.Key.StartsWith(
               $"installations/{InstallationId}/infrastructure/config/", StringComparison.Ordinal) ||
               f.Key == SystemdRenderer.InfraRabbitMqInitPath(InstallationId)))
      store.WriteFile(file.Key, file.Value, secret: false);
    store.EnsureDirectory($"installations/{InstallationId}/infrastructure/rabbitmq", secret: true);
    store.EnsureDirectory($"installations/{InstallationId}/infrastructure/secrets", secret: true);
    store.EnsureDirectory($"installations/{InstallationId}/infrastructure/config", secret: true);
    SystemdRenderer.SystemdMaterializer.Materialize(plan, tempContext, store);
    var rabbitEnv = store.Resolve($"installations/{InstallationId}/infrastructure/config/systemd-rabbitmq.env");
    var expectedRuntimeConfig =
      tempRoot + $"/installations/{InstallationId}/infrastructure/rabbitmq/rabbitmq.conf";
    Assert.Contains($"RABBITMQ_CONFIG_FILE={expectedRuntimeConfig}", File.ReadAllText(rabbitEnv));
    var initPath = store.Resolve(SystemdRenderer.InfraRabbitMqInitPath(InstallationId));
    using var process = Process.Start(new ProcessStartInfo("/bin/sh", initPath)
    {
      RedirectStandardError = true,
      RedirectStandardOutput = true,
      UseShellExecute = false,
    })!;
    process.WaitForExit(10_000);
    Assert.True(process.HasExited);
    Assert.Equal(0, process.ExitCode);
    var runtimeConfig = File.ReadAllText(expectedRuntimeConfig);
    Assert.Contains("default_user = tavms-admin-pc-1", runtimeConfig);
    Assert.Contains("default_pass = ", runtimeConfig);
    Assert.Contains("default_permissions.configure = .*", runtimeConfig);
    Assert.Contains("listeners.tcp.1 = 127.0.0.1:", runtimeConfig);
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
      File.GetUnixFileMode(expectedRuntimeConfig));
  }
}
