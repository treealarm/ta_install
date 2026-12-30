// TaVmsHost: runs the ta_vms stack on Windows without Docker. One Windows service ("TreeAlarm VMS")
// that starts placement, MediaMTX, and every service behind its own Dapr sidecar as child
// processes, restarts whatever exits, and stops them in reverse order. PostgreSQL and RabbitMQ are
// Windows services of their own, which this one depends on.
//
//   TaVmsHost [run] [--data <dir>]     the supervisor; what the service runs, also runs in a console
//   TaVmsHost status                   every process, its pid, uptime and restarts
//   TaVmsHost restart <name>           restart one: an app id, "<app-id>.dapr", placement, mediamtx
//   TaVmsHost check-db [--data <dir>]  report the databases POSTGRES_*_DB names (on a node only its
//                                      own POSTGRES_FS_DB); creates nothing
//   TaVmsHost env <KEY> [--data <dir>] print one value of the merged environment (for the
//                                      installer scripts, so that only one parser reads env files)
//   TaVmsHost core <address>           make this machine the core of a deployment over several
//                                      machines (Distributed.cs; the installer runs core and join)
//   TaVmsHost join --core <core> --name <node> <address> [--no-mediamtx]
//                                      join it as a node, asking the core's web for the package; an
//                                      administrator's TAVMS_JOIN_USER and TAVMS_JOIN_PASSWORD once
//                                      the core has closed enrollment
//   TaVmsHost join <package> <address> [--no-mediamtx]
//                                      join it with a package made in the core's web; without
//                                      MediaMTX the node's cameras publish to the core's
//   TaVmsHost ensure                   on the core: bring its own files up to date with this
//                                      version (Distributed.cs); the installer runs it every time
//   TaVmsHost instances apply [--no-restart] [--assignment-file <file>] [--definitions-file <file>]
//                                      make the process list match the integration instances
//                                      placed on this machine (Instances.cs); a Node reads its
//                                      protected local verified assignment export
//
// The installation lives in the directory above this executable (<home>\host\TaVmsHost.exe); its
// data in --data, %ProgramData%\TreeAlarm\VMS unless told otherwise.

using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using Serilog.Extensions.Logging;
using TaVmsHost;

var home = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TreeAlarm", "VMS");
string? root = null;
string? installation = null;
string? slot = null;
string? registryDir = null;
string? readyTimeout = null;
var positional = new List<string>();
for (var i = 0; i < args.Length; i++)
{
  switch (args[i])
  {
    case "--data" when i + 1 < args.Length:
      data = Path.GetFullPath(args[++i]);
      break;
    case "--root" when i + 1 < args.Length:
      root = Path.GetFullPath(args[++i]);
      break;
    case "--installation" when i + 1 < args.Length:
      installation = args[++i];
      break;
    case "--slot" when i + 1 < args.Length:
      slot = args[++i];
      break;
    case "--registry" when i + 1 < args.Length:
      registryDir = Path.GetFullPath(args[++i]);
      break;
    case "--timeout" when i + 1 < args.Length:
      readyTimeout = args[++i];
      break;
    default:
      positional.Add(args[i]);
      break;
  }
}
var slotRequested = slot is not null || installation is not null || root is not null;

