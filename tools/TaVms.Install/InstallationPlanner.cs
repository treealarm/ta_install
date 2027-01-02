namespace TaVms.Install;

public sealed record PlannerOptions(
  string HostName,
  bool LegacyImport = false,
  bool AllowExistingInstallation = false,
  PortPolicy? PortPolicy = null,
  bool CheckHostPorts = false,
  string? Root = null);

public sealed record InstallationPlanResult(
  InstallationPlan Plan,
  ManifestDocument Manifest,
  IReadOnlyList<RegistryReservation> Reservations);

/// <summary>Turns a manifest into concrete, secret-free names, ports, paths and databases without
/// touching the registry file or any process. A dry run and an apply use the same computation;
/// apply writes the result under the registry lock and materializes it.</summary>
public static class InstallationPlanner
{
  public static InstallationPlanResult Plan(
    ManifestDocument input, HostRegistryDocument registry, PlannerOptions options)
  {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(registry);
    ArgumentNullException.ThrowIfNull(options);

    var overlay = registry.Clone();
    var portPolicy = options.PortPolicy ?? PortPolicy.FromHost();
    ManifestValidation.ValidateDeclaration(input);
    var isExisting = ManifestValidation.HasStoredData(input);

    var drafts = ExpandDrafts(input, options);
    ValidateRoleShape(drafts);

    var installationId = ResolveInstallationId(
      input.InstallationId, options, overlay, isExisting);
    var ownerId = installationId;
    var existingInstallation = registry.Installations.FirstOrDefault(i =>
      string.Equals(i.InstallationId, installationId, StringComparison.Ordinal));

    var takenNodeNames = new HashSet<string>(StringComparer.Ordinal);
    var takenSiteNames = new HashSet<string>(StringComparer.Ordinal);
    if (existingInstallation is not null)
    {
      foreach (var instance in existingInstallation.Instances)
      {
        if (instance.Role == "node") takenNodeNames.Add(instance.LocalName);
        if (instance.Role == "site") takenSiteNames.Add(instance.LocalName);
      }
    }

    // First resolve local names, because uniqueness is checked against the registry as well as
    // against the other entries of this manifest.
    for (var idx = 0; idx < drafts.Count; idx++)
    {
      var draft = drafts[idx];
      var sameRole = drafts.Where(d => d.Role == draft.Role && !ReferenceEquals(d, draft))
        .Select(d => d.LocalName).Where(n => n is { Length: > 0 }).ToHashSet(StringComparer.Ordinal);
      if (!string.IsNullOrEmpty(draft.LocalName))
      {
        Slug.Require(draft.LocalName, $"{draft.Role} localName");
        if (sameRole.Contains(draft.LocalName))
          throw new ManifestException(
            $"local name '{draft.LocalName}' occurs twice in role '{draft.Role}'");
        if (existingInstallation is not null && draft.IsStored == false &&
            (draft.Role == "node" ? takenNodeNames : takenSiteNames).Contains(draft.LocalName))
          throw new ManifestException(
            $"local name '{draft.LocalName}' is already used by installation '{installationId}' in role '{draft.Role}'");
      }
      else
      {
        if (draft.Role == "site")
        {
          draft.LocalName = "main";
        }
        else if (options.LegacyImport)
        {
          draft.LocalName = "main";
        }
        else if (input.Profile == "standalone" && drafts.Count(d => d.Role == "node") == 1)
        {
          draft.LocalName = "main";
        }
        else
        {
          draft.LocalName = Slug.FromHostName(options.HostName,
            candidate => sameRole.Contains(candidate) || takenNodeNames.Contains(candidate));
        }
      }
    }

    var plan = new InstallationPlan
    {
      FormatVersion = ManifestDocument.CurrentFormatVersion,
      InstallationId = installationId,
      Profile = input.Profile ?? (drafts.Any(d => d.Role == "site") && drafts.Any(d => d.Role == "node")
        ? "standalone"
        : drafts.Any(d => d.Role == "site") ? "site" : "node"),
      Legacy = drafts.All(d => d.Legacy),
      Resources = new InstallationPlanResources(),
    };

    var storedInstallationResources = input.Resources;
    var hasStoredInstances = drafts.Any(d => d.IsStored);
    var newInfrastructure = !hasStoredInstances && storedInstallationResources is null ||
                            storedInstallationResources?.Ports is not { Count: > 0 };

    // Reserve/check the installation id early, so a conflict names the owner.
    EnsureReservation(overlay, new RegistryReservation
    {
      OwnerInstallationId = ownerId,
      Kind = ReservationKinds.InstallationId,
      Value = installationId,
    }, nameof(ManifestDocument.InstallationId));

    var planInstances = new List<InstanceStatePlan>();
    var normalizedInstances = new List<ManifestInstance>();

    foreach (var draft in drafts
               .OrderBy(d => d.Role == "site" ? 0 : 1)
               .ThenBy(d => d.LocalName, StringComparer.Ordinal))
    {
      if (draft.IsStored)
      {
        var (instancePlan, storedManifest) = RehydrateInstance(
          draft, installationId, isExisting, overlay, portPolicy, options.CheckHostPorts, options.Root,
          options.LegacyImport);
        planInstances.Add(instancePlan);
        normalizedInstances.Add(storedManifest);
      }
      else
      {
        var (instancePlan, newManifest) = AllocateInstance(
          draft, installationId, overlay, portPolicy, options.CheckHostPorts);
        planInstances.Add(instancePlan);
        normalizedInstances.Add(newManifest);
      }
    }

    if (planInstances.Count > 1 && planInstances.Count(i => i.Role == "site") > 1)
      throw new ManifestException("an installation has one site at most");
    // VmsCfg on a site reads the node registry configuration from MEDIA_SERVER_PAIRS; a manifest's
    // site gets an explicit (possibly empty) value. A new Site imports it once and marks the rows
    // registered without admission; the legacy layout keeps seeding them at every start.
    var manifestNodePairs = planInstances.Where(i => i.Role == "node" &&
        !string.IsNullOrEmpty(i.MediaServerPair)).Select(i => i.MediaServerPair!).ToList();
    foreach (var instancePlan in planInstances)
    {
      instancePlan.Env["TAVMS_INSTALLATION_PROFILE"] = plan.Profile;
      if (instancePlan.Role == "site")
        instancePlan.Env["MEDIA_SERVER_PAIRS"] = string.Join(",", manifestNodePairs);
    }

    if (newInfrastructure)
    {
      AllocateInstallationResources(plan, installationId, overlay, options, portPolicy);
    }
    else if (storedInstallationResources is not null)
    {
      RehydrateInstallationResources(plan, installationId, storedInstallationResources, overlay,
        portPolicy, options.CheckHostPorts, options.Root);
    }

    plan.Instances = planInstances;

    var normalized = new ManifestDocument
    {
      FormatVersion = ManifestDocument.CurrentFormatVersion,
      InstallationId = installationId,
      Profile = input.Profile,
      Instances = normalizedInstances,
      Requirements = input.Requirements,
      Resources = new InstallationResources
      {
        Profile = plan.Profile,
        Slot = storedInstallationResources?.Slot,
        DataRoot = storedInstallationResources?.DataRoot,
        Ports = new Dictionary<string, int>(plan.Resources.Ports, StringComparer.Ordinal),
        Paths = new Dictionary<string, string>(plan.Resources.Paths, StringComparer.Ordinal),
        Names = new Dictionary<string, string>(plan.Resources.Names, StringComparer.Ordinal),
      },
    };

    var reservations = overlay.Reservations
      .Where(r => string.Equals(r.OwnerInstallationId, installationId, StringComparison.Ordinal) &&
                  r.OperationId is null)
      .Select(r => new RegistryReservation
      {
        OwnerInstallationId = r.OwnerInstallationId,
        InstanceKey = r.InstanceKey,
        Kind = r.Kind,
        Value = r.Value,
      })
      .ToList();

    return new InstallationPlanResult(plan, normalized, reservations);
  }

