namespace TaVms.Install;

/// <summary>Platform facts a manifest plan does not carry because they belong to the build rather
/// than to an installation: the container image of each service, its port environment variable and
/// the executable/arguments the Linux and Windows launch paths use.</summary>
public static class PlatformCatalog
{
  public sealed record PlatformService(
    string Key,
    string Image,
    string PortVariable,
    string LinuxExecutable,
    string? LinuxArguments = null);

  private static readonly Dictionary<string, PlatformService> Services = new(StringComparer.Ordinal)
  {
    ["vmscfg"] = new("vmscfg", "treealarm/vmscfg:latest", "CFG_VMS_PORT", "dotnet/VmsCfg/VmsCfg"),
    ["vmsmap"] = new("vmsmap", "treealarm/vmsmap:latest", "MAP_VMS_PORT", "dotnet/VmsMap/VmsMap"),
    ["vmsbacnet"] = new("vmsbacnet", "treealarm/vmsbacnet:latest", "BACNET_SRV_PORT", "dotnet/VmsBacnet/VmsBacnet"),
    ["vmsutils"] = new("vmsutils", "treealarm/vmsutils:latest", "UTILS_VMS_PORT", "dotnet/VmsUtils/VmsUtils"),
    ["vmssingleton"] = new("vmssingleton", "treealarm/vmssingleton:latest", "SINGLETON_VMS_PORT", "dotnet/VmsSingleton/VmsSingleton"),
    ["vmsptztrackingsingleton"] = new("vmsptztrackingsingleton", "treealarm/vmsptztrackingsingleton:latest", "PTZ_TRACKING_VMS_PORT", "dotnet/VmsPtzTrackingSingleton/VmsPtzTrackingSingleton"),
    ["web-vms"] = new("web-vms", "treealarm/web_vms:latest", "WEB_VMS_PORT", "dotnet/web_srv.Server/web_srv.Server"),
    ["vms"] = new("vms", "treealarm/vms:latest", "GRPC_VMS_PORT", "vms/vms"),
    ["vmsfs"] = new("vmsfs", "treealarm/vmsfs:latest", "FS_VMS_PORT", "dotnet/VmsFs/VmsFs"),
    ["vmsonvif"] = new("vmsonvif", "treealarm/vmsonvif:latest", "ONVIF_SRV_PORT", "dotnet/VmsOnvif/VmsOnvif"),
    ["vmsonvif-actors"] = new("vmsonvif-actors", "treealarm/vmsonvif-actors:latest", "ONVIF_ACTORS_PORT", "dotnet/VmsOnvifActors/VmsOnvifActors"),
    ["vmslogger"] = new("vmslogger", "treealarm/vmslogger:latest", "LOGGER_VMS_PORT", "dotnet/VmsLogger/VmsLogger"),
    ["vmsanalytics"] = new("vmsanalytics", "treealarm/vmsanalytics:latest", "ANALYTICS_VMS_PORT", "dotnet/VmsAnalytics/VmsAnalytics"),
    ["roitrc"] = new("roitrc", "treealarm/roitrc:latest", "GRPC_ROI_PORT", "roitrc/roitrc"),
    ["analytics-worker"] = new("analytics-worker", "treealarm/analytics-worker:latest", "ANALYTICS_WORKER_PORT", "video_a/analytics-worker"),
  };

  public static PlatformService For(string serviceKey) =>
    Services.TryGetValue(serviceKey, out var service)
      ? service
      : throw new ManifestException($"unknown service key '{serviceKey}'");

  public static bool TryFor(string serviceKey, out PlatformService service) =>
    Services.TryGetValue(serviceKey, out service!);

  /// <summary>Environment variable through which the service reads its listening port.</summary>
  public static string PortVariable(string serviceKey) => For(serviceKey).PortVariable;
}
