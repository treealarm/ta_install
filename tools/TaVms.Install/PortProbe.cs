using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace TaVms.Install;

/// <summary>OS port policy: ephemeral/reserved ranges and an actual bind probe for TCP and UDP.
/// Tests can construct one from explicit ranges; production reads the host's settings.</summary>
public sealed class PortPolicy
{
  private readonly List<(int Start, int End)> _tcpExcluded;
  private readonly List<(int Start, int End)> _udpExcluded;

  public PortPolicy(IEnumerable<(int Start, int End)>? tcpExcluded = null,
    IEnumerable<(int Start, int End)>? udpExcluded = null)
  {
    _tcpExcluded = tcpExcluded?.Where(r => r.Start > 0 && r.End >= r.Start).ToList() ?? [];
    _udpExcluded = udpExcluded?.Where(r => r.Start > 0 && r.End >= r.Start).ToList() ?? [];
  }

  public static PortPolicy FromHost()
  {
    if (OperatingSystem.IsLinux())
    {
      var ranges = ReadLinuxLocalRange();
      var reserved = ReadLinuxReservedRanges();
      var all = ranges.Concat(reserved).ToList();
      return new PortPolicy(all, all);
    }
    if (OperatingSystem.IsWindows())
    {
      return new PortPolicy(ReadWindowsExcluded("tcp"), ReadWindowsExcluded("udp"));
    }
    return new PortPolicy([(49152, 65535)], [(49152, 65535)]);
  }

  public bool IsExcluded(int port, bool udp) =>
    (udp ? _udpExcluded : _tcpExcluded).Any(r => port >= r.Start && port <= r.End);

  /// <summary>Can a fresh socket bind this port on the wildcard and loopback interfaces for the
  /// requested protocol? A wildcard listener conflicts with an explicit one and vice versa, so
  /// checking both catches both sides of that conflict.</summary>
  public static bool IsBindFree(int port, bool udp)
  {
    foreach (var address in new[] { IPAddress.Any, IPAddress.Loopback, IPAddress.IPv6Any })
    {
      try
      {
        using var socket = new Socket(address.AddressFamily,
          udp ? SocketType.Dgram : SocketType.Stream,
          udp ? ProtocolType.Udp : ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(address, port));
      }
      catch (SocketException)
      {
        return false;
      }
      catch (NotSupportedException)
      {
        // IPv6 disabled: skip that family.
      }
    }
    return true;
  }

  private static IEnumerable<(int Start, int End)> ReadLinuxLocalRange()
  {
    try
    {
      var parts = File.ReadAllText("/proc/sys/net/ipv4/ip_local_port_range")
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
      if (parts.Length >= 2 && int.TryParse(parts[0], out var start) && int.TryParse(parts[1], out var end))
        return [(start, end)];
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
    return [(32768, 60999)];
  }

  private static IEnumerable<(int Start, int End)> ReadLinuxReservedRanges()
  {
    try
    {
      var text = File.ReadAllText("/proc/sys/net/ipv4/ip_local_reserved_ports");
      return ParseRangeList(text);
    }
    catch (IOException)
    {
      return [];
    }
    catch (UnauthorizedAccessException)
    {
      return [];
    }
  }

  internal static List<(int Start, int End)> ParseRangeList(string text)
  {
    var result = new List<(int, int)>();
    foreach (var raw in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
      var dash = raw.IndexOf('-');
      if (dash < 0)
      {
        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var one))
          result.Add((one, one));
        continue;
      }
      if (int.TryParse(raw[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var start) &&
          int.TryParse(raw[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var end))
        result.Add((start, end));
    }
    return result;
  }

  private static List<(int Start, int End)> ReadWindowsExcluded(string protocol)
  {
    var result = new List<(int, int)>();
    try
    {
      var info = new System.Diagnostics.ProcessStartInfo("netsh",
        $"int ipv4 show excludedportrange protocol={protocol}")
      {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
      };
      using var process = System.Diagnostics.Process.Start(info);
      if (process is null) return result;
      var output = process.StandardOutput.ReadToEnd();
      process.WaitForExit(5000);
      foreach (Match match in Regex.Matches(output, @"^\s*(\d+)\s+(\d+)\s*$",
                 RegexOptions.Multiline | RegexOptions.CultureInvariant))
      {
        if (int.TryParse(match.Groups[1].Value, out var start) &&
            int.TryParse(match.Groups[2].Value, out var end))
          result.Add((start, end));
      }
    }
    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
    {
    }
    return result;
  }
}
