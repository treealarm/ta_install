using System.Text.Json;

namespace TaVmsHost.Tests;

// Administrator-defined instances on one machine: what `TaVmsHost instances apply` writes, how
// StackConfig merges it, and the checks that must run before anything is written.
public sealed class InstancesTests : IDisposable
{
  private const string Node = "vms";
  private const string OtherNode = "vms-hall";
  private const string Bacnet = "bacnet";
  private const string Bacnet1 = "bacnet1";
  private const string Bacnet2 = "bacnet2";
  private const string SensorIntegration = "test";
  private const string Sensor1 = "sensor1";
  private const string WidgetIntegration = "widget";
  private const string Widget1 = "widget1";
  private const string ServiceAppId = "vmsfs";
  private const string SensorExe = @"dotnet\VmsTestSensor\VmsTestSensor.exe";
  private const string SensorPortEnv = "TEST_SENSOR_PORT";
  private const string Protocol = "grpc";
  private const string FirstBlock = "5200";
  private const string NextBlock = "5205";
  private const int FirstDaprHttp = 5201;

  private const string Running = "running";
  private const string Stopped = "stopped";
  private const string Defined = "defined";

  private readonly Installation _install = new();

  public InstancesTests() =>
    // A definitions file stands in for the web; Keycloak off is what a standalone installation
    // without login looks like, and there is no token to fetch then.
    _install.AppendSite("KEYCLOAK_URL=");

  public void Dispose() => _install.Dispose();

  private string Definitions(params object[] instances)
  {
    var path = Path.Combine(_install.Data, "definitions.json");
    File.WriteAllText(path, JsonSerializer.Serialize(instances));
    return path;
  }

  private static object Instance(string appId, string integration, string state = Running, string node = Node) =>
    new { appId, integrationId = integration, managedBy = Defined, placementNode = node, desiredState = state };

  private Instances.InstanceManifest Applied() =>
    Instances.InstanceManifest.Load(Instances.ManifestPath(_install.Data));

  private StackConfig Configuration() => _install.Load(ignoreInstanceManifest: true);

  [Fact]
  public async Task Apply_writes_the_running_instances_and_their_port_block()
  {
    var definitions = Definitions(
      Instance(Bacnet1, Bacnet),
      Instance(Bacnet2, Bacnet, state: Stopped));
    var output = new StringWriter();

    Assert.Equal(0, await Instances.ApplyAsync(Configuration(), definitions, restart: false, output));

    var manifest = Applied();
    Assert.Equal(Node, manifest.Node);
    var app = Assert.Single(manifest.Apps);
    Assert.Equal(Bacnet1, app.AppId);
    Assert.Equal(@"dotnet\VmsBacnet\VmsBacnet.exe", app.Exe);
    Assert.Equal(Protocol, app.Protocol);
    Assert.Equal(FirstBlock, app.AppPort);
    Assert.Equal(FirstBlock, app.Env!["BACNET_SRV_PORT"]);
    Assert.Equal(FirstDaprHttp, app.DaprHttpPort);

    Assert.Contains(Bacnet1, output.ToString());
    Assert.DoesNotContain(Bacnet2, output.ToString());
  }

  [Fact]
  public async Task A_later_apply_keeps_the_ports_of_an_instance_and_releases_the_others()
  {
    // A second integration, so that two instances can be applied without breaking the one-bacnet
    // rule; its exe need not exist, nothing starts in this test.
    AddAdapter(SensorIntegration, SensorExe, SensorPortEnv);

    Assert.Equal(0, await Instances.ApplyAsync(
      Configuration(), Definitions(Instance(Bacnet1, Bacnet), Instance(Sensor1, SensorIntegration)),
      restart: false, new StringWriter()));

    var first = Applied();
    var bacnet = first.Apps.Single(a => a.AppId == Bacnet1);
    var sensor = first.Apps.Single(a => a.AppId == Sensor1);
    Assert.Equal(FirstBlock, bacnet.AppPort);
    Assert.Equal(NextBlock, sensor.AppPort);

    // bacnet1 is no longer placed (or was deleted); its block stays reserved, sensor1 keeps its own.
    Assert.Equal(0, await Instances.ApplyAsync(
      Configuration(), Definitions(Instance(Sensor1, SensorIntegration)), restart: false, new StringWriter()));

    var second = Applied();
    Assert.Equal(Sensor1, Assert.Single(second.Apps).AppId);
    Assert.Equal(NextBlock, second.Apps[0].AppPort);
    Assert.Contains($"\"{Bacnet1}\"", File.ReadAllText(Instances.PortsPath(_install.Data)));
  }

