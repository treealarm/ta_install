using Microsoft.Extensions.Logging.Abstractions;
using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class WindowsSlotMaintenanceTests : IDisposable
{
  private const string HostName = "pc-01";
  private const string FirstInstallation = "pc-1";
  private const string SecondInstallation = "pc-2";
  private const string StandaloneManifest =
    """{ "formatVersion": 1, "installationId": "pc-1", "profile": "standalone" }""";
  private const string SecondManifest =
    """{ "formatVersion": 1, "installationId": "pc-2", "profile": "standalone" }""";
  private const string SiteRole = "site";
  private const string NodeRole = "node";
  private const string WindowsServicePrefix = "TaVmsHost-";
  private const string LegacyHostService = "TaVmsHost";
  private const string LegacyPostgresService = "TaVms.Postgres";
  private const string LegacyRabbitMqService = "TaVms.RabbitMQ";
  private const string MissingVhost = "vhost";
  private const string RabbitMqFailure = "ACCESS_REFUSED";
  private const int RetryTimeoutMs = 150;
  private const int MaxRetryElapsedMs = 3000;

  private readonly Installation _install = new();
  private readonly string _work = Directory.CreateTempSubdirectory("tavms-windows-slot").FullName;
  private readonly string _root;
  private readonly string _registry;

  public WindowsSlotMaintenanceTests()
  {
    _root = Path.Combine(_work, "root");
    _registry = Path.Combine(_work, "registry");
  }

  public void Dispose()
  {
    _install.Dispose();
    try { Directory.Delete(_work, true); } catch (IOException) { }
  }

  private InstallationPlan ApplyAndRender(string manifestJson = StandaloneManifest)
  {
    var manifest = ManifestReader.Parse(manifestJson);
    var result = InstallationApplier.Apply(manifest, new ApplyOptions(
      _registry, _root, HostName, CheckHostPorts: false, Environment: _ => null));
    RenderWindows(result.Plan);
    return result.Plan;
  }

  private void RenderWindows(InstallationPlan plan)
  {
    var context = new RenderContext
    {
      Root = _root,
      AssetsDir = FindAssets(),
      ReadSecret = new SecretStore(_root).TryReadSecret,
    };
    var windows = PlatformRenderers.For("windows").Render(plan, context);
    foreach (var file in windows)
      new SecretStore(_root).WriteFile(file.RelativePath, file.Content, secret: false);
    WindowsRenderer.WindowsMaterializer.Materialize(plan, context, new SecretStore(_root));
  }

  private static string FindAssets()
  {
    for (var dir = new DirectoryInfo(GoldenFixtures.Root); dir is not null; dir = dir.Parent)
    {
      var candidate = Path.Combine(dir.FullName, "init_files");
      if (Directory.Exists(candidate)) return candidate;
    }
    throw new DirectoryNotFoundException("init_files not found");
  }

  private WindowsSlotPaths Paths(string installationId, string slot) =>
    WindowsSlotPaths.Resolve(_root, installationId, slot, _registry);

  private static FakeSlotFileSystem FilesOf(params WindowsSlotPaths[] slots)
  {
    var files = new FakeSlotFileSystem();
    if (slots.Length > 0)
    {
      var registryPath = HostRegistry.FilePath(slots[0].RegistryDir);
      if (File.Exists(registryPath)) files.Files[registryPath] = File.ReadAllText(registryPath);
    }
    foreach (var paths in slots)
    {
      foreach (var path in new[] { paths.ManifestPath, paths.InstanceJsonPath, paths.InfrastructureJsonPath })
        if (File.Exists(path)) files.Files[path] = File.ReadAllText(path);
    }
    return files;
  }

  private static InstallationPlan Standalone(string installationId) =>
    InstallationPlanner.Plan(
      ManifestReader.Parse(installationId == FirstInstallation ? StandaloneManifest : SecondManifest),
      new HostRegistryDocument(), new PlannerOptions(HostName)).Plan;

  [Fact]
  public void Manifest_phase_succeeds_before_render_and_full_verify_requires_rendered_files()
  {
    var manifest = ManifestReader.Parse(StandaloneManifest);
    var applied = InstallationApplier.Apply(manifest, new ApplyOptions(
      _registry, _root, HostName, CheckHostPorts: false, Environment: _ => null));
    var site = applied.Plan.Instances.Single(i => i.Role == SiteRole);
    var paths = Paths(FirstInstallation, site.Slot);
    var files = FilesOf(paths);
    Assert.False(files.FileExists(paths.InstanceJsonPath));
    Assert.False(files.FileExists(paths.InfrastructureJsonPath));
    var registry = WindowsSlotGuard.LoadRegistry(paths, files);

    // A first install has only the applied manifest and the host registry: the before-render
    // check must pass, while the full check refuses naming the files render has not created yet.
    var info = WindowsSlotGuard.VerifyManifestPhase(paths, files, registry);
    Assert.Equal(site.Names["windowsService"], info.WindowsService);
    Assert.Equal(site.Names["controlPipe"], info.ControlPipe);
    var notRendered = Assert.Throws<ManifestException>(() => WindowsSlotGuard.Verify(paths, files, registry));
    Assert.Contains("render", notRendered.Message, StringComparison.OrdinalIgnoreCase);

    RenderWindows(applied.Plan);
    var renderedFiles = FilesOf(paths);
    var rendered = WindowsSlotGuard.Verify(paths, renderedFiles, WindowsSlotGuard.LoadRegistry(paths, renderedFiles));
    Assert.Equal(site.Slot, rendered.Instance.Slot);
    Assert.Equal(FirstInstallation, rendered.Infrastructure.InstallationId);
  }

  [Fact]
  public void Full_verify_refuses_swapped_or_tampered_installation_and_slot_identity()
  {
    var first = ApplyAndRender(StandaloneManifest);
    var second = ApplyAndRender(SecondManifest);
    var firstSite = first.Instances.Single(i => i.Role == SiteRole);
    var firstNode = first.Instances.Single(i => i.Role == NodeRole);
    var secondSite = second.Instances.Single(i => i.Role == SiteRole);
    var firstPaths = Paths(FirstInstallation, firstSite.Slot);
    var firstNodePaths = Paths(FirstInstallation, firstNode.Slot);
    var secondPaths = Paths(SecondInstallation, secondSite.Slot);
    var files = FilesOf(firstPaths, firstNodePaths, secondPaths);
    var registry = WindowsSlotGuard.LoadRegistry(firstPaths, files);
    Assert.All(files.Files.Keys, path => Assert.True(files.FileExists(path)));

    // The pair is swapped: pc-2 is a real active installation and ta1 is a real slot, but ta1
    // belongs to pc-1.
    var swapped = Paths(SecondInstallation, firstSite.Slot);
    var swappedError = Assert.Throws<ManifestException>(() =>
      WindowsSlotGuard.Verify(swapped, files, registry));
    Assert.Contains("has no instance in slot", swappedError.Message);
    Assert.Empty(RecordingActions.NoCalls(actions => WindowsSlotOperations.StopSlot(
      _root, SecondInstallation, firstSite.Slot, _registry, actions, files)));
    Assert.Empty(RecordingActions.NoCalls(actions => WindowsSlotOperations.UninstallSlot(
      _root, SecondInstallation, firstSite.Slot, _registry, actions, files)));

    // slot ta3 of pc-2 paired with pc-1: the manifest of pc-1 has no ta3.
    var wrongSlot = Paths(FirstInstallation, secondSite.Slot);
    Assert.Throws<ManifestException>(() => WindowsSlotGuard.Verify(wrongSlot, files, registry));

    // A slot of another installation passed with its own id but through the wrong instance.json.
    var tamperedInstance = FilesOf(firstPaths);
    Replace(tamperedInstance, firstPaths.InstanceJsonPath,
      $"\"installationId\": \"{FirstInstallation}\"", $"\"installationId\": \"{SecondInstallation}\"");
    Assert.Contains("belongs to installation", Assert.Throws<ManifestException>(() =>
      WindowsSlotGuard.Verify(firstPaths, tamperedInstance, registry)).Message);

    var tamperedSlot = FilesOf(firstPaths);
    Replace(tamperedSlot, firstPaths.InstanceJsonPath,
      $"\"slot\": \"{firstSite.Slot}\"", $"\"slot\": \"{firstNode.Slot}\"");
    Assert.Contains("belongs to slot", Assert.Throws<ManifestException>(() =>
      WindowsSlotGuard.Verify(firstPaths, tamperedSlot, registry)).Message);

    var tamperedName = FilesOf(firstPaths);
    Replace(tamperedName, firstPaths.InstanceJsonPath,
      $"\"windowsService\": \"{firstSite.Names["windowsService"]}\"",
      $"\"windowsService\": \"{firstNode.Names["windowsService"]}\"");
    Assert.Contains("windowsService", Assert.Throws<ManifestException>(() =>
      WindowsSlotGuard.Verify(firstPaths, tamperedName, registry)).Message);

    var tamperedInfra = FilesOf(firstPaths);
    Replace(tamperedInfra, firstPaths.InfrastructureJsonPath,
      $"\"installationId\": \"{FirstInstallation}\"", $"\"installationId\": \"{SecondInstallation}\"");
    Assert.Contains("belongs to installation", Assert.Throws<ManifestException>(() =>
      WindowsSlotGuard.Verify(firstPaths, tamperedInfra, registry)).Message);

    var inactive = registry.Clone();
    inactive.Installations.Single(i => i.InstallationId == FirstInstallation).State = "removed";
    Assert.Contains("not active", Assert.Throws<ManifestException>(() =>
      WindowsSlotGuard.Verify(firstPaths, files, inactive)).Message);

    var reallocated = registry.Clone();
    reallocated.Reservations.Single(r =>
      r.Kind == ReservationKinds.Slot && r.Value == firstSite.Slot).OwnerInstallationId = SecondInstallation;
    Assert.Contains("belongs to installation", Assert.Throws<ManifestException>(() =>
      WindowsSlotGuard.Verify(firstPaths, files, reallocated)).Message);
  }

  [Fact]
  public void Stop_and_uninstall_touch_only_the_verified_slot_service_and_its_app_directory()
  {
    var plan = ApplyAndRender(StandaloneManifest);
    var site = plan.Instances.Single(i => i.Role == SiteRole);
    var node = plan.Instances.Single(i => i.Role == NodeRole);
    var paths = Paths(FirstInstallation, site.Slot);
    var files = FilesOf(paths);
    var siteService = site.Names["windowsService"];
    var nodeService = node.Names["windowsService"];
    var siteApp = Path.Combine(_root, "instances", site.Slot, "app") + Path.DirectorySeparatorChar;

    var stopCalls = new RecordingActions();
    stopCalls.Existing.Add(siteService);
    stopCalls.Existing.Add(nodeService);
    var stopped = WindowsSlotOperations.StopSlot(
      _root, FirstInstallation, site.Slot, _registry, stopCalls, files);
    Assert.True(stopped.OtherSlotsInInstallation);
    Assert.Equal([$"stop:{siteService}", $"processes:{siteApp}"], stopCalls.Mutations);
    Assert.DoesNotContain(stopCalls.Mutations, call => call.Contains(nodeService, StringComparison.Ordinal));

    var uninstallCalls = new RecordingActions();
    uninstallCalls.Existing.Add(siteService);
    uninstallCalls.Existing.Add(nodeService);
    var uninstalled = WindowsSlotOperations.UninstallSlot(
      _root, FirstInstallation, site.Slot, _registry, uninstallCalls, files);
    Assert.True(uninstalled.OtherSlotsInInstallation);
    Assert.Equal(
      [
        $"stop:{siteService}",
        $"processes:{siteApp}",
        $"delete:{siteService}",
        $"delete-dir:{Path.Combine(_root, "instances", site.Slot, "app")}",
      ],
      uninstallCalls.Mutations);
    Assert.DoesNotContain(uninstallCalls.Mutations, call => call.Contains(nodeService, StringComparison.Ordinal));
  }

  [Fact]
  public void Package_removal_guard_covers_registered_slots_and_host_services_across_installations()
  {
    var plan = ApplyAndRender(StandaloneManifest);
    var site = plan.Instances.Single(i => i.Role == SiteRole);
    var node = plan.Instances.Single(i => i.Role == NodeRole);
    var registry = HostRegistry.Load(_registry);
    var noServices = new FakeServices();

    var allBlocked = WindowsSlotGuard.PackageRemovalBlockers(registry, noServices);
    Assert.Contains(allBlocked, b => b.Contains(site.Slot, StringComparison.Ordinal));
    Assert.Contains(allBlocked, b => b.Contains(node.Slot, StringComparison.Ordinal));

    // Removing one slot of an installation still leaves the sibling registered.
    var siblingBlocked = WindowsSlotGuard.PackageRemovalBlockers(
      registry, noServices, FirstInstallation, site.Slot, site.Names["windowsService"]);
    Assert.Contains(siblingBlocked, b => b.Contains(node.Slot, StringComparison.Ordinal));

    // Another installation's registered slot blocks even when the target installation is gone.
    var otherRegistry = new HostRegistryDocument();
    var single = InstallationPlanner.Plan(
      ManifestReader.Parse("""{ "formatVersion": 1, "installationId": "pc-site", "profile": "site" }"""),
      new HostRegistryDocument(), new PlannerOptions(HostName)).Plan;
    var singleRegistry = new HostRegistryDocument
    {
      Installations =
      [
        new RegistryInstallation
        {
          InstallationId = "pc-site",
          Profile = "site",
          Instances = [new RegistryInstance { Role = SiteRole, LocalName = "main", Slot = single.Instances[0].Slot }],
        },
      ],
    };
    var lastSlot = WindowsSlotGuard.PackageRemovalBlockers(
      singleRegistry, noServices, "pc-site", single.Instances[0].Slot,
      single.Instances[0].Names["windowsService"]);
    Assert.Empty(lastSlot);

    var legacyHost = new FakeServices();
    legacyHost.Names.Add(LegacyHostService);
    Assert.Contains("legacy host service", string.Join("; ",
      WindowsSlotGuard.PackageRemovalBlockers(singleRegistry, legacyHost,
        "pc-site", single.Instances[0].Slot, single.Instances[0].Names["windowsService"])));

    var otherService = new FakeServices();
    otherService.Names.Add(WindowsServicePrefix + node.Slot);
    var serviceBlocked = WindowsSlotGuard.PackageRemovalBlockers(
      singleRegistry, otherService, "pc-site", single.Instances[0].Slot,
      single.Instances[0].Names["windowsService"]);
    Assert.Contains(serviceBlocked, b => b.Contains(WindowsServicePrefix + node.Slot, StringComparison.Ordinal));

    var infraService = new FakeServices();
    infraService.Names.Add($"TaVms.Postgres-{SecondInstallation}");
    Assert.Contains(WindowsSlotGuard.PackageRemovalBlockers(
        singleRegistry, infraService, "pc-site", single.Instances[0].Slot,
        single.Instances[0].Names["windowsService"]),
      b => b.Contains(SecondInstallation, StringComparison.Ordinal));
    _ = otherRegistry;
  }

  [Fact]
  public void Legacy_uninstall_guard_refuses_registered_slots_and_slot_services_but_not_legacy_ones()
  {
    var plan = ApplyAndRender(StandaloneManifest);
    var site = plan.Instances.Single(i => i.Role == SiteRole);
    var registry = HostRegistry.Load(_registry);
    var empty = new FakeServices();
    var registered = WindowsSlotGuard.LegacyUninstallBlockers(registry, empty);
    Assert.Contains(registered, b => b.Contains(site.Slot, StringComparison.Ordinal));

    var legacyOnly = new FakeServices();
    legacyOnly.Names.Add(LegacyHostService);
    legacyOnly.Names.Add(LegacyPostgresService);
    legacyOnly.Names.Add(LegacyRabbitMqService);
    Assert.Empty(WindowsSlotGuard.LegacyUninstallBlockers(new HostRegistryDocument(), legacyOnly));

    var slotInfra = new FakeServices();
    slotInfra.Names.Add($"TaVms.Postgres-{FirstInstallation}");
    Assert.Contains("TaVms.Postgres-" + FirstInstallation,
      string.Join("; ", WindowsSlotGuard.LegacyUninstallBlockers(new HostRegistryDocument(), slotInfra)));

    var slotService = new FakeServices();
    slotService.Names.Add(WindowsServicePrefix + site.Slot);
    Assert.Contains("TaVmsHost-" + site.Slot,
      string.Join("; ", WindowsSlotGuard.LegacyUninstallBlockers(new HostRegistryDocument(), slotService)));
  }

  [Fact]
  public void Slot_rabbitmq_factory_uses_the_planned_vhost_and_refuses_a_missing_vhost()
  {
    var plan = ApplyAndRender(StandaloneManifest);
    var site = plan.Instances.Single(i => i.Role == SiteRole);
    var config = StackConfig.LoadSlot(_install.Home, _root, FirstInstallation, site.Slot, _registry);
    var factory = Infrastructure.SlotRabbitMqFactory(config);
    var vhost = site.Broker["vhost"];

    Assert.Equal(vhost, factory.VirtualHost);
    Assert.NotEqual("/", factory.VirtualHost);
    Assert.Equal("127.0.0.1", factory.HostName);
    Assert.Equal(config.PlanRabbitMqPort, factory.Port);
    Assert.Equal(config.Slot!.RabbitMqUser, factory.UserName);
    Assert.Equal(config.Slot.RabbitMqPassword, factory.Password);

    config.Slot!.Plan.Broker.Remove(MissingVhost);
    var error = Assert.Throws<InvalidOperationException>(() => Infrastructure.SlotRabbitMqFactory(config));
    Assert.Contains(MissingVhost, error.Message, StringComparison.Ordinal);
  }

  [Fact]
  public async Task Slot_infrastructure_retry_is_bounded_and_reports_the_last_error()
  {
    var started = DateTime.UtcNow;
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      Infrastructure.RetryAsync(
        "RabbitMQ user on vhost tavms-ta1",
        NullLogger.Instance,
        CancellationToken.None,
        _ => throw new InvalidOperationException(RabbitMqFailure),
        TimeSpan.FromMilliseconds(RetryTimeoutMs)));
    Assert.Contains("tavms-ta1", error.Message, StringComparison.Ordinal);
    Assert.Contains(RabbitMqFailure, error.Message, StringComparison.Ordinal);
    Assert.True(DateTime.UtcNow - started < TimeSpan.FromMilliseconds(MaxRetryElapsedMs),
      "the bounded retry must stop near its timeout");
  }

  private static void Replace(FakeSlotFileSystem files, string path, string oldValue, string newValue)
  {
    var text = files.Files[path];
    Assert.Contains(oldValue, text, StringComparison.Ordinal);
    files.Files[path] = text.Replace(oldValue, newValue, StringComparison.Ordinal);
  }

  private sealed class FakeSlotFileSystem : IWindowsSlotFileSystem
  {
    public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
    public bool FileExists(string path) => Files.ContainsKey(path);
    public string ReadAllText(string path) => Files[path];
  }

  private sealed class FakeServices : IWindowsServiceState
  {
    public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Exists(string serviceName) => Names.Contains(serviceName);
    IReadOnlyList<string> IWindowsServiceState.Names => Names.ToList();
  }

  private sealed class RecordingActions : IWindowsSlotActions
  {
    public HashSet<string> Existing { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Mutations { get; } = [];

    public static List<string> NoCalls(Action<RecordingActions> operation)
    {
      var actions = new RecordingActions();
      Assert.Throws<ManifestException>(() => operation(actions));
      Assert.Empty(actions.Mutations);
      return actions.Mutations;
    }

    public bool ServiceExists(string serviceName) => Existing.Contains(serviceName);
    public void StopService(string serviceName, TimeSpan timeout) => Mutations.Add($"stop:{serviceName}");
    public void DeleteService(string serviceName) => Mutations.Add($"delete:{serviceName}");
    public void StopProcessesUnder(string directoryPrefix) => Mutations.Add($"processes:{directoryPrefix}");
    public void DeleteDirectory(string path) => Mutations.Add($"delete-dir:{path}");
  }
}