  private sealed class Draft
  {
    public string Role { get; set; } = "";
    public string? LocalName { get; set; }
    public bool? MediaMtx { get; set; }
    public List<string>? Tasks { get; set; }
    public bool Legacy { get; set; }
    public bool IsStored { get; set; }
    public ManifestInstance Source { get; set; } = new();
  }

  private static List<Draft> ExpandDrafts(ManifestDocument input, PlannerOptions options)
  {
    var result = new List<Draft>();
    if (input.Profile is { Length: > 0 } profile && input.Instances is not { Count: > 0 })
    {
      if (profile == "core")
        throw new ManifestException(
          "profile 'core' is not runnable until plan 47j; import a legacy core explicitly with --import-legacy");
      if (profile == "standalone")
      {
        result.Add(new Draft { Role = "site", LocalName = "main", MediaMtx = false });
        result.Add(new Draft { Role = "node", LocalName = "main", MediaMtx = true });
      }
      else if (profile == "site")
      {
        result.Add(new Draft { Role = "site", LocalName = "main", MediaMtx = false });
      }
      else if (profile == "node")
      {
        result.Add(new Draft { Role = "node", LocalName = "main", MediaMtx = true });
      }
      else
      {
        throw new ManifestException($"unknown profile '{profile}': expected standalone, site or node");
      }
      return result;
    }

    if (input.Instances is null || input.Instances.Count == 0)
      throw new ManifestException("the manifest names neither a profile nor instances");

    foreach (var instance in input.Instances)
    {
      if (string.IsNullOrWhiteSpace(instance.Role))
        throw new ManifestException("an instance has no role");
      if (instance.Role == "core")
        throw new ManifestException(
          "role 'core' is not runnable until plan 47j; import a legacy core explicitly with --import-legacy");
      if (instance.Role is not ("site" or "node"))
        throw new ManifestException($"unknown role '{instance.Role}': expected site or node");
      if (instance.Legacy == true && !options.LegacyImport)
        throw new ManifestException("an instance marked legacy is only accepted through explicit legacy import");
      result.Add(new Draft
      {
        Role = instance.Role,
        LocalName = instance.LocalName,
        MediaMtx = instance.MediaMtx,
        Tasks = instance.Tasks,
        Legacy = instance.Legacy == true,
        IsStored = !string.IsNullOrEmpty(instance.Slot) || instance.Resources is not null,
        Source = instance,
      });
    }
    return result;
  }

  private static void ValidateRoleShape(IReadOnlyList<Draft> drafts)
  {
    if (drafts.Count == 0)
      throw new ManifestException("the manifest has no instances");
    if (drafts.Count(d => d.Role == "site") > 1)
      throw new ManifestException("an installation has one site at most");
    if (drafts.Any(d => d.Role == "node") &&
        drafts.Any(d => d.Role == "site") &&
        drafts.Any(d => d.Legacy) && !drafts.All(d => d.Legacy))
      throw new ManifestException("legacy and new instances cannot be mixed in one manifest");
  }

  private static string ResolveInstallationId(
    string? raw, PlannerOptions options, HostRegistryDocument overlay, bool isExisting)
  {
    if (string.IsNullOrEmpty(raw))
      return Slug.FromHostName(options.HostName, id => overlay.InstallationIdTaken(id));
    var id = Slug.Require(raw, "installationId");
    if (!isExisting && overlay.InstallationIdTaken(id))
    {
      var owner = overlay.ActiveReservations.First(r =>
        r.Kind == ReservationKinds.InstallationId && r.Value == id);
      throw new ManifestException(
        $"installationId '{id}' is already used on this host by installation '{owner.OwnerInstallationId}'");
    }
    return id;
  }

  private static string? NormalizeKey(string? key) => string.IsNullOrEmpty(key) ? null : key;

  private static bool SameReservationOwner(RegistryReservation reservation, string owner, string? instanceKey) =>
    string.Equals(reservation.OwnerInstallationId, owner, StringComparison.Ordinal) &&
    string.Equals(NormalizeKey(reservation.InstanceKey), NormalizeKey(instanceKey), StringComparison.Ordinal);

  private static string DescribeReservationOwner(RegistryReservation reservation) =>
    string.IsNullOrEmpty(reservation.InstanceKey)
      ? $"installation '{reservation.OwnerInstallationId}'"
      : $"instance '{reservation.InstanceKey}' of installation '{reservation.OwnerInstallationId}'";

