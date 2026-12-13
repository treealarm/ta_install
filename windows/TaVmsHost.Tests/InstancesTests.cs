using System.Text.Json;

namespace TaVmsHost.Tests;

// Administrator-defined instances on one machine: what `TaVmsHost instances apply` writes, how
// StackConfig merges it, and the checks that must run before anything is written.
public sealed class InstancesTests : IDisposable
{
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

  private static object Instance(string appId, string integration, string state = "running", string node = "vms") =>
    new { appId, integrationId = integration, managedBy = "defined", placementNode = node, desiredState = state };

  private Instances.InstanceManifest Applied() =>
    Instances.InstanceManifest.Load(Instances.ManifestPath(_install.Data));

  [Fact]
  public async Task Apply_writes_the_running_instances_and_their_port_block()
  {
    var definitions = Definitions(
      Instance("bacnet1", "bacnet"),
      Instance("bacnet2", "bacnet", state: "stopped"));
    var output = new StringWriter();

    Assert.Equal(0, await Instances.ApplyAsync(_install.Load(ignoreInstanceManifest: true), definitions, restart: false, output));

    var manifest = Applied();
    Assert.Equal("vms", manifest.Node);
    var app = Assert.Single(manifest.Apps);
    Assert.Equal("bacnet1", app.AppId);
    Assert.Equal(@"dotnet\VmsBacnet\VmsBacnet.exe", app.Exe);
    Assert.Equal("grpc", app.Protocol);
    Assert.Equal("5200", app.AppPort);
    Assert.Equal("5200", app.Env!["BACNET_SRV_PORT"]);
    Assert.Equal(5201, app.DaprHttpPort);

    Assert.Contains("bacnet1", output.ToString());
    Assert.DoesNotContain("bacnet2", output.ToString());
  }

  [Fact]
  public async Task A_later_apply_keeps_the_ports_of_an_instance_and_releases_the_others()
  {
    // A second integration, so that two instances can be applied without breaking the one-bacnet
    // rule; its exe need not exist, nothing starts in this test.
    AddAdapter("test", @"dotnet\VmsTestSensor\VmsTestSensor.exe", "TEST_SENSOR_PORT");

    Assert.Equal(0, await Instances.ApplyAsync(
      _install.Load(ignoreInstanceManifest: true), Definitions(Instance("bacnet1", "bacnet"), Instance("sensor1", "test")),
      restart: false, new StringWriter()));

    var first = Applied();
    var bacnet = first.Apps.Single(a => a.AppId == "bacnet1");
    var sensor = first.Apps.Single(a => a.AppId == "sensor1");
    Assert.Equal("5200", bacnet.AppPort);
    Assert.Equal("5205", sensor.AppPort);

    // bacnet1 is no longer placed (or was deleted); its block stays reserved, sensor1 keeps its own.
    Assert.Equal(0, await Instances.ApplyAsync(
      _install.Load(ignoreInstanceManifest: true), Definitions(Instance("sensor1", "test")), restart: false, new StringWriter()));

    var second = Applied();
    Assert.Equal("sensor1", Assert.Single(second.Apps).AppId);
    Assert.Equal("5205", second.Apps[0].AppPort);
    Assert.Contains("\"bacnet1\"", File.ReadAllText(Instances.PortsPath(_install.Data)));
  }

  [Fact]
  public async Task Every_port_of_the_merged_manifest_stays_unique_and_below_the_dynamic_ranges()
  {
    AddAdapter("test", @"dotnet\VmsTestSensor\VmsTestSensor.exe", "TEST_SENSOR_PORT");
    await Instances.ApplyAsync(
      _install.Load(ignoreInstanceManifest: true), Definitions(Instance("bacnet1", "bacnet"), Instance("sensor1", "test")),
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
    var definitions = Definitions(Instance("bacnet1", "bacnet"), Instance("bacnet2", "bacnet"));

    var error = await Assert.ThrowsAsync<InvalidOperationException>(
      () => Instances.ApplyAsync(_install.Load(ignoreInstanceManifest: true), definitions, restart: false, new StringWriter()));

    Assert.Contains("bacnet1", error.Message);
    Assert.Contains("bacnet2", error.Message);
    Assert.False(File.Exists(Instances.ManifestPath(_install.Data)));
  }

  [Fact]
  public async Task An_integration_without_an_adapter_is_refused_by_name()
  {
    var error = await Assert.ThrowsAsync<InvalidOperationException>(
      () => Instances.ApplyAsync(_install.Load(ignoreInstanceManifest: true), Definitions(Instance("widget1", "widget")),
        restart: false, new StringWriter()));

    Assert.Contains("widget", error.Message);
    Assert.Contains("adapters.json", error.Message);
  }

  [Fact]
  public void An_instance_manifest_written_for_another_machine_refuses_to_load()
  {
    Directory.CreateDirectory(Instances.DirOf(_install.Data));
    File.WriteAllText(Instances.ManifestPath(_install.Data), """
      { "node": "vms-hall", "apps": [] }
      """);

    var error = Assert.Throws<InvalidOperationException>(() => _install.Load());
    Assert.Contains("vms-hall", error.Message);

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
      ["protocol"] = "grpc",
      ["portEnv"] = portEnv,
    };
    File.WriteAllText(path, JsonSerializer.Serialize(adapters));
  }
}
