using System.Text;
using System.Text.Json;
using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class InstallationManifestTests
{
  private const string HostName = "PC-01";
  private const string InstallationRoot = "/var/lib/treealarm";

  private static string RegistryDir() =>
    Directory.CreateTempSubdirectory("tavms-registry").FullName;

  private static InstallationPlanResult Plan(
    ManifestDocument manifest, HostRegistryDocument? registry = null, PlannerOptions? options = null)
  {
    var dir = RegistryDir();
    try
    {
      var reg = registry ?? HostRegistry.Load(dir);
      return InstallationPlanner.Plan(manifest, reg,
        options ?? new PlannerOptions(HostName));
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  private static ManifestDocument Parse(string json) => ManifestReader.Parse(json);

  [Fact]
  public void Valid_slugs_are_accepted_and_invalid_ones_are_refused()
  {
    foreach (var slug in new[] { "ab", "pc-1", "shop-east-01", "a-b-c-d-e-f-g-h-i-j" })
      Assert.True(Slug.IsValid(slug), slug);
    foreach (var slug in new[] { "a", "-ab", "ab-", "Ab", "a_b", "a.b", "1ab", new string('a', 21) })
      Assert.False(Slug.IsValid(slug), slug);
    var error = Assert.Throws<ManifestException>(() => Slug.Require("ab-", "installationId"));
    Assert.Contains("installationId", error.Message);
  }

  [Fact]
  public void A_manual_installation_id_is_checked_as_written_and_never_silently_fixed()
  {
    var manifest = Parse("""{ "formatVersion": 1, "profile": "site", "installationId": "My-Shop" }""");
    var error = Assert.Throws<ManifestException>(() => Plan(manifest));
    Assert.Contains("My-Shop", error.Message);
  }

  [Fact]
  public void An_empty_installation_id_is_generated_from_the_short_hostname()
  {
    var manifest = Parse("""{ "formatVersion": 1, "profile": "site" }""");
    Assert.Equal("pc-01-1", Plan(manifest).Plan.InstallationId);
    Assert.Equal("pc-1", Plan(Parse("""{ "formatVersion": 1, "profile": "site" }"""),
      options: new PlannerOptions("pc")).Plan.InstallationId);
    var digitHost = Plan(Parse("""{ "formatVersion": 1, "profile": "site" }"""),
      options: new PlannerOptions("1")).Plan.InstallationId;
    Assert.True(Slug.IsValid(digitHost));
    Assert.StartsWith("pc-", digitHost);
  }

  [Fact]
  public void Long_and_non_ascii_hostnames_generate_valid_slugs_and_free_numbers()
  {
    var longName = new string('x', 60);
    Assert.True(Slug.IsValid(Slug.FromHostName(longName, _ => false)));
    Assert.True(Slug.IsValid(Slug.FromHostName("компьютер-офис", _ => false)));
    Assert.Contains("-", Slug.FromHostName("компьютер-офис", _ => false));
    var taken = new HashSet<string>();
    var first = Slug.FromHostName("shop", n => taken.Contains(n));
    taken.Add(first);
    var second = Slug.FromHostName("shop", n => taken.Contains(n));
    Assert.NotEqual(first, second);
    Assert.EndsWith("-1", first);
    Assert.EndsWith("-2", second);
  }

  [Fact]
  public void A_renamed_host_keeps_the_stored_installation_id()
  {
    var first = Plan(Parse("""{ "formatVersion": 1, "profile": "site", "installationId": "pc-1" }"""));
    var second = Plan(Parse("""{ "formatVersion": 1, "profile": "site", "installationId": "pc-1" }"""),
      options: new PlannerOptions("renamed-host"));
    Assert.Equal("pc-1", first.Plan.InstallationId);
    Assert.Equal("pc-1", second.Plan.InstallationId);
  }

  [Fact]
  public void A_taken_manual_installation_id_names_the_conflict()
  {
    var registry = new HostRegistryDocument();
    registry.Reservations.Add(new RegistryReservation
    {
      OwnerInstallationId = "pc-1",
      Kind = ReservationKinds.InstallationId,
      Value = "pc-1",
    });
    var manifest = Parse("""{ "formatVersion": 1, "profile": "site", "installationId": "pc-1" }""");
    var error = Assert.Throws<ManifestException>(() => Plan(manifest, registry));
    Assert.Contains("pc-1", error.Message);
  }

  [Fact]
  public void Duplicate_keys_unknown_versions_and_unknown_fields_are_refused()
  {
    var duplicate = Assert.Throws<ManifestException>(() => Parse(
      """{ "formatVersion": 1, "profile": "site", "profile": "node" }"""));
    Assert.Contains("duplicate key 'profile'", duplicate.Message);

    var version = Assert.Throws<ManifestException>(() => Parse(
      """{ "formatVersion": 2, "profile": "site" }"""));
    Assert.Contains("formatVersion 2", version.Message);

    var unknown = Assert.Throws<ManifestException>(() => Parse(
      """{ "formatVersion": 1, "profile": "site", "surprise": true }"""));
    Assert.Contains("surprise", unknown.Message);

    var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(
      """{ "formatVersion": 1, "profile": "site" }""")).ToArray();
    Assert.Throws<ManifestException>(() => ManifestReader.Parse(bom));
  }

  [Fact]
  public void Standalone_expands_to_a_site_and_a_node_and_core_is_refused()
  {
    var result = Plan(Parse("""{ "formatVersion": 1, "profile": "standalone" }"""));
    Assert.Equal(2, result.Plan.Instances.Count);
    var site = result.Plan.Instances.Single(i => i.Role == "site");
    var node = result.Plan.Instances.Single(i => i.Role == "node");
    Assert.Equal("main", site.LocalName);
    Assert.Equal("main", node.LocalName);
    Assert.False(site.MediaMtx);
    Assert.True(node.MediaMtx);
    Assert.Equal("vms", node.ServerId);
    Assert.Equal(["vms", "vmsfs", "vmsonvif", "vmslogger", "vmsanalytics"], node.Pair);
    Assert.Null(site.Pair);

    var core = Assert.Throws<ManifestException>(() =>
      Plan(Parse("""{ "formatVersion": 1, "profile": "core" }""")));
    Assert.Contains("47j", core.Message);
  }

  [Fact]
  public void Standard_pairs_follow_the_node_name_and_an_empty_node_runs_no_optional_task()
  {
    var manifest = Parse("""
{ "formatVersion": 1, "instances": [
      { "role": "node", "localName": "east", "mediaMtx": false }
    ] }

""");
    var node = Plan(manifest).Plan.Instances.Single();
    Assert.Equal("vms-east", node.ServerId);
    Assert.Null(node.RoiId);
    Assert.Equal(["vms-east", "vmsfs-east", "vmsonvif-east", "vmslogger-east", "vmsanalytics-east"], node.Pair);
    Assert.Equal("vms-east:vmsfs-east:vmsonvif-east:vmslogger-east::vmsanalytics-east",
      node.MediaServerPair);
    Assert.Equal("vms-east", node.AppIds["vms"]);
    Assert.Equal("vmsonvif-actors-east", node.AppIds["vmsonvif-actors"]);
    Assert.DoesNotContain("analytics-worker", node.AppIds.Keys);
    Assert.DoesNotContain("roitrc", node.AppIds.Keys);
    Assert.DoesNotContain(node.Services, s => s.Key is "analytics-worker" or "roitrc");
    Assert.DoesNotContain(node.Ports.Keys, k => k.StartsWith("analytics-worker.", StringComparison.Ordinal) ||
      k.StartsWith("roitrc.", StringComparison.Ordinal));
    Assert.Equal("vms-east:vmsfs-east:vmsonvif-east:vmslogger-east::vmsanalytics-east",
      node.Env["MEDIA_SERVER_PAIRS"]);
  }

  [Fact]
  public void Node_tasks_enable_the_worker_and_roi_with_their_real_ids_and_ports()
  {
    var manifest = Parse("""
{ "formatVersion": 1, "instances": [
      { "role": "node", "localName": "east", "mediaMtx": false,
        "tasks": ["analytics", "roi"] }
    ] }
""");
    var node = Plan(manifest).Plan.Instances.Single();
    Assert.Equal("roitrc-east", node.RoiId);
    Assert.Equal("vms-east:vmsfs-east:vmsonvif-east:vmslogger-east:roitrc-east:vmsanalytics-east",
      node.MediaServerPair);
    Assert.Equal("analytics-worker-east", node.AppIds["analytics-worker"]);
    Assert.Equal("roitrc-east", node.AppIds["roitrc"]);
    Assert.Contains(node.Services, s => s.Key == "analytics-worker" && s.AppId == "analytics-worker-east");
    Assert.Contains(node.Services, s => s.Key == "roitrc" && s.AppId == "roitrc-east");
    Assert.True(node.Ports.ContainsKey("analytics-worker.app"));
    Assert.True(node.Ports.ContainsKey("analytics-worker.rtsp"));
    Assert.NotEqual(node.Ports["analytics-worker.app"], node.Ports["analytics-worker.rtsp"]);
    Assert.True(node.Ports.ContainsKey("roitrc.app"));
    Assert.Equal("vms-east:vmsfs-east:vmsonvif-east:vmslogger-east:roitrc-east:vmsanalytics-east",
      node.Env["MEDIA_SERVER_PAIRS"]);

    // The stored manifest keeps the declaration and rehydrates the same optional services.
    var stored = ManifestReader.Parse(ManifestWriter.Write(Plan(manifest).Manifest));
    var rehydrated = Plan(stored, new HostRegistryDocument(), new PlannerOptions(HostName, AllowExistingInstallation: true));
    var again = rehydrated.Plan.Instances.Single();
    Assert.Equal(["analytics", "roi"], stored.Instances!.Single().Tasks);
    Assert.Equal(node.Services.Select(s => s.Key), again.Services.Select(s => s.Key));
    Assert.Equal(node.Ports, again.Ports);
  }

  [Fact]
  public void Invalid_task_declarations_are_refused()
  {
    var site = Assert.Throws<ManifestException>(() => Plan(Parse("""
      { "formatVersion": 1, "instances": [
        { "role": "site", "localName": "main", "tasks": ["analytics"] }
      ] }
      """)));
    Assert.Contains("only a node", site.Message);
    var unknown = Assert.Throws<ManifestException>(() => Plan(Parse("""
      { "formatVersion": 1, "instances": [
        { "role": "node", "localName": "east", "mediaMtx": false, "tasks": ["mining"] }
      ] }
      """)));
    Assert.Contains("unknown task 'mining'", unknown.Message);
    var duplicate = Assert.Throws<ManifestException>(() => Plan(Parse("""
      { "formatVersion": 1, "instances": [
        { "role": "node", "localName": "east", "mediaMtx": false, "tasks": ["roi", "roi"] }
      ] }
      """)));
    Assert.Contains("twice", duplicate.Message);
  }

  [Fact]
  public void Two_instances_of_one_manifest_get_distinct_slots_ports_paths_and_databases()
  {
    var result = Plan(Parse("""
{ "formatVersion": 1, "instances": [
      { "role": "site", "localName": "main" },
      { "role": "node", "localName": "east", "mediaMtx": false },
      { "role": "node", "localName": "west", "mediaMtx": false }
    ] }
"""));
    Assert.Equal(3, result.Plan.Instances.Count);
    Assert.Equal(["ta1", "ta2", "ta3"], result.Plan.Instances.Select(i => i.Slot).ToArray());
    var allPorts = result.Plan.Instances.SelectMany(i => i.Ports.Values)
      .Concat(result.Plan.Resources.Ports.Values).ToList();
    Assert.Equal(allPorts.Count, allPorts.Distinct().Count());
    var allPaths = result.Plan.Instances.SelectMany(i => i.Paths.Values).ToList();
    Assert.Equal(allPaths.Count, allPaths.Distinct().Count());
    var allDatabases = result.Plan.Instances.SelectMany(i => i.Databases.Values).ToList();
    Assert.Equal(allDatabases.Count, allDatabases.Distinct().Count());
  }

  [Fact]
  public void Disabling_mediamtx_reserves_no_mediamtx_ports()
  {
    var disabled = Plan(Parse("""
{ "formatVersion": 1, "instances": [
      { "role": "node", "localName": "east", "mediaMtx": false }
    ] }
    
""")).Plan.Instances.Single();
    Assert.False(disabled.MediaMtx);
    Assert.DoesNotContain(disabled.Ports.Keys, k => k.StartsWith("mediamtx.", StringComparison.Ordinal));

    var enabled = Plan(Parse("""
{ "formatVersion": 1, "instances": [
      { "role": "node", "localName": "east", "mediaMtx": true }
    ] }
    
""")).Plan.Instances.Single();
    Assert.True(enabled.MediaMtx);
    Assert.Contains("mediamtx.rtsp", enabled.Ports.Keys);
    Assert.Contains("mediamtx.rtp-udp", enabled.Ports.Keys);
    Assert.Contains("mediamtx.rtcp-udp", enabled.Ports.Keys);
    Assert.Contains("mediamtx.ice-udp", enabled.Ports.Keys);
  }

  [Fact]
  public void A_node_without_an_explicit_mediamtx_choice_is_refused()
  {
    var error = Assert.Throws<ManifestException>(() => Plan(
      Parse("""{ "formatVersion": 1, "instances": [ { "role": "node", "localName": "east" } ] }""")));
    Assert.Contains("mediaMtx", error.Message);
  }

  [Fact]
  public void Port_and_path_conflicts_name_the_existing_owner()
  {
    var registry = new HostRegistryDocument();
    registry.Reservations.Add(new RegistryReservation
    {
      OwnerInstallationId = "other",
      InstanceKey = "other/node/east",
      Kind = ReservationKinds.Port,
      Value = "21000",
    });
    var manifest = Parse("""
{ "formatVersion": 1, "instances": [
      { "role": "node", "localName": "east", "mediaMtx": false }
    ] }
    
""");
    // The first block 21000 collides, so allocation skips to the next free block; no conflict yet
    // because the planner chooses the first free layout. A stored/legacy port is the hard refusal.
    var plan = Plan(manifest, registry);
    Assert.DoesNotContain(21000, plan.Plan.Instances.Single().Ports.Values);

    var stored = Plan(Parse("""{ "formatVersion": 1, "profile": "site", "installationId": "pc-1" }"""));
    var storedManifest = stored.Manifest;
    storedManifest.Resources!.Ports!["postgres"] = 5432;
    registry.Reservations.Add(new RegistryReservation
    {
      OwnerInstallationId = "other",
      InstanceKey = "other/node/east",
      Kind = ReservationKinds.Port,
      Value = "5432",
    });
    var error = Assert.Throws<ManifestException>(() => Plan(storedManifest, registry));
    Assert.Contains("other", error.Message);
  }

  [Fact]
  public void The_same_fixture_has_the_same_normalized_plan_for_both_platform_renderers()
  {
    foreach (var name in new[] { "standalone", "named-nodes" })
    {
      var manifest = ManifestReader.ParseFile(Path.Combine(GoldenFixtures.Root, $"{name}.json"));
      var result = Plan(manifest);
      var json = PlanJson.Write(result.Plan);
      var expected = GoldenFixtures.ReadExpected($"{name}-plan.json");
      Assert.Equal(expected, json);
    }
  }

  [Fact]
  public void The_second_instance_gets_the_next_free_host_slot()
  {
    var registry = new HostRegistryDocument();
    registry.Reservations.Add(new RegistryReservation
    {
      OwnerInstallationId = "pc-0",
      InstanceKey = "pc-0/site/main",
      Kind = ReservationKinds.Slot,
      Value = "ta1",
    });
    var result = Plan(Parse("""
      { "formatVersion": 1, "profile": "standalone", "installationId": "pc-1" }
      
"""), registry);
    Assert.Equal(["ta2", "ta3"], result.Plan.Instances.Select(i => i.Slot).ToArray());
  }

  [Fact]
  public void Existing_app_ids_and_ports_of_a_legacy_standalone_are_preserved_on_import()
  {
    using var install = new Installation();
    var manifest = LegacyImporter.Import(install.Home, install.Data, "pc-1");
    var result = InstallationPlanner.Plan(manifest, new HostRegistryDocument(),
      new PlannerOptions(HostName, LegacyImport: true));
    Assert.True(result.Plan.Legacy);
    var site = result.Plan.Instances.Single(i => i.Role == "site");
    var node = result.Plan.Instances.Single(i => i.Role == "node");
    Assert.Equal("legacy", site.Contour);
    Assert.Equal("legacy", node.Contour);
    Assert.Equal("TaVmsHost", site.Names["windowsService"]);
    Assert.Equal("TaVmsHost.control", site.Names["controlPipe"]);
    Assert.Equal("vms", node.ServerId);
    Assert.Equal(["vms", "vmsfs", "vmsonvif", "vmslogger", "vmsanalytics"], node.Pair);
    Assert.Equal(5135, site.Ports["vmscfg.app"]);
    Assert.Equal(5150, node.Ports["vms.app"]);
    Assert.Equal(19032, site.Ports["vmscfg.dapr-grpc"]);
    Assert.Equal(5433, result.Plan.Resources.Ports["postgres"]);
    Assert.Equal("ta_fs", node.Databases["fs"]);
    Assert.Equal("ta_cfg", site.Databases["cfg"]);
    Assert.Equal("vms:vmsfs:vmsonvif:vmslogger::vmsanalytics", node.MediaServerPair);
    Assert.Equal("site.env:POSTGRES_PASSWORD", site.SecretRefs["POSTGRES_PASSWORD"]);
    var legacyJson = PlanJson.Write(result.Plan);
    Assert.DoesNotContain("it's", legacyJson);
    Assert.DoesNotContain("p@ss", legacyJson);
    Assert.DoesNotContain("kc-admin", legacyJson);
  }

  [Fact]
  public void Legacy_node_import_preserves_its_own_ta_fs_block_and_local_postgres_port()
  {
    using var install = new Installation();
    Directory.CreateDirectory(Path.Combine(install.Data, "distributed"));
    File.WriteAllLines(Path.Combine(install.Data, "distributed", "node.env"),
    [
      "POSTGRES_FS_HOST=127.0.0.1",
      "POSTGRES_FS_PORT=5444",
      "POSTGRES_FS_USER=nodefs",
      "POSTGRES_FS_PASSWORD=fs-secret",
      "POSTGRES_FS_DB=ta_fs",
    ]);
    var manifest = LegacyImporter.Import(install.Home, install.Data, "pc-1", hostRole: "node");
    var result = InstallationPlanner.Plan(manifest, new HostRegistryDocument(),
      new PlannerOptions(HostName, LegacyImport: true));
    var node = result.Plan.Instances.Single(i => i.Role == "node");
    Assert.Equal("ta_fs", node.Databases["fs"]);
    Assert.Equal("nodefs", node.DatabaseRoles["fs"]);
    Assert.Equal("node.env:POSTGRES_FS_PASSWORD", node.SecretRefs["POSTGRES_FS_PASSWORD"]);
    Assert.Equal("127.0.0.1", node.Env["POSTGRES_FS_HOST"]);
    Assert.Equal("5444", node.Env["POSTGRES_FS_PORT"]);
    Assert.Equal(5444, result.Plan.Resources.Ports["postgres"]);
    Assert.EndsWith("/postgres", result.Plan.Resources.Paths["postgres"]);
    Assert.DoesNotContain("fs-secret", PlanJson.Write(result.Plan));

    // Until 47i the legacy layout is only imported for a dry run and never started as a new install.
    var error = Assert.Throws<ManifestException>(() => InstallationApplier.Apply(manifest,
      new ApplyOptions(Path.Combine(install.Data, "registry"), Path.Combine(install.Data, "root-converted"),
        HostName, LegacyImport: true, CheckHostPorts: false)));
    Assert.Contains("legacy layout", error.Message);
  }

  [Fact]
  public void Legacy_named_node_resolves_suffixed_apps_and_keeps_saved_base_ports_on_import()
  {
    using var install = new Installation();
    // A real Linux joined node: config/ta_vms.env (base .env), no windows.env; its own
    // distributed/node.env and a base MEDIA_SERVER_PAIRS without the node suffix.
    File.Delete(Path.Combine(install.Home, "config", "windows.env"));
    install.AppendSite("TAVMS_NODE_NAME=hall", "TAVMS_ROLE=node");
    Directory.CreateDirectory(Path.Combine(install.Data, "distributed"));
    File.WriteAllLines(Path.Combine(install.Data, "distributed", "node.env"),
    [
      "POSTGRES_FS_HOST=127.0.0.1",
      "POSTGRES_FS_PORT=5444",
      "POSTGRES_FS_USER=postgres",
      "POSTGRES_FS_PASSWORD=fs-secret",
      "POSTGRES_FS_DB=ta_fs",
    ]);
    File.WriteAllLines(Path.Combine(install.Data, "distributed", "distributed.env"),
    [
      "TAVMS_ROLE=node",
      "TAVMS_NODE_NAME=hall",
      "MEDIA_SERVER_PAIRS=vms:vmsfs:vmsonvif:vmslogger:roitrc:vmsanalytics",
    ]);
    var manifest = LegacyImporter.Import(install.Home, install.Data, "pc-1", hostRole: "node");
    var result = InstallationPlanner.Plan(manifest, new HostRegistryDocument(),
      new PlannerOptions(HostName, LegacyImport: true));
    var node = result.Plan.Instances.Single(i => i.Role == "node");
    Assert.Equal("vms-hall", node.ServerId);
    Assert.Equal("vms-hall", node.AppIds["vms"]);
    Assert.Equal("vmsfs-hall", node.AppIds["vmsfs"]);
    Assert.Equal("vmsonvif-hall", node.AppIds["vmsonvif"]);
    Assert.Equal("vmsonvif-actors-hall", node.AppIds["vmsonvif-actors"]);
    Assert.Equal("vmslogger-hall", node.AppIds["vmslogger"]);
    Assert.Equal("vmsanalytics-hall", node.AppIds["vmsanalytics"]);
    Assert.Equal("web-vms-hall", node.AppIds["web-vms"]);
    // Base .env keeps the old Linux vms gRPC port 50051, inside the host's ephemeral exclusion
    // range; the dry-run legacy import preserves it instead of refusing the faithful import.
    Assert.Equal(50051, node.Ports["vms.app"]);
    Assert.Equal("vms-hall:vmsfs-hall:vmsonvif-hall:vmslogger-hall:roitrc-hall:vmsanalytics-hall",
      node.MediaServerPair);
    Assert.Equal("ta_fs", node.Databases["fs"]);
    Assert.Equal("vms-hall", node.Env["TAVMS_SERVER_ID"]);
  }

  [Fact]
  public void A_legacy_core_is_imported_as_site_and_node_only_explicitly()
  {
    using var install = new Installation();
    var manifest = LegacyImporter.Import(install.Home, install.Data, "pc-1", hostRole: "core");
    var result = InstallationPlanner.Plan(manifest, new HostRegistryDocument(),
      new PlannerOptions(HostName, LegacyImport: true));
    Assert.Equal("standalone", result.Plan.Profile);
    Assert.Contains(result.Plan.Instances, i => i.Role == "site");
    Assert.Contains(result.Plan.Instances, i => i.Role == "node");

    var implicitCore = Parse("""
      { "formatVersion": 1, "instances": [
        { "role": "site", "localName": "main" },
        { "role": "node", "localName": "east", "mediaMtx": false, "legacy": true }
      ] }
      
""");
    Assert.Throws<ManifestException>(() => Plan(implicitCore));
  }

  [Fact]
  public void A_session_secret_is_only_referenced_and_never_written_into_the_plan()
  {
    var result = Plan(Parse("""{ "formatVersion": 1, "profile": "standalone", "installationId": "pc-1" }"""));
    var json = PlanJson.Write(result.Plan);
    Assert.DoesNotContain("change_me", json);
    Assert.Contains("instances/ta1/secrets/whep-session.key", json);
    Assert.Contains("DAPR_API_TOKEN", json);
    Assert.Contains("POSTGRES_CFG_PASSWORD", json);
  }

  [Fact]
  public async Task Two_concurrent_registry_writers_get_different_slots()
  {
    var dir = RegistryDir();
    try
    {
      using var start = new ManualResetEventSlim(false);
      var tasks = Enumerable.Range(0, 2).Select(i => Task.Run(() =>
      {
        start.Wait();
        return HostRegistry.WithLock(dir, document =>
        {
          var slot = document.FirstFreeSlot();
          document.Reservations.Add(new RegistryReservation
          {
            OwnerInstallationId = $"pc-{i}",
            Kind = ReservationKinds.Slot,
            Value = slot,
          });
          Thread.Sleep(50);
          return slot;
        });
      })).ToArray();
      start.Set();
      var slots = await Task.WhenAll(tasks);
      Assert.Equal(2, slots.Distinct().Count());
      var saved = HostRegistry.Load(dir);
      Assert.Equal(slots.OrderBy(s => s), saved.Reservations.Select(r => r.Value).OrderBy(s => s));
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public void Standalone_gives_site_and_node_each_their_own_local_vmscfg()
  {
    var result = Plan(Parse(
      """{ "formatVersion": 1, "profile": "standalone", "installationId": "pc-1" }"""));
    var site = result.Plan.Instances.Single(i => i.Role == "site");
    var node = result.Plan.Instances.Single(i => i.Role == "node");

    Assert.Contains(site.Services, s => s.Key == "vmscfg" && s.AppId == "vmscfg");
    Assert.Contains(node.Services, s => s.Key == "vmscfg" && s.AppId == "vmscfg");

    Assert.Equal($"ta_cfg_{site.Slot}", site.Databases["cfg"]);
    Assert.Equal($"ta_cfg_{node.Slot}", node.Databases["cfg"]);
    Assert.NotEqual(site.DatabaseRoles["cfg"], node.DatabaseRoles["cfg"]);
    Assert.NotEqual(site.Contour, node.Contour);
    Assert.NotEqual(site.Paths["resolver"], node.Paths["resolver"]);
    Assert.NotEqual(site.Ports["vmscfg.app"], node.Ports["vmscfg.app"]);
    Assert.NotEqual(site.Ports["vmscfg.dapr-grpc"], node.Ports["vmscfg.dapr-grpc"]);
  }
}

internal static class GoldenFixtures
{
  public static string Root => FindFixtureRoot();

  public static string ReadExpected(string name)
  {
    var path = Path.Combine(FindFixtureRoot(), name);
    return File.ReadAllText(path).ReplaceLineEndings("\n");
  }

  private static string FindFixtureRoot()
  {
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
    {
      var candidate = Path.Combine(dir.FullName, "tests", "fixtures", "manifest-v1");
      if (Directory.Exists(candidate)) return candidate;
    }
    throw new DirectoryNotFoundException("tests/fixtures/manifest-v1 not found above the test binaries");
  }
}
