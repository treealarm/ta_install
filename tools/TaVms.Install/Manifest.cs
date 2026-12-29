using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaVms.Install;

public sealed class ManifestDocument
{
  public const int CurrentFormatVersion = 1;

  public int FormatVersion { get; set; }
  public string? InstallationId { get; set; }

  /// <summary>Shorthand on input: standalone, site, node. <c>core</c> is refused until plan 47j.</summary>
  public string? Profile { get; set; }

  public List<ManifestInstance>? Instances { get; set; }

  /// <summary>Installation-wide resources (the shared local PostgreSQL and RabbitMQ).</summary>
  public InstallationResources? Resources { get; set; }

  /// <summary>Optional host resources the installation needs before any change is made.</summary>
  public HostRequirements? Requirements { get; set; }
}

/// <summary>Host requirements checked before any side effect: free disk space on the root's
/// filesystem, executables (a command name in PATH or a path relative to the root) and hardware
/// capabilities (dri, vaapi, qsv, nvidia, gpu, media-foundation, or a device path).</summary>
public sealed class HostRequirements
{
  public long? FreeDiskBytes { get; set; }
  public List<string>? Executables { get; set; }
  public List<string>? Hardware { get; set; }
}

/// <summary>One instance in the manifest. On input only Role, LocalName and MediaMtx are read;
/// the rest is written by an apply/import and preserved from then on.</summary>
public sealed class ManifestInstance
{
  public string Role { get; set; } = "";
  public string? LocalName { get; set; }

  /// <summary>Whether a local MediaMTX belongs to this instance. Default: true on a node.</summary>
  public bool? MediaMtx { get; set; }

  /// <summary>Optional node tasks enabled on this instance until 47f assigns them from
  /// configuration: "analytics" (the video_a worker) and "roi" (roitrc).</summary>
  public List<string>? Tasks { get; set; }

  /// <summary>Resolved and stored by apply/import: video node id and pair of app ids.</summary>
  public string? ServerId { get; set; }
  public string? Slot { get; set; }
  public string? RoiId { get; set; }
  public List<string>? Pair { get; set; }

  /// <summary>True only for an explicit import of the pre-47a layout.</summary>
  public bool? Legacy { get; set; }

  public InstanceResources? Resources { get; set; }

  /// <summary>Names of secret values this instance references; never their values.</summary>
  public Dictionary<string, string>? SecretRefs { get; set; }
}

public sealed class InstallationResources
{
  public string? Profile { get; set; }
  public string? DataRoot { get; set; }
  public string? Slot { get; set; }
  public Dictionary<string, int>? Ports { get; set; }
  public Dictionary<string, string>? Paths { get; set; }
  public Dictionary<string, string>? Names { get; set; }
}

public sealed class InstanceResources
{
  public string? Contour { get; set; }
  public Dictionary<string, int>? Ports { get; set; }
  public Dictionary<string, string>? Paths { get; set; }
  public Dictionary<string, string>? Names { get; set; }
  public Dictionary<string, string>? Databases { get; set; }
  public Dictionary<string, string>? DatabaseRoles { get; set; }
  public Dictionary<string, string>? Broker { get; set; }
  public Dictionary<string, string>? Keycloak { get; set; }
  public Dictionary<string, string>? AppIds { get; set; }
  public Dictionary<string, string>? Env { get; set; }
  public List<MountSpec>? Mounts { get; set; }
  public Dictionary<string, string>? SecretRefs { get; set; }
}

public sealed class MountSpec
{
  public string Service { get; set; } = "";
  public string Source { get; set; } = "";
  public string Target { get; set; } = "";
  public string Mode { get; set; } = "ro";
}

public static class ManifestReader
{
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = false,
    ReadCommentHandling = JsonCommentHandling.Disallow,
    AllowTrailingCommas = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    WriteIndented = true,
  };

  public static ManifestDocument ParseFile(string path)
  {
    byte[] bytes;
    try
    {
      bytes = File.ReadAllBytes(path);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      throw new ManifestException($"cannot read manifest {path}: {ex.Message}", ex);
    }
    try
    {
      return Parse(bytes);
    }
    catch (ManifestException ex)
    {
      throw new ManifestException($"{path}: {ex.Message}", ex);
    }
  }

  public static ManifestDocument Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

  public static ManifestDocument Parse(ReadOnlyMemory<byte> bytes)
  {
    var span = bytes.Span;
    if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
      throw new ManifestException("the manifest must be UTF-8 without a byte-order mark");
    try
    {
      RejectDuplicateKeys(span);
      using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
      {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 32,
      });
      if (document.RootElement.ValueKind != JsonValueKind.Object)
        throw new ManifestException("the manifest root must be a JSON object");
      if (!document.RootElement.TryGetProperty("formatVersion", out var versionElement) ||
          versionElement.ValueKind != JsonValueKind.Number ||
          !versionElement.TryGetInt32(out var version))
        throw new ManifestException("formatVersion is required and must be an integer");
      if (version != ManifestDocument.CurrentFormatVersion)
        throw new ManifestException(
          $"unsupported manifest formatVersion {version}: this build reads version {ManifestDocument.CurrentFormatVersion}");
      var manifest = JsonSerializer.Deserialize<ManifestDocument>(span, Json)
        ?? throw new ManifestException("the manifest is empty");
      if (manifest.FormatVersion != ManifestDocument.CurrentFormatVersion)
        throw new ManifestException($"unsupported manifest formatVersion {manifest.FormatVersion}");
      return manifest;
    }
    catch (JsonException ex)
    {
      throw new ManifestException($"invalid manifest JSON: {ex.Message}", ex);
    }
  }

  /// <summary>System.Text.Json silently lets the last duplicate property win; the manifest must not.</summary>
  private static void RejectDuplicateKeys(ReadOnlySpan<byte> utf8)
  {
    var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
    {
      AllowTrailingCommas = false,
      CommentHandling = JsonCommentHandling.Disallow,
      MaxDepth = 32,
    });
    var scopes = new Stack<Scope>();
    while (reader.Read())
    {
      switch (reader.TokenType)
      {
        case JsonTokenType.StartObject:
          scopes.Push(new Scope(isObject: true));
          break;
        case JsonTokenType.StartArray:
          scopes.Push(new Scope(isObject: false));
          break;
        case JsonTokenType.EndObject:
        case JsonTokenType.EndArray:
          scopes.Pop();
          break;
        case JsonTokenType.PropertyName:
        {
          if (scopes.Count == 0 || !scopes.Peek().IsObject)
            throw new ManifestException("invalid manifest JSON structure");
          var scope = scopes.Peek();
          var name = reader.GetString() ?? "";
          if (!scope.Keys.Add(name))
            throw new ManifestException($"duplicate key '{name}' in the manifest");
          break;
        }
      }
    }
  }

  private sealed class Scope(bool isObject)
  {
    public bool IsObject { get; } = isObject;
    public HashSet<string> Keys { get; } = new(StringComparer.Ordinal);
  }
}

public static class ManifestWriter
{
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  public static string Write(ManifestDocument manifest) => JsonSerializer.Serialize(manifest, Json) + "\n";
}
