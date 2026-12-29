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
  IReadOnlyDictionary<string, string>? BaseEnv = null,
  bool RequireServiceContracts = false);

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

  /// <summary>The canonical absolute root used in the operation journal and by recovery.</summary>
  public static string CanonicalRoot(string root)
  {
    if (string.IsNullOrWhiteSpace(root))
      throw new ManifestException("the installation root is empty");
    return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
  }

  public static ApplyResult Apply(ManifestDocument input, ApplyOptions options)
  {
    ArgumentNullException.ThrowIfNull(input);
    var root = CanonicalRoot(options.Root);
    var store = new SecretStore(root);
    var environment = options.Environment ?? Environment.GetEnvironmentVariable;

    string installationId;
    string stagingRel;
    InstallationPlanResult planned;
    bool reusedExisting;
    var operationId = Guid.NewGuid().ToString("N");
    using var rootLease = HostRegistry.AcquireRootApplyLock(options.RegistryDir, root);
    using var operationLease = HostRegistry.TryAcquireOperationLock(options.RegistryDir, operationId)
      ?? throw new ManifestException($"operation {operationId}: could not acquire its operation lock");

    using (HostRegistry.AcquireLock(options.RegistryDir))
    {
      var registry = HostRegistry.Load(options.RegistryDir);
      var effective = input;
      reusedExisting = false;

      var hasStored = ManifestValidation.HasStoredData(input);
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
        CheckHostPorts: options.CheckHostPorts,
        Root: root);
      planned = InstallationPlanner.Plan(effective, registry, plannerOptions);
      if (planned.Plan.Legacy)
        throw new ManifestException(
          "the legacy layout is imported for dry-run only in 47a; the working install continues to run through its existing entry points");
      HostPreflight.Check(planned.Plan, effective, new PreflightOptions(
        Root: root, CheckPlatformBinaries: false, CheckRootWritable: true));
      installationId = planned.Plan.InstallationId;
      stagingRel = $"installations/{installationId}/staging/{operationId}";

      var existingInstallation = registry.Installations.Any(i =>
        string.Equals(i.InstallationId, installationId, StringComparison.Ordinal));
      registry.Operations.Add(new RegistryOperation
      {
        OperationId = operationId,
        Kind = "apply",
        InstallationId = installationId,
        Root = root,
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
    var hasSavedBase = ServiceMaterializer.HasSavedBaseEnv(planned.Plan, store);
    ServiceMaterializer.Materialize(planned.Plan, store, options.BaseEnv, root,
      requireContracts: options.BaseEnv is not null || hasSavedBase || options.RequireServiceContracts);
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
    var canonicalRoot = CanonicalRoot(root);
    var store = new SecretStore(canonicalRoot);
    var completed = new List<string>();
    var aborted = new List<string>();
    using var lease = HostRegistry.AcquireLock(registryDir);
    var registry = HostRegistry.Load(registryDir);
    var pending = registry.Operations
      .Where(o => o.State == RegistryOperation.Preparing)
      .Select(o => o.OperationId)
      .ToList();
    foreach (var pendingId in pending)
    {
      // The registry is reloaded for every operation: an earlier completion in this loop
      // rewrote it, and the state of another operation must never be taken from stale memory.
      registry = HostRegistry.Load(registryDir);
      var operation = registry.Operations.FirstOrDefault(o => o.OperationId == pendingId);
      if (operation is null || operation.State != RegistryOperation.Preparing) continue;
      if (!string.Equals(operation.Root, canonicalRoot, StringComparison.Ordinal))
        continue; // bound to another installation root: never touch it from here
      using var operationLease = HostRegistry.TryAcquireOperationLock(registryDir, operation.OperationId);
      if (operationLease is null)
        continue; // a live apply owns the operation: nothing to recover yet

      registry = HostRegistry.Load(registryDir);
      operation = registry.Operations.FirstOrDefault(o => o.OperationId == pendingId);
      if (operation is null || operation.State != RegistryOperation.Preparing) continue;
      if (!string.Equals(operation.Root, canonicalRoot, StringComparison.Ordinal)) continue;

      var stagingRel = operation.StagingDir
        ?? throw new ManifestException($"pending operation {operation.OperationId} has no staging directory");
      var stagedManifestRel = $"{stagingRel}/manifest.json";
      var markerRel = $"{stagingRel}/materialized.ok";
      var manifestPath = store.Resolve(stagedManifestRel);
      var markerPath = store.Resolve(markerRel);
      var markerMatches = File.Exists(markerPath) &&
        string.Equals(File.ReadAllText(markerPath).Trim(), operation.OperationId, StringComparison.Ordinal);

      if (markerMatches && File.Exists(manifestPath))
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
          PortPolicy: PortPolicy.FromHost(), CheckHostPorts: false, Root: canonicalRoot));
        CommitUnderLock(registryDir, store, registry, operation.OperationId, installationId,
          stagingRel, planResult);
        completed.Add(operation.OperationId);
        stepHook?.Invoke($"completed:{operation.OperationId}");
        continue;
      }

      // Nothing is active yet: drop only this operation's reservations and its own new tree.
      // Re-verify under the registry lock that the operation is still ours to abort and that no
      // committed installation owns one of the slots being removed.
      var stagedManifest = File.Exists(manifestPath) ? TryReadManifest(manifestPath) : null;
      registry.Reservations.RemoveAll(r => r.OperationId == operation.OperationId);
      if (operation.CreatedInstallation && stagedManifest?.Instances is not null)
      {
        var committedSlots = registry.Installations
          .SelectMany(i => i.Instances.Select(instance => instance.Slot))
          .ToHashSet(StringComparer.Ordinal);
        foreach (var instance in stagedManifest.Instances)
        {
          if (string.IsNullOrEmpty(instance.Slot) || committedSlots.Contains(instance.Slot)) continue;
          if (registry.Reservations.Any(r =>
                r.Kind == ReservationKinds.Slot && r.Value == instance.Slot &&
                r.OwnerInstallationId != operation.InstallationId))
            continue;
          var instanceRoot = store.Resolve($"instances/{instance.Slot}");
          if (Directory.Exists(instanceRoot))
            Directory.Delete(instanceRoot, recursive: true);
        }
        var installationDir = store.Resolve($"installations/{operation.InstallationId}");
        if (Directory.Exists(installationDir) &&
            !File.Exists(Path.Combine(installationDir, "manifest.json")) &&
            !registry.Installations.Any(i =>
              string.Equals(i.InstallationId, operation.InstallationId, StringComparison.Ordinal)))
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
    var root = CanonicalRoot(store.Root);
    var operation = registry.Operations.FirstOrDefault(o => o.OperationId == operationId)
      ?? throw new ManifestException($"operation {operationId} is not in the registry");
    if (!string.Equals(operation.Root, root, StringComparison.Ordinal))
      throw new ManifestException(
        $"operation {operationId} is bound to root '{operation.Root}', not '{root}'; refusing to commit");
    if (operation.State == RegistryOperation.Committed)
      return;
    if (operation.State != RegistryOperation.Preparing)
      throw new ManifestException(
        $"operation {operationId} is '{operation.State}', not '{RegistryOperation.Preparing}'; refusing to commit");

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

  /// <summary>The active installation manifest a render/apply input unambiguously names: by the
  /// explicit id, or by the unique matching declaration. Null when none exists; an ambiguous
  /// auto-name is an error rather than an arbitrary choice.</summary>
  public static ManifestDocument? FindActiveManifest(
    ManifestDocument input, string root, HostRegistryDocument registry)
  {
    var store = new SecretStore(CanonicalRoot(root));
    ManifestDocument? LoadActive(RegistryInstallation record)
    {
      if (!string.Equals(record.State, "active", StringComparison.Ordinal)) return null;
      if (string.IsNullOrEmpty(record.InstallationId)) return null;
      var path = store.Resolve($"installations/{record.InstallationId}/manifest.json");
      if (!File.Exists(path)) return null;
      return ReadManifestFile(path);
    }

    if (!string.IsNullOrEmpty(input.InstallationId))
    {
      var record = registry.Installations.FirstOrDefault(i =>
        string.Equals(i.InstallationId, input.InstallationId, StringComparison.Ordinal));
      if (record is null) return null;
      var active = LoadActive(record);
      if (active is null) return null;
      EnsureSameDeclaration(active, input);
      return active;
    }

    var matches = new List<ManifestDocument>();
    foreach (var record in registry.Installations)
    {
      var active = LoadActive(record);
      if (active is null) continue;
      if (!DeclarationsMatch(active, input)) continue;
      matches.Add(active);
    }
    if (matches.Count > 1)
      throw new ManifestException(
        "more than one active installation matches this declaration: " +
        string.Join(", ", matches.Select(m => m.InstallationId)) +
        "; specify installationId to choose one");
    return matches.SingleOrDefault();
  }

  /// <summary>A rendered or materialized relative path must belong to this installation and to no
  /// other: the slot must be one of its own and every active path reservation covering the target
  /// must be owned by it.</summary>
  public static void EnsureInstallationOwnsPath(
    InstallationPlan plan, HostRegistryDocument registry, string relativePath)
  {
    if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
      throw new ManifestException($"'{relativePath}' is not a relative path inside the installation root");
    var normalized = relativePath.Replace('\\', '/');
    var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
      throw new ManifestException($"'{relativePath}' escapes the installation root");
    if (segments[0] == "installations" && segments.Length > 1)
    {
      if (!string.Equals(segments[1], plan.InstallationId, StringComparison.Ordinal))
        throw new ManifestException(
          $"path '{relativePath}' belongs to installation '{segments[1]}', not '{plan.InstallationId}'");
    }
    else if (segments[0] == "instances" && segments.Length > 1)
    {
      if (!plan.Instances.Any(i => string.Equals(i.Slot, segments[1], StringComparison.Ordinal)))
        throw new ManifestException(
          $"path '{relativePath}' belongs to slot '{segments[1]}', which is not part of installation '{plan.InstallationId}'");
    }
    else
    {
      throw new ManifestException(
        $"path '{relativePath}' is outside this installation's reserved directories");
    }

    var other = registry.ActiveReservations.FirstOrDefault(r =>
      r.Kind == ReservationKinds.Path &&
      !string.Equals(r.OwnerInstallationId, plan.InstallationId, StringComparison.Ordinal) &&
      HostRegistryDocument.PathsOverlap(normalized, r.Value));
    if (other is not null)
      throw new ManifestException(
        $"path '{relativePath}' is reserved by installation '{other.OwnerInstallationId}'; refusing to overwrite");
    var owned = registry.ActiveReservations.Any(r =>
      r.Kind == ReservationKinds.Path &&
      string.Equals(r.OwnerInstallationId, plan.InstallationId, StringComparison.Ordinal) &&
      HostRegistryDocument.PathsOverlap(normalized, r.Value));
    if (!owned)
      throw new ManifestException(
        $"path '{relativePath}' is not reserved to installation '{plan.InstallationId}'");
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
             (pair.First.Role == "site" || pair.First.MediaMtx == pair.Second.MediaMtx) &&
             pair.First.Tasks == pair.Second.Tasks);
  }

  private static List<(string Role, string? LocalName, bool? MediaMtx, string? Tasks)> Declarations(ManifestDocument manifest)
  {
    static string? NormalizeTasks(IEnumerable<string>? tasks) =>
      tasks is null ? null : string.Join(",", tasks.OrderBy(t => t, StringComparer.Ordinal));
    if (!string.IsNullOrEmpty(manifest.Profile) && manifest.Instances is not { Count: > 0 } ||
        manifest.Instances?.All(i => string.IsNullOrEmpty(i.Slot) && i.Resources is null) == true)
    {
      return manifest.Profile switch
      {
        "standalone" => [("site", "main", false, null), ("node", "main", true, null)],
        "site" => [("site", "main", false, null)],
        "node" => [("node", "main", true, null)],
        _ => (manifest.Instances ?? []).Select(i =>
          (i.Role, i.LocalName ?? "", i.MediaMtx, NormalizeTasks(i.Tasks))).OrderBy(x => x.Role == "site" ? 0 : 1)
          .ThenBy(x => x.Item2, StringComparer.Ordinal).ToList(),
      };
    }
    return (manifest.Instances ?? [])
      .Select(i => (i.Role, i.LocalName, i.MediaMtx, NormalizeTasks(i.Tasks)))
      .OrderBy(x => x.Role == "site" ? 0 : 1)
      .ThenBy(x => x.LocalName, StringComparer.Ordinal)
      .ToList();
  }
}
