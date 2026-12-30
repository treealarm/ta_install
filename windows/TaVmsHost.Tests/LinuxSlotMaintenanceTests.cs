using System.Text.Json;
using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class LinuxSlotMaintenanceTests : IDisposable
{
  private const string HostName = "pc-01";
  private const string InstallationOne = "pc-1";
  private const string InstallationTwo = "pc-2";
  private const string SiteSlot = "ta1";
  private const string NodeSlot = "ta2";
  private const string OtherInstallationSlot = "ta3";
  private const string Standalone = """{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }""";
  private const string StandaloneTwo = """{ "formatVersion": 1, "installationId": "pc-2", "profile": "standalone" }""";
  private const string DataMarker = "keep-me";

  private readonly string _work = Directory.CreateTempSubdirectory("tavms-linux-slot").FullName;
  private readonly string _registry;
  private readonly string _root;

  public LinuxSlotMaintenanceTests()
  {
    _registry = Path.Combine(_work, "registry");
    _root = Path.Combine(_work, "root");
  }

  public void Dispose()
  {
    try { Directory.Delete(_work, true); } catch (IOException) { }
  }

  private sealed record Call(string Kind, string First, string Second);

  private sealed class RecordingActions : ILinuxSlotActions
  {
    public List<Call> Calls { get; } = [];

    public void StopComposeProject(string composeFile, string projectName, TimeSpan timeout) =>
      Calls.Add(new Call("stop-compose", composeFile, projectName));

    public void RemoveComposeProject(string composeFile, string projectName, TimeSpan timeout) =>
      Calls.Add(new Call("remove-compose", composeFile, projectName));

    public void StopSystemdSlot(string prefix, TimeSpan timeout) =>
      Calls.Add(new Call("stop-systemd", prefix, ""));

    public void RemoveSystemdSlot(string prefix, string slot, TimeSpan timeout) =>
      Calls.Add(new Call("remove-systemd", prefix, slot));
  }

  private static ManifestDocument Manifest(string json) => ManifestReader.Parse(json);

  private ApplyOptions Options() =>
    new(_registry, _root, HostName, CheckHostPorts: false, Environment: _ => null);

  private ApplyResult Apply(string json) => InstallationApplier.Apply(Manifest(json), Options());

  private static string ComposePath(string root, string slot) =>
    Path.Combine(root, "instances", slot, "compose.yml");

  private static string SystemdTargetPath(string root, string slot) =>
    Path.Combine(root, "instances", slot, "systemd", $"tavms-{slot}.target");

  private void RenderEntries(string root, string slot, string prefix)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(ComposePath(root, slot))!);
    File.WriteAllText(ComposePath(root, slot), "name: tavms-" + slot + "\n");
    var systemd = Path.GetDirectoryName(SystemdTargetPath(root, slot))!;
    Directory.CreateDirectory(systemd);
    File.WriteAllText(SystemdTargetPath(root, slot), "[Unit]\n");
    File.WriteAllText(Path.Combine(systemd, $"{prefix}.target"), "[Unit]\n");
  }

  private static string DataFile(string root, string slot)
  {
    var dir = Path.Combine(root, "instances", slot, "data");
    Directory.CreateDirectory(dir);
    var path = Path.Combine(dir, "marker.txt");
    File.WriteAllText(path, DataMarker);
    return path;
  }

  [Fact]
  public void Linux_uninstall_removes_only_the_named_slot_and_preserves_data_manifest_and_reservations()
  {
    Apply(Standalone);
    RenderEntries(_root, SiteSlot, $"tavms-{SiteSlot}");
    RenderEntries(_root, NodeSlot, $"tavms-{NodeSlot}");
    var siteData = DataFile(_root, SiteSlot);
    var nodeData = DataFile(_root, NodeSlot);
    var manifestPath = Path.Combine(_root, "installations", InstallationOne, "manifest.json");
    var secretsPath = Path.Combine(_root, "instances", SiteSlot, "secrets", "db-cfg.password");
    var manifestBefore = File.ReadAllText(manifestPath);
    var secretsBefore = File.ReadAllText(secretsPath);
    var reservationsBefore = HostRegistry.Load(_registry).Reservations.Count;

    var actions = new RecordingActions();
    var result = LinuxSlotOperations.UninstallSlot(
      _root, InstallationOne, SiteSlot, _registry, "compose", actions, stopTimeout: TimeSpan.FromSeconds(5));

    var call = Assert.Single(actions.Calls);
    Assert.Equal("remove-compose", call.Kind);
    Assert.Equal(ComposePath(_root, SiteSlot), call.First);
    Assert.Equal($"tavms-{SiteSlot}", call.Second);
    Assert.Equal([NodeSlot], result.Manifest.OtherSlots);
    Assert.True(result.OtherSlotsInInstallation);
    Assert.Equal(DataMarker, File.ReadAllText(siteData));
    Assert.Equal(DataMarker, File.ReadAllText(nodeData));
    Assert.Equal(manifestBefore, File.ReadAllText(manifestPath));
    Assert.Equal(secretsBefore, File.ReadAllText(secretsPath));
    Assert.True(File.Exists(ComposePath(_root, NodeSlot)));

    var registryAfter = HostRegistry.Load(_registry);
    Assert.Equal(reservationsBefore, registryAfter.Reservations.Count);
    Assert.Contains(registryAfter.ActiveReservations, r =>
      r.Kind == ReservationKinds.Slot && r.Value == SiteSlot && r.OwnerInstallationId == InstallationOne);
    Assert.Contains(registryAfter.ActiveReservations, r =>
      r.Kind == ReservationKinds.Path && r.Value == $"instances/{SiteSlot}");
  }

  [Fact]
  public void Linux_systemd_uninstall_targets_the_slot_prefix_and_stop_keeps_the_runtime()
  {
    Apply(Standalone);
    RenderEntries(_root, SiteSlot, $"tavms-{SiteSlot}");
    RenderEntries(_root, NodeSlot, $"tavms-{NodeSlot}");
    var nodeData = DataFile(_root, NodeSlot);

    var stopActions = new RecordingActions();
    LinuxSlotOperations.StopSlot(
      _root, InstallationOne, NodeSlot, _registry, "systemd", stopActions, stopTimeout: TimeSpan.FromSeconds(5));
    var stopCall = Assert.Single(stopActions.Calls);
    Assert.Equal("stop-systemd", stopCall.Kind);
    Assert.Equal($"tavms-{NodeSlot}", stopCall.First);

    var actions = new RecordingActions();
    var result = LinuxSlotOperations.UninstallSlot(
      _root, InstallationOne, NodeSlot, _registry, "systemd", actions, stopTimeout: TimeSpan.FromSeconds(5));
    var call = Assert.Single(actions.Calls);
    Assert.Equal("remove-systemd", call.Kind);
    Assert.Equal($"tavms-{NodeSlot}", call.First);
    Assert.Equal(NodeSlot, call.Second);
    Assert.Equal([SiteSlot], result.Manifest.OtherSlots);
    Assert.Equal(DataMarker, File.ReadAllText(nodeData));
  }

  [Fact]
  public void Linux_slot_guard_refuses_swapped_identities_and_missing_render_before_any_action()
  {
    Apply(Standalone);
    Apply(StandaloneTwo);
    RenderEntries(_root, SiteSlot, $"tavms-{SiteSlot}");
    RenderEntries(_root, OtherInstallationSlot, $"tavms-{OtherInstallationSlot}");
    var actions = new RecordingActions();
    var timeout = TimeSpan.FromSeconds(5);

    // A slot of another installation under this installation's id.
    Assert.Throws<ManifestException>(() => LinuxSlotOperations.UninstallSlot(
      _root, InstallationOne, OtherInstallationSlot, _registry, "compose", actions, stopTimeout: timeout));
    // A slot that the active manifest does not contain.
    Assert.Throws<ManifestException>(() => LinuxSlotOperations.UninstallSlot(
      _root, InstallationTwo, SiteSlot, _registry, "compose", actions, stopTimeout: timeout));
    // An unknown installation id.
    Assert.Throws<ManifestException>(() => LinuxSlotOperations.UninstallSlot(
      _root, "pc-9", SiteSlot, _registry, "compose", actions, stopTimeout: timeout));
    // A render entry that was never produced for the named platform.
    File.Delete(SystemdTargetPath(_root, SiteSlot));
    Assert.Throws<ManifestException>(() => LinuxSlotOperations.StopSlot(
      _root, InstallationOne, SiteSlot, _registry, "systemd", actions, stopTimeout: timeout));
    // An unknown platform.
    Assert.Throws<ManifestException>(() => LinuxSlotOperations.UninstallSlot(
      _root, InstallationOne, SiteSlot, _registry, "kubernetes", actions, stopTimeout: timeout));

    Assert.Empty(actions.Calls);
  }

  [Fact]
  public void Linux_slot_guard_refuses_an_inactive_installation_or_missing_reservation()
  {
    Apply(Standalone);
    RenderEntries(_root, SiteSlot, $"tavms-{SiteSlot}");
    var actions = new RecordingActions();
    var timeout = TimeSpan.FromSeconds(5);

    var registry = HostRegistry.Load(_registry);
    registry.Installations.Single(i => i.InstallationId == InstallationOne).State = "removed";
    HostRegistry.Save(_registry, registry);
    Assert.Throws<ManifestException>(() => LinuxSlotOperations.StopSlot(
      _root, InstallationOne, SiteSlot, _registry, "compose", actions, stopTimeout: timeout));

    var inactive = HostRegistry.Load(_registry);
    inactive.Installations.Single(i => i.InstallationId == InstallationOne).State = "active";
    inactive.Reservations.RemoveAll(r => r.Kind == ReservationKinds.Slot && r.Value == SiteSlot);
    HostRegistry.Save(_registry, inactive);
    Assert.Throws<ManifestException>(() => LinuxSlotOperations.StopSlot(
      _root, InstallationOne, SiteSlot, _registry, "compose", actions, stopTimeout: timeout));

    Assert.Empty(actions.Calls);
  }

  [Fact]
  public void Systemd_unit_matcher_never_takes_a_neighbour_with_a_longer_slot_name()
  {
    Assert.True(LinuxSlotActions.IsSlotUnitFile("tavms-ta1.target", "tavms-ta1"));
    Assert.True(LinuxSlotActions.IsSlotUnitFile("tavms-ta1-vmscfg.service", "tavms-ta1"));
    Assert.True(LinuxSlotActions.IsSlotUnitFile("tavms-ta1-backup.path", "tavms-ta1"));
    Assert.False(LinuxSlotActions.IsSlotUnitFile("tavms-ta10.target", "tavms-ta1"));
    Assert.False(LinuxSlotActions.IsSlotUnitFile("tavms-ta10-vmscfg.service", "tavms-ta1"));
    Assert.False(LinuxSlotActions.IsSlotUnitFile("tavms-infra-pc-1-postgres.service", "tavms-ta1"));
  }
}