  private static void EnsureReservation(
    HostRegistryDocument overlay, RegistryReservation reservation, string what)
  {
    var owner = reservation.OwnerInstallationId;
    var instanceKey = NormalizeKey(reservation.InstanceKey);

    if (reservation.Kind == ReservationKinds.InstallationId)
    {
      var existingId = overlay.ActiveReservations.FirstOrDefault(r =>
        r.Kind == ReservationKinds.InstallationId && r.Value == reservation.Value &&
        !SameReservationOwner(r, owner, instanceKey));
      if (existingId is not null)
        throw new ManifestException(
          $"{what} '{reservation.Value}' is already used on this host by installation '{existingId.OwnerInstallationId}'");
    }
    else if (reservation.Kind == ReservationKinds.Slot)
    {
      var existingSlot = overlay.ActiveReservations.FirstOrDefault(r =>
        r.Kind == ReservationKinds.Slot && r.Value == reservation.Value &&
        !SameReservationOwner(r, owner, instanceKey));
      if (existingSlot is not null)
        throw new ManifestException(
          string.Equals(existingSlot.OwnerInstallationId, owner, StringComparison.Ordinal)
            ? $"slot '{reservation.Value}' is already used by instance '{existingSlot.InstanceKey}'"
            : $"slot '{reservation.Value}' is already used on this host by installation '{existingSlot.OwnerInstallationId}'");
    }
    else if (reservation.Kind == ReservationKinds.Port)
    {
      if (!int.TryParse(reservation.Value, out var port) || port is <= 0 or > 65535)
        throw new ManifestException($"{what}: '{reservation.Value}' is not a port number");
      var existingPort = overlay.ActiveReservations.FirstOrDefault(r =>
        (r.Kind == ReservationKinds.Port && int.TryParse(r.Value, out var p) && p == port ||
         r.Kind == ReservationKinds.PortBlock && int.TryParse(r.Value, out var b) &&
         port >= b && port < b + ResourcePlanner.PortBlockSize) &&
        !SameReservationOwner(r, owner, instanceKey));
      if (existingPort is not null)
        throw new ManifestException(
          $"{what}: port {port} is already reserved on this host by {DescribeReservationOwner(existingPort)}");
    }
    else if (reservation.Kind == ReservationKinds.Path)
    {
      var existingPath = overlay.ActiveReservations.FirstOrDefault(r =>
        r.Kind == ReservationKinds.Path &&
        !SameReservationOwner(r, owner, instanceKey) &&
        // Installation-scoped infrastructure paths (no instance key) of the same installation
        // may nest with its instances, as the preserved legacy layout does; two slot paths of
        // different instances may never overlap.
        !(string.Equals(r.OwnerInstallationId, owner, StringComparison.Ordinal) &&
          (string.IsNullOrEmpty(r.InstanceKey) || instanceKey is null)) &&
        PathsOverlap(reservation.Value, r.Value));
      if (existingPath is not null)
        throw new ManifestException(
          $"{what}: path '{reservation.Value}' overlaps '{existingPath.Value}' of {DescribeReservationOwner(existingPath)}");
    }
    else
    {
      var existing = overlay.ActiveReservations.FirstOrDefault(r =>
        r.Kind == reservation.Kind &&
        string.Equals(r.Value, reservation.Value, StringComparison.OrdinalIgnoreCase) &&
        !SameReservationOwner(r, owner, instanceKey));
      if (existing is not null)
        throw new ManifestException(
          $"{what}: {reservation.Kind} '{reservation.Value}' is already reserved on this host by {DescribeReservationOwner(existing)}");
    }

    var duplicate = overlay.Reservations.Any(r =>
      r.Kind == reservation.Kind &&
      string.Equals(r.Value, reservation.Value, StringComparison.OrdinalIgnoreCase) &&
      SameReservationOwner(r, owner, instanceKey) &&
      r.OperationId is null);
    if (!duplicate)
    {
      overlay.Reservations.Add(new RegistryReservation
      {
        OwnerInstallationId = owner,
        InstanceKey = instanceKey,
        Kind = reservation.Kind,
        Value = reservation.Value,
      });
    }
  }

