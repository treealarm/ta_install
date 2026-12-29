using System.Net;
using System.Net.Sockets;
using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class InstallationSlotOwnershipTests : IDisposable
{
  private const string HostName = "pc-01";
  private const string InstallationId = "pc-1";
  private const string SiteKey = "pc-1/site/main";
  private const string NodeKey = "pc-1/node/main";
  private const int FreePortFallback = 25600;
  private readonly string _work = Directory.CreateTempSubdirectory("tavms-slot").FullName;

  public void Dispose()
  {
    try { Directory.Delete(_work, true); } catch (IOException) { }
  }

  private static ManifestDocument Declaration(string json) => ManifestReader.Parse(json);

  private static ManifestDocument StoredStandalone()
  {
    var result = InstallationPlanner.Plan(
      Declaration("""{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }"""),
      new HostRegistryDocument(), new PlannerOptions(HostName));
    return ManifestReader.Parse(ManifestWriter.Write(result.Manifest));
  }

  private static ManifestDocument Clone(ManifestDocument manifest) =>
    ManifestReader.Parse(ManifestWriter.Write(manifest));

  private static ManifestInstance Instance(ManifestDocument manifest, string role) =>
    manifest.Instances!.Single(i => i.Role == role);

  private static ManifestException PlanRefused(
    ManifestDocument manifest, HostRegistryDocument? registry = null, PlannerOptions? options = null)
  {
    return Assert.Throws<ManifestException>(() => InstallationPlanner.Plan(
      manifest, registry ?? new HostRegistryDocument(), options ?? new PlannerOptions(HostName)));
  }

  [Fact]
  public void Saved_manifest_collisions_are_refused_for_every_resource_kind()
  {
    var cases = new (string Name, Action<ManifestDocument> Mutate)[]
    {
      ("slot", manifest => Instance(manifest, "node").Slot = Instance(manifest, "site").Slot),
      ("port", manifest => Instance(manifest, "node").Resources!.Ports!["vmslogger.app"] =
        Instance(manifest, "site").Resources!.Ports!["vmslogger.app"]),
      ("database", manifest => Instance(manifest, "node").Resources!.Databases!["state"] =
        Instance(manifest, "site").Resources!.Databases!["state"]),
      ("database role", manifest => Instance(manifest, "node").Resources!.DatabaseRoles!["state"] =
        Instance(manifest, "site").Resources!.DatabaseRoles!["state"]),
      ("path", manifest => Instance(manifest, "node").Resources!.Paths!["data"] =
        Instance(manifest, "site").Resources!.Paths!["data"]),
      ("vhost", manifest => Instance(manifest, "node").Resources!.Broker!["vhost"] =
        Instance(manifest, "site").Resources!.Broker!["vhost"]),
      ("name", manifest => Instance(manifest, "node").Resources!.Names!["windowsService"] =
        Instance(manifest, "site").Resources!.Names!["windowsService"]),
    };

    foreach (var (name, mutate) in cases)
    {
      var manifest = StoredStandalone();
      mutate(manifest);
      var error = PlanRefused(manifest);
      Assert.True(error.Message.Contains(InstallationId, StringComparison.Ordinal),
        $"{name}: expected the existing owner in '{error.Message}'");
      Assert.True(error.Message.Contains(SiteKey, StringComparison.Ordinal),
        $"{name}: expected the conflicting instance in '{error.Message}'");
    }
  }

  [Fact]
  public void Saved_manifest_with_core_profile_or_role_is_refused_everywhere()
  {
    var withProfile = StoredStandalone();
    withProfile.Profile = "core";
    var profileError = PlanRefused(withProfile);
    Assert.Contains("47j", profileError.Message);

    var withRole = StoredStandalone();
    withRole.Profile = null;
    Instance(withRole, "site").Role = "core";
    var roleError = PlanRefused(withRole);
    Assert.Contains("47j", roleError.Message);

    var declaration = Declaration("""{ "formatVersion": 1, "profile": "core" }""");
    Assert.Contains("47j", PlanRefused(declaration).Message);
  }

  [Fact]
  public void Saved_port_excluded_by_the_host_policy_is_refused_not_moved()
  {
    var manifest = StoredStandalone();
    var port = FreeTcpPort();
    Instance(manifest, "site").Resources!.Ports!["vmslogger.app"] = port;
    var policy = new PortPolicy([(port, port)], []);
    var error = PlanRefused(manifest, options: new PlannerOptions(HostName, PortPolicy: policy));
    Assert.Contains(port.ToString(), error.Message);
    Assert.Contains("excluded", error.Message);
  }

  [Fact]
  public void Saved_port_that_is_busy_is_refused_with_its_owner_not_recomputed()
  {
    var manifest = StoredStandalone();
    var port = FreeTcpPort();
    using var listener = new TcpListener(IPAddress.Loopback, port);
    listener.Start();
    Instance(manifest, "site").Resources!.Ports!["vmslogger.app"] = port;
    var before = ManifestWriter.Write(manifest);

    var error = PlanRefused(manifest,
      options: new PlannerOptions(HostName, PortPolicy: new PortPolicy(), CheckHostPorts: true));
    Assert.Contains(port.ToString(), error.Message);
    Assert.Contains(SiteKey, error.Message);
    Assert.Contains("in use", error.Message);
    Assert.Equal(before, ManifestWriter.Write(manifest));

    // The next fresh allocation would skip the busy port; the saved manifest keeps its names
    // and simply refuses.
    var fresh = InstallationPlanner.Plan(
      Declaration("""{ "formatVersion": 1, "installationId": "pc-2", "profile": "site" }"""),
      new HostRegistryDocument(),
      new PlannerOptions(HostName, PortPolicy: new PortPolicy(), CheckHostPorts: true));
    Assert.DoesNotContain(port, fresh.Plan.Instances.Single().Ports.Values);
  }

  [Fact]
  public void Saved_port_held_by_a_provably_own_process_is_accepted()
  {
    if (!OperatingSystem.IsLinux()) return;
    var manifest = StoredStandalone();
    var port = FreeTcpPort();
    Instance(manifest, "site").Resources!.Ports!["vmslogger.app"] = port;
    var instanceRoot = Path.Combine(_work, "root", "instances", Instance(manifest, "site").Slot!);
    Directory.CreateDirectory(instanceRoot);
    using var holder = OwnPortHolder(port, instanceRoot);
    if (holder is null) return;

    var result = InstallationPlanner.Plan(
      manifest, new HostRegistryDocument(),
      new PlannerOptions(HostName, PortPolicy: new PortPolicy(), CheckHostPorts: true, Root: Path.Combine(_work, "root")));
    Assert.Equal(port, result.Plan.Instances.Single(i => i.Role == "site").Ports["vmslogger.app"]);
  }

  [Fact]
  public void Saving_a_disabled_slot_or_moving_the_manifest_keeps_original_names()
  {
    var manifest = StoredStandalone();
    var node = Instance(manifest, "node");
    node.MediaMtx = false;
    node.Resources!.Ports!.Remove("mediamtx.rtsp");
    node.Resources.Ports.Remove("mediamtx.webrtc");
    node.Resources.Ports.Remove("mediamtx.api");
    node.Resources.Ports.Remove("mediamtx.rtp-udp");
    node.Resources.Ports.Remove("mediamtx.rtcp-udp");
    node.Resources.Ports.Remove("mediamtx.ice-udp");

    var originalSlots = manifest.Instances!.Select(i => i.Slot).ToArray();
    var originalPorts = manifest.Instances!.SelectMany(i => i.Resources!.Ports!.Values).ToArray();

    var onOtherHost = InstallationPlanner.Plan(manifest, new HostRegistryDocument(),
      new PlannerOptions("another-host", CheckHostPorts: false));
    Assert.Equal(originalSlots, onOtherHost.Plan.Instances.Select(i => i.Slot).ToArray());
    Assert.Equal(originalPorts.OrderBy(p => p),
      onOtherHost.Plan.Instances.SelectMany(i => i.Ports.Values).OrderBy(p => p));
    Assert.False(onOtherHost.Plan.Instances.Single(i => i.Role == "node").MediaMtx);
  }

  [Fact]
  public void Own_repeated_plan_and_apply_of_stored_resources_are_accepted()
  {
    var registryDir = Path.Combine(_work, "registry");
    var root = Path.Combine(_work, "root");
    var options = new ApplyOptions(registryDir, root, HostName, CheckHostPorts: false,
      Environment: _ => null);
    var first = InstallationApplier.Apply(
      Declaration("""{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }"""),
      options);
    var stored = ManifestReader.Parse(ManifestWriter.Write(first.Manifest));
    var registry = HostRegistry.Load(registryDir);

    var planned = InstallationPlanner.Plan(stored, registry,
      new PlannerOptions(HostName, AllowExistingInstallation: true,
        PortPolicy: new PortPolicy(), CheckHostPorts: true, Root: root));
    Assert.Equal(first.Plan.Instances.Select(i => i.Slot), planned.Plan.Instances.Select(i => i.Slot));
    Assert.Equal(
      first.Plan.Instances.SelectMany(i => i.Ports.Values).OrderBy(p => p),
      planned.Plan.Instances.SelectMany(i => i.Ports.Values).OrderBy(p => p));

    var second = InstallationApplier.Apply(stored, options);
    Assert.Equal(first.Plan.Instances.Select(i => i.Slot), second.Plan.Instances.Select(i => i.Slot));
    Assert.Single(HostRegistry.Load(registryDir).Installations);
  }

  [Fact]
  public void Instance_ports_skip_udp_excluded_dynamic_ranges_and_reserve_fixed_bacnet_udp_once()
  {
    var registry = Path.Combine(_work, "instances-registry");
    var portsA = Path.Combine(_work, "ports-a.json");
    var portsB = Path.Combine(_work, "ports-b.json");
    const int blockStart = 5200;
    const int blockSize = 5;
    const int bacnetUdpPort = 47809;
    var policy = new PortPolicy([], [(blockStart, blockStart + blockSize - 1)]);

    var allocated = InstancePorts.Reserve(registry, "dev:slot-a", "vms", portsA,
      ["bacnet1"], blockStart, 32768, blockSize, policy,
      [new InstanceUdpPort("bacnet1", bacnetUdpPort)]);
    Assert.Equal(blockStart + blockSize, allocated["bacnet1"].App);

    var conflicted = Assert.Throws<ManifestException>(() => InstancePorts.Reserve(
      registry, "dev:slot-b", "vms", portsB, ["bacnet1"], blockStart, 32768, blockSize, policy,
      [new InstanceUdpPort("bacnet1", bacnetUdpPort)]));
    Assert.Contains(bacnetUdpPort.ToString(), conflicted.Message);
    Assert.Contains("dev:slot-a", conflicted.Message);

    var repeat = InstancePorts.Reserve(registry, "dev:slot-a", "vms", portsA,
      ["bacnet1"], blockStart, 32768, blockSize, policy,
      [new InstanceUdpPort("bacnet1", bacnetUdpPort)]);
    Assert.Equal(allocated["bacnet1"].App, repeat["bacnet1"].App);
  }

  private static int FreeTcpPort()
  {
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
  }

  private static System.Diagnostics.Process? OwnPortHolder(int port, string workingDirectory)
  {
    var script =
      "import socket, sys, time\n" +
      "s = socket.socket()\n" +
      "s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)\n" +
      "s.bind(('127.0.0.1', int(sys.argv[1])))\n" +
      "s.listen()\n" +
      "print('ready', flush=True)\n" +
      "time.sleep(30)\n";
    System.Diagnostics.Process? process;
    try
    {
      process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
      {
        FileName = "python3",
        WorkingDirectory = workingDirectory,
        RedirectStandardOutput = true,
        UseShellExecute = false,
        ArgumentList = { "-c", script, port.ToString() },
        Environment =
        {
          ["TAVMS_INSTALLATION_ID"] = InstallationId,
          ["TAVMS_INSTANCE_KEY"] = SiteKey,
        },
      });
    }
    catch (System.ComponentModel.Win32Exception)
    {
      return null;
    }
    if (process is null) return null;
    var line = process.StandardOutput.ReadLine();
    if (line != "ready")
    {
      process.Dispose();
      throw new InvalidOperationException("port holder did not start");
    }
    return process;
  }
}
