using System.Runtime.InteropServices;

namespace TaVms.Install;

public sealed record PreflightOptions(
  string? Root = null,
  string? Platform = null,
  string? InstallPrefix = null,
  bool CheckPlatformBinaries = true,
  bool CheckRootWritable = true);

/// <summary>The host facts a preflight reads. Subclassed in tests to simulate free space, a
/// missing executable or missing hardware without touching the real machine.</summary>
public class PreflightHost
{
  public static PreflightHost Real { get; } = new();

  public virtual bool IsWindows => OperatingSystem.IsWindows();

  public virtual bool FileExists(string path) => File.Exists(path);

  public virtual bool DirectoryExists(string path) => Directory.Exists(path);

  public virtual bool IsExecutable(string path)
  {
    if (IsWindows) return File.Exists(path);
    if (!File.Exists(path)) return false;
    return Access(path, Execute) == 0;
  }

  public virtual bool CanAccessReadWrite(string path)
  {
    if (IsWindows) return File.Exists(path) || Directory.Exists(path);
    return Access(path, Read | Write) == 0;
  }

  public virtual bool CanWriteDirectory(string path)
  {
    if (!Directory.Exists(path)) return false;
    if (IsWindows) return true;
    return Access(path, Write | Execute) == 0;
  }

  public virtual long AvailableFreeBytes(string existingPath)
  {
    var full = Path.GetFullPath(existingPath);
    var probe = IsWindows ? Path.GetPathRoot(full) ?? full : full;
    return new DriveInfo(probe).AvailableFreeSpace;
  }

