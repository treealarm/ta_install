using System.Text;
using System.Text.Json;
using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class KubernetesRenderTests
{
  private const string StandaloneFixture = "standalone";
  private const string NamedNodesFixture = "named-nodes";
  private const string KeycloakRealmSecret = "keycloak-realm";
  private const string KeycloakEnvSecret = "keycloak-env";
  private const string RealmJsonKey = "realm.json";
  private const string TokenKey = "token";
  private const string DeploymentKind = "kind: Deployment";
  private const string SecretKind = "kind: Secret";
  private const string ServiceKind = "kind: Service";
  private const string ComponentKind = "kind: Component";
  private const string NetworkPolicyKind = "kind: NetworkPolicy";
  private const string VmsCfgService = "  name: vmscfg\n";

  private static readonly string RepoRoot = FindRepoRoot();
  private static readonly string FixtureRoot = GoldenFixtures.Root;

  private static string FindRepoRoot()
  {
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
    {
      if (File.Exists(Path.Combine(dir.FullName, "tools", "TaVms.Install", "TaVms.Install.csproj")))
        return dir.FullName;
    }
    throw new DirectoryNotFoundException("ta_install repository root not found");
  }

  private static InstallationPlan Plan(string fixture)
  {
    var manifest = ManifestReader.ParseFile(Path.Combine(FixtureRoot, $"{fixture}.json"));
    return InstallationPlanner.Plan(manifest, new HostRegistryDocument(), new PlannerOptions("ignored")).Plan;
  }

  private static RenderContext Context() => new()
  {
    Root = "/srv/treealarm",
    InstallPrefix = "/opt/treealarm/vms",
    AssetsDir = Path.Combine(RepoRoot, "init_files"),
    ReadSecret = relative => "golden-" + Path.GetFileName(relative),
  };

  private static List<RenderedFile> Render(string fixture, out InstallationPlan plan)
  {
    plan = Plan(fixture);
    return PlatformRenderers.For("kubernetes").Render(plan, Context()).ToList();
  }

  private static string InstanceDoc(string files, Func<string, bool> predicate) =>
    files.Split("\n---\n").Single(predicate);

  private static IReadOnlyList<RenderedFile> MutateDoc(
    IReadOnlyList<RenderedFile> files, string path, Func<string, bool> match, Func<string, string> mutate) =>
    files.Select(file => file.RelativePath != path
        ? file
        : new RenderedFile(file.RelativePath, string.Join("\n---\n",
          file.Content.Split("\n---\n").Select(doc => match(doc) ? mutate(doc) : doc))))
      .ToList();

  private static string ReplaceSecretValue(string secretDoc, string dataKey, string find, string replace)
  {
    var prefix = $"  {dataKey}: ";
    var lines = secretDoc.Split('\n').ToList();
    var index = lines.FindIndex(line => line.StartsWith(prefix, StringComparison.Ordinal));
    Assert.True(index >= 0, $"Secret has no key {dataKey}");
    var encoded = lines[index][prefix.Length..];
    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
    Assert.Contains(find, decoded);
    lines[index] = prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(decoded.Replace(find, replace, StringComparison.Ordinal)));
    return string.Join('\n', lines);
  }

  private static void AssertRejected(
    IReadOnlyList<RenderedFile> files, InstallationPlan plan, string expected)
  {
    var error = Assert.Throws<ManifestException>(() => KubernetesRenderer.Validate(files, plan));
    Assert.True(error.Message.Contains(expected, StringComparison.Ordinal), error.Message);
  }

  [Fact]
  public void Keycloak_realm_mounts_the_generated_secret_and_imports_it()
  {
    var files = Render(StandaloneFixture, out var plan);
    var site = plan.Instances.Single(i => i.Role == "site");
    var path = KubernetesRenderer.InstanceManifestPath(site.Slot);
    var manifests = files.Single(f => f.RelativePath == path).Content;

    var keycloak = InstanceDoc(manifests, doc =>
      doc.Contains(DeploymentKind, StringComparison.Ordinal) &&
      doc.Contains($"  name: keycloak-{site.Slot}\n", StringComparison.Ordinal));
    Assert.Contains("        secret:\n          secretName: " + KeycloakRealmSecret, keycloak);
    Assert.DoesNotContain("configMap:", keycloak);
    Assert.Contains("/opt/keycloak/data/import/realm.json", keycloak);
    Assert.Contains($"subPath: {RealmJsonKey}", keycloak);
    Assert.Contains("--import-realm", keycloak);

    var realmSecret = InstanceDoc(manifests, doc =>
      doc.Contains(SecretKind, StringComparison.Ordinal) &&
      doc.Contains($"  name: {KeycloakRealmSecret}\n", StringComparison.Ordinal));
    var encoded = realmSecret.Split('\n')
      .Single(line => line.StartsWith($"  {RealmJsonKey}: ", StringComparison.Ordinal))
      .Split(':', 2)[1].Trim();
    var realmJson = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
    using var realm = JsonDocument.Parse(realmJson);
    Assert.Equal(site.Keycloak["realm"], realm.RootElement.GetProperty("realm").GetString());
    var client = realm.RootElement.GetProperty("clients").EnumerateArray()
      .Single(c => c.GetProperty("clientId").GetString() == site.Keycloak["client"]);
    Assert.True(client.GetProperty("enabled").GetBoolean());
    var admin = realm.RootElement.GetProperty("users").EnumerateArray()
      .Single(user => user.GetProperty("username").GetString() == "admin");
    var credential = admin.GetProperty("credentials").EnumerateArray()
      .Single(entry => entry.GetProperty("type").GetString() == "password");
    Assert.Equal("golden-keycloak-realm-admin.password", credential.GetProperty("value").GetString());
    Assert.DoesNotContain("\"value\": \"admin\"", realmJson);
    Assert.DoesNotContain(PlatformRenderers.RealmAdminPasswordPlaceholder, realmJson);

    Assert.Empty(KubernetesRenderer.Validate(files, plan));
  }

  [Fact]
  public void Empty_allowed_environment_values_stay_present_in_the_secret()
  {
    var manifest = ManifestReader.Parse("""{ "formatVersion": 1, "installationId": "pc-site", "profile": "site" }""");
    var plan = InstallationPlanner.Plan(manifest, new HostRegistryDocument(), new PlannerOptions("ignored")).Plan;
    var files = PlatformRenderers.For("kubernetes").Render(plan, Context()).ToList();
    Assert.Empty(KubernetesRenderer.Validate(files, plan));
    var site = plan.Instances.Single();
    var manifests = files.Single(f => f.RelativePath == KubernetesRenderer.InstanceManifestPath(site.Slot)).Content;
    var vmscfg = InstanceDoc(manifests, doc =>
      doc.Contains(SecretKind, StringComparison.Ordinal) &&
      doc.Contains("  name: tavms-vmscfg-env\n", StringComparison.Ordinal));
    Assert.Contains("  MEDIA_SERVER_PAIRS: \"\"\n", vmscfg);
  }

  [Fact]
  public void Rabbitmq_config_is_mounted_from_a_secret_with_the_admin_credentials()
  {
    var files = Render(StandaloneFixture, out _);
    var infra = files.Single(f =>
      f.RelativePath == KubernetesRenderer.InfraManifestPath("pc-1")).Content;
    var config = InstanceDoc(infra, doc =>
      doc.Contains(SecretKind, StringComparison.Ordinal) &&
      doc.Contains("  name: tavms-infra-rabbitmq-config\n", StringComparison.Ordinal));
    var encoded = config.Split('\n')
      .Single(line => line.StartsWith("  rabbitmq.conf: ", StringComparison.Ordinal))
      .Split(':', 2)[1].Trim();
    var conf = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
    Assert.Contains("default_user = tavms-admin-pc-1\n", conf);
    Assert.Contains("default_pass = golden-rabbitmq-admin.password\n", conf);
    Assert.Contains("default_permissions.configure = .*\n", conf);
    var rabbit = InstanceDoc(infra, doc =>
      doc.Contains(DeploymentKind, StringComparison.Ordinal) &&
      doc.Contains("  name: rabbitmq\n", StringComparison.Ordinal));
    Assert.Contains("secretName: tavms-infra-rabbitmq-config", rabbit);
    Assert.Contains("mountPath: /etc/rabbitmq/conf.d/20-config.conf", rabbit);
    Assert.Contains("subPath: rabbitmq.conf", rabbit);
    Assert.DoesNotContain("RABBITMQ_DEFAULT_PASS", rabbit);
  }

  [Fact]
  public void Dapr_control_plane_egress_covers_service_and_target_ports()
  {
    var files = Render(StandaloneFixture, out var plan);
    var site = plan.Instances.Single(i => i.Role == "site");
    var manifests = files.Single(f =>
      f.RelativePath == KubernetesRenderer.InstanceManifestPath(site.Slot)).Content;
    var policy = InstanceDoc(manifests, doc =>
      doc.Contains(NetworkPolicyKind, StringComparison.Ordinal) &&
      doc.Contains("  name: allow-dapr-control-plane\n", StringComparison.Ordinal));
    var ports = policy.Split('\n').Select(line => line.Trim()).ToHashSet(StringComparer.Ordinal);
    foreach (var port in new[] { 443, 80, 6500, 50001, 50005, 50006, 9090 })
      Assert.Contains($"port: {port}", ports);
  }

  [Theory]
  [InlineData(StandaloneFixture)]
  [InlineData(NamedNodesFixture)]
  public void Kubernetes_validator_accepts_the_complete_resource_graph(string fixture)
  {
    var files = Render(fixture, out var plan);
    Assert.Empty(KubernetesRenderer.Validate(files, plan));
  }

  [Fact]
  public void Kubernetes_validator_rejects_a_realm_secret_mounted_as_configmap()
  {
    var files = Render(StandaloneFixture, out var plan);
    var site = plan.Instances.Single(i => i.Role == "site");
    var path = KubernetesRenderer.InstanceManifestPath(site.Slot);
    var mutated = MutateDoc(files, path,
      doc => doc.Contains(DeploymentKind, StringComparison.Ordinal) &&
             doc.Contains($"  name: keycloak-{site.Slot}\n", StringComparison.Ordinal),
      doc => doc.Replace(
        $"        secret:\n          secretName: {KeycloakRealmSecret}",
        $"        configMap:\n          name: {KeycloakRealmSecret}", StringComparison.Ordinal));

    AssertRejected(mutated, plan,
      $"references ConfigMap '{KeycloakRealmSecret}' in namespace '{KubernetesRenderer.InstanceNamespace(plan, site)}', but it is a Secret");
  }

  [Fact]
  public void Kubernetes_validator_checks_type_namespace_name_and_key_of_references()
  {
    var files = Render(StandaloneFixture, out var plan);
    var site = plan.Instances.Single(i => i.Role == "site");
    var node = plan.Instances.Single(i => i.Role == "node");
    var sitePath = KubernetesRenderer.InstanceManifestPath(site.Slot);
    var nodePath = KubernetesRenderer.InstanceManifestPath(node.Slot);
    var siteNs = KubernetesRenderer.InstanceNamespace(plan, site);
    var nodeNs = KubernetesRenderer.InstanceNamespace(plan, node);

    AssertRejected(MutateDoc(files, sitePath,
        doc => doc.Contains($"  name: keycloak-{site.Slot}\n", StringComparison.Ordinal) &&
               doc.Contains(DeploymentKind, StringComparison.Ordinal),
        doc => doc.Replace($"            name: {KeycloakEnvSecret}",
          "            name: missing-env", StringComparison.Ordinal)),
      plan, "references missing Secret 'missing-env'");

    AssertRejected(MutateDoc(files, sitePath,
        doc => doc.Contains($"  name: keycloak-{site.Slot}\n", StringComparison.Ordinal) &&
               doc.Contains(DeploymentKind, StringComparison.Ordinal),
        doc => doc.Replace("        - secretRef:", "        - configMapRef:", StringComparison.Ordinal)),
      plan, $"references ConfigMap '{KeycloakEnvSecret}' in namespace '{siteNs}', but it is a Secret");

    AssertRejected(MutateDoc(files, nodePath,
        doc => doc.Contains(ComponentKind, StringComparison.Ordinal) &&
               doc.Contains("  name: statestore\n", StringComparison.Ordinal),
        doc => doc.Replace("key: \"statestore-connection-string\"",
          "key: \"statestore-connection-string-missing\"", StringComparison.Ordinal)),
      plan, $"references missing key 'statestore-connection-string-missing' in Secret 'dapr-{node.Slot}' (namespace '{nodeNs}')");

    AssertRejected(MutateDoc(files, sitePath,
        doc => doc.Contains(SecretKind, StringComparison.Ordinal) &&
               doc.Contains($"  name: {KeycloakRealmSecret}\n", StringComparison.Ordinal),
        doc => doc.Replace($"  namespace: {siteNs}", $"  namespace: {nodeNs}", StringComparison.Ordinal)),
      plan, $"references missing Secret '{KeycloakRealmSecret}' in namespace '{siteNs}'");

    AssertRejected(MutateDoc(files, sitePath,
        doc => doc.Contains(SecretKind, StringComparison.Ordinal) &&
               doc.Contains($"  name: {KeycloakRealmSecret}\n", StringComparison.Ordinal),
        doc => doc.Replace($"  {RealmJsonKey}:", "  other.json:", StringComparison.Ordinal)),
      plan, $"volumeMount 'realm' uses subPath '{RealmJsonKey}', which is not a key of Secret '{KeycloakRealmSecret}'");

    AssertRejected(MutateDoc(files, sitePath,
        doc => doc.Contains(SecretKind, StringComparison.Ordinal) &&
               doc.Contains("  name: tavms-vmscfg-api-token\n", StringComparison.Ordinal),
        doc => doc.Replace($"  {TokenKey}: ", "  other: ", StringComparison.Ordinal)),
      plan, $"references missing key '{TokenKey}' in Secret 'tavms-vmscfg-api-token'");

    AssertRejected(MutateDoc(files, sitePath,
        doc => doc.Contains(DeploymentKind, StringComparison.Ordinal) &&
               doc.Contains(VmsCfgService, StringComparison.Ordinal),
        doc => doc.Replace("dapr.io/app-id: \"vmscfg\"", "dapr.io/app-id: \"vmscfg-missing\"", StringComparison.Ordinal)),
      plan, "references missing Service 'vmscfg-missing' for dapr.io/app-id");

    AssertRejected(MutateDoc(files, sitePath,
        doc => doc.Contains(DeploymentKind, StringComparison.Ordinal) &&
               doc.Contains(VmsCfgService, StringComparison.Ordinal),
        doc => doc.Replace("claimName: logs", "claimName: missing-logs", StringComparison.Ordinal)),
      plan, "references missing PersistentVolumeClaim 'missing-logs'");

    AssertRejected(MutateDoc(files, sitePath,
        doc => doc.Contains(DeploymentKind, StringComparison.Ordinal) &&
               doc.Contains(VmsCfgService, StringComparison.Ordinal),
        doc => doc.Replace("        - name: logs\n          mountPath:",
          "        - name: logs-missing\n          mountPath:", StringComparison.Ordinal)),
      plan, "volumeMount 'logs-missing' references a volume that is not declared in volumes");

    AssertRejected(MutateDoc(files, sitePath,
        doc => doc.Contains(ServiceKind, StringComparison.Ordinal) &&
               doc.Contains(VmsCfgService, StringComparison.Ordinal),
        doc => doc.Replace("  selector:\n    app: vmscfg", "  selector:\n    app: vmscfg-missing", StringComparison.Ordinal)),
      plan, "selector matches no pod template in namespace");

    AssertRejected(MutateDoc(files, sitePath,
        doc => doc.Contains(ServiceKind, StringComparison.Ordinal) &&
               doc.Contains(VmsCfgService, StringComparison.Ordinal),
        doc => doc.Replace($"targetPort: {site.Ports["vmscfg.app"]}", "targetPort: 1", StringComparison.Ordinal)),
      plan, "targets containerPort 1");

    AssertRejected(MutateDoc(files, sitePath,
        doc => doc.Contains(NetworkPolicyKind, StringComparison.Ordinal) &&
               doc.Contains("  name: allow-keycloak-ingress\n", StringComparison.Ordinal),
        doc => doc.Replace("          treealarm.dev/tier: slot", "          treealarm.dev/tier: nowhere", StringComparison.Ordinal)),
      plan, "namespace selector labels");

    AssertRejected(MutateDoc(files, sitePath,
        doc => doc.Contains(SecretKind, StringComparison.Ordinal) &&
               doc.Contains("  name: tavms-web-vms-env\n", StringComparison.Ordinal),
        doc => ReplaceSecretValue(doc, "KEYCLOAK_URL",
          $".svc.cluster.local:{site.Ports["keycloak.http"]}", ".svc.cluster.local:1")),
      plan, $"references port 1 of Service 'keycloak-{site.Slot}'");

    AssertRejected(MutateDoc(files, nodePath,
        doc => doc.Contains(SecretKind, StringComparison.Ordinal) &&
               doc.Contains($"  name: dapr-{node.Slot}\n", StringComparison.Ordinal),
        doc => ReplaceSecretValue(doc, "statestore-connection-string",
          $"postgres.{KubernetesRenderer.InfraNamespace(plan.InstallationId)}.svc.cluster.local",
          $"ghost.{KubernetesRenderer.InfraNamespace(plan.InstallationId)}.svc.cluster.local")),
      plan, "references Service 'ghost' in namespace '"
        + KubernetesRenderer.InfraNamespace(plan.InstallationId) + "' that is not rendered");
  }

  [Theory]
  [InlineData(StandaloneFixture)]
  [InlineData(NamedNodesFixture)]
  public void Every_rendered_deployment_container_uses_the_local_image_when_present(string fixture)
  {
    var files = Render(fixture, out _);
    foreach (var file in files)
    {
      foreach (var doc in file.Content.Split("\n---\n"))
      {
        if (!doc.Contains(DeploymentKind, StringComparison.Ordinal)) continue;
        var lines = doc.Split('\n');
        var images = lines.Count(line => line.TrimStart().StartsWith("image:", StringComparison.Ordinal));
        var policies = lines.Count(line => line.TrimStart().StartsWith("imagePullPolicy:", StringComparison.Ordinal));
        Assert.True(images > 0, file.RelativePath);
        Assert.Equal(images, policies);
        Assert.Contains("imagePullPolicy: IfNotPresent", doc);
      }
    }
  }

  [Fact]
  public void Kubernetes_validator_rejects_a_volume_name_missing_from_a_mount_and_a_deployment_selector_mismatch()
  {
    var files = Render(StandaloneFixture, out var plan);
    var site = plan.Instances.Single(i => i.Role == "site");
    var path = KubernetesRenderer.InstanceManifestPath(site.Slot);

    AssertRejected(MutateDoc(files, path,
        doc => doc.Contains(DeploymentKind, StringComparison.Ordinal) &&
               doc.Contains(VmsCfgService, StringComparison.Ordinal),
        doc => doc.Replace("  selector:\n    matchLabels:\n      app: vmscfg",
          "  selector:\n    matchLabels:\n      app: vmscfg-mismatch", StringComparison.Ordinal)),
      plan, "selector does not match the pod template labels");
  }
}
