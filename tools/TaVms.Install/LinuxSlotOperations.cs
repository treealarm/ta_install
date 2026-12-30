using System.Diagnostics;

namespace TaVms.Install;

/// <summary>The canonical paths of one Linux (Compose or systemd) manifest slot: the active
/// installation manifest, the host registry directory and the slot's own root.</summary>
public sealed record LinuxSlotPaths(
  string Root,
  string InstallationId,
  string Slot,
  string RegistryDir,
  string ManifestPath,
  string InstanceDir)
{
  public static LinuxSlotPaths Resolve(string root, string installationId, string slot, string registryDir)
  {
    ValidateSegment(installationId, "installation id");
    ValidateSegment(slot, "slot");
    if (string.IsNullOrWhiteSpace(root))
      throw new ManifestException("--root is required for a manifest slot");
    if (string.IsNullOrWhiteSpace(registryDir))
      throw new ManifestException("--registry is required for a manifest slot");
    var canonicalRoot = InstallationApplier.CanonicalRoot(root);
    var canonicalRegistry = InstallationApplier.CanonicalRoot(registryDir);
    return new LinuxSlotPaths(
      canonicalRoot,
      installationId,
      slot,
      canonicalRegistry,
      Path.Combine(canonicalRoot, "installations", installationId, "manifest.json"),
      Path.Combine(canonicalRoot, "instances", slot));
  }

  private static void ValidateSegment(string value, string what)
  {
    if (string.IsNullOrWhiteSpace(value))
      throw new ManifestException($"{what} is required");
    if (value is "." or ".." || value.Contains("..", StringComparison.Ordinal) ||
        value.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
      throw new ManifestException($"{what} '{value}' is not a safe path segment");
  }
}

public interface ILinuxSlotFileSystem
{
  bool FileExists(string path);
}

public sealed class PhysicalLinuxSlotFileSystem : ILinuxSlotFileSystem
{
  public static readonly PhysicalLinuxSlotFileSystem Instance = new();
  public bool FileExists(string path) => File.Exists(path);
}

public sealed record LinuxSlotManifestInfo(
  string InstallationId,
  string Slot,
  string Role,
  string ComposeProject,
  string SystemdPrefix,
  string OsUser,
  string InstanceRootRelative,
  IReadOnlyList<string> OtherSlots);

/// <summary>The mutating Compose/systemd operations of a Linux slot stop or uninstall. Production
/// runs docker compose and systemctl; tests substitute a recording fake so swapped identities are
/// rejected before the first action and only the named slot is touched.</summary>
public interface ILinuxSlotActions
{
  void StopComposeProject(string composeFile, string projectName, TimeSpan timeout);
  void RemoveComposeProject(string composeFile, string projectName, TimeSpan timeout);
  void StopSystemdSlot(string prefix, TimeSpan timeout);
  void RemoveSystemdSlot(string prefix, string slot, TimeSpan timeout);
}

public sealed record LinuxSlotOperationResult(
  LinuxSlotManifestInfo Manifest,
  string Platform,
  string DataRoot,
  bool OtherSlotsInInstallation);

public static class LinuxSlotOperations
{
  public static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(90);

  public static LinuxSlotOperationResult StopSlot(
    string root,
    string installationId,
    string slot,
    string registryDir,
    string platform,
    ILinuxSlotActions actions,
    ILinuxSlotFileSystem? files = null,
    TimeSpan? stopTimeout = null)
  {
    ArgumentNullException.ThrowIfNull(actions);
    var paths = LinuxSlotPaths.Resolve(root, installationId, slot, registryDir);
    var fileSystem = files ?? PhysicalLinuxSlotFileSystem.Instance;
    var registry = LoadRegistry(paths, fileSystem);
    var info = Verify(paths, fileSystem, registry, platform);
    var timeout = stopTimeout ?? DefaultStopTimeout;

    if (platform == "compose")
      actions.StopComposeProject(ComposePath(paths), info.ComposeProject, timeout);
    else
      actions.StopSystemdSlot(info.SystemdPrefix, timeout);

    return new LinuxSlotOperationResult(info, platform, paths.InstanceDir,
      info.OtherSlots.Count > 0);
  }

  public static LinuxSlotOperationResult UninstallSlot(
    string root,
    string installationId,
    string slot,
    string registryDir,
    string platform,
    ILinuxSlotActions actions,
    ILinuxSlotFileSystem? files = null,
    TimeSpan? stopTimeout = null)
  {
    ArgumentNullException.ThrowIfNull(actions);
    var paths = LinuxSlotPaths.Resolve(root, installationId, slot, registryDir);
    var fileSystem = files ?? PhysicalLinuxSlotFileSystem.Instance;
    var registry = LoadRegistry(paths, fileSystem);
    var info = Verify(paths, fileSystem, registry, platform);
    var timeout = stopTimeout ?? DefaultStopTimeout;

    if (platform == "compose")
      actions.RemoveComposeProject(ComposePath(paths), info.ComposeProject, timeout);
    else
      actions.RemoveSystemdSlot(info.SystemdPrefix, info.Slot, timeout);

    // Data, secrets, the active manifest and the host reservations stay: removing the runtime is
    // not a decision to destroy the archive or to hand the slot's names to another installation.
    return new LinuxSlotOperationResult(info, platform, paths.InstanceDir,
      info.OtherSlots.Count > 0);
  }

  public static HostRegistryDocument LoadRegistry(LinuxSlotPaths paths, ILinuxSlotFileSystem files)
  {
    var registryPath = HostRegistry.FilePath(paths.RegistryDir);
    if (!files.FileExists(registryPath)) return new HostRegistryDocument();
    try
    {
      return HostRegistry.Load(paths.RegistryDir);
    }
    catch (Exception ex) when (ex is ManifestException or IOException or System.Text.Json.JsonException)
    {
      throw new ManifestException($"cannot read host registry {registryPath}: {ex.Message}", ex);
    }
  }

  /// <summary>Verifies that the (installation id, slot) pair belongs together and that the
  /// platform runtime was actually rendered for it, before any process or unit is touched.</summary>
  public static LinuxSlotManifestInfo Verify(
    LinuxSlotPaths paths, ILinuxSlotFileSystem files, HostRegistryDocument registry, string platform)
  {
    if (platform is not ("compose" or "systemd"))
      throw new ManifestException($"--platform must be compose or systemd for a Linux slot, not '{platform}'");
    if (!files.FileExists(paths.ManifestPath))
      throw new ManifestException(
        $"{paths.ManifestPath} is missing: apply installation '{paths.InstallationId}' with ta-install first");
    ManifestDocument manifest;
    try
    {
      manifest = ManifestReader.Parse(File.ReadAllText(paths.ManifestPath));
    }
    catch (ManifestException ex)
    {
      throw new ManifestException($"{paths.ManifestPath}: {ex.Message}", ex);
    }
    if (!string.Equals(manifest.InstallationId, paths.InstallationId, StringComparison.Ordinal))
      throw new ManifestException(
        $"{paths.ManifestPath} belongs to installation '{manifest.InstallationId ?? "<auto>"}', " +
        $"not '{paths.InstallationId}'");

    var instance = manifest.Instances?.FirstOrDefault(i =>
        string.Equals(i.Slot, paths.Slot, StringComparison.Ordinal))
      ?? throw new ManifestException(
        $"{paths.ManifestPath} has no instance in slot '{paths.Slot}' " +
        $"(slots: {string.Join(", ", (manifest.Instances ?? []).Select(i => i.Slot ?? "<none>"))})");
    var names = instance.Resources?.Names
      ?? throw new ManifestException(
        $"{paths.ManifestPath}: instance '{paths.Slot}' has no resolved resources; apply the installation first");
    string RequiredName(string key) =>
      names.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
        ? value
        : throw new ManifestException($"{paths.ManifestPath}: instance '{paths.Slot}' has no '{key}'");
    var composeProject = RequiredName("composeProject");
    var systemdPrefix = RequiredName("systemdPrefix");
    var osUser = RequiredName("osUser");
    var expectedRelativeRoot = $"instances/{paths.Slot}";
    var storedRoot = instance.Resources?.Paths?.GetValueOrDefault("root");
    if (!string.Equals(storedRoot, expectedRelativeRoot, StringComparison.Ordinal))
      throw new ManifestException(
        $"{paths.ManifestPath}: instance '{paths.Slot}' has root '{storedRoot ?? "<missing>"}', expected '{expectedRelativeRoot}'");

    var record = registry.Installations.FirstOrDefault(i =>
        string.Equals(i.InstallationId, paths.InstallationId, StringComparison.Ordinal))
      ?? throw new ManifestException(
        $"installation '{paths.InstallationId}' is not registered in {HostRegistry.FilePath(paths.RegistryDir)}");
    if (!string.Equals(record.State, "active", StringComparison.Ordinal))
      throw new ManifestException(
        $"installation '{paths.InstallationId}' in {HostRegistry.FilePath(paths.RegistryDir)} is '{record.State}', not active");
    if (!record.Instances.Any(i => string.Equals(i.Slot, paths.Slot, StringComparison.Ordinal)))
      throw new ManifestException(
        $"registered installation '{paths.InstallationId}' has no slot '{paths.Slot}' " +
        $"(slots: {string.Join(", ", record.Instances.Select(i => i.Slot))})");

    RequireReservation(registry, ReservationKinds.Slot, paths.Slot, paths);
    RequireReservation(registry, ReservationKinds.Path, expectedRelativeRoot, paths);
    RequireReservation(registry, $"{ReservationKinds.Name}:composeProject", composeProject, paths);
    RequireReservation(registry, $"{ReservationKinds.Name}:systemdPrefix", systemdPrefix, paths);

    var renderedEntry = platform == "compose"
      ? ComposePath(paths)
      : Path.Combine(paths.InstanceDir, "systemd", $"{systemdPrefix}.target");
    if (!files.FileExists(renderedEntry))
      throw new ManifestException(
        $"{renderedEntry} is missing: render the {platform} files for installation " +
        $"'{paths.InstallationId}' slot '{paths.Slot}' first");

    var otherSlots = (manifest.Instances ?? [])
      .Where(i => !string.IsNullOrEmpty(i.Slot) &&
                  !string.Equals(i.Slot, paths.Slot, StringComparison.Ordinal))
      .Select(i => i.Slot!)
      .OrderBy(s => s, StringComparer.Ordinal)
      .ToList();
    return new LinuxSlotManifestInfo(
      paths.InstallationId,
      paths.Slot,
      instance.Role,
      composeProject,
      systemdPrefix,
      osUser,
      expectedRelativeRoot,
      otherSlots);
  }

  private static string ComposePath(LinuxSlotPaths paths) =>
    Path.Combine(paths.InstanceDir, "compose.yml");

  private static void RequireReservation(
    HostRegistryDocument registry, string kind, string value, LinuxSlotPaths paths)
  {
    var reservation = registry.ActiveReservations.FirstOrDefault(r =>
      r.Kind == kind && string.Equals(r.Value, value, StringComparison.OrdinalIgnoreCase));
    if (reservation is null)
      throw new ManifestException(
        $"{kind} '{value}' is not reserved in {HostRegistry.FilePath(paths.RegistryDir)}");
    if (!string.Equals(reservation.OwnerInstallationId, paths.InstallationId, StringComparison.Ordinal))
      throw new ManifestException(
        $"{kind} '{value}' belongs to installation '{reservation.OwnerInstallationId}', not '{paths.InstallationId}'");
  }
}

/// <summary>Production Compose/systemd actions for a Linux manifest slot. Only the named slot's
/// Compose project or unit prefix is touched; shared installation infrastructure is never stopped.</summary>
public sealed class LinuxSlotActions : ILinuxSlotActions
{
  public const string SystemdUnitDir = "/etc/systemd/system";
  public const string TreeAlarmEtcDir = "/etc/treealarm";

  public void StopComposeProject(string composeFile, string projectName, TimeSpan timeout)
  {
    Run(timeout, "docker", "compose", "stop", "--remove-orphans",
      "-p", projectName, "-f", composeFile);
  }

  public void RemoveComposeProject(string composeFile, string projectName, TimeSpan timeout)
  {
    Run(timeout, "docker", "compose", "down", "--remove-orphans",
      "-p", projectName, "-f", composeFile);
  }

  public void StopSystemdSlot(string prefix, TimeSpan timeout)
  {
    Run(timeout, "systemctl", "stop", $"{prefix}.target", $"{prefix}-firewall.service");
  }

  public void RemoveSystemdSlot(string prefix, string slot, TimeSpan timeout)
  {
    // Disable before deleting the unit files so the slot never comes back on boot, and stop the
    // firewall unit explicitly: it carries no PartOf= the target, so stopping the target alone
    // would leave its nftables table behind.
    Run(timeout, "systemctl", "disable", "--now", $"{prefix}.target");
    Run(timeout, "systemctl", "stop", $"{prefix}-firewall.service");

    if (Directory.Exists(SystemdUnitDir))
    {
      foreach (var file in Directory.EnumerateFiles(SystemdUnitDir))
      {
        if (IsSlotUnitFile(Path.GetFileName(file), prefix)) File.Delete(file);
      }
    }
    // The enable symlinks live in the targets' wants directories: the slot target's own Wants=
    // links and the multi-user links the installer created for the target and its firewall unit.
    // Both must go with the unit files, or a later enable of a neighbour or re-render picks up
    // dangling entries.
    var targetWants = Path.Combine(SystemdUnitDir, $"{prefix}.target.wants");
    if (Directory.Exists(targetWants)) Directory.Delete(targetWants, recursive: true);
    var multiUserWants = Path.Combine(SystemdUnitDir, "multi-user.target.wants");
    if (Directory.Exists(multiUserWants))
    {
      foreach (var file in Directory.EnumerateFiles(multiUserWants))
      {
        if (IsSlotUnitFile(Path.GetFileName(file), prefix)) File.Delete(file);
      }
    }
    var backupCommand = Path.Combine(TreeAlarmEtcDir, $"ta-install-backup-{slot}");
    if (File.Exists(backupCommand)) File.Delete(backupCommand);

    Run(timeout, "systemctl", "daemon-reload");
  }

  /// <summary>Unit files installed for one slot prefix only: the target and its own
  /// <c>prefix-*.service</c>/<c>prefix-*.path</c> units, never a neighbour whose prefix merely
  /// starts with the same characters (ta1 must not match ta10).</summary>
  public static bool IsSlotUnitFile(string fileName, string prefix) =>
    string.Equals(fileName, $"{prefix}.target", StringComparison.Ordinal) ||
    (fileName.StartsWith(prefix + "-", StringComparison.Ordinal) &&
     (fileName.EndsWith(".service", StringComparison.Ordinal) ||
      fileName.EndsWith(".path", StringComparison.Ordinal)));

  internal static void Run(TimeSpan timeout, params string[] args)
  {
    var start = new ProcessStartInfo
    {
      FileName = args[0],
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var arg in args.Skip(1)) start.ArgumentList.Add(arg);
    using var process = Process.Start(start)
      ?? throw new ManifestException($"cannot start '{args[0]}'");
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    var ms = (int)Math.Clamp(timeout.TotalMilliseconds, 1000, int.MaxValue);
    if (!process.WaitForExit(ms))
    {
      try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
      throw new TimeoutException($"'{string.Join(' ', args)}' did not finish within {timeout.TotalSeconds:0}s");
    }
    var error = stderr.GetAwaiter().GetResult().Trim();
    stdout.GetAwaiter().GetResult();
    if (process.ExitCode != 0)
      throw new ManifestException(
        $"'{string.Join(' ', args)}' exited with code {process.ExitCode}" +
        (error.Length > 0 ? $": {error}" : ""));
  }
}
