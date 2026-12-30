using Microsoft.Extensions.Logging;
using TaVms.Install;

namespace TaVmsHost;

// Decides which loopback ports of a manifest slot need WFP local filtering and checks that the
// elevated installer applied them. A slot's own app/Dapr/placement/Keycloak/MediaMTX ports permit
// only that slot's service SID; installation-wide infrastructure ports permit every slot service of
// the same installation plus the infrastructure services. Windows Defender Firewall itself does
// not filter loopback, which is why the WFP state file is the proof checked here.
internal static class SlotIsolation
{
  public static IReadOnlyList<WfpIsolation.PortRule> Rules(StackConfig config)
  {
    var slot = config.Slot ?? throw new InvalidOperationException("not a manifest slot");
    var plan = slot.Plan;
    var manifestPath = Path.Combine(slot.InstallationRoot, "installations", slot.InstallationId, "manifest.json");
    var manifest = InstallationApplier.ReadManifestFile(manifestPath);
    var ownPorts = new SortedSet<int>();
    foreach (var service in plan.Services)
    {
      foreach (var suffix in new[] { "app", "dapr-http", "dapr-grpc", "dapr-internal", "metrics" })
      {
        // Operator browsers access the web UI's app port as another local account; the web
        // service's Dapr ports remain restricted.
        if (service.Key == "web-vms" && suffix == "app") continue;
        if (plan.Ports.TryGetValue($"{service.Key}.{suffix}", out var port)) ownPorts.Add(port);
      }
    }
    if (plan.Ports.TryGetValue("placement.grpc", out var placement))
    {
      ownPorts.Add(placement);
      ownPorts.Add(plan.Ports["placement.healthz"]);
      ownPorts.Add(plan.Ports["placement.metrics"]);
      ownPorts.Add(plan.Ports["placement.raft"]);
    }
    if (plan.Ports.TryGetValue("keycloak.http", out var keycloak)) ownPorts.Add(keycloak);
    if (plan.MediaMtx)
    {
      foreach (var key in new[] { "mediamtx.rtsp", "mediamtx.webrtc", "mediamtx.api", "mediamtx.rtp-udp",
                 "mediamtx.rtcp-udp", "mediamtx.ice-udp" })
        ownPorts.Add(plan.Ports[key]);
    }

    var rules = new List<WfpIsolation.PortRule>();
    foreach (var port in ownPorts)
      rules.Add(new WfpIsolation.PortRule(port, [slot.ServiceName]));

    var sharedServices = new List<string> { slot.ServiceName };
    var manifestDir = Path.Combine(slot.InstallationRoot, "installations", slot.InstallationId);
    foreach (var siblingPath in Directory.Exists(manifestDir)
               ? Directory.GetFiles(manifestDir, "manifest.json")
               : [])
    {
      ManifestDocument sibling;
      try { sibling = InstallationApplier.ReadManifestFile(siblingPath); }
      catch (ManifestException) { continue; }
      foreach (var instance in sibling.Instances ?? [])
      {
        if (instance.Resources?.Names?.TryGetValue("windowsService", out var serviceName) == true &&
            !string.IsNullOrWhiteSpace(serviceName))
          sharedServices.Add(serviceName);
      }
    }
    foreach (var infraService in new[] { "postgresService", "rabbitmqService" })
    {
      if (manifest.Resources?.Names?.TryGetValue(infraService, out var name) == true &&
          !string.IsNullOrWhiteSpace(name))
        sharedServices.Add(name);
    }
    sharedServices = sharedServices.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    foreach (var key in new[] { "postgres", "rabbitmq", "rabbitmq-management", "erlang-distribution", "epmd" })
    {
      if (manifest.Resources?.Ports?.TryGetValue(key, out var port) == true)
        rules.Add(new WfpIsolation.PortRule(port, sharedServices));
    }
    return rules
      .GroupBy(r => r.Port)
      .Select(g => new WfpIsolation.PortRule(g.Key,
        g.SelectMany(r => r.PermitServiceNames).Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
      .OrderBy(r => r.Port)
      .ToList();
  }

  public static string StatePath(StackConfig config) => WfpIsolation.StatePath(config);

  public static void Apply(StackConfig config)
  {
    if (!OperatingSystem.IsWindows())
      throw new PlatformNotSupportedException("slot isolation apply is only available on Windows");
    var slot = config.Slot ?? throw new InvalidOperationException("not a manifest slot");
    WfpIsolation.Apply(StatePath(config), slot.InstallationId, slot.Slot, slot.ServiceName, Rules(config));
    // Shared infrastructure ports permit every installed slot service of this installation. When a
    // new slot's service appears, the earlier slots' filters must be refreshed to permit it.
    var manifestPath = Path.Combine(slot.InstallationRoot, "installations", slot.InstallationId, "manifest.json");
    if (!File.Exists(manifestPath)) return;
    var manifest = InstallationApplier.ReadManifestFile(manifestPath);
    foreach (var instance in manifest.Instances ?? [])
    {
      if (string.IsNullOrEmpty(instance.Slot) ||
          string.Equals(instance.Slot, slot.Slot, StringComparison.Ordinal))
        continue;
      var statePath = Path.Combine(slot.InstallationRoot, "instances", instance.Slot, "windows", "wfp-filters.json");
      if (!File.Exists(statePath)) continue; // that slot has not been installed/isolated yet
      var sibling = StackConfig.LoadSlot(config.Home, slot.InstallationRoot, slot.InstallationId,
        instance.Slot, slot.RegistryDir);
      var siblingSlot = sibling.Slot!;
      WfpIsolation.Apply(statePath, siblingSlot.InstallationId, siblingSlot.Slot,
        siblingSlot.ServiceName, Rules(sibling));
    }
  }

  public static void Remove(StackConfig config) => WfpIsolation.Remove(StatePath(config));

  // A "second set" means another slot service is actually installed on this host (or the legacy
  // machine-wide service is), not merely reserved in the host registry: an apply reserves every
  // slot of a manifest before any of them is installed.
  public static bool OtherSlotsExist(StackConfig config)
  {
    var slot = config.Slot ?? throw new InvalidOperationException("not a manifest slot");
    if (!OperatingSystem.IsWindows()) return false;
    try
    {
      using var services = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
        @"SYSTEM\CurrentControlSet\Services");
      if (services is null) return false;
      foreach (var name in services.GetSubKeyNames())
      {
        if (string.Equals(name, slot.ServiceName, StringComparison.OrdinalIgnoreCase)) continue;
        if (string.Equals(name, "TaVmsHost", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith("TaVmsHost-", StringComparison.OrdinalIgnoreCase)) return true;
      }
    }
    catch (Exception)
    {
      // Cannot enumerate services: cannot prove this is the only set, so fail closed.
      return true;
    }
    return false;
  }

  public static void EnsureProof(StackConfig config, ILogger log)
  {
    if (config.Slot is null) return;
    var path = StatePath(config);
    var valid = false;
    if (File.Exists(path))
    {
      try
      {
        var state = System.Text.Json.JsonSerializer.Deserialize<WfpIsolation.WfpState>(File.ReadAllText(path));
        var rules = Rules(config);
        valid = state is not null &&
                state.InstallationId == config.Slot.InstallationId &&
                state.Slot == config.Slot.Slot &&
                state.ServiceName == config.Slot.ServiceName &&
                rules.All(rule => state.Ports.Contains(rule.Port)) &&
                rules.All(rule => state.PermitFilters.Count > 0);
      }
      catch (Exception ex)
      {
        log.LogWarning("WFP isolation state {Path} is unreadable: {Error}", path, ex.Message);
      }
    }
    EnsureProofDecision(valid, OtherSlotsExist(config), config.Slot.Slot, path, log);
  }

  internal static void EnsureProofDecision(bool proofValid, bool otherSlots, string slot, string path, ILogger log)
  {
    if (proofValid)
    {
      log.LogInformation("Local loopback isolation for slot {Slot} is recorded in {Path}", slot, path);
      return;
    }
    if (otherSlots)
      throw new InvalidOperationException(
        $"WFP local loopback isolation for slot '{slot}' is not applied ({path} is missing or " +
        "stale) and another slot service is installed on this host; refusing to start a second set. " +
        "Run 'TaVmsHost isolation apply' elevated while installing this slot.");
    log.LogWarning(
      "WFP local loopback isolation for slot {Slot} is not applied: this slot starts as the only set; " +
      "a second set will refuse to start until isolation is applied", slot);
  }
}
