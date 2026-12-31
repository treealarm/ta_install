using System.Text.Json;
using TaVms.Install;

var positional = new List<string>();
var trailing = new List<string>();
var options = new Dictionary<string, string>(StringComparer.Ordinal);
for (var i = 0; i < args.Length; i++)
{
  var arg = args[i];
  if (arg == "--")
  {
    for (var j = i + 1; j < args.Length; j++) trailing.Add(args[j]);
    break;
  }
  if (arg.StartsWith("--", StringComparison.Ordinal))
  {
    var eq = arg.IndexOf('=');
    if (eq > 0)
    {
      options[arg[2..eq]] = arg[(eq + 1)..];
    }
    else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) &&
             arg is not "--import-legacy")
    {
      options[arg[2..]] = args[++i];
    }
    else
    {
      options[arg[2..]] = "true";
    }
  }
  else
  {
    positional.Add(arg);
  }
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };

try
{
  if (positional.Count == 0 || positional[0] is "help" or "--help" or "-h")
  {
    Usage();
    return 0;
  }

  switch (positional[0])
  {
    case "version":
      Console.WriteLine("ta-install manifest format 1");
      return 0;

    case "validate":
    {
      if (positional.Count != 2) throw new ManifestException("usage: ta-install validate <manifest.json>");
      var manifest = ManifestReader.ParseFile(positional[1]);
      ValidateOnly(manifest);
      Console.WriteLine($"manifest ok: installationId={manifest.InstallationId ?? "<auto>"}");
      return 0;
    }

    case "plan":
    {
      if (positional.Count != 2) throw new ManifestException("usage: ta-install plan <manifest.json> [--registry <dir>] [--host <name>] [--root <dir>] [--import-legacy]");
      var manifest = ManifestReader.ParseFile(positional[1]);
      var registryDir = RegistryDir(options);
      var registry = HostRegistry.Load(registryDir);
      var hostName = options.GetValueOrDefault("host") ?? Environment.MachineName;
      var legacy = options.ContainsKey("import-legacy") || manifest.Instances?.Any(i => i.Legacy == true) == true;
      var planRoot = options.TryGetValue("root", out var planRootValue)
        ? Path.GetFullPath(planRootValue)
        : null;
      var result = InstallationPlanner.Plan(manifest, registry, new PlannerOptions(
        hostName, LegacyImport: legacy, AllowExistingInstallation: options.ContainsKey("allow-existing"),
        PortPolicy: PortPolicy.FromHost(), CheckHostPorts: options.ContainsKey("check-host-ports"),
        Root: planRoot));
      HostPreflight.Check(result.Plan, result.Manifest ?? manifest, new PreflightOptions(
        Root: planRoot, CheckPlatformBinaries: false, CheckRootWritable: false));
      Console.Write(PlanJson.Write(result.Plan));
      return 0;
    }

    case "apply":
    {
      if (positional.Count != 2)
        throw new ManifestException(
          "usage: ta-install apply <manifest.json> --registry <dir> --root <dir> [--host <name>] " +
          "[--import-legacy] [--provision] [--no-check-host-ports] [--output <manifest.json>]");
      var manifest = ManifestReader.ParseFile(positional[1]);
      var registryDir = RegistryDir(options);
      var root = options.TryGetValue("root", out var rootValue)
        ? Path.GetFullPath(rootValue)
        : throw new ManifestException("--root is required for apply");
      var hostName = options.GetValueOrDefault("host") ?? Environment.MachineName;
      var legacy = options.ContainsKey("import-legacy");
      var provision = options.ContainsKey("provision");
      var checkHostPorts = !options.ContainsKey("no-check-host-ports");
      var failStep = Environment.GetEnvironmentVariable("TAVMS_INSTALL_TEST_FAIL_STEP");
      var baseEnv = options.TryGetValue("base-env", out var baseEnvPath)
        ? ReadEnvFile(baseEnvPath)
        : null;
      var result = InstallationApplier.Apply(manifest, new ApplyOptions(
        registryDir, root, hostName, legacy, provision, checkHostPorts,
        StepHook: step =>
        {
          if (!string.IsNullOrEmpty(failStep) && step == failStep)
            throw new InvalidOperationException($"test hook: simulated failure after '{step}'");
        }, BaseEnv: baseEnv));
      if (options.TryGetValue("output", out var outputPath))
      {
        var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(outputPath, ManifestWriter.Write(result.Manifest));
      }
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        operationId = result.OperationId,
        installationId = result.Plan.InstallationId,
        profile = result.Plan.Profile,
        reusedExisting = result.ReusedExisting,
        instances = result.Plan.Instances.Select(i => new { role = i.Role, localName = i.LocalName, slot = i.Slot }),
      }, new JsonSerializerOptions { WriteIndented = true }));
      return 0;
    }

    case "render":
    {
      if (positional.Count != 2)
        throw new ManifestException(
          "usage: ta-install render <manifest.json> --platform compose|systemd|kubernetes|windows --root <dir> " +
          "[--out <dir>] [--registry <dir>] [--host <name>] [--base-env <file>] [--assets <dir>] " +
          "[--install-prefix <dir>] [--apply] [--check-host-ports] [--check-host] [--link-fixture <dir>]");
      var platform = options.GetValueOrDefault("platform")
        ?? throw new ManifestException("--platform is required for render: compose, systemd, kubernetes or windows");
      var root = options.TryGetValue("root", out var rootValue)
        ? InstallationApplier.CanonicalRoot(rootValue)
        : throw new ManifestException("--root is required for render");
      var outDir = options.TryGetValue("out", out var outValue)
        ? InstallationApplier.CanonicalRoot(outValue)
        : root;
      if (!string.Equals(outDir, root, StringComparison.Ordinal))
        throw new ManifestException(
          "--out must equal --root: rendered files reference the installation root's absolute paths");
      var registryDir = RegistryDir(options);
      var linkFixture = options.TryGetValue("link-fixture", out var fixtureDir)
        ? LinkFixture.Load(fixtureDir)
        : null;
      if (linkFixture is not null && platform != "compose")
        throw new ManifestException(
          "--link-fixture is supported with --platform compose only: the L4 forwarder belongs to the contour netns");
      var manifest = ManifestReader.ParseFile(positional[1]);
      ManifestValidation.ValidateDeclaration(manifest);
      ServiceCatalog.CheckPlatformSupport(manifest, platform);
      var hostName = options.GetValueOrDefault("host") ?? Environment.MachineName;
      var legacyImport = manifest.Instances?.Any(i => i.Legacy == true) == true;
      var checkHostPorts = options.ContainsKey("check-host-ports");
      var checkHost = options.ContainsKey("check-host");
      var apply = options.ContainsKey("apply");
      var installPrefix = options.GetValueOrDefault("install-prefix") ?? "/opt/treealarm/vms";
      var store = new SecretStore(root);
      var baseEnv = options.TryGetValue("base-env", out var baseEnvPath) ? ReadEnvFile(baseEnvPath) : null;
      var assetsDir = PlatformRenderers.FindAssetsDir(options.GetValueOrDefault("assets"));

      // Writing is allowed only for an unambiguously identified active installation: its
      // manifest and reservations already exist under the registry lock. --apply creates a
      // missing installation through the same Apply, so a render can never reserve nothing.
      var active = InstallationApplier.FindActiveManifest(manifest, root, HostRegistry.Load(registryDir));
      ManifestDocument effective;
      if (active is not null)
      {
        effective = active;
      }
      else if (apply)
      {
        var applied = InstallationApplier.Apply(manifest, new ApplyOptions(
          registryDir, root, hostName, LegacyImport: legacyImport, Provision: false,
          CheckHostPorts: checkHostPorts, BaseEnv: baseEnv, RequireServiceContracts: true));
        effective = applied.Manifest;
      }
      else
      {
        // A clean dry run: plan against a snapshot, write neither registry nor files.
        var dryPlan = InstallationPlanner.Plan(manifest, HostRegistry.Load(registryDir), new PlannerOptions(
          hostName, LegacyImport: legacyImport, AllowExistingInstallation: true,
          PortPolicy: PortPolicy.FromHost(), CheckHostPorts: checkHostPorts, Root: root));
        ServiceCatalog.CheckPlatformSupport(dryPlan.Plan, platform);
        HostPreflight.Check(dryPlan.Plan, dryPlan.Manifest ?? manifest, new PreflightOptions(
          Root: root, Platform: checkHost ? platform : null, InstallPrefix: installPrefix,
          CheckPlatformBinaries: checkHost, CheckRootWritable: false));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
          platform,
          dryRun = true,
          installationId = dryPlan.Plan.InstallationId,
          profile = dryPlan.Plan.Profile,
          outDir,
          instances = dryPlan.Plan.Instances.Select(i => new
          {
            role = i.Role,
            localName = i.LocalName,
            slot = i.Slot,
            mediaMtx = i.MediaMtx,
            services = i.Services.Count,
          }),
          files = Array.Empty<string>(),
        }, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
      }

      InstallationPlanResult planResult;
      IReadOnlyList<RenderedFile> files;
      using (HostRegistry.AcquireLock(registryDir))
      {
        var registry = HostRegistry.Load(registryDir);
        var current = InstallationApplier.FindActiveManifest(effective, root, registry)
          ?? throw new ManifestException(
            $"installation '{effective.InstallationId}' is not active under '{root}'; refusing to write");
        planResult = InstallationPlanner.Plan(current, registry, new PlannerOptions(
          hostName,
          LegacyImport: legacyImport,
          AllowExistingInstallation: true,
          PortPolicy: PortPolicy.FromHost(),
          CheckHostPorts: checkHostPorts,
          Root: root));
        ServiceCatalog.CheckPlatformSupport(planResult.Plan, platform);
        HostPreflight.Check(planResult.Plan, current, new PreflightOptions(
          Root: root, Platform: checkHost ? platform : null, InstallPrefix: installPrefix,
          CheckPlatformBinaries: checkHost, CheckRootWritable: true));
        if (apply)
        {
          ServiceMaterializer.EnsureSecrets(planResult.Plan, store);
          ServiceMaterializer.Materialize(planResult.Plan, store, baseEnv, root,
            platform, installPrefix, requireContracts: true);
          if (linkFixture is not null)
            LinkFixtureMaterializer.Materialize(planResult.Plan, store, linkFixture);
          switch (platform)
          {
            case "compose":
              ComposeMaterializer.Materialize(planResult.Plan,
                BuildContext(root, assetsDir, options, store, baseEnv, linkFixture), store);
              break;
            case "systemd":
              SystemdRenderer.SystemdMaterializer.Materialize(planResult.Plan,
                BuildContext(root, assetsDir, options, store, baseEnv, linkFixture), store);
              break;
            case "kubernetes":
              KubernetesMaterializer.Materialize(planResult.Plan,
                BuildContext(root, assetsDir, options, store, baseEnv, linkFixture), store);
              break;
            case "windows":
              WindowsRenderer.WindowsMaterializer.Materialize(planResult.Plan,
                BuildContext(root, assetsDir, options, store, baseEnv, linkFixture), store);
              break;
          }
        }
        var context = BuildContext(root, assetsDir, options, store, baseEnv, linkFixture);
        var renderer = PlatformRenderers.For(platform);
        files = renderer.Render(planResult.Plan, context);
        foreach (var file in files)
        {
          // The renderer output carries only the placeholder-bearing realm template; --apply
          // writes the deployed realm with the generated administrator secret right after.
          // Writing the placeholder over an already deployed realm would replace the file (and
          // its owner) on every render, locking the Keycloak service and backup task out.
          if (platform != "kubernetes" &&
              file.RelativePath.StartsWith("instances/", StringComparison.Ordinal) &&
              file.RelativePath.EndsWith("/config/keycloak-realm.json", StringComparison.Ordinal))
            continue;
          InstallationApplier.EnsureInstallationOwnsPath(planResult.Plan, registry, file.RelativePath);
          new SecretStore(outDir).WriteFile(file.RelativePath, file.Content,
            secret: platform == "kubernetes" || file.RelativePath.StartsWith("instances/", StringComparison.Ordinal) &&
              file.RelativePath.Contains("/dapr/", StringComparison.Ordinal));
        }
        if (apply && platform != "kubernetes")
          ServiceMaterializer.WriteKeycloakRealmFiles(planResult.Plan, store, assetsDir);
        if (options.ContainsKey("validate") && platform == "kubernetes")
          KubernetesRenderer.Validate(files, planResult.Plan);
      }
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        platform,
        installationId = planResult.Plan.InstallationId,
        profile = planResult.Plan.Profile,
        outDir,
        instances = planResult.Plan.Instances.Select(i => new
        {
          role = i.Role,
          localName = i.LocalName,
          slot = i.Slot,
          mediaMtx = i.MediaMtx,
          services = i.Services.Count,
        }),
        files = files.Select(f => f.RelativePath),
      }, new JsonSerializerOptions { WriteIndented = true }));
      return 0;
    }

    case "preflight":
    {
      if (positional.Count != 2)
        throw new ManifestException(
          "usage: ta-install preflight <manifest.json> --root <dir> [--platform compose|systemd|kubernetes|windows] " +
          "[--install-prefix <dir>] [--registry <dir>] [--host <name>] [--import-legacy] [--check-host-ports]");
      var manifest = ManifestReader.ParseFile(positional[1]);
      ManifestValidation.ValidateDeclaration(manifest);
      var root = options.TryGetValue("root", out var rootValue)
        ? InstallationApplier.CanonicalRoot(rootValue)
        : throw new ManifestException("--root is required for preflight");
      var platform = options.GetValueOrDefault("platform");
      if (platform is not null && platform is not ("compose" or "systemd" or "kubernetes" or "windows"))
        throw new ManifestException(
          $"unknown platform '{platform}': expected compose, systemd, kubernetes or windows");
      var registryDir = RegistryDir(options);
      var registry = HostRegistry.Load(registryDir);
      var hostName = options.GetValueOrDefault("host") ?? Environment.MachineName;
      var legacy = options.ContainsKey("import-legacy") ||
                   manifest.Instances?.Any(i => i.Legacy == true) == true;
      var planResult = InstallationPlanner.Plan(manifest, registry, new PlannerOptions(
        hostName, LegacyImport: legacy, AllowExistingInstallation: true,
        PortPolicy: PortPolicy.FromHost(), CheckHostPorts: options.ContainsKey("check-host-ports"),
        Root: root));
      HostPreflight.Check(planResult.Plan, planResult.Manifest, new PreflightOptions(
        Root: root, Platform: platform,
        InstallPrefix: options.GetValueOrDefault("install-prefix") ?? "/opt/treealarm/vms",
        CheckPlatformBinaries: platform is not null, CheckRootWritable: true));
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        ok = true,
        installationId = planResult.Plan.InstallationId,
        profile = planResult.Plan.Profile,
        root,
        platform,
      }, new JsonSerializerOptions { WriteIndented = true }));
      return 0;
    }

    case "backup":
    {
      var root = options.TryGetValue("root", out var rootValue)
        ? Path.GetFullPath(rootValue)
        : throw new ManifestException("--root is required for backup");
      var installation = options.GetValueOrDefault("installation")
        ?? throw new ManifestException("--installation is required for backup");
      var target = options.GetValueOrDefault("target")
        ?? throw new ManifestException("--target is required for backup");
      var period = options.GetValueOrDefault("period")
        ?? throw new ManifestException("--period is required for backup");
      var attempt = options.GetValueOrDefault("attempt")
        ?? throw new ManifestException("--attempt is required for backup");
      var role = ResolveBackupRole(options, root, installation);
      if (role == "node")
      {
        if (options.ContainsKey("barrier-version"))
          throw new ManifestException("--barrier-version is only valid for a Site backup");
        var nodeResult = NodeBackupTask.Backup(root, installation, target, period,
          cancellationToken: cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
          ok = nodeResult.Ok,
          bundlePath = nodeResult.BundlePath,
          error = nodeResult.Error,
        }, new JsonSerializerOptions { WriteIndented = false }));
        return nodeResult.Ok ? 0 : 1;
      }
      var versionText = options.GetValueOrDefault("barrier-version")
        ?? throw new ManifestException("--barrier-version is required for backup");
      if (!ulong.TryParse(versionText, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var barrierVersion) || barrierVersion == 0)
        throw new ManifestException("--barrier-version must be a positive integer");
      var result = SiteBackupTask.Backup(root, installation, target, period,
        barrier: new BackupBarrierProof(attempt, barrierVersion), cancellationToken: cancellation.Token);
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        ok = result.Ok,
        bundlePath = result.BundlePath,
        error = result.Error,
      }, new JsonSerializerOptions { WriteIndented = false }));
      return result.Ok ? 0 : 1;
    }

    case "verify-target":
    {
      var root = options.TryGetValue("root", out var rootValue)
        ? Path.GetFullPath(rootValue)
        : throw new ManifestException("--root is required for verify-target");
      var installation = options.GetValueOrDefault("installation")
        ?? throw new ManifestException("--installation is required for verify-target");
      var target = options.GetValueOrDefault("target")
        ?? throw new ManifestException("--target is required for verify-target");
      var role = ResolveBackupRole(options, root, installation);
      var result = role == "node"
        ? NodeBackupTask.VerifyTarget(root, installation, target)
        : SiteBackupTask.VerifyTarget(root, installation, target);
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        ok = result.Ok,
        error = result.Error,
      }, new JsonSerializerOptions { WriteIndented = false }));
      return result.Ok ? 0 : 1;
    }

    case "dispatch":
    {
      var spool = options.TryGetValue("spool", out var spoolValue)
        ? Path.GetFullPath(spoolValue)
        : throw new ManifestException("--spool is required for dispatch");
      var result = BackupTaskSpool.Dispatch(spool, trailing);
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        ok = result.Ok,
        bundlePath = result.BundlePath,
        error = result.Error,
      }, new JsonSerializerOptions { WriteIndented = false }));
      return result.Ok ? 0 : 1;
    }

    case "task-runner":
    {
      var root = options.TryGetValue("root", out var rootValue)
        ? Path.GetFullPath(rootValue)
        : throw new ManifestException("--root is required for task-runner");
      var installation = options.GetValueOrDefault("installation")
        ?? throw new ManifestException("--installation is required for task-runner");
      var spool = options.TryGetValue("spool", out var spoolValue)
        ? Path.GetFullPath(spoolValue)
        : throw new ManifestException("--spool is required for task-runner");
      BackupTaskSpool.RunPendingRequests(root, installation, spool);
      return 0;
    }

    case "restore":
    {
      var root = options.TryGetValue("root", out var rootValue)
        ? Path.GetFullPath(rootValue)
        : throw new ManifestException("--root is required for restore");
      var installation = options.GetValueOrDefault("installation")
        ?? throw new ManifestException("--installation is required for restore");
      var bundle = options.GetValueOrDefault("bundle")
        ?? throw new ManifestException("--bundle is required for restore");
      var keyFile = options.GetValueOrDefault("recovery-key-file")
        ?? throw new ManifestException("--recovery-key-file is required for restore");
      var role = ResolveBackupRole(options, root, installation);
      var result = role == "node"
        ? NodeBackupTask.Restore(root, bundle, keyFile, installation, cancellationToken: cancellation.Token)
        : SiteBackupTask.Restore(root, bundle, keyFile, installation, cancellationToken: cancellation.Token);
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        ok = result.Ok,
        verified = result.Verified,
        error = result.Error,
        siteId = result.SiteId,
        journalPath = result.JournalPath,
        missingFiles = result.MissingFiles,
      }, new JsonSerializerOptions { WriteIndented = false }));
      return result.Ok ? 0 : 1;
    }

    case "restore-admit":
    {
      var root = options.TryGetValue("root", out var rootValue)
        ? Path.GetFullPath(rootValue)
        : throw new ManifestException("--root is required for restore-admit");
      var installation = options.GetValueOrDefault("installation")
        ?? throw new ManifestException("--installation is required for restore-admit");
      var confirmIsolation = options.ContainsKey("confirm-isolation");
      var confirmAssignments = options.ContainsKey("confirm-assignments");
      var result = NodeBackupTask.AdmitRestore(root, installation, confirmIsolation, confirmAssignments);
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        ok = result.Ok,
        error = result.Error,
        state = result.Admission?.State ?? "",
      }, new JsonSerializerOptions { WriteIndented = false }));
      return result.Ok ? 0 : 1;
    }

    case "recover":
    {
      if (positional.Count != 1)
        throw new ManifestException("usage: ta-install recover --registry <dir> --root <dir>");
      var registryDir = RegistryDir(options);
      var root = options.TryGetValue("root", out var rootValue)
        ? Path.GetFullPath(rootValue)
        : throw new ManifestException("--root is required for recover");
      var result = InstallationApplier.Recover(registryDir, root);
      foreach (var id in result.Completed) Console.WriteLine($"completed {id}");
      foreach (var id in result.Aborted) Console.WriteLine($"aborted {id}");
      if (result.Completed.Count == 0 && result.Aborted.Count == 0)
        Console.WriteLine("nothing to recover");
      return 0;
    }

    case "reserve-instance-ports":
    {
      var apps = (options.GetValueOrDefault("apps") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
      if (apps.Length == 0)
        throw new ManifestException("--apps is required for reserve-instance-ports");
      var portsFile = options.GetValueOrDefault("ports-file")
        ?? throw new ManifestException("--ports-file is required for reserve-instance-ports");
      var registryDir = RegistryDir(options);
      var owner = options.GetValueOrDefault("owner") ?? "default";
      var prefix = options.GetValueOrDefault("prefix") ?? "instances";
      var start = ParseOption(options, "start", 5200);
      var limit = ParseOption(options, "limit", 32768);
      var block = ParseOption(options, "block", 5);
      var udpPorts = new List<InstanceUdpPort>();
      foreach (var entry in (options.GetValueOrDefault("udp-ports") ?? "")
                 .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
      {
        var colon = entry.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(entry[(colon + 1)..], out var udpPort))
          throw new ManifestException($"--udp-ports entry '{entry}' must be <app>:<port>");
        udpPorts.Add(new InstanceUdpPort(entry[..colon], udpPort));
      }
      var reserved = InstancePorts.Reserve(registryDir, owner, prefix, Path.GetFullPath(portsFile),
        apps, start, limit, block, udpPorts: udpPorts);
      Console.Write(JsonSerializer.Serialize(reserved, new JsonSerializerOptions
      {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
      }) + "\n");
      return 0;
    }

    case "status":
    {
      var registryDir = RegistryDir(options);
      var registry = HostRegistry.Load(registryDir);
      Console.Write(JsonSerializer.Serialize(registry, new JsonSerializerOptions
      {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
      }) + "\n");
      return 0;
    }

    case "slot":
    {
      if (positional.Count < 2)
        throw new ManifestException(
          "usage: ta-install slot verify|stop|uninstall|package-check|legacy-check [options]");
      return RunSlotCommand(positional[1], options);
    }

    case "import-legacy":
    {
      if (positional.Count != 3)
        throw new ManifestException("usage: ta-install import-legacy <home> <data> --installation-id <id> [--role standalone|core|node] [--registry <dir>] [--output <manifest.json>]");
      var installationId = options.GetValueOrDefault("installation-id")
        ?? throw new ManifestException("--installation-id is required for an explicit legacy import");
      var role = options.GetValueOrDefault("role");
      bool? mediaMtx = null;
      if (options.TryGetValue("media-mtx", out var mt))
        mediaMtx = mt is "1" or "true" or "yes";
      if (options.ContainsKey("no-mediamtx")) mediaMtx = false;
      var manifest = LegacyImporter.Import(positional[1], positional[2], installationId, role, mediaMtx);
      if (options.TryGetValue("output", out var output))
      {
        var dir = Path.GetDirectoryName(Path.GetFullPath(output));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(output, ManifestWriter.Write(manifest));
        Console.Error.WriteLine($"wrote {output}");
      }
      else
      {
        Console.Write(ManifestWriter.Write(manifest));
      }
      return 0;
    }

    default:
      throw new ManifestException($"unknown command '{positional[0]}'");
  }
}
catch (ManifestException ex)
{
  Console.Error.WriteLine($"error: {ex.Message}");
  return 1;
}
catch (Exception ex)
{
  Console.Error.WriteLine($"error: {ex.Message}");
  return 1;
}

