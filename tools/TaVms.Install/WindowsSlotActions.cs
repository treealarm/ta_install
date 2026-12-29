using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TaVms.Install;

/// <summary>The mutating SCM/file operations of a slot stop or uninstall. Production uses the
/// Windows API; tests substitute a recording fake so swapped identities can be shown to be
/// rejected before the first change.</summary>
public interface IWindowsSlotActions
{
  bool ServiceExists(string serviceName);
  void StopService(string serviceName, TimeSpan timeout);
  void DeleteService(string serviceName);
  void StopProcessesUnder(string directoryPrefix);
  void DeleteDirectory(string path);
}

public sealed record WindowsSlotOperationResult(WindowsSlotContext Context, bool OtherSlotsInInstallation);

public static class WindowsSlotOperations
{
  public static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(90);

  public static WindowsSlotOperationResult StopSlot(
    string root,
    string installationId,
    string slot,
    string registryDir,
    IWindowsSlotActions actions,
    IWindowsSlotFileSystem? files = null,
    TimeSpan? stopTimeout = null)
  {
    ArgumentNullException.ThrowIfNull(actions);
    var paths = WindowsSlotPaths.Resolve(root, installationId, slot, registryDir);
    var fileSystem = files ?? PhysicalWindowsSlotFileSystem.Instance;
    var registry = WindowsSlotGuard.LoadRegistry(paths, fileSystem);
    var context = WindowsSlotGuard.Verify(paths, fileSystem, registry);

    actions.StopService(context.Manifest.WindowsService, stopTimeout ?? DefaultStopTimeout);
    actions.StopProcessesUnder(AppPrefix(context));
    return new WindowsSlotOperationResult(context, OtherSlotsPresent(fileSystem, paths, actions, slot));
  }

  public static WindowsSlotOperationResult UninstallSlot(
    string root,
    string installationId,
    string slot,
    string registryDir,
    IWindowsSlotActions actions,
    IWindowsSlotFileSystem? files = null,
    TimeSpan? stopTimeout = null)
  {
    ArgumentNullException.ThrowIfNull(actions);
    var paths = WindowsSlotPaths.Resolve(root, installationId, slot, registryDir);
    var fileSystem = files ?? PhysicalWindowsSlotFileSystem.Instance;
    var registry = WindowsSlotGuard.LoadRegistry(paths, fileSystem);
    var context = WindowsSlotGuard.Verify(paths, fileSystem, registry);

    actions.StopService(context.Manifest.WindowsService, stopTimeout ?? DefaultStopTimeout);
    actions.StopProcessesUnder(AppPrefix(context));
    actions.DeleteService(context.Manifest.WindowsService);
    actions.DeleteDirectory(Path.Combine(context.Instance.Paths["root"], "app"));
    var other = OtherSlotsPresent(fileSystem, paths, actions, slot);
    return new WindowsSlotOperationResult(context, other);
  }

  private static string AppPrefix(WindowsSlotContext context)
  {
    var root = context.Instance.Paths["root"];
    return Path.Combine(root, "app") + Path.DirectorySeparatorChar;
  }

  private static bool OtherSlotsPresent(
    IWindowsSlotFileSystem files, WindowsSlotPaths paths, IWindowsSlotActions actions, string slot)
  {
    var manifest = ManifestReader.Parse(files.ReadAllText(paths.ManifestPath));
    foreach (var instance in manifest.Instances ?? [])
    {
      if (string.IsNullOrEmpty(instance.Slot) || string.Equals(instance.Slot, slot, StringComparison.Ordinal))
        continue;
      var service = instance.Resources?.Names?.GetValueOrDefault("windowsService");
      if (!string.IsNullOrWhiteSpace(service) && actions.ServiceExists(service))
        return true;
    }
    return false;
  }
}

/// <summary>Production SCM and process operations for a manifest slot. Only the named service
/// and processes under that slot's own app directory are touched.</summary>
public sealed class WindowsSlotActions : IWindowsSlotActions
{
  private const uint ScManagerConnect = 0x0001;
  private const uint ServiceQueryStatus = 0x0004;
  private const uint ServiceStop = 0x0020;
  private const uint DeleteAccess = 0x00010000;
  private const uint ServiceControlStop = 0x00000001;
  private const int ScStatusProcessInfo = 0;
  private const uint StateStopped = 1;
  private const int ErrorServiceDoesNotExist = 1060;
  private const int ErrorServiceNotActive = 1062;
  private const int ErrorServiceMarkedForDelete = 1072;

  public bool ServiceExists(string serviceName)
  {
    EnsureWindows();
    var scm = OpenSCManager(null, null, ScManagerConnect);
    if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
    try
    {
      var service = OpenService(scm, serviceName, ServiceQueryStatus);
      if (service == IntPtr.Zero)
      {
        var error = Marshal.GetLastWin32Error();
        if (error == ErrorServiceDoesNotExist) return false;
        throw new Win32Exception(error, $"cannot open service '{serviceName}'");
      }
      CloseServiceHandle(service);
      return true;
    }
    finally
    {
      CloseServiceHandle(scm);
    }
  }

