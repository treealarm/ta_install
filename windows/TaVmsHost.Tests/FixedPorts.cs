namespace TaVmsHost.Tests;

// Every port the manifest fixes on one machine: the infrastructure daemons' arguments and ready
// ports, then each app's own port and its sidecar's four. Two owners on one port is a start-up
// failure the manifest can be checked for without running it.
internal static class FixedPorts
{
  public static IReadOnlyList<(string Owner, int Port)> Of(StackConfig config)
  {
    var ports = new List<(string Owner, int Port)>();
    foreach (var infra in config.Manifest.Infrastructure)
    {
      var args = config.Infra(infra).Args;
      foreach (var arg in args.Where(a => int.TryParse(a, out _)))
        ports.Add((infra.Name, int.Parse(arg)));
      // Some ready ports are already a numeric argument (placement's "--port"); each process
      // counts its port once.
      if (config.ReadyPort(infra) is int ready && !args.Contains(ready.ToString()))
        ports.Add(($"{infra.Name}.readyPort", ready));
    }
    foreach (var app in config.Manifest.Apps)
    {
      ports.Add(($"{app.AppId}.appPort", config.AppPort(app)));
      ports.Add(($"{app.AppId}.daprHttpPort", app.DaprHttpPort));
      ports.Add(($"{app.AppId}.daprGrpcPort", app.DaprGrpcPort));
      ports.Add(($"{app.AppId}.daprInternalGrpcPort", app.DaprInternalGrpcPort));
      ports.Add(($"{app.AppId}.metricsPort", app.MetricsPort));
    }
    return ports;
  }

  public static string[] Duplicates(StackConfig config) =>
    Of(config)
      .GroupBy(p => p.Port)
      .Where(g => g.Count() > 1)
      .Select(g => $"{g.Key}: {string.Join(", ", g.Select(p => p.Owner))}")
      .ToArray();
}