static void ValidateOnly(ManifestDocument manifest) =>
  ManifestValidation.ValidateDeclaration(manifest);

static int RunSlotCommand(string command, Dictionary<string, string> options)
{
  var registryDir = RegistryDir(options);
  var json = new JsonSerializerOptions { WriteIndented = true };
  switch (command)
  {
    case "verify":
    {
      var paths = SlotPaths(options, registryDir);
      var files = PhysicalWindowsSlotFileSystem.Instance;
      var registry = WindowsSlotGuard.LoadRegistry(paths, files);
      var phase = options.GetValueOrDefault("phase") ?? "full";
      if (phase == "manifest")
      {
        var info = WindowsSlotGuard.VerifyManifestPhase(paths, files, registry);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
          ok = true,
          phase,
          installationId = info.InstallationId,
          slot = info.Slot,
          windowsService = info.WindowsService,
          controlPipe = info.ControlPipe,
          firewallGroup = info.FirewallGroup,
          registryKey = info.RegistryKey,
          manifest = paths.ManifestPath,
        }, json));
        return 0;
      }
      if (phase != "full")
        throw new ManifestException("--phase must be manifest or full");
      var context = WindowsSlotGuard.Verify(paths, files, registry);
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        ok = true,
        phase,
        installationId = context.Manifest.InstallationId,
        slot = context.Manifest.Slot,
        windowsService = context.Manifest.WindowsService,
        controlPipe = context.Manifest.ControlPipe,
        firewallGroup = context.Manifest.FirewallGroup,
        registryKey = context.Manifest.RegistryKey,
        manifest = paths.ManifestPath,
        instanceJson = paths.InstanceJsonPath,
        infrastructureJson = paths.InfrastructureJsonPath,
      }, json));
      return 0;
    }
    case "stop":
    case "uninstall":
    {
      var platform = options.GetValueOrDefault("platform");
      if (platform is "compose" or "systemd")
      {
        var root = options.GetValueOrDefault("root")
          ?? throw new ManifestException("--root is required for a Linux manifest slot");
        var installationId = options.GetValueOrDefault("installation")
          ?? throw new ManifestException("--installation is required for a Linux manifest slot");
        var slot = options.GetValueOrDefault("slot")
          ?? throw new ManifestException("--slot is required for a Linux manifest slot");
        var seconds = ParseOption(options, "timeout",
          (int)LinuxSlotOperations.DefaultStopTimeout.TotalSeconds);
        if (seconds <= 0) throw new ManifestException("--timeout must be a positive number of seconds");
        var timeout = TimeSpan.FromSeconds(seconds);
        var linuxActions = new LinuxSlotActions();
        var linuxResult = command == "stop"
          ? LinuxSlotOperations.StopSlot(root, installationId, slot, registryDir, platform, linuxActions,
            stopTimeout: timeout)
          : LinuxSlotOperations.UninstallSlot(root, installationId, slot, registryDir, platform, linuxActions,
            stopTimeout: timeout);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
          ok = true,
          platform = linuxResult.Platform,
          installationId = linuxResult.Manifest.InstallationId,
          slot = linuxResult.Manifest.Slot,
          role = linuxResult.Manifest.Role,
          composeProject = linuxResult.Manifest.ComposeProject,
          systemdPrefix = linuxResult.Manifest.SystemdPrefix,
          dataRoot = linuxResult.DataRoot,
          otherSlots = linuxResult.Manifest.OtherSlots,
        }, json));
        return 0;
      }
      if (platform is not null && platform != "windows")
        throw new ManifestException("--platform must be windows, compose or systemd for a slot command");
      var paths = SlotPaths(options, registryDir);
      var secondsWindows = ParseOption(options, "timeout",
        (int)WindowsSlotOperations.DefaultStopTimeout.TotalSeconds);
      if (secondsWindows <= 0) throw new ManifestException("--timeout must be a positive number of seconds");
      var timeoutWindows = TimeSpan.FromSeconds(secondsWindows);
      var windowsActions = new WindowsSlotActions();
      var windowsResult = command == "stop"
        ? WindowsSlotOperations.StopSlot(paths.Root, paths.InstallationId, paths.Slot, paths.RegistryDir,
          windowsActions, stopTimeout: timeoutWindows)
        : WindowsSlotOperations.UninstallSlot(paths.Root, paths.InstallationId, paths.Slot, paths.RegistryDir,
          windowsActions, stopTimeout: timeoutWindows);
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        ok = true,
        installationId = windowsResult.Context.Manifest.InstallationId,
        slot = windowsResult.Context.Manifest.Slot,
        windowsService = windowsResult.Context.Manifest.WindowsService,
        otherSlots = windowsResult.OtherSlotsInInstallation,
      }, json));
      return 0;
    }
    case "package-check":
    {
      var registry = HostRegistry.Load(registryDir);
      var installationId = options.GetValueOrDefault("installation");
      var slot = options.GetValueOrDefault("slot");
      string? serviceName = null;
      if (!string.IsNullOrEmpty(installationId) || !string.IsNullOrEmpty(slot))
      {
        if (string.IsNullOrEmpty(installationId) || string.IsNullOrEmpty(slot))
          throw new ManifestException("--installation and --slot are required together");
        var root = options.GetValueOrDefault("root")
          ?? throw new ManifestException("--root is required when checking a slot pair");
        var paths = WindowsSlotPaths.Resolve(root, installationId, slot, registryDir);
        var context = WindowsSlotGuard.Verify(paths, PhysicalWindowsSlotFileSystem.Instance, registry);
        serviceName = context.Manifest.WindowsService;
      }
      var blockers = WindowsSlotGuard.PackageRemovalBlockers(
        registry, WindowsRegistryServiceState.Instance, installationId, slot, serviceName);
      if (blockers.Count > 0)
        throw new ManifestException("cannot remove the shared package: " + string.Join("; ", blockers));
      Console.WriteLine(JsonSerializer.Serialize(new { ok = true }, json));
      return 0;
    }
    case "legacy-check":
    {
      var registry = HostRegistry.Load(registryDir);
      var blockers = WindowsSlotGuard.LegacyUninstallBlockers(
        registry, WindowsRegistryServiceState.Instance);
      if (blockers.Count > 0)
        throw new ManifestException(
          "Manifest slots are still installed (" + string.Join(", ", blockers) +
          "): uninstall each slot before removing the shared package");
      Console.WriteLine(JsonSerializer.Serialize(new { ok = true }, json));
      return 0;
    }
    default:
      throw new ManifestException($"unknown slot command '{command}'");
  }
}

