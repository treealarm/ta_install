using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TaVms.Install;

namespace TaVmsHost;

// The stack, in the order compose's depends_on gives it: databases and the broker answering, then
// placement and MediaMTX, then every app behind its own sidecar. Stopped the other way round.
internal sealed class Supervisor(StackConfig config, ILogger<Supervisor> log) : BackgroundService
{
  private static readonly TimeSpan InfraReadyTimeout = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan SidecarReadyTimeout = TimeSpan.FromSeconds(60);
  // How long a node waits for the core's PostgreSQL and RabbitMQ before starting the rest of its
  // stack without them: VmsFs has its own local database and must not be held back by the core.
  internal static readonly TimeSpan CoreInfraTimeout = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan AppStopTimeout = TimeSpan.FromSeconds(8);
  private static readonly TimeSpan SidecarStopTimeout = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan InfraStopTimeout = TimeSpan.FromSeconds(5);

  private readonly List<SupervisedProcess> _infra = [];
  private readonly List<(SupervisedProcess Sidecar, SupervisedProcess App)> _apps = [];
  private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };
  private volatile bool _ready;

  // True once the whole ordered startup (infrastructure, infrastructure apps, the rest) has
  // returned. `TaVmsHost ready` polls this over the slot's control pipe, so the installer checks a
  // real operation of this slot rather than only the SCM's Running state.
  public bool Ready => _ready;

  // A snapshot: the control pipe reads it while startup is still adding to the lists.
  public IReadOnlyList<SupervisedProcess> All
  {
    get
    {
      lock (_infra) lock (_apps)
        return _infra.Concat(_apps.SelectMany(a => new[] { a.Sidecar, a.App })).ToList();
    }
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    try
    {
      Directory.CreateDirectory(config.HostLogDir);
      if (config.Slot is not null)
      {
        SlotIsolation.EnsureProof(config, log);
        if (IsRestorePending(config.Slot.InstallationRoot, config.Slot.InstallationId))
          throw new InvalidOperationException(
            $"installation '{config.Slot.InstallationId}' has an unfinished restore; " +
            "the slot stays stopped until the restore is verified");
        await Infrastructure.WaitForSlotInfrastructureAsync(config, log, stoppingToken);
        await EnsureKeycloakRealmAsync(config, stoppingToken);
        await StartInfrastructureAsync(stoppingToken);
        foreach (var app in config.Manifest.Apps)
          await StartAppAsync(app, stoppingToken);
        _ready = true;
        log.LogInformation("All {Count} processes started", All.Count());
        return;
      }
      DaprComponents.Write(config);

      // Every role waits for the PostgreSQL server(s) its databases live on and ensures them before
      // any app starts: the shared one on a core or standalone, the node's own for ta_fs on a node.
      await Infrastructure.WaitForPostgresAsync(config, log, stoppingToken);
      await Infrastructure.EnsureDatabasesAsync(config, checkOnly: false, log, stoppingToken);

      if (config.Role == Role.Node)
      {
        await RunNodeStartupAsync(
          config.Manifest,
          StartInfrastructureAsync,
          StartAppAsync,
          ct => WaitForCoreInfrastructureAsync(config, log, CoreInfraTimeout, ct),
          stoppingToken);
      }
      else
      {
        await Infrastructure.WaitForRabbitMqAsync(config, log, stoppingToken);
        await StartInfrastructureAsync(stoppingToken);
        foreach (var app in config.Manifest.Apps)
          await StartAppAsync(app, stoppingToken);
      }
      _ready = true;
      log.LogInformation("All {Count} processes started", All.Count());
    }
    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
    {
      // Stopped during startup; StopAsync takes down whatever did start.
    }
    catch (Exception ex)
    {
      // The host then stops (BackgroundServiceExceptionBehavior.StopHost). A non-zero exit code is
      // what makes the SCM count it as a failure and apply the restart the installer configured.
      log.LogCritical(ex, "Startup failed");
      Environment.ExitCode = 1;
      throw;
    }
  }

  internal static bool IsRestorePending(string root, string installationId) =>
    File.Exists(SiteBackupTask.RestoreGatePath(root, installationId));

  public override async Task StopAsync(CancellationToken cancellationToken)
  {
    // Every process at once, before the tiers below: at system shutdown Windows has already told
    // each child to exit, and one that does so while an earlier tier is still stopping must not be
    // started again.
    foreach (var process in All) process.StopRestarting();
    await base.StopAsync(cancellationToken);

    // In parallel within each tier: the SCM allows a service about 20 seconds at system shutdown.
    await Task.WhenAll(_apps.Select(a => a.App.StopAsync(AppStopTimeout)));
    await Task.WhenAll(_apps.Select(a => a.Sidecar.StopAsync(SidecarStopTimeout)));
    foreach (var process in Enumerable.Reverse(_infra))
    {
      await process.StopAsync(InfraStopTimeout);
    }
    foreach (var process in All) await process.DisposeAsync();
    log.LogInformation("All processes stopped");
  }

  public SupervisedProcess? Find(string name) =>
    All.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

  // A node starts its local infrastructure and VmsFs first, then waits for the core's PostgreSQL
  // and RabbitMQ with a bounded timeout, then the rest of the apps. VmsFs owns its local ta_fs and
  // its sidecar wait is bounded too, so an unreachable core cannot keep it from starting.
  internal static async Task RunNodeStartupAsync(
    Manifest manifest,
    Func<CancellationToken, Task> startInfrastructure,
    Func<DaprApp, CancellationToken, Task> startApp,
    Func<CancellationToken, Task> waitForCoreInfrastructure,
    CancellationToken stoppingToken)
  {
    await startInfrastructure(stoppingToken);
    var vmsfs = manifest.Apps.FirstOrDefault(a =>
      a.AppId == "vmsfs" || a.AppId.StartsWith("vmsfs-", StringComparison.OrdinalIgnoreCase));
    if (vmsfs is not null)
      await startApp(vmsfs, stoppingToken);
    await waitForCoreInfrastructure(stoppingToken);
    foreach (var app in manifest.Apps.Where(a => !ReferenceEquals(a, vmsfs)))
      await startApp(app, stoppingToken);
  }

  // The core's PostgreSQL and RabbitMQ: sidecars need them for the state store and the bus, and
  // the shared databases live there. A node waits only as long as the timeout, then starts the
  // rest of its stack anyway; VmsFs has its own local database.
  internal static async Task WaitForCoreInfrastructureAsync(
    StackConfig config, ILogger log, TimeSpan timeout, CancellationToken stoppingToken)
  {
    using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
    timeoutSource.CancelAfter(timeout);
    try
    {
      await Infrastructure.WaitForSharedPostgresAsync(config, log, timeoutSource.Token);
      await Infrastructure.WaitForRabbitMqAsync(config, log, timeoutSource.Token);
    }
    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
    {
      log.LogWarning(
        "Core PostgreSQL/RabbitMQ is not available after {Timeout:0}s; starting the node's remaining processes without it",
        timeout.TotalSeconds);
    }
  }

  // A manifest site slot imports its own realm file into its own Keycloak database once, before
  // the server starts. The shared install directory's data\import cannot hold two sites' realms.
  private static async Task EnsureKeycloakRealmAsync(StackConfig config, CancellationToken ct)
  {
    if (config.Slot is not { RoleName: "site" } slot) return;
    var keycloak = config.Manifest.Infrastructure.FirstOrDefault(p => p.Name == "keycloak");
    if (keycloak is null) return;
    if (File.Exists(slot.KeycloakMarkerPath)) return;
    if (!File.Exists(slot.KeycloakRealmPath))
      throw new InvalidOperationException(
        $"{slot.KeycloakRealmPath} is missing: render the slot's Windows files before starting it");
    var spec = config.Infra(keycloak);
    var psi = new System.Diagnostics.ProcessStartInfo(spec.FileName)
    {
      WorkingDirectory = spec.WorkingDirectory,
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
    };
    psi.ArgumentList.Add("import");
    // The staged Keycloak is built once (Build-Stage.ps1); rebuilding during the import would
    // write into the shared installation prefix instead of using that build.
    psi.ArgumentList.Add("--optimized");
    psi.ArgumentList.Add("--file");
    psi.ArgumentList.Add(slot.KeycloakRealmPath);
    foreach (var (key, value) in spec.Env) psi.Environment[key] = value;
    using var process = System.Diagnostics.Process.Start(psi)
      ?? throw new InvalidOperationException("Keycloak import process did not start");
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeout.CancelAfter(TimeSpan.FromSeconds(120));
    try
    {
      await process.WaitForExitAsync(timeout.Token);
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
      process.Kill(entireProcessTree: true);
      throw new InvalidOperationException("Keycloak realm import timed out");
    }
    if (process.ExitCode != 0)
    {
      var output = (await stdout) + (await stderr);
      throw new InvalidOperationException(
        $"Keycloak realm import for slot {slot.Slot} failed with exit code {process.ExitCode}: {output.Trim()}");
    }
    Directory.CreateDirectory(Path.GetDirectoryName(slot.KeycloakMarkerPath)!);
    File.WriteAllText(slot.KeycloakMarkerPath, DateTime.UtcNow.ToString("O") + "\n");
  }

  private async Task StartInfrastructureAsync(CancellationToken ct)
  {
    foreach (var spec in config.Manifest.Infrastructure)
    {
      var process = Add(_infra, config.Infra(spec));
      process.Start();
      if (config.ReadyPort(spec) is int port)
        await WaitForPortAsync(spec.Name, config.ReadyAddress(spec), port, InfraReadyTimeout, ct);
    }
  }

  private async Task StartAppAsync(DaprApp app, CancellationToken ct)
  {
    var sidecar = new SupervisedProcess(config.Sidecar(app), config.HostLogDir, log);
    var process = new SupervisedProcess(config.App(app), config.HostLogDir, log);
    lock (_apps) _apps.Add((sidecar, process));

    sidecar.Start();
    await WaitForSidecarAsync(app, ct);
    process.Start();
  }

  private SupervisedProcess Add(List<SupervisedProcess> list, ProcessSpec spec)
  {
    var process = new SupervisedProcess(spec, config.HostLogDir, log);
    lock (list) list.Add(process);
    return process;
  }

  // Not readiness of the app — nothing generic says that — only that the next one in line has
  // something to talk to. Past the timeout the next process is started anyway: the supervisor keeps
  // restarting whatever failed, and holding the rest of the stack back would not help it.
  private async Task WaitForPortAsync(string name, string address, int port, TimeSpan timeout, CancellationToken ct)
  {
    var deadline = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < deadline)
    {
      try
      {
        using var client = new TcpClient();
        await client.ConnectAsync(address, port, ct);
        return;
      }
      catch (SocketException)
      {
        await Task.Delay(500, ct);
      }
    }
    log.LogWarning("{Name} is not listening on {Address}:{Port} after {Timeout:0}s; going on",
      name, address, port, timeout.TotalSeconds);
  }

  // /v1.0/healthz/outbound turns 204 once the sidecar has loaded its components and can serve the
  // app — unlike /v1.0/healthz, it does not wait for the app, which is only started after this.
  private async Task WaitForSidecarAsync(DaprApp app, CancellationToken ct)
  {
    var url = $"http://127.0.0.1:{app.DaprHttpPort}/v1.0/healthz/outbound";
    var deadline = DateTime.UtcNow + SidecarReadyTimeout;
    while (DateTime.UtcNow < deadline)
    {
      try
      {
        using var response = await _http.GetAsync(url, ct);
        if (response.IsSuccessStatusCode) return;
      }
      catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
      {
      }
      await Task.Delay(500, ct);
    }
    log.LogWarning("Sidecar of {AppId} not healthy after {Timeout:0}s; starting the app anyway",
      app.AppId, SidecarReadyTimeout.TotalSeconds);
  }

  public override void Dispose()
  {
    _http.Dispose();
    base.Dispose();
  }
}
