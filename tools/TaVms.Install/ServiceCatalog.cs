namespace TaVms.Install;

/// <summary>One service of a profile, as far as placement and dry-run need it. Images, executables
/// and dependency edges stay in the platform launch files until the platform renderers use them.</summary>
internal sealed record ServiceDefinition(
  string Key,
  string Role,
  string AppIdKind,
  string Protocol,
  bool Placement = false,
  bool NeedsData = true,
  bool NeedsStorage = false,
  bool NeedsExports = false,
  bool LegacyOnly = false,
  string? Task = null);

internal static class ServiceCatalog
{
  public const int PortBlockSize = ResourcePlanner.PortBlockSize;

  // The Site is the store's authority: configuration and its registry, the map, utilities, the
  // singletons and login. It never runs a video node's processes (vms, vmsfs, ONVIF, roitrc,
  // analytics workers or that node's MediaMTX). VmsLogger is per instance: a Site's logger reads
  // only the Site's own logs, and each node's logger its own.
  private static readonly ServiceDefinition[] SiteServices =
  [
    new("vmscfg", "site", "fixed:vmscfg", "grpc"),
    new("vmsmap", "site", "fixed:vmsmap", "grpc", NeedsData: true),
    new("vmsutils", "site", "fixed:vmsutils", "grpc", NeedsData: false),
    new("vmssingleton", "site", "fixed:vmssingleton", "grpc"),
    new("vmsptztrackingsingleton", "site", "fixed:vmsptztrackingsingleton", "grpc"),
    new("vmslogger", "site", "fixed:vmslogger", "grpc"),
    new("web-vms", "site", "fixed:web-vms", "http", NeedsExports: true),
    // The pre-47a integration adapter was a fixed process of a single-machine install; a new Site
    // runs integrations as instances and a node-side process, so it is kept only for legacy import.
    new("vmsbacnet", "site", "fixed:vmsbacnet", "http", NeedsData: false, LegacyOnly: true),
  ];

  private static readonly ServiceDefinition[] NodeServices =
  [
    new("vms", "node", "pair:server", "grpc", NeedsStorage: true, NeedsExports: true),
    new("vmsfs", "node", "pair:fs", "grpc", NeedsStorage: true, NeedsExports: true),
    new("vmsonvif", "node", "pair:onvif", "grpc", Placement: true),
    new("vmsonvif-actors", "node", "suffix:vmsonvif-actors", "http", Placement: true),
    new("vmslogger", "node", "pair:logger", "grpc"),
    new("vmsanalytics", "node", "pair:analytics", "grpc", NeedsStorage: true),
    // ROI transcoding and the video_a worker run only when the node has been assigned work for
    // them (the manifest task switch is the 47f fixture): a node with no tasks runs neither their
    // processes nor their sidecars, and names no target for them in MEDIA_SERVER_PAIRS.
    new("roitrc", "node", "suffix:roitrc", "grpc", NeedsData: false, NeedsStorage: true,
      Task: ManifestValidation.TaskRoi),
    new("analytics-worker", "node", "suffix:analytics-worker", "grpc",
      NeedsData: false, Task: ManifestValidation.TaskAnalytics),
    // Each contour has its own singleton: on a Node it hosts the NodeLink module and, from 47e,
    // the local timers; on a Site the SiteLink module and the store-wide coordination.
    new("vmssingleton", "node", "fixed:vmssingleton", "grpc"),
    // A Node's local VmsCfg (plan 47d): the same binary over its own ta_cfg_<slot> database and
    // contour, serving the applied Site slice to the node's services. Appended after the paired
    // services so their planned ports keep their existing offsets.
    // The Node's VmsCfg verifies storage roots against the local base before applying a slice
    // (plan 47d §2), so it must see the node storage volume too.
    new("vmscfg", "node", "fixed:vmscfg", "grpc", NeedsStorage: true),
    // Pre-47a joined nodes ran their own web under the node suffix; kept only when importing
    // that layout, never part of a new Node profile (47b).
    new("web-vms", "node", "suffix:web-vms", "http", NeedsExports: true, LegacyOnly: true),
  ];

  public static IReadOnlyList<ServiceDefinition> ForRole(
    string role, bool includeLegacy = false, IReadOnlySet<string>? tasks = null) => role switch
  {
    "site" => includeLegacy ? SiteServices : SiteServices.Where(s => !s.LegacyOnly).ToList(),
    "node" => includeLegacy
      ? NodeServices
      : NodeServices.Where(s => !s.LegacyOnly && (s.Task is null || tasks?.Contains(s.Task) == true)).ToList(),
    _ => throw new ManifestException($"unknown role '{role}'"),
  };