  public void StopService(string serviceName, TimeSpan timeout)
  {
    EnsureWindows();
    var scm = OpenSCManager(null, null, ScManagerConnect);
    if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
    try
    {
      var service = OpenService(scm, serviceName, ServiceQueryStatus | ServiceStop);
      if (service == IntPtr.Zero)
      {
        var error = Marshal.GetLastWin32Error();
        if (error == ErrorServiceDoesNotExist) return;
        throw new Win32Exception(error, $"cannot open service '{serviceName}'");
      }
      try
      {
        if (QueryState(service, serviceName) == StateStopped) return;
        var status = default(ServiceStatus);
        if (!ControlService(service, ServiceControlStop, ref status))
        {
          var error = Marshal.GetLastWin32Error();
          if (error == ErrorServiceNotActive) return;
          if (error != ErrorServiceDoesNotExist)
            throw new Win32Exception(error, $"cannot stop service '{serviceName}'");
        }
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
          if (QueryState(service, serviceName) == StateStopped) return;
          Thread.Sleep(250);
        }
        throw new TimeoutException($"service '{serviceName}' did not stop within {timeout.TotalSeconds:0}s");
      }
      finally
      {
        CloseServiceHandle(service);
      }
    }
    finally
    {
      CloseServiceHandle(scm);
    }
  }

  public void DeleteService(string serviceName)
  {
    EnsureWindows();
    var scm = OpenSCManager(null, null, ScManagerConnect);
    if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
    try
    {
      var service = OpenService(scm, serviceName, DeleteAccess);
      if (service == IntPtr.Zero)
      {
        var error = Marshal.GetLastWin32Error();
        if (error == ErrorServiceDoesNotExist) return;
        throw new Win32Exception(error, $"cannot open service '{serviceName}' to delete it");
      }
      try
      {
        if (!DeleteService(service))
        {
          var error = Marshal.GetLastWin32Error();
          if (error is not (ErrorServiceDoesNotExist or ErrorServiceMarkedForDelete))
            throw new Win32Exception(error, $"cannot delete service '{serviceName}'");
        }
      }
      finally
      {
        CloseServiceHandle(service);
      }
    }
    finally
    {
      CloseServiceHandle(scm);
    }
  }

  public void StopProcessesUnder(string directoryPrefix)
  {
    EnsureWindows();
    var prefix = directoryPrefix.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
    foreach (var process in Process.GetProcesses())
    {
      try
      {
        string? path;
        try
        {
          path = process.MainModule?.FileName;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
          continue;
        }
        if (path is null || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
        try
        {
          process.Kill();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
          // Already exited or inaccessible: the service stop above already handled this slot.
        }
      }
      finally
      {
        process.Dispose();
      }
    }
  }

  public void DeleteDirectory(string path)
  {
    if (!Directory.Exists(path)) return;
    try
    {
      Directory.Delete(path, recursive: true);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      // A locked leftover does not undo the service removal; the next install replaces the stage.
    }
  }

  private static uint QueryState(IntPtr service, string serviceName)
  {
    var buffer = default(ServiceStatusProcess);
    var size = Marshal.SizeOf<ServiceStatusProcess>();
    if (!QueryServiceStatusEx(service, ScStatusProcessInfo, ref buffer, size, out _))
      throw new Win32Exception(Marshal.GetLastWin32Error(), $"cannot query service '{serviceName}'");
    return buffer.CurrentState;
  }

  private static void EnsureWindows()
  {
    if (!OperatingSystem.IsWindows())
      throw new PlatformNotSupportedException("Windows slot service operations are available on Windows only");
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct ServiceStatus
  {
    public uint ServiceType;
    public uint CurrentState;
    public uint ControlsAccepted;
    public uint Win32ExitCode;
    public uint ServiceSpecificExitCode;
    public uint CheckPoint;
    public uint WaitHint;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct ServiceStatusProcess
  {
    public uint ServiceType;
    public uint CurrentState;
    public uint ControlsAccepted;
    public uint Win32ExitCode;
    public uint ServiceSpecificExitCode;
    public uint CheckPoint;
    public uint WaitHint;
    public uint ProcessId;
    public uint ServiceFlags;
  }

  [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
  private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

  [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
  private static extern IntPtr OpenService(IntPtr scManager, string serviceName, uint desiredAccess);

  [DllImport("advapi32.dll", SetLastError = true)]
  private static extern bool QueryServiceStatusEx(
    IntPtr service, int infoLevel, ref ServiceStatusProcess buffer, int bufferSize, out int bytesNeeded);

  [DllImport("advapi32.dll", SetLastError = true)]
  private static extern bool ControlService(IntPtr service, uint control, ref ServiceStatus status);

  [DllImport("advapi32.dll", SetLastError = true)]
  private static extern bool DeleteService(IntPtr service);

  [DllImport("advapi32.dll", SetLastError = true)]
  private static extern bool CloseServiceHandle(IntPtr handle);
}