  public virtual IReadOnlyList<string> PathDirectories
  {
    get
    {
      var raw = Environment.GetEnvironmentVariable("PATH") ?? "";
      return raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
  }

  public virtual IReadOnlyList<string> FindEntries(string directory, string pattern)
  {
    try
    {
      if (!Directory.Exists(directory)) return [];
      return Directory.GetFiles(directory, pattern);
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

  protected const int Read = 4;
  protected const int Write = 2;
  protected const int Execute = 1;

  [DllImport("libc", SetLastError = true, EntryPoint = "access")]
  private static extern int LibcAccess(string pathname, int mode);

  private static int Access(string path, int mode)
  {
    try
    {
      return LibcAccess(path, mode);
    }
    catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
    {
      // No libc access(2): fall back to the mode bits we can read; tests can override.
      if (OperatingSystem.IsWindows()) return -1;
      try
      {
        var bits = File.GetUnixFileMode(path);
        var ok = true;
        if ((mode & Read) != 0) ok &= bits.HasFlag(UnixFileMode.UserRead);
        if ((mode & Write) != 0) ok &= bits.HasFlag(UnixFileMode.UserWrite);
        if ((mode & Execute) != 0) ok &= bits.HasFlag(UnixFileMode.UserExecute);
        return ok ? 0 : -1;
      }
      catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
      {
        return -1;
      }
    }
  }
}

/// <summary>Preflight before any installation side effect: root writability and the manifest's
/// declared reserves (free disk space, executables, hardware capabilities), plus the platform's
/// own required binaries when a platform and install prefix are given.</summary>
public static class HostPreflight
{
  public static void Check(
    InstallationPlan plan, ManifestDocument manifest, PreflightOptions options,
    PreflightHost? host = null)
  {
    ArgumentNullException.ThrowIfNull(plan);
    ArgumentNullException.ThrowIfNull(manifest);
    ArgumentNullException.ThrowIfNull(options);
    host ??= PreflightHost.Real;
    var issues = new List<string>();
    var owner = $"installation '{plan.InstallationId}'";
    var root = string.IsNullOrWhiteSpace(options.Root)
      ? null
      : InstallationApplier.CanonicalRoot(options.Root);
    var requirements = manifest.Requirements;
    var diskBytes = requirements?.FreeDiskBytes is > 0 ? requirements.FreeDiskBytes : null;

    if (options.CheckRootWritable || diskBytes is not null)
    {
      if (root is null)
      {
        issues.Add($"{owner}: --root is required to check the host filesystem");
      }
      else
      {
        var existing = NearestExistingDirectory(root, host, out var fileConflict);
        if (fileConflict)
        {
          issues.Add($"{owner}: root '{root}' exists as a file, not a directory");
        }
        else if (existing is null)
        {
          issues.Add($"{owner}: root '{root}' has no existing parent directory to write into");
        }
        else
        {
          if (options.CheckRootWritable && !host.CanWriteDirectory(existing))
            issues.Add($"{owner}: root '{root}' is not writable (checked '{existing}')");
          if (diskBytes is not null)
          {
            try
            {
              var available = host.AvailableFreeBytes(existing);
              if (available < diskBytes.Value)
                issues.Add($"{owner}: '{existing}' has {available} bytes free, but the manifest " +
                  $"requires {diskBytes.Value} for root '{root}'");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
              issues.Add($"{owner}: cannot read free space for '{existing}': {ex.Message}");
            }
          }
        }
      }
    }

    foreach (var executable in requirements?.Executables ?? [])
      CheckExecutable(owner, executable, root, host, issues);
    foreach (var hardware in requirements?.Hardware ?? [])
      CheckHardware(owner, hardware, root, host, issues);

    if (options.CheckPlatformBinaries && !string.IsNullOrWhiteSpace(options.Platform))
      CheckPlatform(plan, options.Platform, options.InstallPrefix ?? "/opt/treealarm/vms", host, issues);

    if (issues.Count > 0)
      throw new ManifestException("host preflight failed:\n  " + string.Join("\n  ", issues));
  }

  private static string? NearestExistingDirectory(string root, PreflightHost host, out bool fileConflict)
  {
    fileConflict = false;
    var probe = root;
    while (!string.IsNullOrEmpty(probe))
    {
      if (host.DirectoryExists(probe)) return probe;
      if (host.FileExists(probe))
      {
        fileConflict = true;
        return null;
      }
      var parent = Path.GetDirectoryName(probe);
      if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.Ordinal))
        return null;
      probe = parent;
    }
    return null;
  }

  private static void CheckExecutable(
    string owner, string spec, string? root, PreflightHost host, List<string> issues)
  {
    if (string.IsNullOrWhiteSpace(spec)) return;
    var hasSeparator = spec.Contains('/') || spec.Contains('\\');
    if (hasSeparator || Path.IsPathRooted(spec))
    {
      string? path;
      if (Path.IsPathRooted(spec))
      {
        path = Path.GetFullPath(spec);
      }
      else if (root is not null)
      {
        path = Path.GetFullPath(Path.Combine(root,
          spec.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
      }
      else
      {
        issues.Add($"{owner}: relative executable '{spec}' needs --root");
        return;
      }
      if (!host.IsExecutable(path))
        issues.Add($"{owner}: executable '{spec}' is missing or not executable at '{path}'");
      return;
    }

    if (IsExecutableInPath(spec, host)) return;
    var tried = ExecutableCandidates(spec, host).Take(8).ToList();
    issues.Add($"{owner}: executable '{spec}' was not found in PATH" +
      (tried.Count > 0 ? $" (tried {string.Join(", ", tried)})" : ""));
  }

  private static bool IsExecutableInPath(string name, PreflightHost host)
  {
    foreach (var candidate in ExecutableCandidates(name, host))
      if (host.IsExecutable(candidate)) return true;
    return false;
  }

  private static IEnumerable<string> ExecutableCandidates(string name, PreflightHost host)
  {
    var extensions = host.IsWindows
      ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT;.COM")
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Prepend("")
      : [""];
    foreach (var directory in host.PathDirectories)
    {
      foreach (var extension in extensions)
        yield return Path.Combine(directory, name + extension);
    }
  }

  private static void RequireExecutable(
    string owner, string display, string path, PreflightHost host, List<string> issues)
  {
    if (!host.IsExecutable(path))
      issues.Add($"{owner}: required executable '{display}' is missing or not executable ('{path}')");
  }

  private static void RequireFile(
    string owner, string display, string path, PreflightHost host, List<string> issues)
  {
    if (!host.FileExists(path))
      issues.Add($"{owner}: required file '{display}' is missing ('{path}')");
  }

  private static void CheckPlatform(
    InstallationPlan plan, string platform, string installPrefix, PreflightHost host,
    List<string> issues)
  {
    if (string.Equals(platform, "systemd", StringComparison.Ordinal))
    {
      var prefix = installPrefix.TrimEnd('/');
      string P(string relative) => prefix + "/" + relative;
      var installationOwner = $"installation '{plan.InstallationId}'";
      var infraOwner = $"{installationOwner} infrastructure";
      RequireExecutable(infraOwner, "pgsql/bin/postgres", P("pgsql/bin/postgres"), host, issues);
      RequireExecutable(infraOwner, "pgsql/bin/initdb", P("pgsql/bin/initdb"), host, issues);
      RequireExecutable(infraOwner, "pgsql/bin/psql", P("pgsql/bin/psql"), host, issues);
      RequireExecutable(infraOwner, "pgsql/bin/pg_isready", P("pgsql/bin/pg_isready"), host, issues);
      RequireExecutable(infraOwner, "rabbitmq/sbin/rabbitmq-server",
        P("rabbitmq/sbin/rabbitmq-server"), host, issues);
      if (plan.Instances.Count > 0)
        RequireExecutable(infraOwner, "dapr/daprd", P("dapr/daprd"), host, issues);
      if (plan.Instances.Any(i => i.Services.Any(s => s.Placement)))
        RequireExecutable(infraOwner, "dapr/placement", P("dapr/placement"), host, issues);
      if (plan.Instances.Any(i => i.Role == "node" && i.MediaMtx))
        RequireExecutable($"{installationOwner} MediaMTX", "mediamtx/mediamtx",
          P("mediamtx/mediamtx"), host, issues);
      if (plan.Instances.Any(i => i.Role == "site"))
      {
        var siteOwner = $"{installationOwner} site";
        RequireExecutable(siteOwner, "keycloak/bin/kc.sh", P("keycloak/bin/kc.sh"), host, issues);
        RequireExecutable(siteOwner, "jre/bin/java", P("jre/bin/java"), host, issues);
        RequireExecutable(siteOwner, "ta-install", P("ta-install"), host, issues);
      }
      foreach (var instance in plan.Instances)
      {
        foreach (var service in instance.Services)
        {
          if (!PlatformCatalog.TryFor(service.Key, out var platformService)) continue;
          RequireExecutable($"service '{service.AppId}'", platformService.LinuxExecutable,
            P(platformService.LinuxExecutable), host, issues);
        }
      }
      RequireFile(infraOwner, "scripts/prepare-databases.sh",
        P("scripts/prepare-databases.sh"), host, issues);
      return;
    }
    if (string.Equals(platform, "compose", StringComparison.Ordinal))
    {
      if (!IsExecutableInPath("docker", host))
        issues.Add($"installation '{plan.InstallationId}': required executable 'docker' was not found in PATH");
    }
    if (string.Equals(platform, "windows", StringComparison.Ordinal) ||
        string.Equals(platform, "kubernetes", StringComparison.Ordinal))
    {
      foreach (var instance in plan.Instances)
      {
        foreach (var service in instance.Services.Where(s => s.Key is "roitrc" or "analytics-worker"))
          issues.Add($"instance '{instance.Key}': service '{service.Key}' is not supported on platform '{platform}' " +
            "(enabled by its node task; supported on compose and systemd)");
      }
    }
  }

  private static void CheckHardware(
    string owner, string spec, string? root, PreflightHost host, List<string> issues)
  {
    var value = spec.Trim();
    var hasSeparator = value.Contains('/') || value.Contains('\\') || Path.IsPathRooted(value);
    if (hasSeparator)
    {
      string? path;
      if (Path.IsPathRooted(value))
      {
        path = Path.GetFullPath(value);
      }
      else if (root is not null)
      {
        path = Path.GetFullPath(Path.Combine(root,
          value.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
      }
      else
      {
        issues.Add($"{owner}: relative hardware path '{spec}' needs --root");
        return;
      }
      if (!host.FileExists(path) && !host.DirectoryExists(path))
        issues.Add($"{owner}: hardware path '{spec}' is missing ('{path}')");
      else if (!host.CanAccessReadWrite(path))
        issues.Add($"{owner}: hardware path '{spec}' is not accessible read/write ('{path}')");
      return;
    }

    switch (value.ToLowerInvariant())
    {
      case "dri":
      case "vaapi":
      case "qsv":
        CheckDri(owner, value.ToLowerInvariant(), host, issues);
        break;
      case "nvidia":
      case "nvenc":
        CheckNvidia(owner, value.ToLowerInvariant(), root, host, issues);
        break;
      case "gpu":
        if (!HasDri(host) && !HasNvidia(root, host))
          issues.Add($"{owner}: hardware capability 'gpu' is missing (no /dev/dri/renderD* and no NVIDIA device)");
        break;
      case "media-foundation":
      case "mediafoundation":
        if (!host.IsWindows)
          issues.Add($"{owner}: hardware capability '{value}' is only available on Windows");
        break;
      default:
        issues.Add($"{owner}: unknown hardware capability '{spec}' " +
          "(expected dri, vaapi, qsv, nvidia, gpu, media-foundation or a device path)");
        break;
    }
  }

  private static void CheckDri(string owner, string capability, PreflightHost host, List<string> issues)
  {
    if (host.IsWindows)
    {
      issues.Add($"{owner}: hardware capability '{capability}' needs Linux /dev/dri (not Windows)");
      return;
    }
    var nodes = host.FindEntries("/dev/dri", "renderD*");
    if (nodes.Count == 0)
    {
      issues.Add($"{owner}: hardware capability '{capability}' is missing: no /dev/dri/renderD* device");
      return;
    }
    if (!nodes.Any(host.CanAccessReadWrite))
      issues.Add($"{owner}: hardware capability '{capability}' device is not accessible read/write ({string.Join(", ", nodes)})");
  }

  private static bool HasDri(PreflightHost host) =>
    !host.IsWindows && host.FindEntries("/dev/dri", "renderD*").Any(host.CanAccessReadWrite);

  private static void CheckNvidia(
    string owner, string capability, string? root, PreflightHost host, List<string> issues)
  {
    if (!HasNvidia(root, host))
      issues.Add($"{owner}: hardware capability '{capability}' is missing (no /dev/nvidia0 and no nvidia-smi)");
  }

  private static bool HasNvidia(string? root, PreflightHost host)
  {
    if (!host.IsWindows && host.FileExists("/dev/nvidia0") && host.CanAccessReadWrite("/dev/nvidia0"))
      return true;
    _ = root;
    return IsExecutableInPath("nvidia-smi", host);
  }
}
