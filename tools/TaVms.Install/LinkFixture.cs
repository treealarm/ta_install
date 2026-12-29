using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaVms.Install;

/// <summary>
/// The explicit test fixture for the SiteLink/NodeLink mTLS transport of plan 47c. It supplies
/// the pre-created CA, per-instance certificates and membership JSON; product bootstrap and
/// membership generation belong to 47h. The link stays disabled unless this fixture is passed
/// to a renderer.
/// </summary>
public sealed class LinkFixture
{
  public sealed class Document
  {
    public string? Ca { get; set; }
    public string? Membership { get; set; }
    public Dictionary<string, Instance>? Instances { get; set; }
  }

  public sealed class Instance
  {
    public string? Identity { get; set; }
    public string? Cert { get; set; }
    public string? Key { get; set; }
  }

  public sealed record Entry(string Identity, string CertPath, string KeyPath);

  public string Root { get; }
  public string CaPath { get; }
  public string MembershipPath { get; }
  public IReadOnlyDictionary<string, Entry> Instances { get; }

  private LinkFixture(string root, string caPath, string membershipPath, IReadOnlyDictionary<string, Entry> instances)
  {
    Root = root;
    CaPath = caPath;
    MembershipPath = membershipPath;
    Instances = instances;
  }

  public static LinkFixture Load(string directory)
  {
    var root = Path.GetFullPath(directory);
    if (!Directory.Exists(root))
      throw new ManifestException($"link fixture directory '{directory}' does not exist");
    var descriptor = Path.Combine(root, "link-fixture.json");
    if (!File.Exists(descriptor))
      throw new ManifestException(
        $"link fixture '{directory}' has no link-fixture.json descriptor");
    Document? document;
    try
    {
      document = JsonSerializer.Deserialize<Document>(File.ReadAllBytes(descriptor), new JsonSerializerOptions
      {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
      });
    }
    catch (JsonException ex)
    {
      throw new ManifestException($"link fixture '{descriptor}' is invalid: {ex.Message}", ex);
    }
    if (document is null)
      throw new ManifestException($"link fixture '{descriptor}' is empty");
    var ca = Resolve(root, document.Ca, "ca");
    var membership = Resolve(root, document.Membership, "membership");
    if (document.Instances is null || document.Instances.Count == 0)
      throw new ManifestException($"link fixture '{descriptor}' names no instances");
    var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
    foreach (var (key, instance) in document.Instances)
    {
      if (instance is null)
        throw new ManifestException($"link fixture '{descriptor}': instance '{key}' is empty");
      if (string.IsNullOrWhiteSpace(instance.Identity))
        throw new ManifestException(
          $"link fixture '{descriptor}': instance '{key}' has no identity");
      var cert = Resolve(root, instance.Cert, $"{key}.cert");
      var privateKey = Resolve(root, instance.Key, $"{key}.key");
      entries[key] = new Entry(instance.Identity.Trim(), cert, privateKey);
    }
    return new LinkFixture(root, ca, membership, entries);
  }

  private static string Resolve(string root, string? relative, string field)
  {
    if (string.IsNullOrWhiteSpace(relative))
      throw new ManifestException($"link fixture: '{field}' is required");
    if (Path.IsPathRooted(relative))
      throw new ManifestException($"link fixture: '{field}' must be relative to the fixture directory");
    var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
    var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
    if (!full.StartsWith(prefix, StringComparison.Ordinal))
      throw new ManifestException($"link fixture: '{field}' escapes the fixture directory");
    if (!File.Exists(full))
      throw new ManifestException($"link fixture: '{field}' points at missing file '{relative}'");
    return full;
  }

  /// <summary>The fixture entry of one planned site/node instance; a missing entry names both
  /// the instance and the expected key so the fixture author can correct it immediately.</summary>
  public Entry Require(InstanceStatePlan instance)
  {
    var key = $"{instance.Role}/{instance.LocalName}";
    return Instances.TryGetValue(key, out var entry)
      ? entry
      : throw new ManifestException(
        $"link fixture '{Root}' has no entry for instance '{key}' (expected instances[\"{key}\"])");
  }
}

/// <summary>Copies the fixture CA, certificates and membership JSON into each site/node
/// instance's owner-only secrets directory. Only the paths are rendered into the Compose file.</summary>
public static class LinkFixtureMaterializer
{
  public const string CaFile = "ca.crt";
  public const string MembershipFile = "membership.json";
  public const string CertFile = "cert.pem";
  public const string KeyFile = "key.pem";

  public static string SecretDirectory(InstanceStatePlan instance) =>
    $"{instance.Paths["secrets"]}/link";

  public static void Materialize(InstallationPlan plan, SecretStore store, LinkFixture fixture)
  {
    if (plan.Legacy)
      throw new ManifestException("link fixture is only valid for manifest site/node instances");
    foreach (var instance in plan.Instances.Where(i => i.Role is "site" or "node"))
    {
      var entry = fixture.Require(instance);
      if (!instance.Ports.ContainsKey("vmssingleton.link") ||
          !instance.Ports.ContainsKey("vmssingleton.link-forward"))
        throw new ManifestException(
          $"link fixture: instance '{instance.Key}' has no planned link ports; re-apply the manifest");
      var directory = SecretDirectory(instance);
      store.EnsureDirectory(directory, secret: true);
      store.WriteFile($"{directory}/{CaFile}", File.ReadAllText(fixture.CaPath), secret: true);
      store.WriteFile($"{directory}/{MembershipFile}", File.ReadAllText(fixture.MembershipPath), secret: true);
      store.WriteFile($"{directory}/{CertFile}", File.ReadAllText(entry.CertPath), secret: true);
      store.WriteFile($"{directory}/{KeyFile}", File.ReadAllText(entry.KeyPath), secret: true);
    }
  }
}