static WindowsSlotPaths SlotPaths(Dictionary<string, string> options, string registryDir)
{
  var root = options.GetValueOrDefault("root")
    ?? throw new ManifestException("--root is required for a Windows manifest slot");
  var installationId = options.GetValueOrDefault("installation")
    ?? throw new ManifestException("--installation is required for a Windows manifest slot");
  var slot = options.GetValueOrDefault("slot")
    ?? throw new ManifestException("--slot is required for a Windows manifest slot");
  return WindowsSlotPaths.Resolve(root, installationId, slot, registryDir);
}

static string ResolveBackupRole(Dictionary<string, string> options, string root, string installation)
{
  var explicitRole = options.GetValueOrDefault("role");
  if (explicitRole is not null && explicitRole is not ("site" or "node"))
    throw new ManifestException("--role must be site or node");
  var manifestPath = Path.Combine(root, "installations", installation, "manifest.json");
  var hasSite = false;
  var hasNode = false;
  if (File.Exists(manifestPath))
  {
    var doc = InstallationApplier.ReadManifestFile(manifestPath);
    hasSite = doc.Instances?.Any(i => i.Role == "site" && i.Resources is not null) == true;
    hasNode = doc.Instances?.Any(i => i.Role == "node" && i.Resources is not null) == true;
  }
  if (explicitRole is not null) return explicitRole;
  if (hasNode && !hasSite) return "node";
  if (hasSite) return "site";
  if (hasNode) return "node";
  throw new ManifestException(
    $"installation '{installation}' has no Site or Node instance with materialized resources");
}

