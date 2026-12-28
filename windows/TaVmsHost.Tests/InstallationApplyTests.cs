using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class InstallationApplyTests : IDisposable
{
  private const string HostName = "pc-01";
  private readonly string _work = Directory.CreateTempSubdirectory("tavms-apply").FullName;
  private readonly string _registry;
  private readonly string _root;

  public InstallationApplyTests()
  {
    _registry = Path.Combine(_work, "registry");
    _root = Path.Combine(_work, "root");
  }

  public void Dispose()
  {
    try { Directory.Delete(_work, true); } catch (IOException) { }
  }

  private ApplyOptions Options(bool provision = false, Action<string>? hook = null) =>
    new(_registry, _root, HostName, Provision: provision, CheckHostPorts: false,
      Environment: _ => null, StepHook: hook);

  private static ManifestDocument Manifest(string json) => ManifestReader.Parse(json);

  private static string SecretValue(string path) => File.ReadAllText(path).Trim();

  [Fact]
  public void Apply_writes_owner_only_secrets_components_and_a_protected_manifest()
  {
    var result = InstallationApplier.Apply(
      Manifest("""{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }"""),
      Options());

    Assert.False(result.ReusedExisting);
    Assert.Equal("pc-1", result.Plan.InstallationId);
    Assert.Equal(2, result.Plan.Instances.Count);

    var manifestPath = Path.Combine(_root, "installations", "pc-1", "manifest.json");
    Assert.True(File.Exists(manifestPath));
    Assert.Equal("pc-1", ManifestReader.ParseFile(manifestPath).InstallationId);
    if (!OperatingSystem.IsWindows())
    {
      Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(manifestPath));
      var config = Path.Combine(_root, "instances", "ta1", "config", "vmscfg.env");
      Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(config));
      Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
        File.GetUnixFileMode(Path.Combine(_root, "instances", "ta1", "secrets")));
    }

    var site = result.Plan.Instances.Single(i => i.Role == "site");
    var node = result.Plan.Instances.Single(i => i.Role == "node");
    var siteComponents = Path.Combine(_root, site.Paths["components"].Replace('/', Path.DirectorySeparatorChar));
    var nodeComponents = Path.Combine(_root, node.Paths["components"].Replace('/', Path.DirectorySeparatorChar));
    Assert.Contains(site.Databases["state"], File.ReadAllText(Path.Combine(siteComponents, "statestore.yaml")));
    Assert.Contains(node.Databases["state"], File.ReadAllText(Path.Combine(nodeComponents, "statestore.yaml")));
    Assert.Contains(site.Broker["vhost"], File.ReadAllText(Path.Combine(siteComponents, "orderpubsub.yaml")));
    Assert.Contains(node.Broker["vhost"], File.ReadAllText(Path.Combine(nodeComponents, "orderpubsub.yaml")));
    Assert.DoesNotContain(node.Broker["vhost"], File.ReadAllText(Path.Combine(siteComponents, "orderpubsub.yaml")));

    // A service environment holds its own DB block and its own tokens, not the other DB blocks
    // or the broker credentials of the contour.
    var vmscfgEnv = File.ReadAllText(Path.Combine(_root, "instances", "ta1", "config", "vmscfg.env"));
    Assert.Contains("POSTGRES_CFG_PASSWORD=", vmscfgEnv);
    Assert.DoesNotContain("POSTGRES_MAP_DB=", vmscfgEnv);
    Assert.DoesNotContain("POSTGRES_KEYCLOAK_PASSWORD=", vmscfgEnv);
    Assert.DoesNotContain("RABBITMQ_DEFAULT_PASS=", vmscfgEnv);
    Assert.DoesNotContain("RABBITMQ_PASSWORD", vmscfgEnv);

    var vmsmapEnv = File.ReadAllText(Path.Combine(_root, "instances", "ta1", "config", "vmsmap.env"));
    Assert.Contains("POSTGRES_MAP_PASSWORD=", vmsmapEnv);
    Assert.DoesNotContain("POSTGRES_CFG_PASSWORD=", vmsmapEnv);

    var cfgToken = SecretValue(Path.Combine(_root, "instances", "ta1", "secrets", "dapr", "vmscfg.api-token"));
    var mapToken = SecretValue(Path.Combine(_root, "instances", "ta1", "secrets", "dapr", "vmsmap.api-token"));
    Assert.NotEqual(cfgToken, mapToken);
    Assert.Contains($"DAPR_API_TOKEN={cfgToken}", vmscfgEnv);
    Assert.DoesNotContain(mapToken, vmscfgEnv);
  }

  [Fact]
  public void Repeating_apply_keeps_secrets_manifest_and_registry_reservations()
  {
    var manifest = Manifest("""{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }""");
    var first = InstallationApplier.Apply(manifest, Options());
    var envPath = Path.Combine(_root, "instances", "ta1", "config", "vmscfg.env");
    var manifestPath = Path.Combine(_root, "installations", "pc-1", "manifest.json");
    var envBefore = File.ReadAllText(envPath);
    var manifestBefore = File.ReadAllText(manifestPath);
    var registryBefore = HostRegistry.Load(_registry);
    var reservationCount = registryBefore.Reservations.Count;
    var committedBefore = registryBefore.Reservations.Count(r => r.OperationId is null);

    var second = InstallationApplier.Apply(manifest, Options());
    Assert.True(second.ReusedExisting);
    Assert.Equal(first.Plan.Instances.Select(i => i.Slot), second.Plan.Instances.Select(i => i.Slot));
    Assert.Equal(envBefore, File.ReadAllText(envPath));
    Assert.Equal(manifestBefore, File.ReadAllText(manifestPath));
    var registryAfter = HostRegistry.Load(_registry);
    Assert.Equal(reservationCount, registryAfter.Reservations.Count);
    Assert.Equal(committedBefore, registryAfter.Reservations.Count(r => r.OperationId is null));
    Assert.Single(registryAfter.Installations);
  }

  [Fact]
  public void Two_installations_on_one_host_get_disjoint_ports_paths_databases_vhosts_and_secrets()
  {
    var one = InstallationApplier.Apply(
      Manifest("""{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }"""), Options());
    var two = InstallationApplier.Apply(
      Manifest("""{ "formatVersion": 1, "installationId": "pc-2", "profile": "standalone" }"""), Options());

    Assert.Empty(one.Plan.Instances.Select(i => i.Slot).Intersect(two.Plan.Instances.Select(i => i.Slot)));
    var allPortsOne = one.Plan.Instances.SelectMany(i => i.Ports.Values).Concat(one.Plan.Resources.Ports.Values).ToList();
    var allPortsTwo = two.Plan.Instances.SelectMany(i => i.Ports.Values).Concat(two.Plan.Resources.Ports.Values).ToList();
    Assert.Empty(allPortsOne.Intersect(allPortsTwo));
    var pathsOne = one.Plan.Instances.SelectMany(i => i.Paths.Values).ToList();
    var pathsTwo = two.Plan.Instances.SelectMany(i => i.Paths.Values).ToList();
    Assert.DoesNotContain(pathsTwo, p => pathsOne.Any(q =>
      p == q || p.StartsWith(q + "/", StringComparison.Ordinal) || q.StartsWith(p + "/", StringComparison.Ordinal)));
    Assert.Empty(one.Plan.Instances.SelectMany(i => i.Databases.Values)
      .Intersect(two.Plan.Instances.SelectMany(i => i.Databases.Values)));
    Assert.Empty(one.Plan.Instances.SelectMany(i => i.Broker.Values)
      .Intersect(two.Plan.Instances.SelectMany(i => i.Broker.Values)));
    Assert.Empty(one.Plan.Resources.Names.Values.Intersect(two.Plan.Resources.Names.Values));

    var secretOne = SecretValue(Path.Combine(_root, "instances", "ta1", "secrets", "db-cfg.password"));
    var secretTwo = SecretValue(Path.Combine(_root, "instances", "ta3", "secrets", "db-cfg.password"));
    Assert.NotEqual(secretOne, secretTwo);
    var tokenOne = SecretValue(Path.Combine(_root, "instances", "ta1", "secrets", "dapr", "vmscfg.api-token"));
    var tokenTwo = SecretValue(Path.Combine(_root, "instances", "ta3", "secrets", "dapr", "vmscfg.api-token"));
    Assert.NotEqual(tokenOne, tokenTwo);
  }

  [Fact]
  public void A_crash_before_the_marker_is_rolled_back_without_touching_an_other_installation()
  {
    var one = InstallationApplier.Apply(
      Manifest("""{ "formatVersion": 1, "installationId": "pc-1", "profile": "site" }"""), Options());
    var oneManifest = Path.Combine(_root, "installations", "pc-1", "manifest.json");
    var oneBytes = File.ReadAllBytes(oneManifest);

    var error = Assert.Throws<InvalidOperationException>(() => InstallationApplier.Apply(
      Manifest("""{ "formatVersion": 1, "installationId": "pc-2", "profile": "site" }"""),
      Options(hook: step => { if (step == "secrets") throw new InvalidOperationException("simulated crash"); })));
    Assert.Contains("simulated crash", error.Message);

    var pending = HostRegistry.Load(_registry);
    Assert.Contains(pending.Operations, o => o.State == RegistryOperation.Preparing);
    Assert.Contains(pending.Reservations, r => r.OperationId is not null);

    var recovered = InstallationApplier.Recover(_registry, _root);
    Assert.Single(recovered.Aborted);
    Assert.Empty(recovered.Completed);
    var after = HostRegistry.Load(_registry);
    Assert.DoesNotContain(after.Reservations, r => r.OperationId is not null);
    Assert.DoesNotContain(after.Reservations, r => r.OwnerInstallationId == "pc-2");
    Assert.False(File.Exists(Path.Combine(_root, "installations", "pc-2", "manifest.json")));
    Assert.False(Directory.Exists(Path.Combine(_root, "instances", "ta2")));
    Assert.Equal(oneBytes, File.ReadAllBytes(oneManifest));
    Assert.True(Directory.Exists(Path.Combine(_root, "instances", "ta1")));
    Assert.Equal("ta1", one.Plan.Instances.Single().Slot);

    // After the failed reservation was removed, a fresh apply gets the same free slot.
    var retry = InstallationApplier.Apply(
      Manifest("""{ "formatVersion": 1, "installationId": "pc-2", "profile": "site" }"""), Options());
    Assert.Equal("ta2", retry.Plan.Instances.Single().Slot);
  }

  [Fact]
  public void A_crash_after_the_marker_is_completed_by_recover()
  {
    Assert.Throws<InvalidOperationException>(() => InstallationApplier.Apply(
      Manifest("""{ "formatVersion": 1, "installationId": "pc-1", "profile": "site" }"""),
      Options(hook: step => { if (step == "marked") throw new InvalidOperationException("simulated crash after marker"); })));

    Assert.False(File.Exists(Path.Combine(_root, "installations", "pc-1", "manifest.json")));
    var recovered = InstallationApplier.Recover(_registry, _root);
    Assert.Single(recovered.Completed);
    Assert.Empty(recovered.Aborted);
    Assert.True(File.Exists(Path.Combine(_root, "installations", "pc-1", "manifest.json")));
    var registry = HostRegistry.Load(_registry);
    Assert.Single(registry.Installations);
    Assert.DoesNotContain(registry.Reservations, r => r.OperationId is not null);
    Assert.DoesNotContain(registry.Operations, o => o.State == RegistryOperation.Preparing);
  }

  [Fact]
  public void Provisioning_without_admin_environment_fails_before_any_password_is_invented()
  {
    var error = Assert.Throws<ManifestException>(() => InstallationApplier.Apply(
      Manifest("""{ "formatVersion": 1, "installationId": "pc-1", "profile": "site" }"""),
      Options(provision: true)));
    Assert.Contains("TAVMS_PROVISION_POSTGRES_HOST", error.Message);
  }

  [Fact]
  public void Port_policy_refuses_excluded_and_bound_tcp_and_udp_ports()
  {
    var policy = new PortPolicy([(21000, 21010)], [(22000, 22010)]);
    Assert.True(policy.IsExcluded(21005, udp: false));
    Assert.False(policy.IsExcluded(21005, udp: true));
    Assert.True(policy.IsExcluded(22005, udp: true));
    Assert.Contains((21512, 21530), PortPolicy.ParseRangeList("21000, 21512-21530"));
    Assert.Empty(PortPolicy.ParseRangeList(""));

    using var tcp = new TcpListener(IPAddress.Loopback, 0);
    tcp.Start();
    var tcpPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
    Assert.False(PortPolicy.IsBindFree(tcpPort, udp: false));

    using var wildcard = new TcpListener(IPAddress.Any, 0);
    wildcard.Start();
    var wildcardPort = ((IPEndPoint)wildcard.LocalEndpoint).Port;
    Assert.False(PortPolicy.IsBindFree(wildcardPort, udp: false));

    using var udp = new UdpClient(AddressFamily.InterNetwork);
    udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
    var udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    Assert.False(PortPolicy.IsBindFree(udpPort, udp: true));
  }

  [Fact]
  public void Planner_skips_ports_excluded_by_the_os_policy()
  {
    var registry = new HostRegistryDocument();
    var policy = new PortPolicy([(21000, 21099)], []);
    var result = InstallationPlanner.Plan(
      Manifest("""{ "formatVersion": 1, "installationId": "pc-1", "profile": "site" }"""),
      registry,
      new PlannerOptions("host", PortPolicy: policy));
    var ports = result.Plan.Instances.Single().Ports.Values;
    Assert.DoesNotContain(ports, p => p >= 21000 && p <= 21099);
    Assert.Contains(21256, ports);
  }
}