  [Fact]
  public async Task Every_port_of_the_merged_manifest_stays_unique_and_below_the_dynamic_ranges()
  {
    AddAdapter(SensorIntegration, SensorExe, SensorPortEnv);
    await Instances.ApplyAsync(
      Configuration(), Definitions(Instance(Bacnet1, Bacnet), Instance(Sensor1, SensorIntegration)),
      restart: false, new StringWriter());

    var config = _install.Load();
    var ports = config.Manifest.Apps
      .SelectMany(a => new[]
      {
        config.AppPort(a), a.DaprGrpcPort, a.DaprInternalGrpcPort, a.DaprHttpPort, a.MetricsPort,
      })
      .ToList();
    Assert.Equal(ports.Count, ports.Distinct().Count());
    Assert.DoesNotContain(ports, p => p >= 32768);
  }

  [Fact]
  public async Task A_second_bacnet_on_one_machine_is_refused_and_nothing_is_written()
  {
    var definitions = Definitions(Instance(Bacnet1, Bacnet), Instance(Bacnet2, Bacnet));

    var error = await Assert.ThrowsAsync<InvalidOperationException>(
      () => Instances.ApplyAsync(Configuration(), definitions, restart: false, new StringWriter()));

    Assert.Contains(Bacnet1, error.Message);
    Assert.Contains(Bacnet2, error.Message);
    Assert.False(File.Exists(Instances.ManifestPath(_install.Data)));
  }

  [Fact]
  public async Task An_integration_without_an_adapter_is_refused_by_name()
  {
    var error = await Assert.ThrowsAsync<InvalidOperationException>(
      () => Instances.ApplyAsync(Configuration(), Definitions(Instance(Widget1, WidgetIntegration)),
        restart: false, new StringWriter()));

    Assert.Contains(WidgetIntegration, error.Message);
    Assert.Contains("adapters.json", error.Message);
  }

  [Fact]
  public async Task An_app_id_of_an_installation_service_is_refused()
  {
    var error = await Assert.ThrowsAsync<InvalidOperationException>(
      () => Instances.ApplyAsync(Configuration(), Definitions(Instance(ServiceAppId, Bacnet)),
        restart: false, new StringWriter()));

    Assert.Contains(ServiceAppId, error.Message);
    Assert.False(File.Exists(Instances.ManifestPath(_install.Data)));
  }

  [Fact]
  public void An_instance_manifest_written_for_another_machine_refuses_to_load()
  {
    Directory.CreateDirectory(Instances.DirOf(_install.Data));
    File.WriteAllText(Instances.ManifestPath(_install.Data), $$"""
      { "node": "{{OtherNode}}", "apps": [] }
      """);

    var error = Assert.Throws<InvalidOperationException>(() => _install.Load());
    Assert.Contains(OtherNode, error.Message);

    // `instances apply` itself loads the configuration with the file ignored: it is here to
    // replace exactly this file.
    _install.Load(ignoreInstanceManifest: true);
  }

  private void AddAdapter(string integration, string exe, string portEnv)
  {
    var path = Path.Combine(_install.Home, "config", "instances", "adapters.json");
    var adapters = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(
      File.ReadAllText(path))!;
    adapters[integration] = new Dictionary<string, string>
    {
      ["image"] = $"treealarm/{integration}:latest",
      ["exe"] = exe,
      ["protocol"] = Protocol,
      ["portEnv"] = portEnv,
    };
    File.WriteAllText(path, JsonSerializer.Serialize(adapters));
  }
}