static string RegistryDir(Dictionary<string, string> options)
{
  if (options.TryGetValue("registry", out var registry)) return Path.GetFullPath(registry);
  var env = Environment.GetEnvironmentVariable("TAVMS_REGISTRY_DIR");
  if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
  return OperatingSystem.IsWindows()
    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TreeAlarm", "Registry")
    : "/var/lib/treealarm/registry";
}

static RenderContext BuildContext(
  string root, string assetsDir, Dictionary<string, string> options, SecretStore store,
  Dictionary<string, string>? baseEnv, LinkFixture? linkFixture = null) => new()
  {
    Root = root,
    InstallPrefix = options.GetValueOrDefault("install-prefix") ?? "/opt/treealarm/vms",
    AssetsDir = assetsDir,
    ReadSecret = store.TryReadSecret,
    BaseEnv = baseEnv,
    LinkFixture = linkFixture,
  };

static Dictionary<string, string> ReadEnvFile(string path)
{
  var env = new Dictionary<string, string>(StringComparer.Ordinal);
  foreach (var raw in File.ReadAllLines(path))
  {
    var line = raw.Trim();
    if (line.Length == 0 || line.StartsWith('#')) continue;
    var eq = line.IndexOf('=');
    if (eq <= 0) continue;
    var key = line[..eq].Trim();
    var value = line[(eq + 1)..].Trim();
    if (value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\''))
      value = value[1..^1];
    else
    {
      var comment = value.IndexOf(" #", StringComparison.Ordinal);
      if (comment >= 0) value = value[..comment].TrimEnd();
    }
    env[key] = value;
  }
  return env;
}

