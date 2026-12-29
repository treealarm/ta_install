using System.Text.Json;
using TaVms.Install;

var positional = new List<string>();
var options = new Dictionary<string, string>(StringComparer.Ordinal);
for (var i = 0; i < args.Length; i++)
{
  var arg = args[i];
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
      var result = InstallationPlanner.Plan(manifest, registry, new PlannerOptions(
        hostName, LegacyImport: legacy, AllowExistingInstallation: options.ContainsKey("allow-existing"),
        PortPolicy: PortPolicy.FromHost(), CheckHostPorts: options.ContainsKey("check-host-ports")));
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
          "[--install-prefix <dir>] [--apply] [--check-host-ports] [--link-fixture <dir>]");
      var platform = options.GetValueOrDefault("platform")
        ?? throw new ManifestException("--platform is required for render: compose, systemd, kubernetes or windows");
      var root = options.TryGetValue("root", out var rootValue)
        ? Path.GetFullPath(rootValue)
        : throw new ManifestException("--root is required for render");
      var outDir = options.TryGetValue("out", out var outValue) ? Path.GetFullPath(outValue) : root;
      if (!string.Equals(outDir.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.Ordinal))
        throw new ManifestException(
          "--out must equal --root: rendered files reference the installation root's absolute paths");
      var registryDir = RegistryDir(options);
      var registry = HostRegistry.Load(registryDir);
      var linkFixture = options.TryGetValue("link-fixture", out var fixtureDir)
        ? LinkFixture.Load(fixtureDir)
        : null;
      if (linkFixture is not null && platform != "compose")
        throw new ManifestException(
          "--link-fixture is supported with --platform compose only: the L4 forwarder belongs to the contour netns");
      var manifest = ManifestReader.ParseFile(positional[1]);
      var hasStored = manifest.Instances?.Any(i => !string.IsNullOrEmpty(i.Slot) || i.Resources is not null) == true;
      if (!hasStored && manifest.InstallationId is { Length: > 0 } declaredId)
      {
        var activePath = new SecretStore(root).Resolve($"installations/{declaredId}/manifest.json");
        if (File.Exists(activePath))
        {
          var active = InstallationApplier.ReadManifestFile(activePath);
          manifest = active;
        }
      }
      var hostName = options.GetValueOrDefault("host") ?? Environment.MachineName;
      var planResult = InstallationPlanner.Plan(manifest, registry, new PlannerOptions(
        hostName,
        LegacyImport: manifest.Instances?.Any(i => i.Legacy == true) == true,
        AllowExistingInstallation: true,
        PortPolicy: PortPolicy.FromHost(),
        CheckHostPorts: options.ContainsKey("check-host-ports")));
      var store = new SecretStore(root);
      var baseEnv = options.TryGetValue("base-env", out var baseEnvPath) ? ReadEnvFile(baseEnvPath) : null;
      var assetsDir = PlatformRenderers.FindAssetsDir(options.GetValueOrDefault("assets"));
      var apply = options.ContainsKey("apply");
      if (apply)
      {
        ServiceMaterializer.EnsureSecrets(planResult.Plan, store);
        ServiceMaterializer.Materialize(planResult.Plan, store, baseEnv);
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
      var files = renderer.Render(planResult.Plan, context);
      foreach (var file in files)
      {
        new SecretStore(outDir).WriteFile(file.RelativePath, file.Content,
          secret: platform == "kubernetes" || file.RelativePath.StartsWith("instances/", StringComparison.Ordinal) &&
            file.RelativePath.Contains("/dapr/", StringComparison.Ordinal));
      }
      if (apply && platform != "kubernetes")
        ServiceMaterializer.WriteKeycloakRealmFiles(planResult.Plan, store, assetsDir);
      if (options.ContainsKey("validate") && platform == "kubernetes")
        KubernetesRenderer.Validate(files, planResult.Plan);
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
      var result = SiteBackupTask.Backup(root, installation, target, period);
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        ok = result.Ok,
        bundlePath = result.BundlePath,
        error = result.Error,
      }, new JsonSerializerOptions { WriteIndented = false }));
      return result.Ok ? 0 : 1;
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
      var result = SiteBackupTask.Restore(root, bundle, keyFile, installation);
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        ok = result.Ok,
        verified = result.Verified,
        error = result.Error,
        siteId = result.SiteId,
        journalPath = result.JournalPath,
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
      var reserved = InstancePorts.Reserve(registryDir, owner, prefix, Path.GetFullPath(portsFile),
        apps, start, limit, block);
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

static void ValidateOnly(ManifestDocument manifest)
{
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
  if (manifest.Instances is not null)
  {
    var names = new HashSet<(string, string)>();
    foreach (var instance in manifest.Instances)
    {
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
    }
  }
  if (manifest.InstallationId is { Length: > 0 })
    Slug.Require(manifest.InstallationId, "installationId");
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
      ta-install recover --root <dir> [--registry <dir>]
      ta-install backup --root <dir> --installation <id> --target <dir> --period <key>
      ta-install restore --root <dir> --installation <id> --bundle <file> --recovery-key-file <file>
      ta-install import-legacy <home> <data> --installation-id <id> [--role standalone|core|node]
                                [--media-mtx true|false | --no-mediamtx] [--output <manifest.json>]
    """);
}