  private static bool PathsOverlap(string left, string right)
  {
    var l = left.Replace('\\', '/').TrimEnd('/');
    var r = right.Replace('\\', '/').TrimEnd('/');
    return string.Equals(l, r, StringComparison.OrdinalIgnoreCase) ||
           l.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase) ||
           r.StartsWith(l + "/", StringComparison.OrdinalIgnoreCase);
  }

  private static (InstanceStatePlan Plan, ManifestInstance Manifest) AllocateInstance(
    Draft draft, string installationId, HostRegistryDocument overlay,
    PortPolicy portPolicy, bool checkHostPorts)
  {
    var role = draft.Role;
    var localName = draft.LocalName!;
    var key = $"{installationId}/{role}/{localName}";
    var slot = overlay.FirstFreeSlot();
    EnsureReservation(overlay, new RegistryReservation
    {
      OwnerInstallationId = installationId,
      InstanceKey = key,
      Kind = ReservationKinds.Slot,
      Value = slot,
    }, $"{key} slot");

    var tasks = draft.Tasks is { Count: > 0 }
      ? new HashSet<string>(draft.Tasks, StringComparer.Ordinal)
      : null;
    var services = ServiceCatalog.ServicesFor(role, localName, tasks: tasks);
    var suffix = ServiceCatalog.NodeSuffix(localName);
    string? serverId = null;
    string? roiId = null;
    List<string>? pair = null;
    string? mediaPair = null;
    if (role == "node")
    {
      serverId = "vms" + suffix;
      roiId = services.Any(s => s.Key == "roitrc") ? "roitrc" + suffix : null;
      var fsId = "vmsfs" + suffix;
      var onvifId = "vmsonvif" + suffix;
      var loggerId = "vmslogger" + suffix;
      var analyticsId = "vmsanalytics" + suffix;
      pair = [serverId, fsId, onvifId, loggerId, analyticsId];
      mediaPair = $"{serverId}:{fsId}:{onvifId}:{loggerId}:{roiId ?? ""}:{analyticsId}";
    }
    if (role == "node" && draft.MediaMtx is null)
      throw new ManifestException(
        $"node instance '{key}' must state mediaMtx: true or false in the manifest");
    var mediaMtx = role == "node" && draft.MediaMtx == true;

    var paths = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["root"] = $"instances/{slot}",
      ["data"] = $"instances/{slot}/data",
      ["storage"] = $"instances/{slot}/media_storage",
      ["exports"] = $"instances/{slot}/exports",
      ["logs"] = $"instances/{slot}/logs",
      ["secrets"] = $"instances/{slot}/secrets",
      ["components"] = $"instances/{slot}/dapr/components",
      ["resolver"] = $"instances/{slot}/dapr/nameresolution.db",
      ["config"] = $"instances/{slot}/config",
      ["staging"] = $"instances/{slot}/staging",
    };
    foreach (var (pathKey, path) in paths)
    {
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId,
        InstanceKey = key,
        Kind = ReservationKinds.Path,
        Value = path,
      }, $"{key} path {pathKey}");
    }

    var hasPlacement = services.Any(s => s.Placement);
    var requiredOffsets = new List<(int Offset, bool Udp)>();
    for (var i = 0; i < services.Count; i++)
    {
      requiredOffsets.Add((ResourcePlanner.AppOffset + i, false));
      requiredOffsets.Add((ResourcePlanner.DaprHttpOffset + i, false));
      requiredOffsets.Add((ResourcePlanner.DaprGrpcOffset + i, false));
      requiredOffsets.Add((ResourcePlanner.DaprInternalOffset + i, false));
      requiredOffsets.Add((ResourcePlanner.MetricsOffset + i, false));
    }
    if (services.Any(s => s.Key == "analytics-worker"))
      requiredOffsets.Add((ResourcePlanner.AnalyticsWorkerRtspOffset, false));
    if (role == "site") requiredOffsets.Add((ResourcePlanner.InstanceInfraOffset, false)); // keycloak
    // Reserved for both site and node contours: the loopback mTLS listener and the published
    // L4 forwarder in the contour netns. They stay unused while the link fixture is not rendered.
    requiredOffsets.Add((ResourcePlanner.LinkOffset, false));
    requiredOffsets.Add((ResourcePlanner.LinkForwardOffset, false));
    if (hasPlacement)
    {
      requiredOffsets.Add((ResourcePlanner.InstanceInfraOffset + 1, false)); // placement grpc
      requiredOffsets.Add((ResourcePlanner.PlacementHealthzOffset, false));
      requiredOffsets.Add((ResourcePlanner.PlacementMetricsOffset, false));
      requiredOffsets.Add((ResourcePlanner.PlacementRaftOffset, false));
    }
    if (role == "node" && mediaMtx)
    {
      requiredOffsets.Add((ResourcePlanner.InstanceInfraOffset + 2, false)); // rtsp
      requiredOffsets.Add((ResourcePlanner.InstanceInfraOffset + 3, false)); // webrtc
      requiredOffsets.Add((ResourcePlanner.InstanceInfraOffset + 4, false)); // api
      requiredOffsets.Add((ResourcePlanner.InstanceInfraOffset + 5, true)); // ice udp
      // MediaMTX requires the RTP port to be even and pairs RTCP as the next port; blocks start
      // even and are 256 wide, so even offsets +6/+7 always give an even/odd pair.
      requiredOffsets.Add((ResourcePlanner.InstanceInfraOffset + 6, true)); // rtp udp
      requiredOffsets.Add((ResourcePlanner.InstanceInfraOffset + 7, true)); // rtcp udp
    }

    var blockBase = FindFreeBlock(overlay, requiredOffsets, key, portPolicy, checkHostPorts);

    var ports = new SortedDictionary<string, int>(StringComparer.Ordinal);
    for (var i = 0; i < services.Count; i++)
    {
      var s = services[i];
      ports[$"{s.Key}.app"] = blockBase + ResourcePlanner.AppOffset + i;
      ports[$"{s.Key}.dapr-http"] = blockBase + ResourcePlanner.DaprHttpOffset + i;
      ports[$"{s.Key}.dapr-grpc"] = blockBase + ResourcePlanner.DaprGrpcOffset + i;
      ports[$"{s.Key}.dapr-internal"] = blockBase + ResourcePlanner.DaprInternalOffset + i;
      ports[$"{s.Key}.metrics"] = blockBase + ResourcePlanner.MetricsOffset + i;
    }
    if (services.Any(s => s.Key == "analytics-worker"))
      ports["analytics-worker.rtsp"] = blockBase + ResourcePlanner.AnalyticsWorkerRtspOffset;
    if (role == "site") ports["keycloak.http"] = blockBase + ResourcePlanner.InstanceInfraOffset;
    ports["vmssingleton.link"] = blockBase + ResourcePlanner.LinkOffset;
    ports["vmssingleton.link-forward"] = blockBase + ResourcePlanner.LinkForwardOffset;
    if (hasPlacement)
    {
      ports["placement.grpc"] = blockBase + ResourcePlanner.InstanceInfraOffset + 1;
      ports["placement.healthz"] = blockBase + ResourcePlanner.PlacementHealthzOffset;
      ports["placement.metrics"] = blockBase + ResourcePlanner.PlacementMetricsOffset;
      ports["placement.raft"] = blockBase + ResourcePlanner.PlacementRaftOffset;
    }
    if (role == "node" && mediaMtx)
    {
      ports["mediamtx.rtsp"] = blockBase + ResourcePlanner.InstanceInfraOffset + 2;
      ports["mediamtx.webrtc"] = blockBase + ResourcePlanner.InstanceInfraOffset + 3;
      ports["mediamtx.api"] = blockBase + ResourcePlanner.InstanceInfraOffset + 4;
      ports["mediamtx.ice-udp"] = blockBase + ResourcePlanner.InstanceInfraOffset + 5;
      ports["mediamtx.rtp-udp"] = blockBase + ResourcePlanner.InstanceInfraOffset + 6;
      ports["mediamtx.rtcp-udp"] = blockBase + ResourcePlanner.InstanceInfraOffset + 7;
    }
    foreach (var (portKey, port) in ports)
    {
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId,
        InstanceKey = key,
        Kind = ReservationKinds.Port,
        Value = port.ToString(),
      }, $"{key} port {portKey}");
    }

    var names = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["composeProject"] = $"tavms-{slot}",
      ["systemdPrefix"] = $"tavms-{slot}",
      ["windowsService"] = $"TaVmsHost-{slot}",
      ["controlPipe"] = $"TaVmsHost-{slot}.control",
      ["firewallGroup"] = $"TreeAlarm VMS {slot}",
      ["registryKey"] = $@"SOFTWARE\TreeAlarm\VMS\Instances\{slot}",
      ["osUser"] = $"tavms-{slot}",
      ["contour"] = slot,
    };
    ReserveNames(overlay, installationId, key, names);

    var databases = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var roles = new SortedDictionary<string, string>(StringComparer.Ordinal);
    // A Node keeps its own local ta_cfg database (47d): the applied Site slice lives there, in
    // its own database, role and contour, separate from the Site's ta_cfg on the same host.
    var dbKeys = role == "site"
      ? new[] { "cfg", "map", "analytics", "state", "keycloak" }
      : new[] { "fs", "state", "analytics", "cfg", "reactions" };
    var dbBases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["cfg"] = "ta_cfg", ["map"] = "ta_map", ["analytics"] = "ta_analytics",
      ["state"] = "ta_state", ["keycloak"] = "ta_keycloak", ["fs"] = "ta_fs",
      ["reactions"] = "ta_reactions",
    };
    foreach (var dbKey in dbKeys)
    {
      var dbName = $"{dbBases[dbKey]}_{slot}";
      var roleName = $"tavms_{slot}_{dbKey}";
      databases[dbKey] = dbName;
      roles[dbKey] = roleName;
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId, InstanceKey = key,
        Kind = ReservationKinds.Database, Value = dbName,
      }, $"{key} database {dbKey}");
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId, InstanceKey = key,
        Kind = ReservationKinds.DatabaseRole, Value = roleName,
      }, $"{key} database role {dbKey}");
    }

    var broker = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["vhost"] = $"tavms-{slot}",
      ["user"] = $"tavms_{slot}",
    };
    EnsureReservation(overlay, new RegistryReservation
    {
      OwnerInstallationId = installationId, InstanceKey = key,
      Kind = ReservationKinds.Vhost, Value = broker["vhost"],
    }, $"{key} broker vhost");
    EnsureReservation(overlay, new RegistryReservation
    {
      OwnerInstallationId = installationId, InstanceKey = key,
      Kind = ReservationKinds.BrokerUser, Value = broker["user"],
    }, $"{key} broker user");

    var keycloak = new SortedDictionary<string, string>(StringComparer.Ordinal);
    if (role == "site")
    {
      keycloak["realm"] = $"tavms-{slot}";
      keycloak["client"] = $"web-{slot}";
      keycloak["adminUsername"] = "admin";
      keycloak["issuerPath"] = $"realms/tavms-{slot}";
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId, InstanceKey = key,
        Kind = ReservationKinds.KeycloakRealm, Value = keycloak["realm"],
      }, $"{key} keycloak realm");
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId, InstanceKey = key,
        Kind = ReservationKinds.KeycloakClient, Value = keycloak["client"],
      }, $"{key} keycloak client");
    }

    var appIds = new SortedDictionary<string, string>(StringComparer.Ordinal);
    foreach (var s in services) appIds[s.Key] = s.AppId;

    var env = BuildEnv(role, installationId, key, slot, paths, databases, roles, broker, keycloak,
      ports, mediaMtx, mediaPair);
    var secretRefs = BuildSecretRefs(role, slot, databases, mediaMtx, services);
    var mounts = BuildMounts(services, paths, slot);
    foreach (var value in secretRefs.Values)
    {
      // Secret paths live under the instance's secrets directory and are reserved with it; the
      // file itself is created only by apply.
    }

    var plan = new InstanceStatePlan
    {
      Key = key,
      InstallationId = installationId,
      Role = role,
      LocalName = localName,
      Slot = slot,
      Contour = slot,
      Legacy = false,
      ServerId = serverId,
      RoiId = roiId,
      Pair = pair,
      MediaServerPair = mediaPair,
      MediaMtx = mediaMtx,
      Ports = ports,
      Paths = paths,
      Names = names,
      Databases = databases,
      DatabaseRoles = roles,
      Broker = broker,
      Keycloak = keycloak,
      AppIds = appIds,
      Env = env,
      SecretRefs = secretRefs,
      Services = services,
      Mounts = mounts,
    };

    var manifest = new ManifestInstance
    {
      Role = role,
      LocalName = localName,
      MediaMtx = mediaMtx,
      Tasks = draft.Tasks is { Count: > 0 } ? [.. draft.Tasks] : null,
      Slot = slot,
      ServerId = serverId,
      RoiId = roiId,
      Pair = pair,
      Legacy = null,
      Resources = ToResources(plan),
      SecretRefs = new Dictionary<string, string>(secretRefs, StringComparer.Ordinal),
    };
    return (plan, manifest);
  }

  private static int FindFreeBlock(
    HostRegistryDocument overlay, IReadOnlyList<(int Offset, bool Udp)> offsets, string owner,
    PortPolicy portPolicy, bool checkHostPorts)
  {
    foreach (var (basePort, _) in PortBlocks())
    {
      var conflict = false;
      foreach (var (offset, udp) in offsets)
      {
        var port = basePort + offset;
        if (overlay.PortTaken(port) || portPolicy.IsExcluded(port, udp) ||
            (checkHostPorts && !PortPolicy.IsBindFree(port, udp)))
        {
          conflict = true;
          break;
        }
      }
      if (!conflict) return basePort;
    }
    throw new ManifestException(
      $"{owner}: no free port block of {ResourcePlanner.PortBlockSize} in " +
      $"{ResourcePlanner.PortRangeStart}..{ResourcePlanner.PortRangeEndExclusive - 1} " +
      "outside the dynamic and reserved ranges");
  }

  private static IEnumerable<(int BasePort, int End)> PortBlocks()
  {
    for (var basePort = ResourcePlanner.PortRangeStart;
         basePort + ResourcePlanner.PortBlockSize <= ResourcePlanner.PortRangeEndExclusive;
         basePort += ResourcePlanner.PortBlockSize)
      yield return (basePort, basePort + ResourcePlanner.PortBlockSize);
  }

  private static void ReserveNames(
    HostRegistryDocument overlay, string installationId, string instanceKey,
    IEnumerable<KeyValuePair<string, string>> names)
  {
    foreach (var (nameKey, value) in names)
    {
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId,
        InstanceKey = instanceKey,
        Kind = $"{ReservationKinds.Name}:{nameKey}",
        Value = value,
      }, $"{instanceKey} {nameKey}");
    }
  }

  private static SortedDictionary<string, string> BuildEnv(
    string role, string installationId, string key, string slot,
    SortedDictionary<string, string> paths, SortedDictionary<string, string> databases,
    SortedDictionary<string, string> roles, SortedDictionary<string, string> broker,
    SortedDictionary<string, string> keycloak, SortedDictionary<string, int> ports,
    bool mediaMtx, string? mediaPair)
  {
    var env = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["TAVMS_INSTALLATION_ID"] = installationId,
      ["TAVMS_INSTANCE_KEY"] = key,
      ["TAVMS_ROLE"] = role,
      ["TAVMS_SLOT"] = slot,
      ["TAVMS_CONTOUR"] = slot,
      ["TAVMS_INSTANCE_ROOT"] = paths["root"],
      ["TAVMS_DATA_DIR"] = paths["data"],
      ["VMS_LOG_PATH"] = paths["logs"],
      ["VMS_STORAGE_BASE_PATH"] = paths["storage"],
      ["VMS_EXPORT_BASE_PATH"] = paths["exports"],
      ["TAVMS_SECRETS_DIR"] = paths["secrets"],
      ["TAVMS_DAPR_COMPONENTS"] = paths["components"],
      ["TAVMS_DAPR_RESOLVER"] = paths["resolver"],
      ["TAVMS_MEDIAMTX"] = mediaMtx ? "1" : "0",
      ["DAPR_STATE_STORE_NAME"] = "statestore",
      ["PUBSUB_NAME"] = "orderpubsub",
      ["RABBITMQ_VHOST"] = broker["vhost"],
      ["RABBITMQ_USER"] = broker["user"],
    };
    foreach (var (dbKey, dbName) in databases)
    {
      var upper = dbKey.ToUpperInvariant();
      env[$"POSTGRES_{upper}_DB"] = dbName;
      env[$"POSTGRES_{upper}_USER"] = roles[dbKey];
    }
    if (role == "node" && mediaPair is not null)
      env["MEDIA_SERVER_PAIRS"] = mediaPair;
    if (role == "site")
    {
      env["KEYCLOAK_REALM_NAME"] = keycloak["realm"];
      env["KEYCLOAK_CLIENT_ID"] = keycloak["client"];
      env["KEYCLOAK_PORT"] = ports["keycloak.http"].ToString();
    }
    return env;
  }

  private static SortedDictionary<string, string> BuildSecretRefs(
    string role, string slot, SortedDictionary<string, string> databases, bool mediaMtx,
    IReadOnlyList<PlannedService> services)
  {
    var refs = new SortedDictionary<string, string>(StringComparer.Ordinal);
    foreach (var dbKey in databases.Keys)
      refs[$"POSTGRES_{dbKey.ToUpperInvariant()}_PASSWORD"] = $"instances/{slot}/secrets/db-{dbKey}.password";
    refs["RABBITMQ_DEFAULT_PASS"] = $"instances/{slot}/secrets/rabbitmq.password";
    if (role == "site")
    {
      // Keycloak's own master-realm bootstrap administrator, used by the web for user management.
      refs["KEYCLOAK_ADMIN_PASSWORD"] = $"instances/{slot}/secrets/keycloak-admin.password";
      // The application realm's initial administrator user (imported from the realm template):
      // generated separately instead of copying the template's known password, and distinct from
      // the master realm above.
      refs["KEYCLOAK_REALM_ADMIN_PASSWORD"] = $"instances/{slot}/secrets/keycloak-realm-admin.password";
      refs["VMS_WHEP_SESSION_KEY"] = $"instances/{slot}/secrets/whep-session.key";
    }
    // The recovery key that encrypts this instance's backup bundles (Site or Node); kept
    // separately from the service secrets and never stored inside a bundle.
    refs["BACKUP_RECOVERY_KEY"] = $"instances/{slot}/secrets/backup-recovery.key";
    if (mediaMtx)
    {
      refs["VMS_MEDIAMTX_PUBLISH_PASS"] = $"instances/{slot}/secrets/mediamtx-publish.password";
      refs["VMS_MEDIAMTX_READ_PASS"] = $"instances/{slot}/secrets/mediamtx-read.password";
    }
    foreach (var service in services)
    {
      var id = service.Key.ToUpperInvariant().Replace('-', '_');
      refs[$"DAPR_API_TOKEN_{id}"] = $"instances/{slot}/secrets/dapr/{service.Key}.api-token";
      refs[$"APP_API_TOKEN_{id}"] = $"instances/{slot}/secrets/dapr/{service.Key}.app-token";
    }
    return refs;
  }

  private static List<MountSpec> BuildMounts(
    IReadOnlyList<PlannedService> services, SortedDictionary<string, string> paths, string slot)
  {
    var mounts = new List<MountSpec>();
    foreach (var service in services)
    {
      mounts.Add(new MountSpec
      {
        Service = service.Key, Source = paths["logs"], Target = "/var/lib/ta-vms/logs", Mode = "rw",
      });
      mounts.Add(new MountSpec
      {
        Service = service.Key, Source = $"{paths["config"]}/{service.Key}.env",
        Target = "/run/secrets/env", Mode = "ro",
      });
      if (service.NeedsData)
        mounts.Add(new MountSpec
        {
          Service = service.Key, Source = paths["data"], Target = "/var/lib/ta-vms/data", Mode = "rw",
        });
      if (service.NeedsStorage)
        mounts.Add(new MountSpec
        {
          Service = service.Key, Source = paths["storage"], Target = "/var/lib/ta-vms/media_storage", Mode = "rw",
        });
      if (service.NeedsExports)
        mounts.Add(new MountSpec
        {
          Service = service.Key, Source = paths["exports"], Target = "/var/lib/ta-vms/exports", Mode = "rw",
        });

      var sidecar = $"{service.Key}.dapr";
      mounts.Add(new MountSpec
      {
        Service = sidecar, Source = paths["components"], Target = "/dapr/components", Mode = "ro",
      });
      mounts.Add(new MountSpec
      {
        Service = sidecar, Source = $"instances/{slot}/dapr", Target = "/dapr/state", Mode = "rw",
      });
      mounts.Add(new MountSpec
      {
        Service = sidecar, Source = $"instances/{slot}/secrets/dapr/{service.Key}.api-token",
        Target = "/run/secrets/dapr-api-token", Mode = "ro",
      });
    }
    return mounts
      .OrderBy(m => m.Service, StringComparer.Ordinal)
      .ThenBy(m => m.Source, StringComparer.Ordinal)
      .ToList();
  }

  private static InstanceResources ToResources(InstanceStatePlan plan) => new()
  {
    Contour = plan.Contour,
    Ports = new Dictionary<string, int>(plan.Ports, StringComparer.Ordinal),
    Paths = new Dictionary<string, string>(plan.Paths, StringComparer.Ordinal),
    Names = new Dictionary<string, string>(plan.Names, StringComparer.Ordinal),
    Databases = new Dictionary<string, string>(plan.Databases, StringComparer.Ordinal),
    DatabaseRoles = new Dictionary<string, string>(plan.DatabaseRoles, StringComparer.Ordinal),
    Broker = new Dictionary<string, string>(plan.Broker, StringComparer.Ordinal),
    Keycloak = new Dictionary<string, string>(plan.Keycloak, StringComparer.Ordinal),
    AppIds = new Dictionary<string, string>(plan.AppIds, StringComparer.Ordinal),
    Env = new Dictionary<string, string>(plan.Env, StringComparer.Ordinal),
    Mounts = plan.Mounts,
    SecretRefs = new Dictionary<string, string>(plan.SecretRefs, StringComparer.Ordinal),
  };

  private static (InstanceStatePlan Plan, ManifestInstance Manifest) RehydrateInstance(
    Draft draft, string installationId, bool existingInstallation, HostRegistryDocument overlay,
    PortPolicy portPolicy, bool checkHostPorts, string? installationRoot, bool legacyImport = false)
  {
    var source = draft.Source;
    var resources = source.Resources
      ?? throw new ManifestException($"instance '{draft.Role}/{draft.LocalName}' has no stored resources");
    var localName = draft.LocalName!;
    var key = $"{installationId}/{draft.Role}/{localName}";
    // A legacy import is one pre-47a host tree shared by its site and node entries; its original
    // paths, names and shared database role belong to that single host-wide contour.
    var reservationKey = source.Legacy == true ? $"{installationId}/legacy" : key;
    var slot = source.Slot;
    if (string.IsNullOrEmpty(slot))
    {
      slot = overlay.FirstFreeSlot();
    }
    else if (!System.Text.RegularExpressions.Regex.IsMatch(slot, @"^ta[1-9][0-9]*$"))
    {
      throw new ManifestException($"instance '{key}' has an invalid stored slot '{slot}'");
    }
    EnsureReservation(overlay, new RegistryReservation
    {
      OwnerInstallationId = installationId, InstanceKey = reservationKey,
      Kind = ReservationKinds.Slot, Value = slot,
    }, $"{key} slot");

    var ports = CopySorted(resources.Ports);
    var paths = CopySorted(resources.Paths);
    var names = CopySorted(resources.Names);
    EnsureDistinctPorts(ports, $"{key} stored ports");
    EnsureNonEmptyValues(paths, $"{key} stored paths");
    EnsureNonEmptyValues(names, $"{key} stored names");
    var instanceRoot = paths.TryGetValue("root", out var storedRoot) ? storedRoot : null;
    foreach (var (k, v) in ports)
    {
      var udp = IsUdpPortKey(k);
      // A legacy import is a secret-free dry run of the old layout, never a live start (47i
      // converts it): old Linux trees kept e.g. vms gRPC on 50051 inside the ephemeral range,
      // which the new host policy excludes. Preserve the saved port so the import stays faithful.
      if (!(legacyImport && source.Legacy == true) && portPolicy.IsExcluded(v, udp))
        throw new ManifestException(
          $"{key} port {k}: saved port {v} is excluded by this host's {ProtocolName(udp)} port policy");
      if (checkHostPorts && !(legacyImport && source.Legacy == true))
      {
        var probeRoot = AbsoluteUnder(installationRoot, instanceRoot);
        var check = HostPortProbe.Check(v, udp, installationId, key, probeRoot);
        if (check.State != HostPortState.Free && check.State != HostPortState.OwnProcess)
          throw new ManifestException(
            $"{key} port {k}: saved {ProtocolName(udp)} port {v} is in use and cannot be shown to belong " +
            $"to this installation ({check.Detail ?? "foreign process"}); refusing to change saved names");
      }
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId, InstanceKey = reservationKey,
        Kind = ReservationKinds.Port, Value = v.ToString(),
      }, $"{key} port {k}");
    }
    foreach (var (k, v) in paths)
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId, InstanceKey = reservationKey,
        Kind = ReservationKinds.Path, Value = v,
      }, $"{key} path {k}");
    ReserveNames(overlay, installationId, reservationKey, names);

    var databases = CopySorted(resources.Databases);
    var roles = CopySorted(resources.DatabaseRoles);
    EnsureDistinctStringValues(databases, $"{key} stored databases");
    EnsureNonEmptyValues(roles, $"{key} stored database roles");
    foreach (var v in databases.Values)
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId, InstanceKey = reservationKey,
        Kind = ReservationKinds.Database, Value = v,
      }, $"{key} database");
    foreach (var v in roles.Values)
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId, InstanceKey = reservationKey,
        Kind = ReservationKinds.DatabaseRole, Value = v,
      }, $"{key} database role");
    var broker = CopySorted(resources.Broker);
    EnsureNonEmptyValues(broker, $"{key} stored broker");
    if (broker.TryGetValue("vhost", out var vhost) && !string.IsNullOrEmpty(vhost))
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId, InstanceKey = reservationKey,
        Kind = ReservationKinds.Vhost, Value = vhost,
      }, $"{key} broker vhost");
    if (broker.TryGetValue("user", out var brokerUser) && !string.IsNullOrEmpty(brokerUser))
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId, InstanceKey = reservationKey,
        Kind = ReservationKinds.BrokerUser, Value = brokerUser,
      }, $"{key} broker user");
    var keycloak = CopySorted(resources.Keycloak);
    EnsureNonEmptyValues(keycloak, $"{key} stored keycloak");
    if (keycloak.TryGetValue("realm", out var realm) && !string.IsNullOrEmpty(realm))
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId, InstanceKey = reservationKey,
        Kind = ReservationKinds.KeycloakRealm, Value = realm,
      }, $"{key} keycloak realm");
    if (keycloak.TryGetValue("client", out var client) && !string.IsNullOrEmpty(client))
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId, InstanceKey = reservationKey,
        Kind = ReservationKinds.KeycloakClient, Value = client,
      }, $"{key} keycloak client");

    var enabledTasks = source.Tasks is { Count: > 0 }
      ? new HashSet<string>(source.Tasks, StringComparer.Ordinal)
      : null;
    var catalog = ServiceCatalog.ForRole(draft.Role, includeLegacy: true);
    var appIds = CopySorted(resources.AppIds);
    if (appIds.Count == 0)
    {
      var defaults = ServiceCatalog.ForRole(draft.Role,
        includeLegacy: source.Legacy == true, tasks: enabledTasks);
      foreach (var s in defaults) appIds[s.Key] = ServiceCatalog.ResolveAppId(s, localName);
    }
    List<ServiceDefinition> storedServices;
    if (source.Legacy == true)
    {
      storedServices = catalog.Where(s => appIds.ContainsKey(s.Key)).ToList();
    }
    else
    {
      storedServices = catalog
        .Where(s => !s.LegacyOnly && (s.Task is null || enabledTasks?.Contains(s.Task) == true))
        .ToList();
      foreach (var service in storedServices)
      {
        if (!appIds.ContainsKey(service.Key))
          throw new ManifestException(
            $"instance '{key}' enables task '{service.Task ?? service.Key}' but has no stored app id for '{service.Key}'");
      }
      var expectedKeys = storedServices.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
      foreach (var service in catalog.Where(s => s.Task is not null))
      {
        if (appIds.ContainsKey(service.Key) && !expectedKeys.Contains(service.Key))
          throw new ManifestException(
            $"instance '{key}' has a stored app id for '{service.Key}' without task '{service.Task}'");
      }
      if (storedServices.Any(s => s.Key == "analytics-worker") &&
          !ports.ContainsKey("analytics-worker.rtsp"))
        throw new ManifestException(
          $"instance '{key}' enables the analytics worker but has no stored 'analytics-worker.rtsp' port");
      if (storedServices.Any(s => s.Key == "roitrc") != (source.RoiId is not null))
        throw new ManifestException(
          $"instance '{key}' has a stored roiId that does not match its roi task");
    }
    var planServices = storedServices
      .Select(s => new PlannedService
      {
        Key = s.Key,
        AppId = appIds[s.Key],
        Protocol = s.Protocol,
        Placement = s.Placement,
        NeedsData = s.NeedsData,
        NeedsStorage = s.NeedsStorage,
        NeedsExports = s.NeedsExports,
      }).ToList();

    var serverId = source.ServerId;
    var roiId = source.RoiId;
    List<string>? pair = source.Pair;
    var mediaPair = draft.Role == "node" && pair is { Count: 5 }
      ? $"{pair[0]}:{pair[1]}:{pair[2]}:{pair[3]}:{roiId ?? ""}:{pair[4]}"
      : null;
    if (draft.Role == "node" && (serverId is null || pair is null))
      throw new ManifestException($"node instance '{key}' has no stored serverId/pair");

    var mediaMtx = source.MediaMtx ?? (ports.Keys.Any(k => k.StartsWith("mediamtx.", StringComparison.Ordinal)));
    var plan = new InstanceStatePlan
    {
      Key = key,
      InstallationId = installationId,
      Role = draft.Role,
      LocalName = localName,
      Slot = slot,
      Contour = resources.Contour ?? slot,
      Legacy = source.Legacy == true,
      ServerId = serverId,
      RoiId = roiId,
      Pair = pair,
      MediaServerPair = mediaPair,
      MediaMtx = mediaMtx,
      Ports = ports,
      Paths = paths,
      Names = names,
      Databases = databases,
      DatabaseRoles = roles,
      Broker = broker,
      Keycloak = keycloak,
      AppIds = appIds,
      Env = CopySorted(resources.Env),
      SecretRefs = CopySorted(resources.SecretRefs),
      Services = planServices,
      Mounts = resources.Mounts is { Count: > 0 }
        ? resources.Mounts.OrderBy(m => m.Service, StringComparer.Ordinal)
          .ThenBy(m => m.Source, StringComparer.Ordinal).ToList()
        : BuildMounts(planServices, paths, slot),
    };
    var manifest = new ManifestInstance
    {
      Role = draft.Role,
      LocalName = localName,
      MediaMtx = mediaMtx,
      Tasks = source.Tasks is { Count: > 0 } ? [.. source.Tasks] : null,
      Slot = slot,
      ServerId = serverId,
      RoiId = roiId,
      Pair = pair,
      Legacy = source.Legacy == true ? true : null,
      Resources = ToResources(plan),
      SecretRefs = new Dictionary<string, string>(plan.SecretRefs, StringComparer.Ordinal),
    };
    return (plan, manifest);
  }

  private static SortedDictionary<string, string> CopySorted(Dictionary<string, string>? source)
  {
    var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
    if (source is null) return result;
    foreach (var (k, v) in source) result[k] = v;
    return result;
  }

  private static SortedDictionary<string, int> CopySorted(Dictionary<string, int>? source)
  {
    var result = new SortedDictionary<string, int>(StringComparer.Ordinal);
    if (source is null) return result;
    foreach (var (k, v) in source) result[k] = v;
    return result;
  }

  private static bool IsUdpPortKey(string key) =>
    key.EndsWith("-udp", StringComparison.OrdinalIgnoreCase);

  private static string ProtocolName(bool udp) => udp ? "UDP" : "TCP";

  private static string? AbsoluteUnder(string? installationRoot, string? relative) =>
    string.IsNullOrEmpty(installationRoot) || string.IsNullOrEmpty(relative)
      ? null
      : Path.GetFullPath(Path.Combine(installationRoot,
        relative.Replace('/', Path.DirectorySeparatorChar)));

  private static void EnsureDistinctPorts(
    IReadOnlyDictionary<string, int> ports, string what)
  {
    var seen = new Dictionary<int, string>();
    foreach (var (key, port) in ports)
    {
      if (port is <= 0 or > 65535)
        throw new ManifestException($"{what}: '{key}' is not a valid port number ({port})");
      if (seen.TryGetValue(port, out var other))
        throw new ManifestException(
          $"{what}: port {port} is assigned to both '{other}' and '{key}'");
      seen[port] = key;
    }
  }

  private static void EnsureNonEmptyValues(
    IReadOnlyDictionary<string, string> values, string what)
  {
    foreach (var (key, value) in values)
    {
      if (string.IsNullOrWhiteSpace(value))
        throw new ManifestException($"{what}: '{key}' is empty");
    }
  }

  private static void EnsureDistinctStringValues(
    IReadOnlyDictionary<string, string> values, string what)
  {
    var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var (key, value) in values)
    {
      if (string.IsNullOrWhiteSpace(value))
        throw new ManifestException($"{what}: '{key}' is empty");
      if (seen.TryGetValue(value, out var other))
        throw new ManifestException(
          $"{what}: '{key}' repeats value '{value}' of '{other}'");
      seen[value] = key;
    }
  }

  private static void AllocateInstallationResources(
    InstallationPlan plan, string installationId, HostRegistryDocument overlay,
    PlannerOptions options, PortPolicy portPolicy)
  {
    var offsets = new[]
    {
      (ResourcePlanner.InfrastructurePostgres, false),
      (ResourcePlanner.InfrastructureRabbitMq, false),
      (ResourcePlanner.InfrastructureRabbitMqManagement, false),
      (ResourcePlanner.InfrastructureErlangDistribution, false),
      (ResourcePlanner.InfrastructureEpmd, false),
    };
    var basePort = FindFreeBlock(overlay, offsets, $"installation '{installationId}' infrastructure",
      portPolicy, options.CheckHostPorts);
    var ports = new SortedDictionary<string, int>(StringComparer.Ordinal)
    {
      ["postgres"] = basePort + ResourcePlanner.InfrastructurePostgres,
      ["rabbitmq"] = basePort + ResourcePlanner.InfrastructureRabbitMq,
      ["rabbitmq-management"] = basePort + ResourcePlanner.InfrastructureRabbitMqManagement,
      ["erlang-distribution"] = basePort + ResourcePlanner.InfrastructureErlangDistribution,
      ["epmd"] = basePort + ResourcePlanner.InfrastructureEpmd,
    };
    foreach (var (key, port) in ports)
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId,
        Kind = ReservationKinds.Port,
        Value = port.ToString(),
      }, $"installation '{installationId}' port {key}");

    var infraRoot = $"installations/{installationId}/infrastructure";
    var paths = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["root"] = infraRoot,
      ["postgres"] = $"{infraRoot}/postgres",
      ["rabbitmq"] = $"{infraRoot}/rabbitmq",
      ["secrets"] = $"{infraRoot}/secrets",
      ["logs"] = $"{infraRoot}/logs",
    };
    foreach (var path in paths.Values)
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId,
        Kind = ReservationKinds.Path,
        Value = path,
      }, $"installation '{installationId}' path");

    var names = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["postgresService"] = $"TaVms.Postgres-{installationId}",
      ["rabbitmqService"] = $"TaVms.RabbitMQ-{installationId}",
      ["rabbitNodename"] = $"tavms-{installationId}@localhost",
      ["postgresOsUser"] = $"tavms-pg-{installationId}",
      ["rabbitmqOsUser"] = $"tavms-rmq-{installationId}",
    };
    foreach (var (key, value) in names)
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId,
        Kind = $"{ReservationKinds.Name}:{key}",
        Value = value,
      }, $"installation '{installationId}' {key}");

    plan.Resources.Ports = ports;
    plan.Resources.Paths = paths;
    plan.Resources.Names = names;
  }

  private static void RehydrateInstallationResources(
    InstallationPlan plan, string installationId, InstallationResources stored,
    HostRegistryDocument overlay, PortPolicy portPolicy, bool checkHostPorts, string? installationRoot)
  {
    var ports = CopySorted(stored.Ports);
    EnsureDistinctPorts(ports, $"installation '{installationId}' stored ports");
    var paths = CopySorted(stored.Paths);
    var probeRoot = paths.TryGetValue("root", out var storedRoot)
      ? AbsoluteUnder(installationRoot, storedRoot)
      : null;
    foreach (var (key, port) in ports)
    {
      var udp = IsUdpPortKey(key);
      if (portPolicy.IsExcluded(port, udp))
        throw new ManifestException(
          $"installation '{installationId}' port {key}: saved port {port} is excluded by this host's " +
          $"{ProtocolName(udp)} port policy");
      if (checkHostPorts)
      {
        var check = HostPortProbe.Check(port, udp, installationId, null, probeRoot);
        if (check.State != HostPortState.Free && check.State != HostPortState.OwnProcess)
          throw new ManifestException(
            $"installation '{installationId}' port {key}: saved {ProtocolName(udp)} port {port} is in use " +
            $"and cannot be shown to belong to this installation ({check.Detail ?? "foreign process"}); " +
            "refusing to change saved names");
      }
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId,
        Kind = ReservationKinds.Port,
        Value = port.ToString(),
      }, $"installation '{installationId}' port {key}");
    }
    EnsureNonEmptyValues(paths, $"installation '{installationId}' stored paths");
    foreach (var path in paths.Values)
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId,
        Kind = ReservationKinds.Path,
        Value = path,
      }, $"installation '{installationId}' path");
    var names = CopySorted(stored.Names);
    EnsureNonEmptyValues(names, $"installation '{installationId}' stored names");
    foreach (var (key, value) in names)
      EnsureReservation(overlay, new RegistryReservation
      {
        OwnerInstallationId = installationId,
        Kind = $"{ReservationKinds.Name}:{key}",
        Value = value,
      }, $"installation '{installationId}' {key}");
    plan.Resources.Ports = ports;
    plan.Resources.Paths = paths;
    plan.Resources.Names = names;
  }
}
