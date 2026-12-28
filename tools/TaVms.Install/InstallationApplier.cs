using System.Text.Json;

namespace TaVms.Install;

public sealed record ApplyOptions(
  string RegistryDir,
  string Root,
  string HostName,
  bool LegacyImport = false,
  bool Provision = false,
  bool CheckHostPorts = true,
  Func<string, string?>? Environment = null,
  Action<string>? StepHook = null,
  IReadOnlyDictionary<string, string>? BaseEnv = null);

public sealed record ApplyResult(
  string OperationId,
  InstallationPlan Plan,
  ManifestDocument Manifest,
  bool ReusedExisting);

public sealed record RecoverResult(IReadOnlyList<string> Completed, IReadOnlyList<string> Aborted);

/// <summary>Two-phase apply: reserve names under the registry lock, materialize into secret files
/// and staging, then commit the active manifest and registry atomically. A crash leaves the old
/// active manifest untouched; `Recover` either finishes a fully materialized operation or drops
/// only its own reservations and staging.</summary>
public static class InstallationApplier
{
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
  };

  public static ApplyResult Apply(ManifestDocument input, ApplyOptions options)
  {
    ArgumentNullException.ThrowIfNull(input);
    var root = Path.GetFullPath(options.Root);
    var store = new SecretStore(root);
    var environment = options.Environment ?? Environment.GetEnvironmentVariable;

    string operationId;
    string installationId;
    string stagingRel;
    InstallationPlanResult planned;
    bool reusedExisting;

    using (HostRegistry.AcquireLock(options.RegistryDir))
    {
      var registry = HostRegistry.Load(options.RegistryDir);
      var effective = input;
      reusedExisting = false;

      var hasStored = input.Instances?.Any(i => !string.IsNullOrEmpty(i.Slot) || i.Resources is not null) == true;
      if (!hasStored && input.InstallationId is { Length: > 0 } id)
      {
        var activePath = store.Resolve($"installations/{id}/manifest.json");
        if (File.Exists(activePath))
        {
          var active = ReadManifestFile(activePath);
          EnsureSameDeclaration(active, input);
          effective = active;
          reusedExisting = true;
        }
      }
      else if (!hasStored)
      {
        // A file without an id can still be a repeat apply of the only matching installation on
        // this host; otherwise it allocates a new installation id as planned.
        var matches = registry.Installations
          .Select(i => (Record: i, Path: store.Resolve($"installations/{i.InstallationId}/manifest.json")))
          .Where(x => File.Exists(x.Path))
          .Select(x => (x.Record, Manifest: ReadManifestFile(x.Path)))
          .Where(x => DeclarationsMatch(x.Manifest, input))
          .ToList();
        if (matches.Count == 1)
        {
          effective = matches[0].Manifest;
          reusedExisting = true;
        }
      }

      var plannerOptions = new PlannerOptions(
        options.HostName,
        LegacyImport: options.LegacyImport || effective.Instances?.Any(i => i.Legacy == true) == true,
        AllowExistingInstallation: true,
        PortPolicy: PortPolicy.FromHost(),
        CheckHostPorts: options.CheckHostPorts);
      planned = InstallationPlanner.Plan(effective, registry, plannerOptions);
      if (planned.Plan.Legacy)
        throw new ManifestException(
          "the legacy layout is imported for dry-run only in 47a; the working install continues to run through its existing entry points");
      installationId = planned.Plan.InstallationId;
      operationId = Guid.NewGuid().ToString("N");
      stagingRel = $"installations/{installationId}/staging/{operationId}";

      var existingInstallation = registry.Installations.Any(i =>
        string.Equals(i.InstallationId, installationId, StringComparison.Ordinal));
      registry.Operations.Add(new RegistryOperation
      {
        OperationId = operationId,
        Kind = "apply",
        InstallationId = installationId,
        State = RegistryOperation.Preparing,
        StagingDir = stagingRel,
        CreatedInstallation = !existingInstallation,
      });
      foreach (var reservation in planned.Reservations)
      {
        var already = registry.Reservations.Any(r =>
          r.OperationId is null &&
          r.OwnerInstallationId == reservation.OwnerInstallationId &&
          r.InstanceKey == reservation.InstanceKey &&
          r.Kind == reservation.Kind &&
          r.Value == reservation.Value);
        if (already) continue;
        registry.Reservations.Add(new RegistryReservation
        {
          OwnerInstallationId = reservation.OwnerInstallationId,
          OperationId = operationId,
          InstanceKey = reservation.InstanceKey,
          Kind = reservation.Kind,
          Value = reservation.Value,
        });
      }
      HostRegistry.Save(options.RegistryDir, registry);
    }

    options.StepHook?.Invoke("reserved");

    store.EnsureDirectory($"installations/{installationId}", secret: true);
    store.EnsureDirectory(stagingRel, secret: true);
    store.WriteFile($"{stagingRel}/manifest.json", ManifestWriter.Write(planned.Manifest), secret: true);
    options.StepHook?.Invoke("staged");

    ServiceMaterializer.EnsureSecrets(planned.Plan, store);
    options.StepHook?.Invoke("secrets");
    ServiceMaterializer.Materialize(planned.Plan, store, options.BaseEnv);
    options.StepHook?.Invoke("materialized");

    if (options.Provision)
    {
      InfrastructureProvisioner.Provision(planned.Plan, store, environment);
      options.StepHook?.Invoke("provisioned");
    }

    store.WriteFile($"{stagingRel}/materialized.ok", operationId + "\n", secret: true);
    options.StepHook?.Invoke("marked");

    Commit(options.RegistryDir, store, operationId, installationId, stagingRel, planned);

    return new ApplyResult(operationId, planned.Plan, planned.Manifest, reusedExisting);
  }

  public static RecoverResult Recover(string registryDir, string root, Action<string>? stepHook = null)
  {
    var store = new SecretStore(root);
    var completed = new List<string>();
    var aborted = new List<string>();
    using var lease = HostRegistry.AcquireLock(registryDir);
    var registry = HostRegistry.Load(registryDir);
    foreach (var operation in registry.Operations.Where(o => o.State == RegistryOperation.Preparing).ToList())
    {
      var stagingRel = operation.StagingDir
        ?? throw new ManifestException($"pending operation {operation.OperationId} has no staging directory");
      var stagedManifestRel = $"{stagingRel}/manifest.json";
      var markerRel = $"{stagingRel}/materialized.ok";
      var manifestPath = store.Resolve(stagedManifestRel);
      var markerPath = store.Resolve(markerRel);

      if (File.Exists(markerPath) && File.Exists(manifestPath))
      {
        var manifest = ReadManifestFile(manifestPath);
        var installationId = operation.InstallationId;
        // The staged manifest already carries slots/resources; plan it against a snapshot in
        // which this operation's reservations look committed, so no duplicate reservations are
        // allocated and the same plan is reproduced.
        var snapshot = registry.Clone();
        foreach (var reservation in snapshot.Reservations.Where(r => r.OperationId == operation.OperationId))
          reservation.OperationId = null;
        var planResult = InstallationPlanner.Plan(manifest, snapshot, new PlannerOptions(
          Environment.MachineName, LegacyImport: false, AllowExistingInstallation: true,
          PortPolicy: PortPolicy.FromHost(), CheckHostPorts: false));
        CommitUnderLock(registryDir, store, registry, operation.OperationId, installationId,
          stagingRel, planResult);
        completed.Add(operation.OperationId);
        stepHook?.Invoke($"completed:{operation.OperationId}");
        registry = HostRegistry.Load(registryDir);
        continue;
      }

      // Nothing is active yet: drop only this operation's reservations and its own new tree.
      var stagedManifest = File.Exists(manifestPath) ? TryReadManifest(manifestPath) : null;
      registry.Reservations.RemoveAll(r => r.OperationId == operation.OperationId);
      if (operation.CreatedInstallation && stagedManifest?.Instances is not null)
      {
        foreach (var instance in stagedManifest.Instances)
        {
          if (string.IsNullOrEmpty(instance.Slot)) continue;
          var instanceRoot = store.Resolve($"instances/{instance.Slot}");
          if (Directory.Exists(instanceRoot))
            Directory.Delete(instanceRoot, recursive: true);
        }
        var installationDir = store.Resolve($"installations/{operation.InstallationId}");
        if (Directory.Exists(installationDir) && !File.Exists(Path.Combine(installationDir, "manifest.json")))
          Directory.Delete(installationDir, recursive: true);
      }
      if (Directory.Exists(store.Resolve(stagingRel)))
        Directory.Delete(store.Resolve(stagingRel), recursive: true);
      operation.State = RegistryOperation.Aborted;
      HostRegistry.Save(registryDir, registry);
      aborted.Add(operation.OperationId);
      stepHook?.Invoke($"aborted:{operation.OperationId}");
    }
    return new RecoverResult(completed, aborted);
  }

  private static void Commit(
    string registryDir, SecretStore store, string operationId, string installationId,
    string stagingRel, InstallationPlanResult planned)
  {
    using var lease = HostRegistry.AcquireLock(registryDir);
    var registry = HostRegistry.Load(registryDir);
    CommitUnderLock(registryDir, store, registry, operationId, installationId, stagingRel, planned);
  }

  private static void CommitUnderLock(
    string registryDir, SecretStore store, HostRegistryDocument registry,
    string operationId, string installationId, string stagingRel,
    InstallationPlanResult planned)
  {
    var operation = registry.Operations.FirstOrDefault(o => o.OperationId == operationId)
      ?? throw new ManifestException($"operation {operationId} is not in the registry");
    if (operation.State == RegistryOperation.Committed)
      return;

    var stagedManifestRel = $"{stagingRel}/manifest.json";
    var stagedPath = store.Resolve(stagedManifestRel);
    var manifestText = File.Exists(stagedPath)
      ? File.ReadAllText(stagedPath)
      : ManifestWriter.Write(planned.Manifest);
    store.WriteFile($"installations/{installationId}/manifest.json", manifestText, secret: true);

    foreach (var reservation in registry.Reservations.Where(r => r.OperationId == operationId))
      reservation.OperationId = null;
    operation.State = RegistryOperation.Committed;

    var record = registry.Installations.FirstOrDefault(i =>
      string.Equals(i.InstallationId, installationId, StringComparison.Ordinal));
    if (record is null)
    {
      record = new RegistryInstallation { InstallationId = installationId, Profile = planned.Plan.Profile };
      registry.Installations.Add(record);
    }
    record.Profile = planned.Plan.Profile;
    record.State = "active";
    record.Instances = planned.Plan.Instances.Select(i => new RegistryInstance
    {
      Role = i.Role,
      LocalName = i.LocalName,
      Slot = i.Slot,
      ServerId = i.ServerId,
      Contour = i.Contour,
    }).ToList();
    HostRegistry.Save(registryDir, registry);

    try
    {
      var staging = store.Resolve(stagingRel);
      if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
  }

  public static ManifestDocument ReadManifestFile(string path)
  {
    try
    {
      return ManifestReader.Parse(File.ReadAllBytes(path));
    }
    catch (ManifestException ex)
    {
      throw new ManifestException($"{path}: {ex.Message}", ex);
    }
  }

  private static ManifestDocument? TryReadManifest(string path)
  {
    try
    {
      return ReadManifestFile(path);
    }
    catch (ManifestException)
    {
      return null;
    }
  }

  private static void EnsureSameDeclaration(ManifestDocument active, ManifestDocument input)
  {
    if (!DeclarationsMatch(active, input))
      throw new ManifestException(
        "this installation already exists with a different declaration; changing an existing " +
        "installation's composition is not part of this stage");
  }

  private static bool DeclarationsMatch(ManifestDocument active, ManifestDocument input)
  {
    var left = Declarations(active);
    var right = Declarations(input);
    return left.Count == right.Count &&
           left.Zip(right).All(pair =>
             pair.First.Role == pair.Second.Role &&
             pair.First.LocalName == pair.Second.LocalName &&
             (pair.First.Role == "site" || pair.First.MediaMtx == pair.Second.MediaMtx));
  }

  private static List<(string Role, string? LocalName, bool? MediaMtx)> Declarations(ManifestDocument manifest)
  {
    if (!string.IsNullOrEmpty(manifest.Profile) && manifest.Instances is not { Count: > 0 } ||
        manifest.Instances?.All(i => string.IsNullOrEmpty(i.Slot) && i.Resources is null) == true)
    {
      return manifest.Profile switch
      {
        "standalone" => [("site", "main", false), ("node", "main", true)],
        "site" => [("site", "main", false)],
        "node" => [("node", "main", true)],
        _ => (manifest.Instances ?? []).Select(i =>
          (i.Role, i.LocalName ?? "", i.MediaMtx)).OrderBy(x => x.Role == "site" ? 0 : 1)
          .ThenBy(x => x.Item2, StringComparer.Ordinal).ToList(),
      };
    }
    return (manifest.Instances ?? [])
      .Select(i => (i.Role, i.LocalName, i.MediaMtx))
      .OrderBy(x => x.Role == "site" ? 0 : 1)
      .ThenBy(x => x.LocalName, StringComparer.Ordinal)
      .ToList();
  }
}
