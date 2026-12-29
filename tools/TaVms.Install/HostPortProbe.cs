using System.Text;

namespace TaVms.Install;

public enum HostPortState
{
  Free,
  OwnProcess,
  ForeignProcess,
  Unknown,
}

public sealed record HostPortCheck(
  HostPortState State, int Port, bool Udp, IReadOnlyList<int> Pids, string? Detail);

/// <summary>Why a saved port is or is not free: a bind probe names the socket holder, and on Linux
/// a process is accepted as this installation's own only when its environment or working
/// directory proves the installation/instance identity. Anything unreadable is foreign: a restore
/// refuses rather than guessing that a listener is ours.</summary>
public static class HostPortProbe
{
  private const string InstallationEnv = "TAVMS_INSTALLATION_ID";
  private const string InstanceKeyEnv = "TAVMS_INSTANCE_KEY";

  public static HostPortCheck Check(
    int port, bool udp, string installationId, string? instanceKey, string? instanceRoot)
  {
    if (PortPolicy.IsBindFree(port, udp))
      return new HostPortCheck(HostPortState.Free, port, udp, [], null);

    if (!OperatingSystem.IsLinux())
      return new HostPortCheck(HostPortState.Unknown, port, udp, [],
        "the port is in use and process ownership cannot be proven on this platform");

    var pids = FindListeners(port, udp);
    if (pids.Count == 0)
      return new HostPortCheck(HostPortState.Unknown, port, udp, [],
        "the port is in use by a process whose pid is not visible to this user");
    var foreign = pids.Where(pid =>
      !IsProvablyOwn(pid, installationId, instanceKey, instanceRoot)).ToList();
    if (foreign.Count > 0)
      return new HostPortCheck(HostPortState.ForeignProcess, port, udp, pids,
        "held by " + string.Join(", ", pids.Select(pid => $"pid {pid} ({Describe(pid)})")));
    return new HostPortCheck(HostPortState.OwnProcess, port, udp, pids, null);
  }

  private static bool IsProvablyOwn(
    int pid, string installationId, string? instanceKey, string? instanceRoot)
  {
    var env = ReadEnvironment(pid);
    if (env is not null)
    {
      if (!env.TryGetValue(InstallationEnv, out var owner) ||
          !string.Equals(owner, installationId, StringComparison.Ordinal))
      {
        // The environment may still prove the slot through another key; fall through to cwd.
      }
      else if (instanceKey is null)
      {
        if (!env.ContainsKey(InstanceKeyEnv)) return true;
      }
      else if (env.TryGetValue(InstanceKeyEnv, out var key) &&
               string.Equals(key, instanceKey, StringComparison.Ordinal))
      {
        return true;
      }
    }
    if (string.IsNullOrEmpty(instanceRoot)) return false;
    try
    {
      var cwd = new FileInfo($"/proc/{pid}/cwd").LinkTarget;
      if (string.IsNullOrEmpty(cwd)) return false;
      var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(instanceRoot));
      return string.Equals(cwd, normalizedRoot, StringComparison.Ordinal) ||
             cwd.StartsWith(normalizedRoot + "/", StringComparison.Ordinal);
    }
    catch (IOException)
    {
      return false;
    }
    catch (UnauthorizedAccessException)
    {
      return false;
    }
  }

  private static Dictionary<string, string>? ReadEnvironment(int pid)
  {
    try
    {
      var raw = Encoding.UTF8.GetString(File.ReadAllBytes($"/proc/{pid}/environ"));
      var result = new Dictionary<string, string>(StringComparer.Ordinal);
      foreach (var text in raw.Split('\0', StringSplitOptions.RemoveEmptyEntries))
      {
        var eq = text.IndexOf('=');
        if (eq <= 0) continue;
        result[text[..eq]] = text[(eq + 1)..];
      }
      return result;
    }
    catch (IOException)
    {
      return null;
    }
    catch (UnauthorizedAccessException)
    {
      return null;
    }
  }

  private static string Describe(int pid)
  {
    try
    {
      var raw = File.ReadAllText($"/proc/{pid}/cmdline").Replace('\0', ' ').Trim();
      return raw.Length == 0 ? "no command line" : raw.Length > 90 ? raw[..90] + "..." : raw;
    }
    catch (IOException)
    {
      return "not readable";
    }
    catch (UnauthorizedAccessException)
    {
      return "not readable";
    }
  }

  private static List<int> FindListeners(int port, bool udp)
  {
    var inodes = new HashSet<string>(StringComparer.Ordinal);
    foreach (var table in udp
               ? new[] { "/proc/net/udp", "/proc/net/udp6" }
               : new[] { "/proc/net/tcp", "/proc/net/tcp6" })
    {
      if (!File.Exists(table)) continue;
      try
      {
        foreach (var line in File.ReadLines(table).Skip(1))
        {
          var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
          if (fields.Length < 10) continue;
          var local = fields[1];
          var colon = local.LastIndexOf(':');
          if (colon < 0) continue;
          if (!int.TryParse(local[(colon + 1)..], System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var localPort) ||
              localPort != port)
            continue;
          if (!udp && !string.Equals(fields[3], "0A", StringComparison.OrdinalIgnoreCase))
            continue;
          if (fields[9] != "0") inodes.Add(fields[9]);
        }
      }
      catch (IOException)
      {
      }
      catch (UnauthorizedAccessException)
      {
      }
    }
    if (inodes.Count == 0) return [];
    var pids = new SortedSet<int>();
    foreach (var entry in Directory.EnumerateDirectories("/proc"))
    {
      if (!int.TryParse(Path.GetFileName(entry), out var pid)) continue;
      try
      {
        foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(entry, "fd")))
        {
          string? link;
          try
          {
            link = new FileInfo(fd).LinkTarget;
          }
          catch (IOException)
          {
            continue;
          }
          if (link is null || !link.StartsWith("socket:[", StringComparison.Ordinal) ||
              !link.EndsWith("]", StringComparison.Ordinal))
            continue;
          var inode = link["socket:[".Length..^1];
          if (inodes.Contains(inode)) pids.Add(pid);
        }
      }
      catch (IOException)
      {
      }
      catch (UnauthorizedAccessException)
      {
      }
    }
    return pids.ToList();
  }
}
