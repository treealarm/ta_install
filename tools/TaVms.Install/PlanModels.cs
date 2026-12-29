using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaVms.Install;

/// <summary>The normalized, secret-free result of planning a manifest. Both platform renderers and
/// dry-run read this one shape; golden tests compare it directly.</summary>
public sealed class InstallationPlan
{
  public int FormatVersion { get; set; } = ManifestDocument.CurrentFormatVersion;
  public string InstallationId { get; set; } = "";
  public string Profile { get; set; } = "";
  public bool Legacy { get; set; }
  public InstallationPlanResources Resources { get; set; } = new();
  public List<InstanceStatePlan> Instances { get; set; } = [];
}

public sealed class InstallationPlanResources
{
  public SortedDictionary<string, int> Ports { get; set; } = new(StringComparer.Ordinal);
  public SortedDictionary<string, string> Paths { get; set; } = new(StringComparer.Ordinal);
  public SortedDictionary<string, string> Names { get; set; } = new(StringComparer.Ordinal);
}

public sealed class InstanceStatePlan
{
  public string Key { get; set; } = "";
  public string InstallationId { get; set; } = "";
  public string Role { get; set; } = "";
  public string LocalName { get; set; } = "";
  public string Slot { get; set; } = "";
  public string Contour { get; set; } = "";
  public bool Legacy { get; set; }
  public string? ServerId { get; set; }
  public string? RoiId { get; set; }

  /// <summary>The five ids of NodePackage.Pair, in that order; null for a Site.</summary>
  public List<string>? Pair { get; set; }

  /// <summary>The six-part MEDIA_SERVER_PAIRS entry; null for a Site.</summary>
  public string? MediaServerPair { get; set; }

  public bool MediaMtx { get; set; }
  public SortedDictionary<string, int> Ports { get; set; } = new(StringComparer.Ordinal);
  public SortedDictionary<string, string> Paths { get; set; } = new(StringComparer.Ordinal);
  public SortedDictionary<string, string> Names { get; set; } = new(StringComparer.Ordinal);
  public SortedDictionary<string, string> Databases { get; set; } = new(StringComparer.Ordinal);
  public SortedDictionary<string, string> DatabaseRoles { get; set; } = new(StringComparer.Ordinal);
  public SortedDictionary<string, string> Broker { get; set; } = new(StringComparer.Ordinal);
  public SortedDictionary<string, string> Keycloak { get; set; } = new(StringComparer.Ordinal);
  public SortedDictionary<string, string> AppIds { get; set; } = new(StringComparer.Ordinal);
  public SortedDictionary<string, string> Env { get; set; } = new(StringComparer.Ordinal);
  public SortedDictionary<string, string> SecretRefs { get; set; } = new(StringComparer.Ordinal);
  public List<PlannedService> Services { get; set; } = [];
  public List<MountSpec> Mounts { get; set; } = [];
}

public sealed class PlannedService
{
  public string Key { get; set; } = "";
  public string AppId { get; set; } = "";
  public string Protocol { get; set; } = "grpc";
  public bool Placement { get; set; }
  public bool NeedsData { get; set; }
  public bool NeedsStorage { get; set; }
  public bool NeedsExports { get; set; }
}

public static class PlanJson
{
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = true,
    NewLine = "\n",
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  public static string Write(InstallationPlan plan) => JsonSerializer.Serialize(plan, Json) + "\n";

  public static string Write(ManifestDocument manifest) => ManifestWriter.Write(manifest);
}
