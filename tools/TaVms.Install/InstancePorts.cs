using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaVms.Install;

/// <summary>Port blocks for administrator-defined integration instances, kept in the same host
/// registry as manifest reservations so that an integration and a manifest instance can never
/// claim the same TCP/UDP port.</summary>
public static class InstancePorts
{
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
  };

  public static SortedDictionary<string, InstancePortBlock> Reserve(
    string registryDir, string owner, string instancePrefix, string portsFile,
    IReadOnlyList<string> appIds, int start = 5200, int limit = 32768, int block = 5,
    PortPolicy? policy = null, IReadOnlyList<InstanceUdpPort>? udpPorts = null)
  {
    policy ??= PortPolicy.FromHost();
    var registryOwner = $"instances:{owner}";
    return HostRegistry.WithLock(registryDir, registry =>
    {
      var ports = new SortedDictionary<string, InstancePortBlock>(StringComparer.Ordinal);
      if (File.Exists(portsFile))
      {
        var existing = JsonSerializer.Deserialize<Dictionary<string, InstancePortBlock>>(
          File.ReadAllText(portsFile), Json)
          ?? throw new ManifestException($"{portsFile}: empty port allocation");
        foreach (var (app, blockPorts) in existing)
          ports[app] = blockPorts;
      }

      // Existing allocations stay reserved by this owner; a conflict with another owner is a hard
      // error rather than silently moving a running instance's ports.
      foreach (var (app, blockPorts) in ports)
      {
        foreach (var port in blockPorts.All)
          Reserve(registry, registryOwner, $"{instancePrefix}:{app}", port, portsFile);
      }

      foreach (var app in appIds.Order(StringComparer.Ordinal))
      {
        if (ports.ContainsKey(app)) continue;
        var next = start;
        while (true)
        {
          if (next < 1 || next + block > limit || next + block > 65535)
            throw new ManifestException(
              $"{portsFile}: no free port block of {block} below {limit}; remove old entries");
          var usable = true;
          for (var offset = 0; offset < block; offset++)
          {
            var port = next + offset;
            // A reserved number may be bound by either protocol; both OS exclusion tables apply,
            // including a dynamic range that differs between TCP and UDP.
            if (policy.IsExcluded(port, udp: false) || policy.IsExcluded(port, udp: true) ||
                registry.PortTaken(port) ||
                registry.ActiveReservations.Any(r =>
                  r.Kind == ReservationKinds.PortBlock &&
                  int.TryParse(r.Value, out var basePort) &&
                  port >= basePort && port < basePort + ResourcePlanner.PortBlockSize))
            {
              usable = false;
              break;
            }
          }
          if (usable) break;
          next += block;
        }
        var allocated = new InstancePortBlock
        {
          App = next,
          DaprHttp = next + 1,
          DaprGrpc = next + 2,
          DaprInternal = next + 3,
          Metrics = next + 4,
        };
        ports[app] = allocated;
        foreach (var port in allocated.All)
          Reserve(registry, registryOwner, $"{instancePrefix}:{app}", port, portsFile);
      }

      if (udpPorts is not null)
      {
        foreach (var udp in udpPorts)
        {
          if (string.IsNullOrWhiteSpace(udp.App))
            throw new ManifestException($"{portsFile}: a fixed UDP port needs an app id");
          if (udp.Port is <= 0 or > 65535)
            throw new ManifestException($"{portsFile}: app '{udp.App}' has an invalid UDP port {udp.Port}");
          // The fixed adapter port is not selectable (the BACnet stack binds it directly), so
          // the OS exclusion table is informational here; it is still reserved host-wide so two
          // sets cannot claim the same UDP bind.
          Reserve(registry, registryOwner, $"udp:{udp.App}", udp.Port, portsFile);
        }
      }

      var directory = Path.GetDirectoryName(Path.GetFullPath(portsFile));
      if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
      var tmp = portsFile + ".tmp";
      File.WriteAllText(tmp, JsonSerializer.Serialize(ports, Json) + "\n");
      File.Move(tmp, portsFile, overwrite: true);
      return ports;
    });
  }

  private static void Reserve(
    HostRegistryDocument registry, string owner, string instanceKey, int port, string portsFile)
  {
    var value = port.ToString();
    var foreign = registry.ActiveReservations.FirstOrDefault(r =>
      (r.Kind == ReservationKinds.Port && r.Value == value ||
       r.Kind == ReservationKinds.PortBlock && int.TryParse(r.Value, out var b) &&
       port >= b && port < b + ResourcePlanner.PortBlockSize) &&
      !string.Equals(r.OwnerInstallationId, owner, StringComparison.Ordinal));
    if (foreign is not null)
      throw new ManifestException(
        $"{portsFile}: port {port} is already reserved on this host by installation '{foreign.OwnerInstallationId}'" +
        (string.IsNullOrEmpty(foreign.InstanceKey) ? "" : $", instance '{foreign.InstanceKey}'"));
    if (!registry.Reservations.Any(r =>
          r.Kind == ReservationKinds.Port && r.Value == value &&
          r.OwnerInstallationId == owner && r.InstanceKey == instanceKey && r.OperationId is null))
    {
      registry.Reservations.Add(new RegistryReservation
      {
        OwnerInstallationId = owner,
        InstanceKey = instanceKey,
        Kind = ReservationKinds.Port,
        Value = value,
      });
    }
  }
}

public sealed record InstanceUdpPort(string App, int Port);

public sealed class InstancePortBlock
{
  public int App { get; set; }
  public int DaprHttp { get; set; }
  public int DaprGrpc { get; set; }
  public int DaprInternal { get; set; }
  public int Metrics { get; set; }

  [JsonIgnore] public IEnumerable<int> All => [App, DaprHttp, DaprGrpc, DaprInternal, Metrics];
}