StackConfig LoadConfig() =>
  slot is not null
    ? StackConfig.LoadSlot(home,
        root ?? throw new InvalidOperationException("--root is required with --slot"),
        installation ?? throw new InvalidOperationException("--installation is required with --slot"),
        slot,
        registryDir ?? Environment.GetEnvironmentVariable("TAVMS_REGISTRY_DIR") ??
          Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TreeAlarm", "Registry"))
    : StackConfig.Load(home, data);

switch (positional)
{
  case [] or ["run"]:
    return await RunAsync(home, LoadConfig());
  case ["status"]:
  {
    var config = LoadConfig();
    return ControlPipe.Send(config.PipeName, "status");
  }
  case ["restart", var name]:
  {
    var config = LoadConfig();
    return ControlPipe.Send(config.PipeName, $"restart {name}");
  }
  case ["check-db"]:
    return await CheckDatabasesAsync(home, LoadConfig());
  case ["ready"]:
    return await ReadyAsync(LoadConfig(), readyTimeout);
  case ["env", var key]:
    return PrintEnv(LoadConfig(), key);
  case ["isolation", "apply"]:
  {
    try
    {
      SlotIsolation.Apply(LoadConfig());
      Console.WriteLine($"isolation applied for slot {slot}");
      return 0;
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine(ex.Message);
      return 1;
    }
  }
  case ["isolation", "remove"]:
  {
    try
    {
      SlotIsolation.Remove(LoadConfig());
      Console.WriteLine($"isolation removed for slot {slot}");
      return 0;
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine(ex.Message);
      return 1;
    }
  }
  case ["core", var address] when !slotRequested:
    return RunDistributed(home, data, c => Distributed.Core(c, RequireLocal(address), Console.Out));
  case ["join", "--core", var core, "--name", var node, var address] when !slotRequested:
    return await JoinCoreAsync(home, data, core, node, RequireLocal(address), mediaMtx: true);
  case ["join", "--core", var core, "--name", var node, var address, "--no-mediamtx"] when !slotRequested:
    return await JoinCoreAsync(home, data, core, node, RequireLocal(address), mediaMtx: false);
  case ["join", var package, var address] when !slotRequested:
    return RunDistributed(home, data, c => Distributed.Join(c, Path.GetFullPath(package), RequireLocal(address), mediaMtx: true, Console.Out));
  case ["join", var package, var address, "--no-mediamtx"] when !slotRequested:
    return RunDistributed(home, data, c => Distributed.Join(c, Path.GetFullPath(package), RequireLocal(address), mediaMtx: false, Console.Out));
  case ["instances", "apply", .. var options] when !slotRequested:
    return await RunInstancesAsync(home, data, options);
  case ["ensure"] when !slotRequested:
    return RunDistributed(home, data, c => Distributed.EnsureCoreFiles(c, Console.Out));
  case ["fingerprint"] when !slotRequested:
    return RunDistributed(home, data, c => Console.WriteLine(Distributed.Fingerprint(c)));
  case ["send-ctrl-c", var pid] when OperatingSystem.IsWindows():
    // Internal: see Native.SendCtrlC.
    Native.SendCtrlC(int.Parse(pid, System.Globalization.CultureInfo.InvariantCulture));
    return 0;
  default:
    Console.Error.WriteLine("usage: TaVmsHost [run] | status | restart <name> | check-db | ready [--timeout <seconds>] | env <KEY> | isolation apply|remove | core <address> | join (<package> | --core <core[:port]> --name <node>) <address> [--no-mediamtx] | ensure | instances apply [--no-restart] [--assignment-file <file>] [--definitions-file <file>] | fingerprint   [--data <dir>] [--root <dir> --installation <id> --slot <slot> [--registry <dir>]]");
    return 2;
}

static async Task<int> RunAsync(string home, StackConfig config)
{
  var data = config.Data;
  Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .WriteTo.File(Path.Combine(StackConfig.HostLogDirOf(data), "TaVmsHost.log"),
      outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
      rollOnFileSizeLimit: true,
      fileSizeLimitBytes: 10 * 1024 * 1024,
      retainedFileCountLimit: 5,
      shared: true)
    .CreateLogger();
  try
  {
    Log.Information("TaVmsHost starting: home {Home}, data {Data}, service {Service}", home, data, config.ServiceName);
    if (OperatingSystem.IsWindows())
    {
      try
      {
        Native.KillChildrenWithHost();
      }
      catch (Exception ex)
      {
        Log.Warning("Could not tie the children to this process ({Error}): if it is killed, they keep running", ex.Message);
      }
    }

    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
      Args = [],
      ContentRootPath = AppContext.BaseDirectory,
    });
    builder.Services.AddWindowsService(o => o.ServiceName = config.ServiceName);
    builder.Services.AddSerilog();
    // Covers Supervisor.StopAsync's tiers (apps, sidecars, infrastructure) with room to spare.
    builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(60));
    builder.Services.AddSingleton(config);
    builder.Services.AddSingleton<Supervisor>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<Supervisor>());
    builder.Services.AddHostedService<ControlPipe>();

    var host = builder.Build();
    // Windows tells every console process that it is shutting down (CTRL_SHUTDOWN_EVENT, SIGTERM to
    // .NET) about as soon as the shutdown starts; the children, each on a hidden console of its own,
    // exit on it. The SCM's own stop reaches this service only after it has notified the services
    // before it -- 20 s later on the test machine, all of which the supervisor spent restarting
    // children. The same event reaches this process, so the stop starts from it.
    using var shutdown = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
    {
      context.Cancel = true;
      Log.Information("Windows is shutting down: stopping the stack");
      host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
    });
    await host.RunAsync();
    return Environment.ExitCode;
  }
  catch (Exception ex)
  {
    Log.Fatal(ex, "TaVmsHost failed");
    return 1;
  }
  finally
  {
    await Log.CloseAndFlushAsync();
  }
}

// `instances apply`: read the definitions placed on this machine, write the instance manifest,
// then restart the service (v1) or ask for that. The instance manifest is ignored while loading
// the configuration: the file is what this command is here to replace, even when it names another
// machine.
static async Task<int> RunInstancesAsync(string home, string data, IReadOnlyList<string> options)
{
  try
  {
    var restart = true;
    string? definitionsFile = null;
    string? assignmentFile = null;
    for (var i = 0; i < options.Count; i++)
    {
      switch (options[i])
      {
        case "--no-restart":
          restart = false;
          break;
        case "--definitions-file":
          if (++i >= options.Count) throw new ArgumentException("--definitions-file needs a path");
          definitionsFile = Path.GetFullPath(options[i]);
          break;
        case "--assignment-file":
          if (++i >= options.Count) throw new ArgumentException("--assignment-file needs a path");
          assignmentFile = Path.GetFullPath(options[i]);
          break;
        default:
          throw new ArgumentException($"unknown option '{options[i]}': expected --no-restart, --assignment-file <file> or --definitions-file <file>");
      }
    }
    var config = StackConfig.Load(home, data, ignoreInstanceManifest: true);
    return await Instances.ApplyAsync(config, definitionsFile, restart, Console.Out, assignmentFile);
  }
  catch (Exception ex)
  {
    Console.Error.WriteLine(ex.Message);
    return 1;
  }
}

