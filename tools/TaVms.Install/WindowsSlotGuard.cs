using System.Text.Json;
using Microsoft.Win32;

namespace TaVms.Install;

/// <summary>The canonical paths of one Windows manifest slot: the active installation manifest,
/// the rendered instance.json and infrastructure.json, and the host registry directory.</summary>
public sealed record WindowsSlotPaths(
  string Root,
  string InstallationId,
  string Slot,
  string RegistryDir,
  string ManifestPath,
  string InstanceJsonPath,
  string InfrastructureJsonPath)
{
  public static WindowsSlotPaths Resolve(string root, string installationId, string slot, string registryDir)
  {
    ValidateSegment(installationId, "installation id");
    ValidateSegment(slot, "slot");
    if (string.IsNullOrWhiteSpace(root))
      throw new ManifestException("--root is required for a Windows manifest slot");
    if (string.IsNullOrWhiteSpace(registryDir))
      throw new ManifestException("--registry is required for a Windows manifest slot");
    var canonicalRoot = InstallationApplier.CanonicalRoot(root);
    var canonicalRegistry = InstallationApplier.CanonicalRoot(registryDir);
    return new WindowsSlotPaths(
      canonicalRoot,
      installationId,
      slot,
      canonicalRegistry,
      Path.Combine(canonicalRoot, "installations", installationId, "manifest.json"),
      Path.Combine(canonicalRoot, "instances", slot, "windows", "instance.json"),
      Path.Combine(canonicalRoot, "installations", installationId, "infrastructure", "windows", "infrastructure.json"));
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

public interface IWindowsSlotFileSystem
{
  bool FileExists(string path);
  string ReadAllText(string path);
}

public sealed class PhysicalWindowsSlotFileSystem : IWindowsSlotFileSystem
{
  public static readonly PhysicalWindowsSlotFileSystem Instance = new();

  public bool FileExists(string path) => File.Exists(path);
  public string ReadAllText(string path) => File.ReadAllText(path);
}

public interface IWindowsServiceState
{
  bool Exists(string serviceName);
  IReadOnlyList<string> Names { get; }
}

/// <summary>Service names from the Windows service registry. On other operating systems there
/// are none; tests substitute the interface rather than touching a real SCM.</summary>
public sealed class WindowsRegistryServiceState : IWindowsServiceState
{
  public static readonly WindowsRegistryServiceState Instance = new();

  public bool Exists(string serviceName) =>
    Names.Any(name => string.Equals(name, serviceName, StringComparison.OrdinalIgnoreCase));

  public IReadOnlyList<string> Names
  {
    get
    {
      if (!OperatingSystem.IsWindows()) return [];
      try
      {
        using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        return services?.GetSubKeyNames() ?? [];
      }
      catch (Exception)
      {
        // Cannot enumerate services: fail closed (the caller treats this as a host with services
        // or an unknown state) rather than claiming the package is removable.
        return ["<unavailable>"];
      }
    }
  }
}

public sealed class WindowsInstanceDocument
{
  public int FormatVersion { get; set; }
  public string InstallationId { get; set; } = "";
  public string InstallationRoot { get; set; } = "";
  public string Slot { get; set; } = "";
  public string Role { get; set; } = "";
  public Dictionary<string, string> Names { get; set; } = new(StringComparer.Ordinal);
  public Dictionary<string, string> Paths { get; set; } = new(StringComparer.Ordinal);
  public Dictionary<string, string> Broker { get; set; } = new(StringComparer.Ordinal);
}

public sealed class WindowsInfrastructureDocument
{
  public int FormatVersion { get; set; }
  public string InstallationId { get; set; } = "";
  public string Root { get; set; } = "";
  public Dictionary<string, string> Names { get; set; } = new(StringComparer.Ordinal);
  public Dictionary<string, string> Paths { get; set; } = new(StringComparer.Ordinal);
}

public sealed record WindowsSlotManifestInfo(
  string InstallationId,
  string Slot,
  string Role,
  string WindowsService,
  string ControlPipe,
  string FirewallGroup,
  string RegistryKey,
  string InstanceRootRelative);

public sealed record WindowsSlotContext(
  WindowsSlotPaths Paths,
  WindowsSlotManifestInfo Manifest,
  WindowsInstanceDocument Instance,
  WindowsInfrastructureDocument Infrastructure);

/// <summary>Verifies that a (installation id, slot) pair passed to a Windows maintenance script
/// belongs together before any service or file is changed. The before-render phase needs only the
/// active installation manifest and the host registry (the first install has not rendered
/// instance.json/infrastructure.json yet); the full phase additionally checks the rendered
/// instance.json and infrastructure.json against that manifest and the registry.</summary>
public static class WindowsSlotGuard
{
  private static readonly JsonSerializerOptions DocumentJson = new()
  {
    PropertyNameCaseInsensitive = true,
  };

  public static HostRegistryDocument LoadRegistry(WindowsSlotPaths paths, IWindowsSlotFileSystem files)
  {
    var registryPath = HostRegistry.FilePath(paths.RegistryDir);
    if (!files.FileExists(registryPath)) return new HostRegistryDocument();
    return HostRegistry.ParseJson(files.ReadAllText(registryPath), registryPath);
  }

  public static WindowsSlotManifestInfo VerifyManifestPhase(
    WindowsSlotPaths paths, IWindowsSlotFileSystem files, HostRegistryDocument registry)
  {
    if (!files.FileExists(paths.ManifestPath))
      throw new ManifestException(
        $"{paths.ManifestPath} is missing: apply installation '{paths.InstallationId}' with ta-install first");
    ManifestDocument manifest;
    try
    {
      manifest = ManifestReader.Parse(files.ReadAllText(paths.ManifestPath));
    }
    catch (ManifestException ex)
    {
      throw new ManifestException($"{paths.ManifestPath}: {ex.Message}", ex);
    }
    if (!string.Equals(manifest.InstallationId, paths.InstallationId, StringComparison.Ordinal))
      throw new ManifestException(
        $"{paths.ManifestPath} belongs to installation '{manifest.InstallationId ?? "<auto>"}', " +
        $"not '{paths.InstallationId}'");

    var instance = manifest.Instances?.FirstOrDefault(i => string.Equals(i.Slot, paths.Slot, StringComparison.Ordinal))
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
    var windowsService = RequiredName("windowsService");
    var controlPipe = RequiredName("controlPipe");
    var firewallGroup = RequiredName("firewallGroup");
    var registryKey = RequiredName("registryKey");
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

    var slotReservation = registry.ActiveReservations.FirstOrDefault(r =>
      r.Kind == ReservationKinds.Slot && string.Equals(r.Value, paths.Slot, StringComparison.Ordinal));
    if (slotReservation is null)
      throw new ManifestException(
        $"slot '{paths.Slot}' has no active reservation in {HostRegistry.FilePath(paths.RegistryDir)}");
    if (!string.Equals(slotReservation.OwnerInstallationId, paths.InstallationId, StringComparison.Ordinal))
      throw new ManifestException(
        $"slot '{paths.Slot}' belongs to installation '{slotReservation.OwnerInstallationId}', not '{paths.InstallationId}'");

    RequireReservation(registry, $"name:windowsService", windowsService, paths);
    RequireReservation(registry, "path", expectedRelativeRoot, paths);

    return new WindowsSlotManifestInfo(
      paths.InstallationId,
      paths.Slot,
      instance.Role,
      windowsService,
      controlPipe,
      firewallGroup,
      registryKey,
      expectedRelativeRoot);
  }

  private static void RequireReservation(
    HostRegistryDocument registry, string kind, string value, WindowsSlotPaths paths)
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

  public static WindowsSlotContext Verify(
    WindowsSlotPaths paths, IWindowsSlotFileSystem files, HostRegistryDocument registry)
  {
    var manifest = VerifyManifestPhase(paths, files, registry);
    if (!files.FileExists(paths.InstanceJsonPath))
      throw new ManifestException(
        $"{paths.InstanceJsonPath} is missing: render the Windows files for installation '{paths.InstallationId}' first");
    WindowsInstanceDocument instance;
    try
    {
      instance = JsonSerializer.Deserialize<WindowsInstanceDocument>(files.ReadAllText(paths.InstanceJsonPath), DocumentJson)
        ?? throw new ManifestException("empty document");
    }
    catch (JsonException ex)
    {
      throw new ManifestException($"{paths.InstanceJsonPath}: invalid JSON: {ex.Message}", ex);
    }
    if (instance.FormatVersion != 1)
      throw new ManifestException($"{paths.InstanceJsonPath}: unsupported formatVersion {instance.FormatVersion}");
    if (!string.Equals(instance.InstallationId, paths.InstallationId, StringComparison.Ordinal))
      throw new ManifestException(
        $"{paths.InstanceJsonPath} belongs to installation '{instance.InstallationId}', not '{paths.InstallationId}'");
    if (!string.Equals(instance.Slot, paths.Slot, StringComparison.Ordinal))
      throw new ManifestException(
        $"{paths.InstanceJsonPath} belongs to slot '{instance.Slot}', not '{paths.Slot}'");
    if (!SamePath(instance.InstallationRoot, paths.Root))
      throw new ManifestException(
        $"{paths.InstanceJsonPath} was rendered for root '{instance.InstallationRoot}', not '{paths.Root}'");

    string InstanceName(string key) =>
      instance.Names.TryGetValue(key, out var value) ? value : "";
    if (!string.Equals(InstanceName("windowsService"), manifest.WindowsService, StringComparison.OrdinalIgnoreCase))
      throw new ManifestException(
        $"{paths.InstanceJsonPath}: windowsService '{InstanceName("windowsService")}' does not match " +
        $"the active manifest's '{manifest.WindowsService}'");
    if (!string.Equals(InstanceName("controlPipe"), manifest.ControlPipe, StringComparison.OrdinalIgnoreCase))
      throw new ManifestException(
        $"{paths.InstanceJsonPath}: controlPipe '{InstanceName("controlPipe")}' does not match " +
        $"the active manifest's '{manifest.ControlPipe}'");
    if (!string.Equals(InstanceName("firewallGroup"), manifest.FirewallGroup, StringComparison.OrdinalIgnoreCase))
      throw new ManifestException(
        $"{paths.InstanceJsonPath}: firewallGroup '{InstanceName("firewallGroup")}' does not match " +
        $"the active manifest's '{manifest.FirewallGroup}'");
    if (!string.Equals(InstanceName("registryKey"), manifest.RegistryKey, StringComparison.OrdinalIgnoreCase))
      throw new ManifestException(
        $"{paths.InstanceJsonPath}: registryKey '{InstanceName("registryKey")}' does not match " +
        $"the active manifest's '{manifest.RegistryKey}'");
    var expectedInstanceRoot = Path.Combine(paths.Root, "instances", paths.Slot);
    if (!instance.Paths.TryGetValue("root", out var instanceRoot) || !SamePath(instanceRoot, expectedInstanceRoot))
      throw new ManifestException(
        $"{paths.InstanceJsonPath}: root '{instanceRoot ?? "<missing>"}' is not this slot's root '{expectedInstanceRoot}'");

    if (!files.FileExists(paths.InfrastructureJsonPath))
      throw new ManifestException(
        $"{paths.InfrastructureJsonPath} is missing: render the Windows files for installation '{paths.InstallationId}' first");
    WindowsInfrastructureDocument infrastructure;
    try
    {
      infrastructure = JsonSerializer.Deserialize<WindowsInfrastructureDocument>(
        files.ReadAllText(paths.InfrastructureJsonPath), DocumentJson)
        ?? throw new ManifestException("empty document");
    }
    catch (JsonException ex)
    {
      throw new ManifestException($"{paths.InfrastructureJsonPath}: invalid JSON: {ex.Message}", ex);
    }
    if (infrastructure.FormatVersion != 1)
      throw new ManifestException(
        $"{paths.InfrastructureJsonPath}: unsupported formatVersion {infrastructure.FormatVersion}");
    if (!string.Equals(infrastructure.InstallationId, paths.InstallationId, StringComparison.Ordinal))
      throw new ManifestException(
        $"{paths.InfrastructureJsonPath} belongs to installation '{infrastructure.InstallationId}', not '{paths.InstallationId}'");
    var expectedInfraRoot = Path.Combine(paths.Root, "installations", paths.InstallationId, "infrastructure");
    if (!SamePath(infrastructure.Root, expectedInfraRoot))
      throw new ManifestException(
        $"{paths.InfrastructureJsonPath}: root '{infrastructure.Root}' is not this installation's infrastructure '{expectedInfraRoot}'");
    if (!infrastructure.Paths.TryGetValue("root", out var infraPathRoot) || !SamePath(infraPathRoot, expectedInfraRoot))
      throw new ManifestException(
        $"{paths.InfrastructureJsonPath}: paths.root '{infraPathRoot ?? "<missing>"}' is not '{expectedInfraRoot}'");

    return new WindowsSlotContext(paths, manifest, instance, infrastructure);
  }

  /// <summary>Reasons the shared machine-wide package must not be removed yet. Both the host
  /// registry and the services installed in the SCM are considered, across every installation on
  /// the host, so a slot of another installation (or a legacy host service) is never overlooked.
  /// When a slot is being removed as part of the package removal, pass the target pair so its own
  /// registration and service do not block its removal.</summary>
  public static IReadOnlyList<string> PackageRemovalBlockers(
    HostRegistryDocument registry,
    IWindowsServiceState services,
    string? removingInstallationId = null,
    string? removingSlot = null,
    string? removingServiceName = null)
  {
    var blockers = new List<string>();
    foreach (var installation in registry.Installations)
    {
      foreach (var instance in installation.Instances)
      {
        if (!string.IsNullOrEmpty(removingSlot) &&
            string.Equals(installation.InstallationId, removingInstallationId, StringComparison.Ordinal) &&
            string.Equals(instance.Slot, removingSlot, StringComparison.Ordinal))
          continue;
        blockers.Add($"registered slot '{instance.Slot}' of installation '{installation.InstallationId}'");
      }
    }
    foreach (var name in services.Names)
    {
      if (string.Equals(name, removingServiceName, StringComparison.OrdinalIgnoreCase)) continue;
      if (string.Equals(name, "<unavailable>", StringComparison.Ordinal))
      {
        blockers.Add("Windows services could not be enumerated");
        continue;
      }
      if (name.StartsWith("TaVmsHost-", StringComparison.OrdinalIgnoreCase) ||
          name.StartsWith("TaVms.Postgres-", StringComparison.OrdinalIgnoreCase) ||
          name.StartsWith("TaVms.RabbitMQ-", StringComparison.OrdinalIgnoreCase))
      {
        if (!string.IsNullOrEmpty(removingInstallationId) &&
            (string.Equals(name, $"TaVms.Postgres-{removingInstallationId}", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(name, $"TaVms.RabbitMQ-{removingInstallationId}", StringComparison.OrdinalIgnoreCase)))
          continue;
        blockers.Add($"service '{name}'");
        continue;
      }
      if (name is "TaVmsHost" or "TaVms.Postgres" or "TaVms.RabbitMQ")
        blockers.Add($"legacy host service '{name}'");
    }
    return blockers.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
  }

  /// <summary>Reasons the legacy machine-wide uninstall must not proceed: any registered manifest
  /// slot or any manifest-slot service (host or installation infrastructure) still exists. The
  /// legacy services themselves (TaVmsHost, TaVms.Postgres, TaVms.RabbitMQ) are the ones being
  /// removed and are not blockers here.</summary>
  public static IReadOnlyList<string> LegacyUninstallBlockers(
    HostRegistryDocument registry, IWindowsServiceState services)
  {
    var blockers = new List<string>();
    foreach (var installation in registry.Installations)
      foreach (var instance in installation.Instances)
        blockers.Add($"registered slot '{instance.Slot}' of installation '{installation.InstallationId}'");
    foreach (var name in services.Names)
    {
      if (string.Equals(name, "<unavailable>", StringComparison.Ordinal))
      {
        blockers.Add("Windows services could not be enumerated");
        continue;
      }
      if (name.StartsWith("TaVmsHost-", StringComparison.OrdinalIgnoreCase) ||
          name.StartsWith("TaVms.Postgres-", StringComparison.OrdinalIgnoreCase) ||
          name.StartsWith("TaVms.RabbitMQ-", StringComparison.OrdinalIgnoreCase))
        blockers.Add($"service '{name}'");
    }
    return blockers.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
  }

  /// <summary>Other slot services of one installation that are still installed; infrastructure
  /// services are kept while any of them exists.</summary>
  public static IReadOnlyList<string> OtherSlotsInInstallation(
    ManifestDocument manifest, IWindowsServiceState services, string slot)
  {
    var result = new List<string>();
    foreach (var instance in manifest.Instances ?? [])
    {
      if (string.IsNullOrEmpty(instance.Slot) || string.Equals(instance.Slot, slot, StringComparison.Ordinal))
        continue;
      var service = instance.Resources?.Names?.GetValueOrDefault("windowsService");
      if (!string.IsNullOrWhiteSpace(service) && services.Exists(service))
        result.Add(service);
    }
    return result;
  }

  internal static bool SamePath(string left, string right)
  {
    static string Normalize(string path) =>
      Path.GetFullPath(path)
        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        .Replace('\\', '/');
    return string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
  }
}
