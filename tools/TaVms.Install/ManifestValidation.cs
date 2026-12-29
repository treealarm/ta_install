namespace TaVms.Install;

/// <summary>One declaration check shared by `validate`, `plan`, `apply`, `render` and the
/// registry lock, so a saved manifest can never pass a weaker check than a supplied one.</summary>
public static class ManifestValidation
{
  public const string TaskAnalytics = "analytics";
  public const string TaskRoi = "roi";

  public static IReadOnlyList<string> AllTasks { get; } = [TaskAnalytics, TaskRoi];

  public static bool IsStored(ManifestInstance instance) =>
    !string.IsNullOrEmpty(instance.Slot) || instance.Resources is not null;

  public static bool HasStoredData(ManifestDocument manifest) =>
    manifest.Instances?.Any(IsStored) == true || manifest.Resources is not null;

  public static void ValidateDeclaration(ManifestDocument manifest)
  {
    ArgumentNullException.ThrowIfNull(manifest);
    if (manifest.FormatVersion != ManifestDocument.CurrentFormatVersion)
      throw new ManifestException($"unsupported formatVersion {manifest.FormatVersion}");
    if (manifest.Profile is { Length: > 0 } profile)
    {
      if (profile == "core")
        throw new ManifestException(
          "profile 'core' is not runnable until plan 47j; import a legacy core explicitly with --import-legacy");
      if (profile is not ("standalone" or "site" or "node"))
        throw new ManifestException($"unknown profile '{profile}': expected standalone, site or node");
    }
    if (manifest.InstallationId is { Length: > 0 } installationId)
      Slug.Require(installationId, "installationId");

    if (manifest.Requirements is { } requirements)
    {
      if (requirements.FreeDiskBytes is <= 0)
        throw new ManifestException("requirements.freeDiskBytes must be a positive byte count");
      ValidateRequirementList(requirements.Executables, "requirements.executables");
      ValidateRequirementList(requirements.Hardware, "requirements.hardware");
    }

    if (manifest.Instances is { Count: > 0 } instances)
    {
      var names = new HashSet<(string, string)>();
      foreach (var instance in instances)
      {
        if (string.IsNullOrWhiteSpace(instance.Role))
          throw new ManifestException("an instance has no role");
        if (instance.Role == "core")
          throw new ManifestException(
            "role 'core' is not runnable until plan 47j; import a legacy core explicitly with --import-legacy");
        if (instance.Role is not ("site" or "node"))
          throw new ManifestException($"unknown role '{instance.Role}': expected site or node");
        if (!string.IsNullOrEmpty(instance.LocalName))
        {
          Slug.Require(instance.LocalName, $"{instance.Role} localName");
          if (!names.Add((instance.Role, instance.LocalName)))
            throw new ManifestException(
              $"local name '{instance.LocalName}' occurs twice in role '{instance.Role}'");
        }
        ValidateTasks(instance);
      }
      if (manifest.Profile is { Length: > 0 } &&
          instances.Any(instance => !IsStored(instance)))
        throw new ManifestException("the manifest names both a profile and new instances: give one of them");
    }
    else if (manifest.Profile is not { Length: > 0 })
    {
      throw new ManifestException("the manifest names neither a profile nor instances");
    }
  }

  private static void ValidateTasks(ManifestInstance instance)
  {
    if (instance.Tasks is not { Count: > 0 }) return;
    if (instance.Role != "node")
      throw new ManifestException(
        $"instance '{instance.Role}/{instance.LocalName}' cannot declare tasks: only a node runs them");
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var task in instance.Tasks)
    {
      if (string.IsNullOrWhiteSpace(task) ||
          !AllTasks.Contains(task, StringComparer.Ordinal))
        throw new ManifestException(
          $"instance '{instance.Role}/{instance.LocalName}' has unknown task '{task}': expected " +
          string.Join(", ", AllTasks));
      if (!seen.Add(task))
        throw new ManifestException(
          $"instance '{instance.Role}/{instance.LocalName}' names task '{task}' twice");
    }
  }

  private static void ValidateRequirementList(List<string>? values, string what)
  {
    if (values is null) return;
    for (var index = 0; index < values.Count; index++)
    {
      if (string.IsNullOrWhiteSpace(values[index]))
        throw new ManifestException($"{what}[{index}] is empty");
    }
  }
}