static async Task<int> CheckDatabasesAsync(string home, StackConfig config)
{
  Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(outputTemplate: "{Message:lj}{NewLine}{Exception}")
    .CreateLogger();
  try
  {
    var log = new SerilogLoggerFactory(Log.Logger).CreateLogger("check-db");
    var missing = config.Slot is not null
      ? await Infrastructure.CheckSlotDatabasesAsync(config, log, CancellationToken.None)
      : await Infrastructure.EnsureDatabasesAsync(config, checkOnly: true, log, CancellationToken.None);
    return missing == 0 ? 0 : 1;
  }
  catch (Exception ex)
  {
    Log.Error(ex.Message);
    return 1;
  }
  finally
  {
    await Log.CloseAndFlushAsync();
  }
}

// `TaVmsHost ready`: proves this slot is actually usable before the installer switches its
// firewall/registry metadata. First a real operation in the slot (its own databases and its own
// RabbitMQ vhost), which names a wrong vhost or missing database, then the supervisor's control
// pipe reports that the whole ordered startup finished (not merely that SCM says Running).
static async Task<int> ReadyAsync(StackConfig config, string? timeoutValue)
{
  try
  {
    if (config.Slot is null)
      throw new InvalidOperationException("'ready' requires a manifest slot (--root --installation --slot)");
    var seconds = 120;
    if (!string.IsNullOrWhiteSpace(timeoutValue) &&
        (!int.TryParse(timeoutValue, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) || seconds <= 0))
      throw new ArgumentException($"--timeout '{timeoutValue}' is not a positive number of seconds");
    var timeout = TimeSpan.FromSeconds(seconds);
    Log.Logger = new LoggerConfiguration()
      .WriteTo.Console(outputTemplate: "{Message:lj}{NewLine}{Exception}")
      .CreateLogger();
    try
    {
      var log = new SerilogLoggerFactory(Log.Logger).CreateLogger("ready");
      var deadline = DateTime.UtcNow + timeout;
      await Infrastructure.WaitForSlotInfrastructureAsync(config, log, CancellationToken.None, timeout);
      while (DateTime.UtcNow < deadline)
      {
        var code = ControlPipe.TryQuery(config.PipeName, "ready", out var answer);
        if (code == 0 && answer.Trim().Equals("ready", StringComparison.OrdinalIgnoreCase))
        {
          log.LogInformation("Slot {Slot} is ready", config.Slot!.Slot);
          return 0;
        }
        await Task.Delay(500);
      }
      throw new InvalidOperationException(
        $"slot {config.Slot!.Slot} supervisor did not report ready within {timeout.TotalSeconds:0}s");
    }
    finally
    {
      await Log.CloseAndFlushAsync();
    }
  }
  catch (Exception ex)
  {
    Console.Error.WriteLine(ex.Message);
    return 1;
  }
}

static int PrintEnv(StackConfig config, string key)
{
  try
  {
    Console.WriteLine(config.Require(key));
    return 0;
  }
  catch (Exception ex)
  {
    Console.Error.WriteLine(ex.Message);
    return 1;
  }
}

static int RunDistributed(string home, string data, Action<StackConfig> command)
{
  try
  {
    command(StackConfig.Load(home, data));
    return 0;
  }
  catch (Exception ex)
  {
    Console.Error.WriteLine(ex.Message);
    return 1;
  }
}

// The package is fetched into the data directory, which only administrators and the service may
// read, joined with, and deleted: it holds the core's passwords.
static async Task<int> JoinCoreAsync(string home, string data, string core, string node, string address, bool mediaMtx)
{
  try
  {
    var config = StackConfig.Load(home, data);
    Roles.RequireNodeName(node, "--name");
    if (!core.Contains(':')) core += ":" + config.Require("WEB_VMS_PORT");
    var package = Path.Combine(config.Data, $"node-{node}.tar.gz");
    try
    {
      await Distributed.FetchPackageAsync(core, node, address, mediaMtx,
        Environment.GetEnvironmentVariable("TAVMS_JOIN_USER"), Environment.GetEnvironmentVariable("TAVMS_JOIN_PASSWORD"), package);
      Distributed.Join(config, package, address, mediaMtx, Console.Out);
    }
    finally
    {
      File.Delete(package);
    }
    return 0;
  }
  catch (Exception ex)
  {
    Console.Error.WriteLine(ex.Message);
    return 1;
  }
}

// The address other machines will reach this one at, and that its sidecars and Consul bind to:
// it has to be one of this machine's own. With a VPN, Hyper-V or Radmin there are several, so the
// machine cannot pick it.
static string RequireLocal(string address)
{
  var own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
    .SelectMany(i => i.GetIPProperties().UnicastAddresses)
    .Select(a => a.Address.ToString());
  return own.Contains(address)
    ? address
    : throw new ArgumentException($"{address} is not an address of this machine");
}
