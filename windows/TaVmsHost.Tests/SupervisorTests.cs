using Microsoft.Extensions.Logging.Abstractions;
using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class SupervisorTests
{
  private const string NodeName = "hall";
  private const string VmsfsAppId = "vmsfs-" + NodeName;
  private const string LoggerAppId = "vmslogger-" + NodeName;
  private const string VmsAppId = "vms-" + NodeName;
  private static readonly TimeSpan CoreWaitTimeout = TimeSpan.FromMilliseconds(150);

  [Fact]
  public async Task A_node_starts_vmsfs_before_waiting_for_the_core_and_waits_only_a_bounded_time()
  {
    var apps = new[]
    {
      App(LoggerAppId),
      App(VmsfsAppId),
      App(VmsAppId),
    };
    var manifest = new Manifest([], apps);
    var config = NodeConfig(manifest);
    var order = new List<string>();
    var started = DateTime.UtcNow;
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

    await Supervisor.RunNodeStartupAsync(
      manifest,
      _ => { order.Add("infrastructure"); return Task.CompletedTask; },
      (app, _) => { order.Add(app.AppId); return Task.CompletedTask; },
      async ct =>
      {
        order.Add("core-wait");
        await Supervisor.WaitForCoreInfrastructureAsync(
          config, NullLogger<Supervisor>.Instance, CoreWaitTimeout, ct);
        order.Add("core-wait-done");
      },
      cts.Token);

    Assert.Equal(
      ["infrastructure", VmsfsAppId, "core-wait", "core-wait-done", LoggerAppId, VmsAppId],
      order);
    // The core answers nothing on these ports: the wait gave up at its own timeout instead of
    // blocking the rest of the node or waiting for the outer cancellation.
    Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
  }

  [Fact]
  public async Task Core_infrastructure_wait_still_stops_when_the_service_is_stopping()
  {
    var manifest = new Manifest([], [App(VmsfsAppId)]);
    var config = NodeConfig(manifest);
    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
      Supervisor.WaitForCoreInfrastructureAsync(
        config, NullLogger<Supervisor>.Instance, TimeSpan.FromSeconds(30), cts.Token));
  }

  [Fact]
  public void An_unfinished_restore_marker_blocks_slot_startup()
  {
    const string InstallationId = "site-1";
    var root = Directory.CreateTempSubdirectory("tavms-restore-gate").FullName;
    try
    {
      var marker = SiteBackupTask.RestoreGatePath(root, InstallationId);
      Assert.Equal(Path.Combine(root, "installations", InstallationId, SiteBackupTask.RestoreGateFileName), marker);
      Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
      Assert.False(Supervisor.IsRestorePending(root, InstallationId));
      File.WriteAllText(marker, "attempt\n");
      Assert.True(Supervisor.IsRestorePending(root, InstallationId));
      File.Delete(marker);
      Assert.False(Supervisor.IsRestorePending(root, InstallationId));
    }
    finally
    {
      Directory.Delete(root, true);
    }
  }

  private static DaprApp App(string appId) =>
    new(appId, "app.exe", "grpc", "5000", 3600, 19030, 19010, 9100, false, null, null);

  private static StackConfig NodeConfig(Manifest manifest)
  {
    var env = new Dictionary<string, string>
    {
      ["POSTGRES_HOST"] = "127.0.0.1",
      ["POSTGRES_PORT"] = "1",
      ["POSTGRES_USER"] = "postgres",
      ["POSTGRES_PASSWORD"] = "postgres",
      ["RABBITMQ_HOST"] = "127.0.0.1",
      ["RABBITMQ_PORT"] = "1",
      ["RABBITMQ_DEFAULT_USER"] = "vms",
      ["RABBITMQ_DEFAULT_PASS"] = "rabbit",
    };
    var data = Path.Combine(Path.GetTempPath(), "tavms-supervisor-test");
    return new StackConfig
    {
      Home = Path.GetTempPath(),
      Data = data,
      Env = env,
      Role = Role.Node,
      Manifest = manifest,
      Services = manifest,
    };
  }
}
