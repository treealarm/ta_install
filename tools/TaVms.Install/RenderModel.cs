using System.Text;
using System.Text.Json;

namespace TaVms.Install;

/// <summary>One rendered file, relative to the installation root, with deterministic content.
/// Secret-free renderers produce the same bytes for the same plan; secrets reach the output only
/// through the files and Kubernetes Secrets the materializer writes from the secret store.</summary>
public sealed record RenderedFile(string RelativePath, string Content);

/// <summary>Inputs shared by every platform renderer.</summary>
public sealed class RenderContext
{
  public required string Root { get; init; }
  public string InstallPrefix { get; init; } = "/opt/treealarm/vms";

  /// <summary>The directory holding ta_install's init_files (keycloak realm, mediamtx.yml).</summary>
  public string AssetsDir { get; init; } = "";

  /// <summary>Reads one secret by its path relative to the installation root. Compose and systemd
  /// renderers do not call it (secrets stay in owner-only files); Kubernetes Secrets do.</summary>
  public required Func<string, string?> ReadSecret { get; init; }

  /// <summary>Shareable (non-secret) defaults from the product's .env, such as tuning settings
  /// and app ids, passed to each service through its own environment file.</summary>
  public IReadOnlyDictionary<string, string>? BaseEnv { get; init; }

  /// <summary>The 47c test fixture for the mTLS link entry, or null when the link is disabled.</summary>
  public LinkFixture? LinkFixture { get; init; }

  public string Absolute(string relativePath) =>
    Root.TrimEnd('/') + "/" + relativePath.Replace('\\', '/').TrimStart('/');

  public string ReadAsset(string relativePath)
  {
    var path = Path.Combine(AssetsDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
    if (!File.Exists(path))
      throw new ManifestException($"render asset '{relativePath}' is missing: pass --assets <dir> or set TAVMS_INSTALL_ASSETS");
    return File.ReadAllText(path).ReplaceLineEndings("\n");
  }
}

public interface IPlatformRenderer
{
  string Platform { get; }
  IReadOnlyList<RenderedFile> Render(InstallationPlan plan, RenderContext context);
}

public static class PlatformRenderers
{
  public static readonly string[] Names = ["compose", "systemd", "kubernetes", "windows"];

  public static IPlatformRenderer For(string platform) => platform switch
  {
    "compose" => ComposeRenderer.Instance,
    "systemd" => SystemdRenderer.Instance,
    "kubernetes" => KubernetesRenderer.Instance,
    "windows" => WindowsRenderer.Instance,
    _ => throw new ManifestException(
      $"unknown platform '{platform}': expected one of {string.Join(", ", Names)}"),
  };

  public static string FindAssetsDir(string? explicitDir)
  {
    var candidates = new List<string>();
    if (!string.IsNullOrWhiteSpace(explicitDir)) candidates.Add(Path.GetFullPath(explicitDir));
    var env = Environment.GetEnvironmentVariable("TAVMS_INSTALL_ASSETS");
    if (!string.IsNullOrWhiteSpace(env)) candidates.Add(Path.GetFullPath(env));
    candidates.Add(Path.Combine(Environment.CurrentDirectory, "init_files"));
    foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
    {
      for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        candidates.Add(Path.Combine(dir.FullName, "init_files"));
    }
    foreach (var candidate in candidates)
    {
      if (File.Exists(Path.Combine(candidate, "config", "mediamtx.yml"))) return candidate;
    }
    return explicitDir is { Length: > 0 } ? Path.GetFullPath(explicitDir) : "";
  }

  /// <summary>YAML double-quoted scalar: JSON escapes are valid YAML double-quoted escapes.</summary>
  public static string Quote(string value) => JsonSerializer.Serialize(value);

  /// <summary>The placeholder the secret-free realm render carries where the application realm's
  /// initial administrator password goes. Materialization substitutes the generated secret.</summary>
  public const string RealmAdminPasswordPlaceholder = "__TAVMS_REALM_ADMIN_PASSWORD__";

  /// <summary>
  /// The Keycloak realm template with this slot's realm and client names substituted, so every Site
  /// has its own realm, client and issuer hostname. The template's known "admin" credential is
  /// replaced by the placeholder; it never reaches a rendered file.
  /// </summary>
  public static string RenderRealm(InstanceStatePlan instance, RenderContext context) =>
    RenderRealm(instance, context.ReadAsset("keycloak/realm.json"), adminPassword: null);

  public static string RenderRealm(InstanceStatePlan instance, string template, string? adminPassword)
  {
    var realm = template
      .Replace("${KEYCLOAK_REALM_NAME}", instance.Keycloak["realm"])
      .Replace("${KEYCLOAK_CLIENT_ID}", instance.Keycloak["client"])
      .Replace("\"value\": \"admin\"", $"\"value\": {JsonSerializer.Serialize(RealmAdminPasswordPlaceholder)}");
    if (adminPassword is not null)
      realm = realm.Replace(JsonSerializer.Serialize(RealmAdminPasswordPlaceholder), JsonSerializer.Serialize(adminPassword));
    return realm;
  }
}

internal static class RenderText
{
  public static string Normalize(string text) =>
    text.ReplaceLineEndings("\n").TrimEnd('\n') + "\n";

  public static string Join(IEnumerable<string> lines) =>
    Normalize(string.Join('\n', lines));

  public static string? Csv(IEnumerable<string> values) =>
    values.Any() ? string.Join(", ", values) : null;
}