  /// <summary>The optional worker/ROI processes are Linux contour processes (compose and native
  /// systemd): Windows has no build and a Kubernetes pod cannot share the contour loopback they
  /// listen on. Checked before a renderer produces process files.</summary>
  public static void CheckPlatformSupport(InstallationPlan plan, string platform)
  {
    if (platform is "compose" or "systemd") return;
    foreach (var instance in plan.Instances)
    {
      foreach (var service in instance.Services)
      {
        if (service.Key is "roitrc" or "analytics-worker")
          throw new ManifestException(
            $"instance '{instance.Key}': service '{service.Key}' is not supported on platform '{platform}' " +
            "(enabled by its node task; supported on compose and systemd)");
      }
    }
  }

  /// <summary>The declaration check before any apply/render side effect: a task that the target
  /// platform cannot run is refused while nothing has been written yet.</summary>
  public static void CheckPlatformSupport(ManifestDocument manifest, string platform)
  {
    if (platform is "compose" or "systemd") return;
    foreach (var instance in manifest.Instances ?? [])
    {
      foreach (var task in instance.Tasks ?? [])
      {
        var key = task == ManifestValidation.TaskAnalytics ? "analytics-worker" : "roitrc";
        throw new ManifestException(
          $"instance '{instance.Role}/{instance.LocalName}': service '{key}' is not supported on platform '{platform}' " +
          "(enabled by its node task; supported on compose and systemd)");
      }
    }
  }

  public static string NodeSuffix(string localName) => localName == "main" ? "" : "-" + localName;

  public static string ResolveAppId(ServiceDefinition service, string localName)
  {
    if (service.AppIdKind.StartsWith("fixed:", StringComparison.Ordinal))
      return service.AppIdKind["fixed:".Length..];
    var suffix = NodeSuffix(localName);
    if (service.AppIdKind.StartsWith("suffix:", StringComparison.Ordinal))
      return service.AppIdKind["suffix:".Length..] + suffix;
    // pair:server/fs/onvif/logger/analytics share the same suffix rule as NodePackage.Pair.
    var prefix = service.AppIdKind["pair:".Length..] switch
    {
      "server" => "vms",
      "fs" => "vmsfs",
      "onvif" => "vmsonvif",
      "logger" => "vmslogger",
      "analytics" => "vmsanalytics",
      var other => throw new InvalidOperationException($"unknown pair kind {other}"),
    };
    return prefix + suffix;
  }

  public static List<PlannedService> ServicesFor(
    string role, string localName, bool includeLegacy = false, IReadOnlySet<string>? tasks = null) =>
    ForRole(role, includeLegacy, tasks)
      .Select(s => new PlannedService
      {
        Key = s.Key,
        AppId = ResolveAppId(s, localName),
        Protocol = s.Protocol,
        Placement = s.Placement,
        NeedsData = s.NeedsData,
        NeedsStorage = s.NeedsStorage,
        NeedsExports = s.NeedsExports,
      })
      .ToList();
}

internal static class ResourcePlanner
{
  public const int PortBlockSize = 256;
  public const int PortRangeStart = 21000;
  public const int PortRangeEndExclusive = 32000;

  // Within an instance block.
  public const int AppOffset = 0;
  public const int DaprHttpOffset = 32;
  public const int DaprGrpcOffset = 64;
  public const int DaprInternalOffset = 96;
  public const int MetricsOffset = 128;
  public const int InstanceInfraOffset = 160;

  // The video_a worker's RTSP push listener, inside the app band (below DaprHttpOffset).
  public const int AnalyticsWorkerRtspOffset = AppOffset + 16;

  // Within an instance block, after the media ports.
  public const int PlacementHealthzOffset = InstanceInfraOffset + 8;
  public const int PlacementMetricsOffset = InstanceInfraOffset + 9;

  // The SiteLink/NodeLink loopback listener and the published L4 forwarder in front of it.
  public const int LinkOffset = InstanceInfraOffset + 10;
  public const int LinkForwardOffset = InstanceInfraOffset + 11;

  // Dapr placement keeps a raft listener on a fixed default port (8201) unless initial-cluster
  // names another one; co-hosted Node slots on one systemd host need their own.
  public const int PlacementRaftOffset = InstanceInfraOffset + 12;

  // Within the installation-wide infrastructure block.
  public const int InfrastructurePostgres = 0;
  public const int InfrastructureRabbitMq = 1;
  public const int InfrastructureRabbitMqManagement = 2;
  public const int InfrastructureErlangDistribution = 3;
  public const int InfrastructureEpmd = 4;
}
