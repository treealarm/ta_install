using System.Text.RegularExpressions;
using System.Text.Json;
using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class PlatformRenderTests
{
  private const string LinuxRoot = "/srv/treealarm";
  private const string WindowsRoot = @"C:\ProgramData\TreeAlarm\Instances";
  private const string InstallPrefix = "/opt/treealarm/vms";

  private static readonly string RepoRoot = FindRepoRoot();
  private static readonly string RenderGoldens = Path.GetFullPath(
    Path.Combine(GoldenFixtures.Root, "..", "render"));
  private static readonly JsonSerializerOptions GoldenJson = new()
  {
    WriteIndented = true,
    NewLine = "\n",
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  private static string FindRepoRoot()
  {
    for (var dir = new DirectoryInfo(GoldenFixtures.Root); dir is not null; dir = dir.Parent)
    {
      if (File.Exists(Path.Combine(dir.FullName, "tools", "TaVms.Install", "TaVms.Install.csproj")))
        return dir.FullName;
    }
    throw new DirectoryNotFoundException("ta_install repository root not found");
  }

  private static InstallationPlan Plan(string fixture)
  {
    var manifest = ManifestReader.ParseFile(Path.Combine(GoldenFixtures.Root, $"{fixture}.json"));
    return InstallationPlanner.Plan(manifest, new HostRegistryDocument(), new PlannerOptions("ignored")).Plan;
  }

  private static RenderContext Context(string platform) => new()
  {
    Root = platform == "windows" ? WindowsRoot : LinuxRoot,
    InstallPrefix = InstallPrefix,
    AssetsDir = Path.Combine(RepoRoot, "init_files"),
    ReadSecret = relative => "golden-" + Path.GetFileName(relative),
  };

  private static Dictionary<string, string> RenderGolden(string platform, InstallationPlan plan) =>
    PlatformRenderers.For(platform).Render(plan, Context(platform))
      .Where(f => !f.RelativePath.EndsWith("/config/mediamtx.yml", StringComparison.Ordinal))
      .OrderBy(f => f.RelativePath, StringComparer.Ordinal)
      .ToDictionary(f => f.RelativePath, f => f.Content, StringComparer.Ordinal);

  [Theory]
  [InlineData("compose", "standalone")]
  [InlineData("compose", "named-nodes")]
  [InlineData("systemd", "standalone")]
  [InlineData("systemd", "named-nodes")]
  [InlineData("kubernetes", "standalone")]
  [InlineData("kubernetes", "named-nodes")]
  [InlineData("windows", "standalone")]
  [InlineData("windows", "named-nodes")]
  public void Renderer_matches_its_golden_fixture(string platform, string fixture)
  {
    var files = RenderGolden(platform, Plan(fixture));
    var expected = File.ReadAllText(Path.Combine(RenderGoldens, $"{platform}-{fixture}.json")).ReplaceLineEndings("\n");
    var actual = JsonSerializer.Serialize(files, GoldenJson) + "\n";
    Assert.Equal(expected, actual);
  }

  [Fact]
  public void MediaMtx_rtp_port_is_even_and_rtcp_is_the_next_port()
  {
    var plan = Plan("named-nodes");
    foreach (var node in plan.Instances.Where(i => i.MediaMtx))
    {
      var rtp = node.Ports["mediamtx.rtp-udp"];
      var rtcp = node.Ports["mediamtx.rtcp-udp"];
      Assert.Equal(0, rtp % 2);
      Assert.Equal(rtp + 1, rtcp);
    }
  }

  [Fact]
  public void Infrastructure_limits_are_explicit_in_every_platform_render()
  {
    var plan = Plan("standalone");
    var brokerConfig = Context("compose").Absolute(ComposeRenderer.InfraRabbitMqConfigPath(plan.InstallationId));
    var compose = RenderGolden("compose", plan);
    Assert.Contains($"max_connections={InfrastructureLimits.PostgresMaxConnections}", compose[ComposeRenderer.InfraComposePath(plan.InstallationId)]);
    Assert.Contains($"{brokerConfig}:/etc/rabbitmq/conf.d/20-limits.conf:ro", compose[ComposeRenderer.InfraComposePath(plan.InstallationId)]);
    var composeBroker = compose[ComposeRenderer.InfraRabbitMqConfigPath(plan.InstallationId)];
    Assert.Contains($"vm_memory_high_watermark.relative = {InfrastructureLimits.RabbitMqVmMemoryHighWatermarkRelative}", composeBroker);
    Assert.Contains($"disk_free_limit.absolute = {InfrastructureLimits.RabbitMqDiskFreeLimitAbsolute}", composeBroker);
    Assert.Contains($"distribution.listener.port_range.min = {plan.Resources.Ports["erlang-distribution"]}", composeBroker);

    var systemd = RenderGolden("systemd", plan);
    Assert.Contains($"-c max_connections={InfrastructureLimits.PostgresMaxConnections}",
      systemd[SystemdRenderer.InfraPostgresUnitPath(plan.InstallationId)]);
    var systemdBroker = systemd[$"installations/{plan.InstallationId}/infrastructure/config/rabbitmq.conf"];
    Assert.Contains($"vm_memory_high_watermark.relative = {InfrastructureLimits.RabbitMqVmMemoryHighWatermarkRelative}", systemdBroker);
    Assert.Contains($"disk_free_limit.absolute = {InfrastructureLimits.RabbitMqDiskFreeLimitAbsolute}", systemdBroker);
    Assert.Contains($"distribution.listener.port_range.min = {plan.Resources.Ports["erlang-distribution"]}", systemdBroker);
    Assert.Contains($"distribution.listener.port_range.max = {plan.Resources.Ports["erlang-distribution"]}", systemdBroker);
    Assert.Contains("distribution.listener.interface = 127.0.0.1", systemdBroker);

    var kube = PlatformRenderers.For("kubernetes").Render(plan, Context("kubernetes"))
      .Single(f => f.RelativePath == KubernetesRenderer.InfraManifestPath(plan.InstallationId)).Content;
    Assert.Contains($"- \"max_connections={InfrastructureLimits.PostgresMaxConnections}\"", kube);
    var kubeBroker = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(
      kube.Split('\n').Single(l => l.StartsWith("  rabbitmq.conf: ", StringComparison.Ordinal))
        .Split(':', 2)[1].Trim()));
    Assert.Contains($"vm_memory_high_watermark.relative = {InfrastructureLimits.RabbitMqVmMemoryHighWatermarkRelative}", kubeBroker);
    Assert.Contains($"disk_free_limit.absolute = {InfrastructureLimits.RabbitMqDiskFreeLimitAbsolute}", kubeBroker);

    var windows = RenderGolden("windows", plan);
    var pgConf = windows[$"installations/{plan.InstallationId}/infrastructure/windows/tavms.conf"];
    Assert.Contains($"max_connections = {InfrastructureLimits.PostgresMaxConnections}", pgConf);
    var windowsSlots = File.ReadAllText(Path.Combine(RepoRoot, "windows", "scripts", "TaVmsSlots.ps1"));
    Assert.Contains("vm_memory_high_watermark.relative = 0.4", windowsSlots);
    Assert.Contains("distribution.listener.port_range.min = ' + $infra.ports.'erlang-distribution'", windowsSlots);
    Assert.Contains("disk_free_limit.absolute = 1GB", windowsSlots);
  }

  [Fact]
  public void Keycloak_realm_is_per_slot_and_assets_are_rendered_but_secrets_never_appear_in_cleartext()
  {
    var plan = Plan("standalone");
    var site = plan.Instances.Single(i => i.Role == "site");
    var node = plan.Instances.Single(i => i.Role == "node");
    foreach (var platform in new[] { "compose", "systemd" })
    {
      var files = PlatformRenderers.For(platform).Render(plan, Context(platform)).ToList();
      var realm = files.Single(f => f.RelativePath == $"instances/{site.Slot}/config/keycloak-realm.json").Content;
      Assert.Contains($"\"realm\": \"{site.Keycloak["realm"]}\"", realm);
      Assert.Contains($"\"clientId\": \"{site.Keycloak["client"]}\"", realm);
      Assert.DoesNotContain("${KEYCLOAK_REALM_NAME}", realm);
      // The template's known admin/admin credential must not be copied into a rendered realm.
      Assert.DoesNotContain("\"value\": \"admin\"", realm);
      Assert.Contains(PlatformRenderers.RealmAdminPasswordPlaceholder, realm);
      var mediamtx = files.Single(f => f.RelativePath == $"instances/{node.Slot}/config/mediamtx.yml").Content;
      Assert.Equal(File.ReadAllText(Path.Combine(RepoRoot, "init_files", "config", "mediamtx.yml")).ReplaceLineEndings("\n"), mediamtx);
      foreach (var file in files)
        Assert.DoesNotContain("golden-", file.Content);
    }
    foreach (var platform in new[] { "kubernetes", "windows" })
    {
      foreach (var file in PlatformRenderers.For(platform).Render(plan, Context(platform)))
        Assert.DoesNotContain("golden-", file.Content);
    }
    // The Kubernetes realm Secret carries the generated application-realm password, not the
    // template's known one; the manifest is base64-encoded.
    var kube = PlatformRenderers.For("kubernetes").Render(plan, Context("kubernetes"))
      .Single(f => f.RelativePath == KubernetesRenderer.InstanceManifestPath(site.Slot)).Content;
    var realmSecret = kube.Split("\n---\n").Single(d =>
      d.Contains("kind: Secret", StringComparison.Ordinal) &&
      d.Contains("  name: keycloak-realm\n", StringComparison.Ordinal));
    var encoded = realmSecret.Split('\n')
      .Single(l => l.StartsWith("  realm.json:", StringComparison.Ordinal))
      .Split(':', 2)[1].Trim();
    var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
    Assert.Contains("golden-keycloak-realm-admin.password", decoded);
    Assert.DoesNotContain(PlatformRenderers.RealmAdminPasswordPlaceholder, decoded);
    Assert.DoesNotContain("\"value\": \"admin\"", decoded);
  }

  [Fact]
  public void Disabling_mediamtx_removes_its_process_ports_and_kubernetes_objects()
  {
    var plan = Plan("named-nodes");
    var east = plan.Instances.Single(i => i.LocalName == "east");
    var west = plan.Instances.Single(i => i.LocalName == "west");
    Assert.True(east.MediaMtx);
    Assert.False(west.MediaMtx);
    Assert.DoesNotContain(west.Ports.Keys, k => k.StartsWith("mediamtx.", StringComparison.Ordinal));
    Assert.Contains("mediamtx.rtsp", east.Ports.Keys);

    var compose = PlatformRenderers.For("compose").Render(plan, Context("compose")).ToDictionary(f => f.RelativePath);
    var eastCompose = compose[$"instances/{east.Slot}/compose.yml"].Content;
    var westCompose = compose[$"instances/{west.Slot}/compose.yml"].Content;
    Assert.Contains($"mediamtx-{east.Slot}", eastCompose);
    Assert.DoesNotContain("mediamtx", westCompose);
    Assert.DoesNotContain(east.Ports["mediamtx.api"].ToString(), westCompose);

    var systemd = PlatformRenderers.For("systemd").Render(plan, Context("systemd")).ToDictionary(f => f.RelativePath);
    Assert.Contains($"instances/{east.Slot}/systemd/tavms-{east.Slot}-mediamtx.service", systemd.Keys);
    Assert.DoesNotContain(systemd.Keys, k => k.StartsWith($"instances/{west.Slot}/", StringComparison.Ordinal) &&
      k.Contains("mediamtx", StringComparison.Ordinal));

    var kube = PlatformRenderers.For("kubernetes").Render(plan, Context("kubernetes")).ToDictionary(f => f.RelativePath);
    var westKube = kube[KubernetesRenderer.InstanceManifestPath(west.Slot)].Content;
    Assert.DoesNotContain($"mediamtx-{west.Slot}", westKube);
    Assert.DoesNotContain(east.Ports["mediamtx.api"].ToString(), westKube);

    var windows = PlatformRenderers.For("windows").Render(plan, Context("windows")).ToDictionary(f => f.RelativePath);
    using var eastJson = JsonDocument.Parse(windows[WindowsRenderer.InstanceJsonPath(east.Slot)].Content);
    using var westJson = JsonDocument.Parse(windows[WindowsRenderer.InstanceJsonPath(west.Slot)].Content);
    Assert.True(eastJson.RootElement.GetProperty("mediaMtx").GetBoolean());
    Assert.False(westJson.RootElement.GetProperty("mediaMtx").GetBoolean());
  }

  [Fact]
  public void Compose_uses_one_project_network_and_volume_set_per_slot_and_a_separate_infrastructure_project()
  {
    var plan = Plan("standalone");
    var files = PlatformRenderers.For("compose").Render(plan, Context("compose")).ToDictionary(f => f.RelativePath);
    var infra = files[$"installations/{plan.InstallationId}/infrastructure/compose.yml"].Content;
    Assert.Contains($"name: tavms-infra-{plan.InstallationId}", infra);
    Assert.Contains($"name: tavms-infra-{plan.InstallationId}", infra);
    Assert.Contains("127.0.0.1:", infra);

    var infraNetwork = ComposeRenderer.InfraNetworkName(plan.InstallationId);
    foreach (var instance in plan.Instances)
    {
      var slotCompose = files[$"instances/{instance.Slot}/compose.yml"].Content;
      Assert.Contains($"name: {instance.Names["composeProject"]}", slotCompose);
      Assert.Contains($"name: {instance.Names["composeProject"]}", slotCompose); // contour network
      Assert.Contains($"name: {infraNetwork}", slotCompose);
      Assert.Contains("external: true", slotCompose);
      Assert.DoesNotContain("network_mode: \"host\"", slotCompose);
      Assert.DoesNotContain("network_mode: host", slotCompose);
      foreach (var other in plan.Instances.Where(i => i.Slot != instance.Slot))
      {
        Assert.DoesNotContain($"/instances/{other.Slot}/", slotCompose);
        Assert.DoesNotContain(other.Names["composeProject"], slotCompose);
      }
      foreach (var service in instance.Services)
      {
        Assert.Contains($"instances/{instance.Slot}/config/{service.Key}.env", slotCompose);
        Assert.Contains($"/instances/{instance.Slot}/config/{service.Key}.dapr.env", slotCompose);
      }
      Assert.Contains($"instances/{instance.Slot}/compose/dapr/components", slotCompose);
    }
  }

  [Fact]
  public void Systemd_runs_each_slot_under_its_own_user_and_blocks_neighbours_loopback_ports()
  {
    var plan = Plan("named-nodes");
    var files = PlatformRenderers.For("systemd").Render(plan, Context("systemd")).ToDictionary(f => f.RelativePath);
    foreach (var instance in plan.Instances)
    {
      var user = instance.Names["osUser"];
      foreach (var (path, file) in files.Where(f => f.Key.StartsWith($"instances/{instance.Slot}/systemd/", StringComparison.Ordinal)))
      {
        if (path.EndsWith("-backup.service", StringComparison.Ordinal))
          Assert.Contains($"User={user}-backup", file.Content);
        else if (path.EndsWith(".service", StringComparison.Ordinal) && !path.EndsWith("-firewall.service", StringComparison.Ordinal))
          Assert.Contains($"User={user}", file.Content);
        if (path.EndsWith(".service", StringComparison.Ordinal))
          Assert.DoesNotContain("docker", file.Content, StringComparison.OrdinalIgnoreCase);
        foreach (var other in plan.Instances.Where(i => i.Slot != instance.Slot))
          Assert.DoesNotContain(other.Names["osUser"], file.Content);
      }
      var firewall = files[$"instances/{instance.Slot}/systemd/firewall.nft"].Content;
      Assert.Contains($"meta skuid != \"{user}\"", firewall);
      Assert.Contains("useradd --system", files[$"instances/{instance.Slot}/systemd/install.sh"].Content);
    }
    // The firewall of a slot lists its own app/dapr ports and never opens them to another user.
    foreach (var instance in plan.Instances)
    {
      var firewall = files[$"instances/{instance.Slot}/systemd/firewall.nft"].Content;
      foreach (var service in instance.Services.Where(s => s.Key != "web-vms"))
        Assert.Contains(instance.Ports[$"{service.Key}.dapr-grpc"].ToString(), firewall);
      var webPort = instance.Services.Any(s => s.Key == "web-vms")
        ? instance.Ports["web-vms.app"].ToString()
        : null;
      if (webPort is not null)
      {
        Assert.DoesNotContain($" {webPort},", firewall);
        Assert.DoesNotContain($" {webPort} }}", firewall);
      }
    }
  }

  [Fact]
  public void Systemd_backup_task_runs_as_its_own_user_from_a_spool_and_reads_only_its_parts()
  {
    var plan = Plan("named-nodes");
    var files = PlatformRenderers.For("systemd").Render(plan, Context("systemd")).ToDictionary(f => f.RelativePath);
    var site = plan.Instances.Single(i => i.Role == "site");
    var node = plan.Instances.First(i => i.Role != "site");
    var user = site.Names["osUser"];
    var backupUser = user + "-backup";
    var spool = $"{LinuxRoot}/instances/{site.Slot}/backup";

    var service = files[$"instances/{site.Slot}/systemd/tavms-{site.Slot}-backup.service"].Content;
    Assert.Contains($"User={backupUser}", service);
    Assert.Contains($"Group={backupUser}", service);
    Assert.Contains("Type=oneshot", service);
    Assert.Contains("Environment=TAVMS_BACKUP_PRIVATE_TMP=1", service);
    Assert.Contains("task-runner --root", service);
    Assert.Contains($"--installation {plan.InstallationId}", service);
    Assert.Contains($"--spool {spool}", service);
    Assert.Contains("ProtectSystem=full", service);
    Assert.Contains("PrivateTmp=true", service);
    Assert.Contains("NoNewPrivileges=true", service);
    Assert.DoesNotContain($"User={user}\n", service);

    var path = files[$"instances/{site.Slot}/systemd/tavms-{site.Slot}-backup.path"].Content;
    Assert.Contains($"PathExistsGlob={spool}/req-*.json", path);
    Assert.Contains($"Unit=tavms-{site.Slot}-backup.service", path);

    var script = files[$"instances/{site.Slot}/systemd/tavms-{site.Slot}-backup-command"].Content;
    Assert.Contains($"dispatch --spool '{spool}' --", script);
    Assert.DoesNotContain("backup-recovery.key", script);

    var singleton = files[$"instances/{site.Slot}/systemd/tavms-{site.Slot}-vmssingleton.service"].Content;
    Assert.Contains($"Environment=TAVMS_BACKUP_COMMAND={SystemdRenderer.InstalledBackupCommandPath(site.Slot)}", singleton);
    Assert.Contains($"SupplementaryGroups={backupUser}", singleton);
    Assert.Contains($"ReadWritePaths={LinuxRoot}/instances/{site.Slot}/data {LinuxRoot}/instances/{site.Slot}/logs {spool}", singleton);

    var install = files[$"instances/{site.Slot}/systemd/install.sh"].Content;
    Assert.Contains($"BACKUP_USER='{backupUser}'", install);
    Assert.Contains("groupadd --system", install);
    Assert.Contains($"chown -R '{backupUser}:{backupUser}' '{LinuxRoot}/instances/{site.Slot}/secrets'", install);
    Assert.Contains($"chmod -R u=rX,go= '{LinuxRoot}/instances/{site.Slot}/secrets'", install);
    Assert.Contains($"chgrp -R '{backupUser}' '{LinuxRoot}/instances/{site.Slot}/config' '{LinuxRoot}/instances/{site.Slot}/dapr/components'", install);
    Assert.Contains($"install -d -m 2770 -o \"$USER\" -g \"$BACKUP_GROUP\" '{spool}'", install);
    Assert.Contains("chmod 0640", install);
    Assert.Contains($"grant_traverse \"$BACKUP_USER\" '{LinuxRoot}/installations/{plan.InstallationId}'", install);
    Assert.Contains($"'{SystemdRenderer.InstalledBackupCommandPath(site.Slot)}'", install);
    Assert.Contains($"tavms-{site.Slot}-backup.path", install);
    Assert.DoesNotContain("chmod o+r", install);

    // Re-running only the infrastructure installer resets config to 0700; it must restore the
    // backup task's read/list grant the same way the slot installer does.
    var infraInstall = files[$"installations/{plan.InstallationId}/infrastructure/systemd/install.sh"].Content;
    var configPath = $"{LinuxRoot}/installations/{plan.InstallationId}/infrastructure/config";
    Assert.Contains($"setfacl -R -m 'u:{backupUser}:rX' '{configPath}'", infraInstall);
    Assert.True(infraInstall.IndexOf($"chmod 0700", StringComparison.Ordinal) <
      infraInstall.IndexOf($"u:{backupUser}:rX", StringComparison.Ordinal),
      "the infrastructure installer must restore the backup ACL after chmod 0700 on config");

    // A Node has its own local backup task, spool and backup user: a Node backup never waits
    // for Site and runs from its own VmsSingleton through the same spool protocol.
    var nodeUser = node.Names["osUser"];
    var nodeBackupUser = nodeUser + "-backup";
    var nodeSpool = $"{LinuxRoot}/instances/{node.Slot}/backup";
    var nodeService = files[$"instances/{node.Slot}/systemd/tavms-{node.Slot}-backup.service"].Content;
    Assert.Contains($"User={nodeBackupUser}", nodeService);
    Assert.Contains($"--spool {nodeSpool}", nodeService);
    var nodePath = files[$"instances/{node.Slot}/systemd/tavms-{node.Slot}-backup.path"].Content;
    Assert.Contains($"PathExistsGlob={nodeSpool}/req-*.json", nodePath);
    Assert.Contains($"Unit=tavms-{node.Slot}-backup.service", nodePath);
    var nodeSingleton = files[$"instances/{node.Slot}/systemd/tavms-{node.Slot}-vmssingleton.service"].Content;
    Assert.Contains($"Environment=TAVMS_BACKUP_COMMAND={SystemdRenderer.InstalledBackupCommandPath(node.Slot)}", nodeSingleton);
    Assert.Contains($"SupplementaryGroups={nodeBackupUser}", nodeSingleton);
    var nodeInstall = files[$"instances/{node.Slot}/systemd/install.sh"].Content;
    Assert.Contains($"BACKUP_USER='{nodeBackupUser}'", nodeInstall);
    Assert.Contains($"chown -R '{nodeBackupUser}:{nodeBackupUser}' '{LinuxRoot}/instances/{node.Slot}/secrets'", nodeInstall);
    Assert.Contains($"install -d -m 2770 -o \"$USER\" -g \"$BACKUP_GROUP\" '{nodeSpool}'", nodeInstall);
    Assert.Contains($"'{SystemdRenderer.InstalledBackupCommandPath(node.Slot)}'", nodeInstall);
    Assert.Contains($"tavms-{node.Slot}-backup.path", nodeInstall);
  }

  [Fact]
  public void Kubernetes_renders_namespace_scoped_resources_and_validator_rejects_broken_manifests()
  {
    var plan = Plan("standalone");
    var files = PlatformRenderers.For("kubernetes").Render(plan, Context("kubernetes")).ToList();
    var site = plan.Instances.Single(i => i.Role == "site");
    var slotNs = KubernetesRenderer.InstanceNamespace(plan, site);
    var manifests = files.Single(f => f.RelativePath == KubernetesRenderer.InstanceManifestPath(site.Slot)).Content;
    foreach (var kind in new[] { "Namespace", "Secret", "PersistentVolumeClaim", "Service", "NetworkPolicy", "Deployment", "Component" })
      Assert.Contains($"kind: {kind}", manifests);
    Assert.Contains("kind: NetworkPolicy", manifests);
    Assert.Contains("name: default-deny", manifests);
    Assert.Contains("spec:\n  podSelector: {}\n  policyTypes: [Ingress, Egress]", manifests);
    Assert.Contains("name: allow-dapr-control-plane", manifests);
    Assert.Contains("kubernetes.io/metadata.name: dapr-system", manifests);
    Assert.Contains($"namespace: {slotNs}", manifests);
    // Every NetworkPolicy spec body is indented under spec, not emitted at column zero.
    foreach (var doc in manifests.Split("\n---\n").Where(d => d.Contains("kind: NetworkPolicy", StringComparison.Ordinal)))
    {
      var spec = doc[(doc.IndexOf("\nspec:\n", StringComparison.Ordinal) + 7)..];
      foreach (var line in spec.Split('\n').Where(l => l.Length > 0))
        Assert.StartsWith("  ", line);
    }
    foreach (var service in site.Services)
    {
      var deployment = manifests.Split("\n---\n")
        .Single(d => d.Contains("kind: Deployment", StringComparison.Ordinal) &&
          d.Contains($"  name: {service.Key}\n", StringComparison.Ordinal) &&
          d.Contains($"namespace: {slotNs}", StringComparison.Ordinal));
      Assert.Contains($"dapr.io/api-token-secret: \"tavms-{service.Key}-api-token\"", deployment);
      Assert.Contains($"dapr.io/app-token-secret: \"tavms-{service.Key}-app-token\"", deployment);
      Assert.Equal(service.Key == "roitrc", deployment.Contains("ROI_ALLOWED_ROOTS", StringComparison.Ordinal));
    }
    var apiTokenSecret = manifests.Split("\n---\n").Single(d =>
      d.Contains("kind: Secret", StringComparison.Ordinal) && d.Contains("  name: tavms-vmscfg-api-token\n", StringComparison.Ordinal));
    Assert.Contains("  token: ", apiTokenSecret);
    Assert.DoesNotContain("app-token", apiTokenSecret);
    var nodeManifest = files.Single(f => f.RelativePath == KubernetesRenderer.InstanceManifestPath(plan.Instances.Single(i => i.Role == "node").Slot)).Content;
    Assert.DoesNotContain("ROI_ALLOWED_ROOTS", nodeManifest);
    Assert.DoesNotContain("analytics-worker", nodeManifest);
    Assert.Contains(KubernetesRenderer.InfraNamespace(plan.InstallationId),
      files.Single(f => f.RelativePath == KubernetesRenderer.InfraManifestPath(plan.InstallationId)).Content);
    // Secrets are base64-encoded only.
    var daprSecret = manifests.Split("\n---\n").Single(doc => doc.Contains("name: dapr-" + site.Slot));
    Assert.Contains("statestore-connection-string:", daprSecret);
    foreach (var line in daprSecret.Split('\n').Where(l => l.StartsWith("  statestore-connection-string:", StringComparison.Ordinal)))
    {
      var value = line[(line.IndexOf(':') + 1)..].Trim();
      var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value));
      Assert.Contains($"postgres.{KubernetesRenderer.InfraNamespace(plan.InstallationId)}.svc.cluster.local", decoded);
    }
    Assert.DoesNotContain("golden-", manifests);

    // Removing the namespace of a slot breaks its namespaced objects.
    var withoutNamespace = files.Select(f => f.RelativePath == KubernetesRenderer.InstanceManifestPath(site.Slot)
      ? new RenderedFile(f.RelativePath, string.Join("\n---\n",
        manifests.Split("\n---\n").Where(doc => !doc.Contains("kind: Namespace"))))
      : f).ToList();
    Assert.Throws<ManifestException>(() => KubernetesRenderer.Validate(withoutNamespace, plan));
    // Duplicating a document is rejected.
    var duplicated = files.Select(f => f.RelativePath == KubernetesRenderer.InstanceManifestPath(site.Slot)
      ? new RenderedFile(f.RelativePath, manifests + "\n---\n" + manifests.Split("\n---\n")[0])
      : f).ToList();
    Assert.Throws<ManifestException>(() => KubernetesRenderer.Validate(duplicated, plan));
    // An unknown top-level key on a document is rejected instead of being silently ignored.
    var unknownKey = files.Select(f => f.RelativePath == KubernetesRenderer.InstanceManifestPath(site.Slot)
      ? new RenderedFile(f.RelativePath, manifests + "\n---\nbogus: true\n")
      : f).ToList();
    Assert.Throws<ManifestException>(() => KubernetesRenderer.Validate(unknownKey, plan));
  }

  [Fact]
  public void Windows_renderer_assigns_distinct_names_pipes_directories_ports_and_rabbit_settings()
  {
    var plan = Plan("standalone");
    var files = PlatformRenderers.For("windows").Render(plan, Context("windows")).ToDictionary(f => f.RelativePath);
    var services = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var pipes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var ports = new HashSet<int>();
    foreach (var instance in plan.Instances)
    {
      using var json = JsonDocument.Parse(files[WindowsRenderer.InstanceJsonPath(instance.Slot)].Content);
      var root = json.RootElement;
      Assert.Equal(instance.Role, root.GetProperty("role").GetString());
      Assert.Equal(instance.Slot, root.GetProperty("slot").GetString());
      var names = root.GetProperty("names");
      var service = names.GetProperty("windowsService").GetString()!;
      var pipe = names.GetProperty("controlPipe").GetString()!;
      Assert.True(services.Add(service));
      Assert.True(pipes.Add(pipe));
      Assert.True(dirs.Add(root.GetProperty("paths").GetProperty("root").GetString()!));
      Assert.Contains(instance.Slot, service);
      Assert.Contains(instance.Slot, pipe);
      Assert.StartsWith(WindowsRoot, root.GetProperty("paths").GetProperty("root").GetString());
      Assert.DoesNotContain("golden-", root.GetRawText());
      foreach (var port in root.GetProperty("ports").EnumerateObject())
        Assert.True(ports.Add(port.Value.GetInt32()), $"duplicate port {port.Value.GetInt32()}");
    }
    var infra = files[WindowsRenderer.InfrastructureJsonPath(plan.InstallationId)].Content;
    Assert.Contains(plan.Resources.Names["rabbitNodename"], infra);
    Assert.Contains(plan.Resources.Names["postgresService"], infra);
    var envConf = files[$"installations/{plan.InstallationId}/infrastructure/windows/rabbitmq-env-conf.bat"].Content;
    Assert.Contains($"set RABBITMQ_NODENAME={plan.Resources.Names["rabbitNodename"]}", envConf);
    Assert.Contains($"set ERL_EPMD_PORT={plan.Resources.Ports["epmd"]}", envConf);
    Assert.Contains($"inet_dist_listen_min {plan.Resources.Ports["erlang-distribution"]}", envConf);
    Assert.Contains("set HOME=", envConf);
    Assert.DoesNotContain("golden-", envConf);
    var pgConf = files[$"installations/{plan.InstallationId}/infrastructure/windows/tavms.conf"].Content;
    Assert.Contains($"port = {plan.Resources.Ports["postgres"]}", pgConf);
  }

  private static string CreateLinkFixture(InstanceStatePlan site, InstanceStatePlan node)
  {
    var dir = Path.Combine(Path.GetTempPath(), "ta-link-fixture-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    File.WriteAllText(Path.Combine(dir, "ca.crt"), "fixture-ca\n");
    File.WriteAllText(Path.Combine(dir, "membership.json"), "{\"authorityId\":\"site-1\"}\n");
    File.WriteAllText(Path.Combine(dir, "site.crt"), "fixture-site-cert\n");
    File.WriteAllText(Path.Combine(dir, "site.key"), "fixture-site-key\n");
    File.WriteAllText(Path.Combine(dir, "node.crt"), "fixture-node-cert\n");
    File.WriteAllText(Path.Combine(dir, "node.key"), "fixture-node-key\n");
    File.WriteAllText(Path.Combine(dir, "link-fixture.json"),
      JsonSerializer.Serialize(new
      {
        ca = "ca.crt",
        membership = "membership.json",
        instances = new Dictionary<string, object>
        {
          [$"{site.Role}/{site.LocalName}"] = new { identity = "site:main", cert = "site.crt", key = "site.key" },
          [$"{node.Role}/{node.LocalName}"] = new { identity = "node:main", cert = "node.crt", key = "node.key" },
        },
      }, new JsonSerializerOptions { WriteIndented = true }));
    return dir;
  }

  private static RenderContext ContextWithLinkFixture(string platform, string fixtureDir) => new()
  {
    Root = platform == "windows" ? WindowsRoot : LinuxRoot,
    InstallPrefix = InstallPrefix,
    AssetsDir = Path.Combine(RepoRoot, "init_files"),
    ReadSecret = relative => "golden-" + Path.GetFileName(relative),
    LinkFixture = LinkFixture.Load(fixtureDir),
  };

  [Fact]
  public void Compose_link_fixture_renders_mtls_env_mount_and_l4_forwarder_in_the_netns()
  {
    var plan = Plan("standalone");
    var site = plan.Instances.Single(i => i.Role == "site");
    var node = plan.Instances.Single(i => i.Role == "node");
    var fixtureDir = CreateLinkFixture(site, node);
    try
    {
      var files = PlatformRenderers.For("compose")
        .Render(plan, ContextWithLinkFixture("compose", fixtureDir))
        .ToDictionary(f => f.RelativePath);
      foreach (var (instance, identity) in new[] { (site, "site:main"), (node, "node:main") })
      {
        var compose = files[ComposeRenderer.InstanceComposePath(instance.Slot)].Content;
        var linkPort = instance.Ports["vmssingleton.link"];
        var forwardPort = instance.Ports["vmssingleton.link-forward"];
        Assert.True(linkPort != forwardPort);
        Assert.True(instance.Ports.ContainsKey("vmssingleton.link"));
        Assert.True(instance.Ports.ContainsKey("vmssingleton.link-forward"));
        Assert.Contains($"      VMS_LINK_PORT: \"{linkPort}\"", compose);
        Assert.Contains($"      VMS_LINK_IDENTITY: \"{identity}\"", compose);
        Assert.Contains("      VMS_LINK_TLS_CERT: \"/run/secrets/link/cert.pem\"", compose);
        Assert.Contains("      VMS_LINK_TLS_KEY: \"/run/secrets/link/key.pem\"", compose);
        Assert.Contains("      VMS_LINK_TLS_CA: \"/run/secrets/link/ca.crt\"", compose);
        Assert.Contains("      VMS_LINK_MEMBERSHIP_FILE: \"/run/secrets/link/membership.json\"", compose);
        Assert.Contains($":/run/secrets/link:ro", compose);
        Assert.Contains($"  link-forward-{instance.Slot}:", compose);
        Assert.Contains($"\"TCP-LISTEN:{forwardPort},fork,reuseaddr\"", compose);
        Assert.Contains($"\"TCP:127.0.0.1:{linkPort}\"", compose);
        Assert.Contains($"- \"0.0.0.0:{forwardPort}:{forwardPort}\"", compose);
        Assert.Equal(1, Regex.Matches(compose, @"^    ports:$", RegexOptions.Multiline).Count);
        Assert.DoesNotContain("fixture-site-key", compose);
        Assert.DoesNotContain("fixture-node-key", compose);
        var forwarderStart = compose.IndexOf($"  link-forward-{instance.Slot}:", StringComparison.Ordinal);
        var nextService = Regex.Match(compose[(forwarderStart + 1)..], @"\n  \S");
        var forwarder = nextService.Success
          ? compose[forwarderStart..(forwarderStart + 1 + nextService.Index)]
          : compose[forwarderStart..];
        Assert.Contains("image: alpine/socat:latest", forwarder);
        Assert.Contains($"network_mode: \"service:{ComposeRenderer.NetnsName(instance)}\"", forwarder);
        Assert.DoesNotContain("secrets/link", forwarder);
        Assert.DoesNotContain("cert.pem", forwarder);
        Assert.DoesNotContain("TLS", forwarder);
      }
      var siteCompose = files[ComposeRenderer.InstanceComposePath(site.Slot)].Content;
      var nodeCompose = files[ComposeRenderer.InstanceComposePath(node.Slot)].Content;
      var forwardAppId = site.Services.Single(s => s.Key == "vmssingleton").AppId;
      var remoteFsAppId = node.Services.Single(s => s.Key == "vmsfs").AppId;
      Assert.Contains($"      VMS_LINK_FORWARD_APP_ID: \"{forwardAppId}\"", siteCompose);
      Assert.Contains($"      VMS_LINK_REMOTE_APP_IDS: \"{remoteFsAppId}\"", siteCompose);
      Assert.DoesNotContain("VMS_LINK_FORWARD_APP_ID", nodeCompose);

      var plain = PlatformRenderers.For("compose").Render(plan, Context("compose")).ToDictionary(f => f.RelativePath);
      foreach (var instance in plan.Instances)
      {
        var compose = plain[ComposeRenderer.InstanceComposePath(instance.Slot)].Content;
        Assert.DoesNotContain("VMS_LINK_", compose);
        Assert.DoesNotContain("link-forward-", compose);
        Assert.DoesNotContain($"{instance.Ports["vmssingleton.link-forward"]}:{instance.Ports["vmssingleton.link-forward"]}", compose);
      }

      var secretRoot = Path.Combine(Path.GetTempPath(), "ta-link-materialize-" + Guid.NewGuid().ToString("N"));
      try
      {
        var store = new SecretStore(secretRoot);
        LinkFixtureMaterializer.Materialize(plan, store, LinkFixture.Load(fixtureDir));
        foreach (var instance in plan.Instances)
        {
          var dir = Path.Combine(secretRoot, "instances", instance.Slot, "secrets", "link");
          Assert.Equal("fixture-ca\n", File.ReadAllText(Path.Combine(dir, "ca.crt")));
          Assert.Equal("{\"authorityId\":\"site-1\"}\n", File.ReadAllText(Path.Combine(dir, "membership.json")));
          Assert.Equal(instance.Role == "site" ? "fixture-site-cert\n" : "fixture-node-cert\n",
            File.ReadAllText(Path.Combine(dir, "cert.pem")));
          Assert.Equal(instance.Role == "site" ? "fixture-site-key\n" : "fixture-node-key\n",
            File.ReadAllText(Path.Combine(dir, "key.pem")));
        }
      }
      finally
      {
        if (Directory.Exists(secretRoot)) Directory.Delete(secretRoot, recursive: true);
      }

      foreach (var platform in new[] { "systemd", "kubernetes", "windows" })
      {
        Assert.Throws<ManifestException>(() =>
          PlatformRenderers.For(platform).Render(plan, ContextWithLinkFixture(platform, fixtureDir)));
      }
    }
    finally
    {
      Directory.Delete(fixtureDir, recursive: true);
    }
  }

  [Fact]
  public void Link_fixture_refuses_a_missing_instance_and_escaping_paths()
  {
    var plan = Plan("standalone");
    var site = plan.Instances.Single(i => i.Role == "site");
    var node = plan.Instances.Single(i => i.Role == "node");
    var dir = Path.Combine(Path.GetTempPath(), "ta-link-fixture-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
      File.WriteAllText(Path.Combine(dir, "ca.crt"), "ca\n");
      File.WriteAllText(Path.Combine(dir, "membership.json"), "{}\n");
      File.WriteAllText(Path.Combine(dir, "site.crt"), "cert\n");
      File.WriteAllText(Path.Combine(dir, "site.key"), "key\n");
      File.WriteAllText(Path.Combine(dir, "link-fixture.json"), JsonSerializer.Serialize(new
      {
        ca = "ca.crt",
        membership = "membership.json",
        instances = new Dictionary<string, object>
        {
          [$"{site.Role}/{site.LocalName}"] = new { identity = "site:main", cert = "site.crt", key = "site.key" },
        },
      }));
      var fixture = LinkFixture.Load(dir);
      var missing = Assert.Throws<ManifestException>(() => fixture.Require(node));
      Assert.Contains($"{node.Role}/{node.LocalName}", missing.Message);

      File.WriteAllText(Path.Combine(dir, "link-fixture.json"), JsonSerializer.Serialize(new
      {
        ca = "../outside.crt",
        membership = "membership.json",
        instances = new Dictionary<string, object>
        {
          [$"{site.Role}/{site.LocalName}"] = new { identity = "site:main", cert = "site.crt", key = "site.key" },
        },
      }));
      Assert.Throws<ManifestException>(() => LinkFixture.Load(dir));
    }
    finally
    {
      Directory.Delete(dir, recursive: true);
    }
  }

  private static int CountOf(string text, string value)
  {
    var count = 0;
    for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
         index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
      count++;
    return count;
  }

  [Fact]
  public void Compose_contour_shares_one_netns_and_publishes_only_operator_ports()
  {
    var plan = Plan("standalone");
    var composeFiles = PlatformRenderers.For("compose").Render(plan, Context("compose"))
      .ToDictionary(f => f.RelativePath);
    foreach (var instance in plan.Instances)
    {
      var compose = composeFiles[ComposeRenderer.InstanceComposePath(instance.Slot)].Content;
      var netns = ComposeRenderer.NetnsName(instance);
      Assert.Contains($"  {netns}:", compose);
      Assert.Contains("    networks: [contour, infra]", compose);
      Assert.Equal(1, Regex.Matches(compose, @"^    ports:$", RegexOptions.Multiline).Count);
      var members = instance.Services.Count * 2
        + (instance.Role == "site" ? 1 : 0)
        + (instance.Role == "node" && instance.MediaMtx ? 1 : 0)
        + (instance.Services.Any(s => s.Placement) && instance.Ports.ContainsKey("placement.grpc") ? 1 : 0);
      Assert.Equal(members, CountOf(compose, $"network_mode: \"service:{netns}\""));
      // The SQLite resolver is mounted only by this contour's sidecars, never by apps or another slot.
      Assert.Equal(instance.Services.Count,
        CountOf(compose, $"instances/{instance.Slot}/dapr:/dapr-state:rw"));
      Assert.Equal(instance.Services.Count,
        CountOf(compose, "--dapr-internal-grpc-listen-address"));
      Assert.DoesNotContain("http://keycloak-", compose);
      Assert.Equal(instance.Role == "site" ? 1 : 0, CountOf(compose, $"  keycloak-{instance.Slot}:"));
      Assert.Equal(instance.Role == "node" && instance.MediaMtx ? 1 : 0,
        CountOf(compose, $"  mediamtx-{instance.Slot}:"));
    }
    var site = plan.Instances.Single(i => i.Role == "site");
    var node = plan.Instances.Single(i => i.Role == "node");
    var siteCompose = composeFiles[ComposeRenderer.InstanceComposePath(site.Slot)].Content;
    var nodeCompose = composeFiles[ComposeRenderer.InstanceComposePath(node.Slot)].Content;
    Assert.DoesNotContain("placement-", siteCompose);
    Assert.Contains($"placement-{node.Slot}:", nodeCompose);
  }

  [Fact]
  public void Placement_health_and_metrics_ports_are_reserved_per_instance()
  {
    var plan = Plan("standalone");
    var all = plan.Instances.SelectMany(i => i.Ports.Values).ToList();
    Assert.Equal(all.Count, all.Distinct().Count());
    var site = plan.Instances.Single(i => i.Role == "site");
    Assert.DoesNotContain(site.Ports.Keys, k => k.StartsWith("placement.", StringComparison.Ordinal));
    var node = plan.Instances.Single(i => i.Role == "node");
    Assert.True(node.Ports.ContainsKey("placement.grpc"));
    Assert.True(node.Ports.ContainsKey("placement.healthz"));
    Assert.True(node.Ports.ContainsKey("placement.metrics"));
  }
}