static int ParseOption(Dictionary<string, string> options, string name, int fallback) =>
  options.TryGetValue(name, out var raw)
    ? int.TryParse(raw, out var value) ? value : throw new ManifestException($"--{name} must be an integer")
    : fallback;

static void Usage()
{
  Console.WriteLine("""
    ta-install — installation manifest v1 (plan 47a)

    usage:
      ta-install validate <manifest.json>
      ta-install plan <manifest.json> [--registry <dir>] [--host <name>] [--import-legacy] [--allow-existing]
      ta-install apply <manifest.json> --root <dir> [--registry <dir>] [--provision] [--base-env <file>]
      ta-install render <manifest.json> --platform compose|systemd|kubernetes --root <dir>
                        [--out <dir>] [--apply] [--validate] [--base-env <file>] [--assets <dir>]
                        [--install-prefix <dir>] [--registry <dir>] [--host <name>]
                        [--link-fixture <dir>] (plan 47c test fixture, compose only)
      ta-install preflight <manifest.json> --root <dir>
                        [--platform compose|systemd|kubernetes|windows]
                        [--install-prefix <dir>] [--registry <dir>] [--host <name>]
                        [--import-legacy] [--check-host-ports]
      ta-install recover --root <dir> [--registry <dir>]
      ta-install backup --root <dir> --installation <id> --target <dir> --period <key>
                        --attempt <id> [--barrier-version <n>] [--role site|node]
      ta-install verify-target --root <dir> --installation <id> --target <dir> [--role site|node]
      ta-install dispatch --spool <dir> -- backup|verify-target --root <dir> --installation <id> --target <dir> [--period <key> --attempt <id> [--barrier-version <n>] [--role site|node]]
      ta-install task-runner --root <dir> --installation <id> --spool <dir>
      ta-install restore --root <dir> --installation <id> --bundle <file> --recovery-key-file <file> [--role site|node]
      ta-install restore-admit --root <dir> --installation <id> --confirm-isolation --confirm-assignments
      ta-install import-legacy <home> <data> --installation-id <id> [--role standalone|core|node]
                                [--media-mtx true|false | --no-mediamtx] [--output <manifest.json>]
      ta-install slot verify --root <dir> --installation <id> --slot <slot> [--registry <dir>]
                             [--phase manifest|full]
      ta-install slot stop --root <dir> --installation <id> --slot <slot> [--registry <dir>] [--timeout <seconds>] [--platform compose|systemd]
      ta-install slot uninstall --root <dir> --installation <id> --slot <slot> [--registry <dir>] [--timeout <seconds>] [--platform compose|systemd]
      ta-install slot package-check [--root <dir> --installation <id> --slot <slot>] [--registry <dir>]
      ta-install slot legacy-check [--registry <dir>]
    """);
}
