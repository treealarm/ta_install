using Microsoft.Extensions.Logging.Abstractions;
using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class SlotModeTests : IDisposable
{
  private readonly Installation _install = new();
  private readonly string _work = Directory.CreateTempSubdirectory("tavms-slot").FullName;
  private readonly string _root;
  private readonly string _registry;

  public SlotModeTests()
  {
    _root = Path.Combine(_work, "root");
    _registry = Path.Combine(_work, "registry");
  }

  public void Dispose()
  {
    _install.Dispose();
    try { Directory.Delete(_work, true); } catch (IOException) { }
  }

  private InstallationPlan ApplyStandalone()
  {
    var manifest = ManifestReader.Parse(
      """{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }""");
    var result = InstallationApplier.Apply(manifest, new ApplyOptions(
      _registry, _root, "pc-01", CheckHostPorts: false, Environment: _ => null));
    var assets = FindAssets();
    var context = new RenderContext
    {
      Root = _root,
      AssetsDir = assets,
      ReadSecret = new SecretStore(_root).TryReadSecret,
    };
    var windows = PlatformRenderers.For("windows").Render(result.Plan, context);
    foreach (var file in windows)
      new SecretStore(_root).WriteFile(file.RelativePath, file.Content, secret: false);
    WindowsRenderer.WindowsMaterializer.Materialize(result.Plan, context, new SecretStore(_root));
    return result.Plan;
  }

  private static string FindAssets()
  {
    for (var dir = new DirectoryInfo(GoldenFixtures.Root); dir is not null; dir = dir.Parent)
    {
      var candidate = Path.Combine(dir.FullName, "init_files");
      if (Directory.Exists(candidate)) return candidate;
    }
    throw new DirectoryNotFoundException("init_files not found");
  }

  private string UnderRoot(string relative) =>
    Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

  private StackConfig Load(string slot) => StackConfig.LoadSlot(_install.Home, _root, "pc-1", slot, _registry);

  private static string ReadSecret(StackConfig config, string fileName) =>
    File.ReadAllText(Path.Combine(config.Data, "secrets", fileName)).Trim();

  [Fact]
  public void Site_and_node_slots_get_their_own_names_ports_files_and_services()
  {
    var plan = ApplyStandalone();
    var sitePlan = plan.Instances.Single(i => i.Role == "site");
    var nodePlan = plan.Instances.Single(i => i.Role == "node");
    var site = Load(sitePlan.Slot);
    var node = Load(nodePlan.Slot);

    Assert.Equal(sitePlan.Names["windowsService"], site.ServiceName);
    Assert.Equal(sitePlan.Names["controlPipe"], site.PipeName);
    Assert.Equal(nodePlan.Names["windowsService"], node.ServiceName);
    Assert.NotEqual(site.ServiceName, node.ServiceName);
    Assert.NotEqual(site.PipeName, node.PipeName);
    Assert.Equal(Path.Combine(_root, "instances", sitePlan.Slot), site.Data);
    Assert.Equal(Path.Combine(_root, "instances", nodePlan.Slot), node.Data);

    // Site: Keycloak only and no placement (no ONVIF actors live there); node: placement because
    // of the ONVIF actors and MediaMTX; neither runs Consul or Sentry.
    Assert.Contains(site.Manifest.Infrastructure, i => i.Name == "keycloak");
    Assert.DoesNotContain(site.Manifest.Infrastructure, i => i.Name == "placement");
    Assert.DoesNotContain(site.Manifest.Infrastructure, i => i.Name is "mediamtx" or "consul-server" or "consul-agent" or "sentry");
    Assert.Contains(node.Manifest.Infrastructure, i => i.Name == "mediamtx");
    Assert.Contains(node.Manifest.Infrastructure, i => i.Name == "placement");
    Assert.DoesNotContain(node.Manifest.Infrastructure, i => i.Name is "keycloak" or "consul-server" or "consul-agent" or "sentry");
    Assert.DoesNotContain(sitePlan.Ports.Keys, k => k.StartsWith("placement.", StringComparison.Ordinal));
    Assert.DoesNotContain(node.Manifest.Apps, a => a.AppId is "roitrc" or "analytics-worker" or "web-vms");
    Assert.Contains(node.Manifest.Apps, a => a.AppId == "vms");
    Assert.DoesNotContain(site.Manifest.Apps, a => a.AppId == "vms");

    Assert.Equal(plan.Resources.Ports["postgres"].ToString(), site.Env["POSTGRES_PORT"]);
    Assert.Equal(plan.Resources.Ports["postgres"].ToString(), node.Env["POSTGRES_PORT"]);
    Assert.Empty(FixedPorts.Duplicates(site));
    Assert.Empty(FixedPorts.Duplicates(node));
    var sitePorts = site.Manifest.Apps.SelectMany(a => new[]
    {
      site.AppPort(a), a.DaprHttpPort, a.DaprGrpcPort, a.DaprInternalGrpcPort, a.MetricsPort,
    }).Concat(site.Manifest.Infrastructure.SelectMany(i => FixedPortsOf(site, i))).ToList();
    var nodePorts = node.Manifest.Apps.SelectMany(a => new[]
    {
      node.AppPort(a), a.DaprHttpPort, a.DaprGrpcPort, a.DaprInternalGrpcPort, a.MetricsPort,
    }).Concat(node.Manifest.Infrastructure.SelectMany(i => FixedPortsOf(node, i))).ToList();
    Assert.Empty(sitePorts.Intersect(nodePorts));

    static IEnumerable<int> FixedPortsOf(StackConfig config, InfraProcess infra)
    {
      var args = config.Infra(infra).Args.Where(a => int.TryParse(a, out _)).Select(int.Parse);
      var ready = config.ReadyPort(infra);
      return ready is null ? args : args.Append(ready.Value);
    }
  }

  [Fact]
  public void A_service_receives_only_its_own_database_credentials_and_tokens()
  {
    var plan = ApplyStandalone();
    var sitePlan = plan.Instances.Single(i => i.Role == "site");
    var site = Load(sitePlan.Slot);
    var vmscfg = site.Manifest.Apps.Single(a => a.AppId == "vmscfg");
    var app = site.App(vmscfg);
    Assert.Equal(sitePlan.Ports["vmscfg.app"].ToString(), app.Env["CFG_VMS_PORT"]);
    Assert.Equal(sitePlan.Ports["vmscfg.dapr-grpc"].ToString(), app.Env["DAPR_GRPC_PORT"]);
    Assert.Equal(UnderRoot(sitePlan.Paths["logs"]), app.Env["VMS_LOG_PATH"]);
    Assert.Equal("pc-1", app.Env["TAVMS_INSTALLATION_ID"]);
    Assert.Contains("POSTGRES_CFG_PASSWORD", app.Env.Keys);
    Assert.Equal("statestore", app.Env["DAPR_STATE_STORE_NAME"]);
    Assert.Contains("vms:vmsfs:", app.Env["MEDIA_SERVER_PAIRS"]);
    Assert.DoesNotContain("POSTGRES_MAP_PASSWORD", app.Env.Keys);
    Assert.DoesNotContain("POSTGRES_MAP_DB", app.Env.Keys);
    Assert.DoesNotContain("RABBITMQ_DEFAULT_PASS", app.Env.Keys);
    Assert.DoesNotContain("KEYCLOAK_ADMIN_PASSWORD", app.Env.Keys);
    var cfgPassword = ReadSecret(site, "db-cfg.password");
    Assert.Equal(cfgPassword, app.Env["POSTGRES_CFG_PASSWORD"]);
    var cfgToken = ReadSecretFrom(site, "secrets/dapr/vmscfg.api-token");
    Assert.Equal(cfgToken, app.Env["DAPR_API_TOKEN"]);
    Assert.NotEqual(cfgToken, app.Env["APP_API_TOKEN"]);
    var mapToken = ReadSecretFrom(site, "secrets/dapr/vmsmap.api-token");
    Assert.DoesNotContain(mapToken, app.Env.Values);

    var sidecar = site.Sidecar(vmscfg);
    Assert.Equal(cfgToken, sidecar.Env["DAPR_API_TOKEN"]);
    Assert.Equal(app.Env["APP_API_TOKEN"], sidecar.Env["APP_API_TOKEN"]);
    Assert.Contains(UnderRoot(sitePlan.Paths["components"]), sidecar.Args);
    Assert.Contains(sidecar.Args, a => a.StartsWith(Path.Combine(_root, "instances", sitePlan.Slot, "dapr"), StringComparison.Ordinal));
    Assert.DoesNotContain("--enable-mtls", sidecar.Args);
    Assert.Contains(sitePlan.Ports["vmscfg.dapr-grpc"].ToString(), sidecar.Args);

    // Keycloak has only its own database block and port, never the app or broker secrets.
    var keycloakSpec = site.Infra(site.Manifest.Infrastructure.Single(i => i.Name == "keycloak"));
    Assert.Contains($"jdbc:postgresql://127.0.0.1:{plan.Resources.Ports["postgres"]}/", keycloakSpec.Env["KC_DB_URL"]);
    Assert.Equal(sitePlan.Ports["keycloak.http"].ToString(), keycloakSpec.Env["KC_HTTP_PORT"]);
    Assert.DoesNotContain("RABBITMQ_DEFAULT_PASS", keycloakSpec.Env.Keys);
    Assert.Equal(["start", "--optimized"], keycloakSpec.Args);
    Assert.Equal("postgres", keycloakSpec.Env["KC_DB"]);
    Assert.Contains("-Xmx", keycloakSpec.Env["JAVA_OPTS_KC_HEAP"]);
    Assert.Equal(sitePlan.Keycloak["realm"], keycloakSpec.Env["KEYCLOAK_REALM_NAME"]);
  }

  [Fact]
  public void Node_services_and_mediamtx_use_the_planned_ports_and_own_secrets()
  {
    var plan = ApplyStandalone();
    var nodePlan = plan.Instances.Single(i => i.Role == "node");
    var node = Load(nodePlan.Slot);
    Assert.Equal(UnderRoot(nodePlan.Paths["root"]), node.Data);

    var vmsfs = node.Manifest.Apps.Single(a => a.AppId == "vmsfs");
    var app = node.App(vmsfs);
    Assert.Equal(nodePlan.Ports["vmsfs.app"].ToString(), app.Env["FS_VMS_PORT"]);
    Assert.Equal(nodePlan.Ports["vmsfs.dapr-grpc"].ToString(), app.Env["DAPR_GRPC_PORT"]);
    Assert.Equal(ReadSecret(node, "db-fs.password"), app.Env["POSTGRES_FS_PASSWORD"]);
    Assert.DoesNotContain("POSTGRES_STATE_PASSWORD", app.Env.Keys);
    Assert.DoesNotContain("RABBITMQ_DEFAULT_PASS", app.Env.Keys);

    var vms = node.Manifest.Apps.Single(a => a.AppId == "vms");
    Assert.Equal(nodePlan.Ports["vms.app"].ToString(), node.App(vms).Env["GRPC_VMS_PORT"]);
    Assert.Equal("vms", node.App(vms).Env["APP_ID"]);
    Assert.True(nodePlan.Databases.ContainsKey("analytics"));
    var analytics = node.Manifest.Apps.Single(a => a.AppId == "vmsanalytics");
    Assert.Equal(nodePlan.Databases["analytics"], node.App(analytics).Env["POSTGRES_ANALYTICS_DB"]);
    Assert.Equal(nodePlan.DatabaseRoles["analytics"], node.App(analytics).Env["POSTGRES_ANALYTICS_USER"]);
    var onvif = node.Manifest.Apps.Single(a => a.AppId == "vmsonvif");
    Assert.Equal(nodePlan.ServerId, node.App(onvif).Env["OWN_SERVER_ID"]);

    var mediamtx = node.Manifest.Infrastructure.Single(i => i.Name == "mediamtx");
    var spec = node.Infra(mediamtx);
    Assert.Equal([Path.Combine(_install.Home, "mediamtx", "mediamtx.yml")], spec.Args);
    Assert.Equal($"127.0.0.1:{nodePlan.Ports["mediamtx.rtsp"]}", spec.Env["MTX_RTSPADDRESS"]);
    Assert.Equal($"127.0.0.1:{nodePlan.Ports["mediamtx.api"]}", spec.Env["MTX_APIADDRESS"]);
    Assert.Equal($"publish-{nodePlan.Slot}", spec.Env["MTX_AUTHINTERNALUSERS_0_USER"]);
    Assert.Equal(ReadSecret(node, "mediamtx-publish.password"), spec.Env["MTX_AUTHINTERNALUSERS_0_PASS"]);
    Assert.Equal(nodePlan.Ports["mediamtx.api"], node.ReadyPort(mediamtx));
    Assert.Contains(nodePlan.Ports["mediamtx.api"], spec.Ports!);

    var placement = node.Manifest.Infrastructure.Single(i => i.Name == "placement");
    var placementSpec = node.Infra(placement);
    Assert.Contains(nodePlan.Ports["placement.grpc"].ToString(), placementSpec.Args);
    Assert.Contains(nodePlan.Ports["placement.healthz"].ToString(), placementSpec.Args);
    Assert.Contains(nodePlan.Ports["placement.metrics"].ToString(), placementSpec.Args);
    Assert.Contains($"dapr-placement-0=127.0.0.1:{nodePlan.Ports["placement.raft"]}", placementSpec.Args);
  }

  [Fact]
  public void Slot_isolation_permits_only_own_sid_on_slot_ports_and_shares_infrastructure_ports()
  {
    var plan = ApplyStandalone();
    var sitePlan = plan.Instances.Single(i => i.Role == "site");
    var nodePlan = plan.Instances.Single(i => i.Role == "node");
    var site = Load(sitePlan.Slot);
    var node = Load(nodePlan.Slot);
    var siteRules = SlotIsolation.Rules(site);
    var nodeRules = SlotIsolation.Rules(node);

    var web = sitePlan.Ports["web-vms.app"];
    Assert.DoesNotContain(siteRules, r => r.Port == web);
    Assert.Contains(siteRules, r => r.Port == sitePlan.Ports["web-vms.dapr-grpc"]);
    Assert.Equal([sitePlan.Names["windowsService"]],
      siteRules.Single(r => r.Port == sitePlan.Ports["web-vms.dapr-grpc"]).PermitServiceNames);
    var cfgRule = siteRules.Single(r => r.Port == sitePlan.Ports["vmscfg.app"]);
    Assert.Equal([sitePlan.Names["windowsService"]], cfgRule.PermitServiceNames);
    var daprRule = siteRules.Single(r => r.Port == sitePlan.Ports["vmscfg.dapr-grpc"]);
    Assert.Equal([sitePlan.Names["windowsService"]], daprRule.PermitServiceNames);
    Assert.Contains(siteRules, r => r.Port == sitePlan.Ports["keycloak.http"]);
    Assert.Contains(nodeRules, r => r.Port == nodePlan.Ports["placement.metrics"]);
    Assert.Contains(nodeRules, r => r.Port == nodePlan.Ports["placement.raft"]);

    var nodeRule = nodeRules.Single(r => r.Port == nodePlan.Ports["vms.app"]);
    Assert.Equal([nodePlan.Names["windowsService"]], nodeRule.PermitServiceNames);
    Assert.DoesNotContain(sitePlan.Names["windowsService"], nodeRule.PermitServiceNames);
    Assert.Contains(nodeRules, r => r.Port == nodePlan.Ports["mediamtx.api"]);

    foreach (var portKey in new[] { "postgres", "rabbitmq", "rabbitmq-management", "erlang-distribution", "epmd" })
    {
      var rule = siteRules.Single(r => r.Port == plan.Resources.Ports[portKey]);
      Assert.Contains(sitePlan.Names["windowsService"], rule.PermitServiceNames);
      Assert.Contains(nodePlan.Names["windowsService"], rule.PermitServiceNames);
      Assert.Contains(plan.Resources.Names["postgresService"], rule.PermitServiceNames);
      Assert.Contains(plan.Resources.Names["rabbitmqService"], rule.PermitServiceNames);
    }
    Assert.NotEqual(SlotIsolation.StatePath(site), SlotIsolation.StatePath(node));
  }

  [Fact]
  public void Missing_wfp_proof_refuses_a_second_set_and_only_warns_for_the_first()
  {
    SlotIsolation.EnsureProofDecision(false, otherSlots: false, "ta1", "/root/instances/ta1/windows/wfp-filters.json",
      NullLogger.Instance);
    var error = Assert.Throws<InvalidOperationException>(() =>
      SlotIsolation.EnsureProofDecision(false, otherSlots: true, "ta2", "path", NullLogger.Instance));
    Assert.Contains("refusing to start a second set", error.Message);
    SlotIsolation.EnsureProofDecision(true, otherSlots: true, "ta2", "path", NullLogger.Instance);
  }

  [Fact]
  public void Legacy_load_is_unchanged_and_slot_files_are_isolated_from_it()
  {
    var plan = ApplyStandalone();
    var legacy = _install.Load();
    Assert.Null(legacy.Slot);
    Assert.Equal("TaVmsHost", legacy.ServiceName);
    Assert.Equal("TaVmsHost.control", legacy.PipeName);
    var slot = Load(plan.Instances.Single(i => i.Role == "site").Slot);
    Assert.NotEqual(legacy.Data, slot.Data);
    Assert.NotEqual(legacy.ServiceName, slot.ServiceName);
    Assert.DoesNotContain(slot.Manifest.Infrastructure, i => i.Name is "consul-server" or "consul-agent" or "sentry");
  }

  private static string ReadSecretFrom(StackConfig config, string relative) =>
    File.ReadAllText(Path.Combine(config.Data, relative.Replace('/', Path.DirectorySeparatorChar))).Trim();
}
