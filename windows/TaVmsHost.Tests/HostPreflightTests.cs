using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class HostPreflightTests : IDisposable
{
  private const string HostName = "pc-01";
  private const string InstallationId = "pc-1";
  // Preflight canonicalizes paths with the host OS rules, which the analyzer stays on even when
  // FakeHost simulates Linux, so the fixture root has to be a valid path on the test host.
  private static readonly string ParentPath =
    OperatingSystem.IsWindows() ? @"C:\preflight" : "/preflight";
  private static readonly string RootPath = Path.Combine(ParentPath, "root");
  private const long FreeBytesOnParent = 1024;
  private const string Prefix = "/opt/treealarm/vms";
  private readonly string _work = Directory.CreateTempSubdirectory("tavms-preflight").FullName;

  public void Dispose()
  {
    try { Directory.Delete(_work, true); } catch (IOException) { }
  }

  private static ManifestDocument Parse(string json) => ManifestReader.Parse(json);

  private static (InstallationPlan Plan, ManifestDocument Manifest) Plan(string json)
  {
    var manifest = Parse(json);
    var result = InstallationPlanner.Plan(manifest, new HostRegistryDocument(),
      new PlannerOptions(HostName, Root: RootPath));
    return (result.Plan, result.Manifest);
  }

  private static ManifestException Refused(
    InstallationPlan plan, ManifestDocument manifest, PreflightOptions options, PreflightHost host)
  {
    return Assert.Throws<ManifestException>(() => HostPreflight.Check(plan, manifest, options, host));
  }

  private sealed class FakeHost : PreflightHost
  {
    public bool Windows { get; set; }
    public bool Writable { get; set; } = true;
    public HashSet<string> Files { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Dirs { get; } = new(StringComparer.Ordinal) { ParentPath };
    public HashSet<string> Executables { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Accessible { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, long> FreeBytes { get; } = new(StringComparer.Ordinal) { [ParentPath] = FreeBytesOnParent };
    public List<string> Paths { get; } = [];
    public Dictionary<string, List<string>> Entries { get; } = new(StringComparer.Ordinal);

    public override bool IsWindows => Windows;
    public override bool FileExists(string path) => Files.Contains(path);
    public override bool DirectoryExists(string path) => Dirs.Contains(path);
    public override bool IsExecutable(string path) => Executables.Contains(path);
    public override bool CanAccessReadWrite(string path) => Accessible.Contains(path);
    public override bool CanWriteDirectory(string path) => Dirs.Contains(path) && Writable;
    public override long AvailableFreeBytes(string existingPath) =>
      FreeBytes.TryGetValue(existingPath, out var bytes)
        ? bytes
        : throw new IOException($"no free-space data for {existingPath}");
    public override IReadOnlyList<string> PathDirectories => Paths;
    public override IReadOnlyList<string> FindEntries(string directory, string pattern) =>
      Entries.TryGetValue(directory, out var entries) ? entries : [];
  }

  [Fact]
  public void Disk_reserve_and_root_writability_are_checked_with_the_installation_owner()
  {
    var (plan, manifest) = Plan("""
      { "formatVersion": 1, "installationId": "pc-1", "profile": "site",
        "requirements": { "freeDiskBytes": 2048 } }
      """);
    var host = new FakeHost();
    var error = Refused(plan, manifest, new PreflightOptions(Root: RootPath), host);
    Assert.Contains($"installation '{InstallationId}'", error.Message);
    Assert.Contains(ParentPath, error.Message);
    Assert.Contains(FreeBytesOnParent.ToString(), error.Message);
    Assert.Contains("2048", error.Message);

    host.FreeBytes[ParentPath] = 8192;
    HostPreflight.Check(plan, manifest, new PreflightOptions(Root: RootPath), host);

    host.Writable = false;
    var readonlyError = Refused(plan, manifest, new PreflightOptions(Root: RootPath), host);
    Assert.Contains("not writable", readonlyError.Message);

    // A dry run that does not write and has no disk reserve has no root filesystem check.
    var (plainPlan, plainManifest) = Plan(
      """{ "formatVersion": 1, "installationId": "pc-1", "profile": "site" }""");
    HostPreflight.Check(plainPlan, plainManifest,
      new PreflightOptions(Root: RootPath, CheckRootWritable: false), new FakeHost());
  }

  [Fact]
  public void Executables_resolve_in_path_or_relative_to_root_and_must_be_executable()
  {
    var (plan, manifest) = Plan("""
      { "formatVersion": 1, "installationId": "pc-1", "profile": "site",
        "requirements": {
          "executables": ["tool", "bin/helper", "/opt/fixed/runner"]
        } }
      """);
    var pathDir = OperatingSystem.IsWindows() ? @"C:\tools\bin" : "/usr/bin";
    var optBin = OperatingSystem.IsWindows() ? @"C:\opt\bin" : "/opt/bin";
    var fixedRunner = Path.GetFullPath("/opt/fixed/runner");
    var tool = Path.Combine(optBin, "tool");
    var host = new FakeHost { Paths = { pathDir, optBin } };
    var error = Refused(plan, manifest, new PreflightOptions(Root: RootPath), host);
    Assert.Contains("'tool'", error.Message);
    Assert.Contains("bin/helper", error.Message);
    Assert.Contains("/opt/fixed/runner", error.Message);

    host.Executables.Add(tool);
    host.Executables.Add(Path.Combine(RootPath, "bin", "helper"));
    host.Executables.Add(fixedRunner);
    HostPreflight.Check(plan, manifest, new PreflightOptions(Root: RootPath), host);

    host.Executables.Remove(tool);
    host.Files.Add(tool);
    var notExecutable = Refused(plan, manifest, new PreflightOptions(Root: RootPath), host);
    Assert.Contains("'tool'", notExecutable.Message);
  }

  [Fact]
  public void Hardware_capabilities_and_device_paths_are_checked()
  {
    var (plan, manifest) = Plan("""
      { "formatVersion": 1, "installationId": "pc-1", "profile": "site",
        "requirements": { "hardware": ["dri", "nvidia", "gpu", "/dev/fake/encoder"] } }
      """);
    var host = new FakeHost();
    var missing = Refused(plan, manifest, new PreflightOptions(Root: RootPath), host);
    Assert.Contains("'dri'", missing.Message);
    Assert.Contains("/dev/dri/renderD*", missing.Message);
    Assert.Contains("'nvidia'", missing.Message);
    Assert.Contains("/dev/fake/encoder", missing.Message);

    var binDir = OperatingSystem.IsWindows() ? @"C:\tools\bin" : "/usr/local/bin";
    var devicePath = Path.GetFullPath("/dev/fake/encoder");
    host.Entries["/dev/dri"] = ["/dev/dri/renderD128"];
    host.Accessible.Add("/dev/dri/renderD128");
    host.Paths.Add(binDir);
    host.Executables.Add(Path.Combine(binDir, "nvidia-smi"));
    host.Files.Add(devicePath);
    host.Accessible.Add(devicePath);
    HostPreflight.Check(plan, manifest, new PreflightOptions(Root: RootPath), host);

    host.Accessible.Remove(devicePath);
    var denied = Refused(plan, manifest, new PreflightOptions(Root: RootPath), host);
    Assert.Contains("not accessible read/write", denied.Message);

    var (unknownPlan, unknownManifest) = Plan("""
      { "formatVersion": 1, "installationId": "pc-1", "profile": "site",
        "requirements": { "hardware": ["quantum"] } }
      """);
    Assert.Contains("unknown hardware capability", Refused(
      unknownPlan, unknownManifest, new PreflightOptions(Root: RootPath), new FakeHost()).Message);

    var (mfPlan, mfManifest) = Plan("""
      { "formatVersion": 1, "installationId": "pc-1", "profile": "site",
        "requirements": { "hardware": ["media-foundation"] } }
      """);
    Assert.Contains("only available on Windows", Refused(
      mfPlan, mfManifest, new PreflightOptions(Root: RootPath), new FakeHost()).Message);
    HostPreflight.Check(mfPlan, mfManifest, new PreflightOptions(Root: RootPath),
      new FakeHost { Windows = true });
  }

  [Fact]
  public void Systemd_platform_binaries_are_required_under_the_install_prefix()
  {
    var (sitePlan, siteManifest) = Plan(
      """{ "formatVersion": 1, "installationId": "pc-1", "profile": "site" }""");
    var host = new FakeHost();
    string P(string relative) => Prefix + "/" + relative;
    string[] common =
    [
      P("pgsql/bin/postgres"), P("pgsql/bin/initdb"), P("pgsql/bin/psql"),
      P("pgsql/bin/pg_isready"), P("rabbitmq/sbin/rabbitmq-server"), P("dapr/daprd"),
      P("keycloak/bin/kc.sh"), P("jre/bin/java"), P("ta-install"),
      P("dotnet/VmsCfg/VmsCfg"), P("dotnet/VmsMap/VmsMap"), P("dotnet/VmsUtils/VmsUtils"),
      P("dotnet/VmsSingleton/VmsSingleton"),
      P("dotnet/VmsPtzTrackingSingleton/VmsPtzTrackingSingleton"),
      P("dotnet/VmsLogger/VmsLogger"), P("dotnet/web_srv.Server/web_srv.Server"),
    ];
    var options = new PreflightOptions(Root: RootPath, Platform: "systemd",
      InstallPrefix: Prefix, CheckRootWritable: true);
    var error = Refused(sitePlan, siteManifest, options, host);
    Assert.Contains("pgsql/bin/postgres", error.Message);
    Assert.Contains(P("dotnet/VmsCfg/VmsCfg"), error.Message);
    Assert.DoesNotContain("dapr/placement", error.Message);
    Assert.DoesNotContain("mediamtx/mediamtx", error.Message);

    foreach (var executable in common) host.Executables.Add(executable);
    host.Files.Add(P("scripts/prepare-databases.sh"));
    HostPreflight.Check(sitePlan, siteManifest, options, host);

    host.Executables.Remove(P("dotnet/VmsCfg/VmsCfg"));
    var serviceError = Refused(sitePlan, siteManifest, options, host);
    Assert.Contains("service 'vmscfg'", serviceError.Message);
  }

  [Fact]
  public void Node_platform_binaries_add_placement_and_only_enabled_mediamtx()
  {
    var (plan, manifest) = Plan(
      """{ "formatVersion": 1, "installationId": "pc-1", "profile": "node" }""");
    var host = new FakeHost();
    string P(string relative) => Prefix + "/" + relative;
    string[] required =
    [
      P("pgsql/bin/postgres"), P("pgsql/bin/initdb"), P("pgsql/bin/psql"),
      P("pgsql/bin/pg_isready"), P("rabbitmq/sbin/rabbitmq-server"), P("dapr/daprd"),
      P("dapr/placement"), P("mediamtx/mediamtx"),
      P("vms/vms"), P("dotnet/VmsFs/VmsFs"), P("dotnet/VmsOnvif/VmsOnvif"),
      P("dotnet/VmsOnvifActors/VmsOnvifActors"), P("dotnet/VmsLogger/VmsLogger"),
      P("dotnet/VmsAnalytics/VmsAnalytics"), P("dotnet/VmsSingleton/VmsSingleton"),
      P("dotnet/VmsCfg/VmsCfg"),
    ];
    var options = new PreflightOptions(Root: RootPath, Platform: "systemd",
      InstallPrefix: Prefix, CheckRootWritable: true);
    foreach (var executable in required.Where(p => !p.EndsWith("/dapr/placement", StringComparison.Ordinal) &&
                 !p.EndsWith("/mediamtx/mediamtx", StringComparison.Ordinal)))
      host.Executables.Add(executable);
    host.Files.Add(P("scripts/prepare-databases.sh"));
    var error = Refused(plan, manifest, options, host);
    Assert.Contains("dapr/placement", error.Message);
    Assert.Contains("mediamtx/mediamtx", error.Message);
    Assert.Contains($"installation '{InstallationId}'", error.Message);

    host.Executables.Add(P("dapr/placement"));
    host.Executables.Add(P("mediamtx/mediamtx"));
    HostPreflight.Check(plan, manifest, options, host);
  }

  [Fact]
  public void Node_tasks_add_the_worker_and_roi_binaries_to_the_platform_check()
  {
    var (plan, manifest) = Plan("""
{ "formatVersion": 1, "installationId": "pc-1", "instances": [
  { "role": "node", "localName": "east", "mediaMtx": false,
    "tasks": ["analytics", "roi"] }
] }
""");
    var host = new FakeHost();
    string P(string relative) => Prefix + "/" + relative;
    foreach (var file in new[]
             {
               "pgsql/bin/postgres", "pgsql/bin/initdb", "pgsql/bin/psql", "pgsql/bin/pg_isready",
               "rabbitmq/sbin/rabbitmq-server", "dapr/daprd", "dapr/placement",
               "vms/vms", "dotnet/VmsFs/VmsFs", "dotnet/VmsOnvif/VmsOnvif",
               "dotnet/VmsOnvifActors/VmsOnvifActors", "dotnet/VmsLogger/VmsLogger",
               "dotnet/VmsAnalytics/VmsAnalytics", "dotnet/VmsSingleton/VmsSingleton",
               "dotnet/VmsCfg/VmsCfg",
             })
      host.Executables.Add(P(file));
    host.Files.Add(P("scripts/prepare-databases.sh"));
    var options = new PreflightOptions(Root: RootPath, Platform: "systemd",
      InstallPrefix: Prefix, CheckRootWritable: true);
    var missing = Refused(plan, manifest, options, host);
    Assert.Contains(P("roitrc/roitrc"), missing.Message);
    Assert.Contains(P("video_a/analytics-worker"), missing.Message);
    host.Executables.Add(P("roitrc/roitrc"));
    host.Executables.Add(P("video_a/analytics-worker"));
    HostPreflight.Check(plan, manifest, options, host);
  }

  [Fact]
  public void Compose_platform_requires_docker_and_kubernetes_does_not()
  {
    var (plan, manifest) = Plan(
      """{ "formatVersion": 1, "installationId": "pc-1", "profile": "site" }""");
    var host = new FakeHost();
    var options = new PreflightOptions(Root: RootPath, Platform: "compose",
      CheckRootWritable: true);
    Assert.Contains("docker", Refused(plan, manifest, options, host).Message);
    var pathDir = OperatingSystem.IsWindows() ? @"C:\tools\bin" : "/usr/bin";
    host.Paths.Add(pathDir);
    host.Executables.Add(Path.Combine(pathDir, "docker"));
    HostPreflight.Check(plan, manifest, options, host);
    HostPreflight.Check(plan, manifest,
      new PreflightOptions(Root: RootPath, Platform: "kubernetes"), new FakeHost());
  }

  [Fact]
  public void Apply_refuses_unmet_requirements_before_any_reservation_or_file()
  {
    var registry = Path.Combine(_work, "registry");
    var root = Path.Combine(_work, "root");
    var manifest = Parse($$"""
      { "formatVersion": 1, "installationId": "pc-1", "profile": "site",
        "requirements": {
          "freeDiskBytes": {{long.MaxValue}},
          "executables": ["/nonexistent/preflight-tool"],
          "hardware": ["/nonexistent/preflight-device"]
        } }
      """);
    var error = Assert.Throws<ManifestException>(() => InstallationApplier.Apply(
      manifest, new ApplyOptions(registry, root, HostName, CheckHostPorts: false,
        Environment: _ => null)));
    Assert.Contains("host preflight failed", error.Message);
    Assert.Contains($"installation '{InstallationId}'", error.Message);
    Assert.Contains("bytes free", error.Message);
    Assert.Contains("/nonexistent/preflight-tool", error.Message);
    Assert.Contains("/nonexistent/preflight-device", error.Message);
    Assert.False(File.Exists(Path.Combine(registry, "registry.json")));
    Assert.False(Directory.Exists(root));
    Assert.Empty(HostRegistry.Load(registry).Operations);
  }

  [Fact]
  public void Manifest_requirements_are_validated_strictly()
  {
    Assert.Throws<ManifestException>(() => ManifestValidation.ValidateDeclaration(Parse("""
      { "formatVersion": 1, "profile": "site", "requirements": { "freeDiskBytes": 0 } }
      """)));
    Assert.Throws<ManifestException>(() => ManifestValidation.ValidateDeclaration(Parse("""
      { "formatVersion": 1, "profile": "site", "requirements": { "executables": [" "] } }
      """)));
    Assert.Throws<ManifestException>(() => ManifestValidation.ValidateDeclaration(Parse("""
      { "formatVersion": 1, "profile": "site", "requirements": { "hardware": [""] } }
      """)));
    Assert.Throws<ManifestException>(() => ManifestReader.Parse("""
      { "formatVersion": 1, "profile": "site", "requirements": { "surprise": 1 } }
      """));
  }

  [Fact]
  public void Normalized_manifest_keeps_requirements_for_repeat_apply()
  {
    var manifest = Parse("""
      { "formatVersion": 1, "installationId": "pc-1", "profile": "site",
        "requirements": { "freeDiskBytes": 4096, "executables": ["sh"], "hardware": ["dri"] } }
      """);
    var result = InstallationPlanner.Plan(manifest, new HostRegistryDocument(),
      new PlannerOptions(HostName, Root: RootPath));
    var normalized = ManifestReader.Parse(ManifestWriter.Write(result.Manifest));
    Assert.Equal(4096, normalized.Requirements!.FreeDiskBytes);
    Assert.Equal(["sh"], normalized.Requirements.Executables!);
    Assert.Equal(["dri"], normalized.Requirements.Hardware!);
  }

  [Fact]
  public void Real_host_probes_reject_a_missing_or_non_executable_file()
  {
    var missing = Path.Combine(_work, "missing-tool");
    var (plan, manifest) = Plan($$"""
      { "formatVersion": 1, "installationId": "pc-1", "profile": "site",
        "requirements": { "executables": ["{{missing.Replace("\\", "\\\\")}}"] } }
      """);
    var error = Assert.Throws<ManifestException>(() => HostPreflight.Check(
      plan, manifest, new PreflightOptions(Root: _work, CheckRootWritable: false)));
    Assert.Contains("missing-tool", error.Message);

    var tool = Path.Combine(_work, "tool");
    File.WriteAllText(tool, "#!/bin/sh\n");
    if (!OperatingSystem.IsWindows())
    {
      File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
      var executableManifest = Parse($$"""
        { "formatVersion": 1, "installationId": "pc-1", "profile": "site",
          "requirements": { "executables": ["{{tool.Replace("\\", "\\\\")}}"] } }
        """);
      HostPreflight.Check(plan, executableManifest,
        new PreflightOptions(Root: _work, CheckRootWritable: false));
    }
  }
}
