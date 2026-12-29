using System.Text;
using System.Text.RegularExpressions;

namespace TaVms.Install;

/// <summary>Renders the installation plan as Kubernetes manifests without a cluster: one
/// namespace per slot with a default-deny NetworkPolicy, per-service Secrets, PVCs, Services and
/// Deployments with Dapr annotations, plus an installation-scoped infrastructure namespace for
/// PostgreSQL and RabbitMQ. The validator checks the generated structure (names, namespaces,
/// references, mediaMtx on/off) without contacting an API server.</summary>
public sealed partial class KubernetesRenderer : IPlatformRenderer
{
  public static readonly KubernetesRenderer Instance = new();

  public string Platform => "kubernetes";

  public static string InfraNamespace(string installationId) => $"tavms-infra-{installationId}";

  public static string InstanceNamespace(InstallationPlan plan, InstanceStatePlan instance) =>
    $"tavms-{plan.InstallationId}-{instance.Slot}";

  public static string PostgresHost(InstallationPlan plan) =>
    $"postgres.{InfraNamespace(plan.InstallationId)}.svc.cluster.local";

  public static string RabbitMqHost(InstallationPlan plan) =>
    $"rabbitmq.{InfraNamespace(plan.InstallationId)}.svc.cluster.local";

  public static string InfraManifestPath(string installationId) =>
    $"installations/{installationId}/infrastructure/kubernetes/manifests.yaml";

  public static string InstanceManifestPath(string slot) =>
    $"instances/{slot}/kubernetes/manifests.yaml";

  public IReadOnlyList<RenderedFile> Render(InstallationPlan plan, RenderContext context)
  {
    if (context.LinkFixture is not null)
      throw new ManifestException("link fixture rendering is supported by the compose renderer only");
    ServiceCatalog.CheckPlatformSupport(plan, Platform);
    var files = new List<RenderedFile>
    {
      new(InfraManifestPath(plan.InstallationId), RenderInfra(plan, context)),
    };
    foreach (var instance in plan.Instances)
      files.Add(new(InstanceManifestPath(instance.Slot), RenderInstance(plan, instance, context)));
    Validate(files, plan);
    return files;
  }

  private static string RenderInfra(InstallationPlan plan, RenderContext context)
  {
    var id = plan.InstallationId;
    var ns = InfraNamespace(id);
    var secretsDir = $"installations/{id}/infrastructure/secrets";
    var postgresPassword = RequireSecret(context, $"{secretsDir}/postgres-admin.password");
    var rabbitPassword = RequireSecret(context, $"{secretsDir}/rabbitmq-admin.password");
    var docs = new List<string>
    {
      NamespaceDoc(ns, id, "infrastructure", null),
      SecretDoc(ns, "tavms-infra-credentials", new SortedDictionary<string, string>(StringComparer.Ordinal)
      {
        ["postgres-admin-password"] = postgresPassword,
        ["rabbitmq-admin-user"] = ComposeMaterializer.RabbitMqAdminUser(id),
        ["rabbitmq-admin-password"] = rabbitPassword,
      }),
      PvcDoc(ns, "postgres-data", "10Gi", "ReadWriteOnce"),
      PvcDoc(ns, "rabbitmq-data", "10Gi", "ReadWriteOnce"),
      ServiceDoc(ns, "postgres", "postgres", [("postgres", 5432, "TCP")]),
      ServiceDoc(ns, "rabbitmq", "rabbitmq", [("amqp", 5672, "TCP"), ("management", 15672, "TCP")]),
      DeploymentDoc(ns, "postgres", "postgres", "treealarm/postgres:latest", 5432, 5432,
        env:
        [
          ("POSTGRES_DB", "postgres"),
          ("POSTGRES_USER", ComposeMaterializer.PostgresAdminUser),
          ("POSTGRES_PASSWORD", "secret:tavms-infra-credentials:postgres-admin-password"),
        ],
        mounts: [("/var/lib/postgresql", "postgres-data")],
        volumes: ["postgres-data"],
        strategyRecreate: true),
      DeploymentDoc(ns, "rabbitmq", "rabbitmq", "rabbitmq:management", 5672, 5672,
        env:
        [
          ("RABBITMQ_DEFAULT_USER", "secret:tavms-infra-credentials:rabbitmq-admin-user"),
          ("RABBITMQ_DEFAULT_PASS", "secret:tavms-infra-credentials:rabbitmq-admin-password"),
          ("RABBITMQ_NODENAME", $"tavms-{id}@localhost"),
        ],
        mounts: [("/var/lib/rabbitmq", "rabbitmq-data")],
        volumes: ["rabbitmq-data"],
        extraPorts: [(15672, "management")],
        strategyRecreate: true),
      NetworkPolicyDoc(ns, "default-deny", null,
      [
        "policyTypes: [Ingress, Egress]",
      ]),
      NetworkPolicyDoc(ns, "allow-dns", null,
      [
        "egress:",
        "- to:",
        "  - namespaceSelector:",
        "      matchLabels:",
        "        kubernetes.io/metadata.name: kube-system",
        "  ports:",
        "  - protocol: UDP",
        "    port: 53",
        "  - protocol: TCP",
        "    port: 53",
      ]),
      NetworkPolicyDoc(ns, "allow-slot-clients", null,
      [
        "ingress:",
        "- from:",
        "  - namespaceSelector:",
        "      matchLabels:",
        $"        treealarm.dev/installation: {PlatformRenderers.Quote(id)}",
        "        treealarm.dev/tier: slot",
        "  ports:",
        "  - protocol: TCP",
        "    port: 5432",
        "  - protocol: TCP",
        "    port: 5672",
      ]),
    };
    return string.Join("\n---\n", docs);
  }

  private static string RenderInstance(InstallationPlan plan, InstanceStatePlan instance, RenderContext context)
  {
    var id = plan.InstallationId;
    var slot = instance.Slot;
    var ns = InstanceNamespace(plan, instance);
    var secrets = ServiceMaterializer.ResolveSecrets(instance, rel => RequireSecret(context, rel));
    var docs = new List<string>
    {
      NamespaceDoc(ns, id, "slot", slot),
      PvcDoc(ns, "logs", "2Gi", "ReadWriteMany"),
    };
    if (instance.Services.Any(s => s.NeedsData)) docs.Add(PvcDoc(ns, "data", "10Gi", "ReadWriteOnce"));
    if (instance.Services.Any(s => s.NeedsStorage)) docs.Add(PvcDoc(ns, "media-storage", "50Gi", "ReadWriteOnce"));
    if (instance.Services.Any(s => s.NeedsExports)) docs.Add(PvcDoc(ns, "exports", "10Gi", "ReadWriteOnce"));

    docs.Add(SecretDoc(ns, $"dapr-{slot}", new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["statestore-connection-string"] = ServiceMaterializer.StateStoreConnectionString(
        instance, secrets, PostgresHost(plan), 5432),
      ["orderpubsub-url"] = ServiceMaterializer.PubSubUrl(
        instance, secrets, RabbitMqHost(plan), 5672),
    }));
    docs.Add(WithNamespace(RenderStateStoreYamlDoc(ServiceMaterializer.RenderStateStoreYaml(
      instance, secrets, PostgresHost(plan), 5432, literal: false,
      secretName: $"dapr-{slot}", secretKey: "statestore-connection-string")), ns));
    docs.Add(WithNamespace(RenderPubSubYamlDoc(ServiceMaterializer.RenderPubSubYaml(
      instance, secrets, RabbitMqHost(plan), 5672, literal: false,
      secretName: $"dapr-{slot}", secretKey: "orderpubsub-url")), ns));

    var keycloakPort = instance.Ports.TryGetValue("keycloak.http", out var kcPort) ? kcPort : 0;
    foreach (var service in instance.Services)
    {
      var upperKey = service.Key.ToUpperInvariant().Replace('-', '_');
      var env = ServiceMaterializer.BuildServiceEnv(plan, instance, service, secrets, context.BaseEnv,
        context.Root, "kubernetes");
      foreach (var (key, value) in AppEnvironmentOverrides(plan, instance, service, keycloakPort, ns))
        env[key] = value;
      docs.Add(SecretDoc(ns, $"tavms-{service.Key}-env",
        new SortedDictionary<string, string>(env, StringComparer.Ordinal)));
      docs.Add(SecretDoc(ns, $"tavms-{service.Key}-api-token",
        new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
          ["token"] = secrets[$"DAPR_API_TOKEN_{upperKey}"],
        }));
      docs.Add(SecretDoc(ns, $"tavms-{service.Key}-app-token",
        new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
          ["token"] = secrets[$"APP_API_TOKEN_{upperKey}"],
        }));
      docs.Add(RenderAppDeployment(plan, instance, service, ns));
      docs.Add(RenderAppService(instance, service, ns));
    }

    if (instance.Role == "site" && keycloakPort > 0 && instance.Databases.ContainsKey("keycloak"))
    {
      var keycloakEnv = ServiceMaterializer.BuildKeycloakEnv(plan, instance, secrets)
        ?? throw new ManifestException($"site instance {instance.Key} has no keycloak environment");
      keycloakEnv["KC_DB_URL"] = $"jdbc:postgresql://{PostgresHost(plan)}:5432/{instance.Databases["keycloak"]}";
      keycloakEnv["KC_DB"] = "postgres";
      keycloakEnv["KC_HTTP_HOST"] = "0.0.0.0";
      keycloakEnv["KC_HTTP_PORT"] = keycloakPort.ToString();
      keycloakEnv["JAVA_OPTS_KC_HEAP"] = "-Xms64m -Xmx512m";
      docs.Add(SecretDoc(ns, "keycloak-env", keycloakEnv));
      docs.Add(SecretDoc(ns, "keycloak-realm", new SortedDictionary<string, string>(StringComparer.Ordinal)
      {
        ["realm.json"] = PlatformRenderers.RenderRealm(instance, context.ReadAsset("keycloak/realm.json"),
          secrets["KEYCLOAK_REALM_ADMIN_PASSWORD"]),
      }));
      docs.Add(RenderKeycloakDeployment(instance, ns, keycloakPort));
      docs.Add(ServiceDoc(ns, $"keycloak-{slot}", $"keycloak-{slot}", [("http", keycloakPort, "TCP")]));
    }

    if (instance.Role == "node" && instance.MediaMtx)
    {
      var mtxEnv = ServiceMaterializer.BuildMediaMtxEnv(instance, secrets);
      mtxEnv["MTX_RTSPADDRESS"] = $":{instance.Ports["mediamtx.rtsp"]}";
      mtxEnv["MTX_WEBRTCADDRESS"] = $":{instance.Ports["mediamtx.webrtc"]}";
      mtxEnv["MTX_APIADDRESS"] = $":{instance.Ports["mediamtx.api"]}";
      mtxEnv["MTX_RTPADDRESS"] = $":{instance.Ports["mediamtx.rtp-udp"]}";
      mtxEnv["MTX_RTCPADDRESS"] = $":{instance.Ports["mediamtx.rtcp-udp"]}";
      mtxEnv["MTX_WEBRTCLOCALUDPADDRESS"] = $":{instance.Ports["mediamtx.ice-udp"]}";
      mtxEnv["MTX_RTMP"] = "no";
      mtxEnv["MTX_HLS"] = "no";
      mtxEnv["MTX_SRT"] = "no";
      mtxEnv["MTX_MOQ"] = "no";
      docs.Add(SecretDoc(ns, $"mediamtx-{slot}-env", mtxEnv));
      docs.Add(ConfigMapDoc(ns, $"mediamtx-{slot}-config", "mediamtx.yml", context.ReadAsset("config/mediamtx.yml")));
      docs.Add(RenderMediaMtxDeployment(instance, ns));
      docs.Add(RenderMediaMtxService(instance, ns));
    }

    if (instance.Services.Any(s => s.Placement) && instance.Ports.ContainsKey("placement.grpc"))
    {
      docs.Add(RenderPlacementDeployment(instance, ns));
      docs.Add(ServiceDoc(ns, $"placement-{slot}", $"placement-{slot}",
        [("grpc", instance.Ports["placement.grpc"], "TCP")]));
    }

    docs.AddRange(RenderNetworkPolicies(plan, instance, ns));
    return string.Join("\n---\n", docs);
  }

  private static SortedDictionary<string, string> AppEnvironmentOverrides(
    InstallationPlan plan, InstanceStatePlan instance, PlannedService service, int keycloakPort, string ns)
  {
    var env = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
      ["TAVMS_INSTANCE_ROOT"] = "/var/lib/ta-vms",
      ["VMS_LOG_PATH"] = "/var/lib/ta-vms/logs",
      ["TAVMS_DATA_DIR"] = "/var/lib/ta-vms/data",
      ["VMS_STORAGE_BASE_PATH"] = "/var/lib/ta-vms/media_storage",
      ["VMS_EXPORT_BASE_PATH"] = "/var/lib/ta-vms/exports",
      ["TAVMS_SECRETS_DIR"] = "/var/lib/ta-vms/secrets",
      ["TAVMS_DAPR_COMPONENTS"] = "/var/lib/ta-vms/dapr/components",
      ["TAVMS_DAPR_RESOLVER"] = "/var/lib/ta-vms/dapr/nameresolution.db",
      ["DAPR_HTTP_PORT"] = "3500",
      ["DAPR_GRPC_PORT"] = "50001",
    };
    if (service.Key == "roitrc")
      env["ROI_ALLOWED_ROOTS"] = "/var/lib/ta-vms/media_storage";
    var dbKeys = ServiceMaterializer.DatabaseKeysFor(service.Key)
      .Where(instance.Databases.ContainsKey).ToList();
    if (dbKeys.Count > 0)
    {
      env["POSTGRES_HOST"] = PostgresHost(plan);
      env["POSTGRES_PORT"] = "5432";
      foreach (var dbKey in dbKeys)
      {
        var upper = dbKey.ToUpperInvariant();
        env[$"POSTGRES_{upper}_HOST"] = PostgresHost(plan);
        env[$"POSTGRES_{upper}_PORT"] = "5432";
      }
    }
    if (service.Key == "web-vms" && instance.Role == "site" && keycloakPort > 0)
      env["KEYCLOAK_URL"] = $"http://keycloak-{instance.Slot}.{ns}.svc.cluster.local:{keycloakPort}";
    return env;
  }

  private static string RenderAppDeployment(
    InstallationPlan plan, InstanceStatePlan instance, PlannedService service, string ns)
  {
    var platform = PlatformCatalog.For(service.Key);
    var appPort = instance.Ports[$"{service.Key}.app"];
    var mounts = new List<(string, string)>();
    var volumes = new List<string>();
    mounts.Add(("/var/lib/ta-vms/logs", "logs"));
    volumes.Add("logs");
    if (service.NeedsData) { mounts.Add(("/var/lib/ta-vms/data", "data")); volumes.Add("data"); }
    if (service.NeedsStorage) { mounts.Add(("/var/lib/ta-vms/media_storage", "media-storage")); volumes.Add("media-storage"); }
    if (service.NeedsExports) { mounts.Add(("/var/lib/ta-vms/exports", "exports")); volumes.Add("exports"); }

    var sb = new StringBuilder();
    sb.AppendLine("apiVersion: apps/v1");
    sb.AppendLine("kind: Deployment");
    sb.AppendLine("metadata:");
    sb.AppendLine($"  name: {service.Key}");
    sb.AppendLine($"  namespace: {ns}");
    sb.AppendLine("  labels:");
    sb.AppendLine($"    app: {service.Key}");
    sb.AppendLine($"    treealarm.dev/installation: {plan.InstallationId}");
    sb.AppendLine($"    treealarm.dev/slot: {instance.Slot}");
    sb.AppendLine("spec:");
    sb.AppendLine("  replicas: 1");
    sb.AppendLine("  selector:");
    sb.AppendLine("    matchLabels:");
    sb.AppendLine($"      app: {service.Key}");
    sb.AppendLine("  template:");
    sb.AppendLine("    metadata:");
    sb.AppendLine("      labels:");
    sb.AppendLine($"        app: {service.Key}");
    sb.AppendLine($"        treealarm.dev/installation: {plan.InstallationId}");
    sb.AppendLine($"        treealarm.dev/slot: {instance.Slot}");
    sb.AppendLine("      annotations:");
    sb.AppendLine("        dapr.io/enabled: \"true\"");
    sb.AppendLine($"        dapr.io/app-id: {PlatformRenderers.Quote(service.AppId)}");
    sb.AppendLine($"        dapr.io/app-port: {PlatformRenderers.Quote(appPort.ToString())}");
    sb.AppendLine($"        dapr.io/app-protocol: {PlatformRenderers.Quote(service.Protocol)}");
    sb.AppendLine($"        dapr.io/api-token-secret: {PlatformRenderers.Quote($"tavms-{service.Key}-api-token")}");
    sb.AppendLine($"        dapr.io/app-token-secret: {PlatformRenderers.Quote($"tavms-{service.Key}-app-token")}");
    sb.AppendLine("        dapr.io/log-level: \"info\"");
    sb.AppendLine("    spec:");
    sb.AppendLine("      containers:");
    sb.AppendLine($"      - name: {service.Key}");
    sb.AppendLine($"        image: {platform.Image}");
    sb.AppendLine("        ports:");
    sb.AppendLine($"        - name: app");
    sb.AppendLine($"          containerPort: {appPort}");
    sb.AppendLine("          protocol: TCP");
    sb.AppendLine("        envFrom:");
    sb.AppendLine("        - secretRef:");
    sb.AppendLine($"            name: tavms-{service.Key}-env");
    sb.AppendLine("        env:");
    foreach (var (key, value) in AppEnvironmentOverrides(plan, instance, service,
      instance.Ports.TryGetValue("keycloak.http", out var kc) ? kc : 0, ns))
      sb.AppendLine($"        - name: {key}").AppendLine($"          value: {PlatformRenderers.Quote(value)}");
    sb.AppendLine("        volumeMounts:");
    foreach (var (mountPath, claim) in mounts)
      sb.AppendLine($"        - name: {claim}").AppendLine($"          mountPath: {mountPath}");
    sb.AppendLine("      volumes:");
    foreach (var claim in volumes)
    {
      sb.AppendLine($"      - name: {claim}");
      sb.AppendLine("        persistentVolumeClaim:");
      sb.AppendLine($"          claimName: {claim}");
    }
    return sb.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
  }

  private static string RenderAppService(InstanceStatePlan instance, PlannedService service, string ns)
  {
    var appPort = instance.Ports[$"{service.Key}.app"];
    return ServiceDoc(ns, service.AppId, service.Key, [("app", appPort, "TCP")]);
  }

  private static string RenderKeycloakDeployment(InstanceStatePlan instance, string ns, int keycloakPort)
  {
    var slot = instance.Slot;
    var name = $"keycloak-{slot}";
    return $$"""
      apiVersion: apps/v1
      kind: Deployment
      metadata:
        name: {{name}}
        namespace: {{ns}}
        labels:
          app: {{name}}
          treealarm.dev/slot: {{slot}}
      spec:
        replicas: 1
        selector:
          matchLabels:
            app: {{name}}
        template:
          metadata:
            labels:
              app: {{name}}
              treealarm.dev/slot: {{slot}}
          spec:
            containers:
            - name: keycloak
              image: quay.io/keycloak/keycloak:latest
              args: ["start", "--import-realm"]
              ports:
              - name: http
                containerPort: {{keycloakPort}}
                protocol: TCP
              envFrom:
              - secretRef:
                  name: keycloak-env
              volumeMounts:
              - name: realm
                mountPath: /opt/keycloak/data/import/realm.json
                subPath: realm.json
                readOnly: true
            volumes:
            - name: realm
              configMap:
                name: keycloak-realm
      """.ReplaceLineEndings("\n");
  }

  private static string RenderMediaMtxDeployment(InstanceStatePlan instance, string ns)
  {
    var slot = instance.Slot;
    var name = $"mediamtx-{slot}";
    var ports = new (string Name, int Port, string Protocol)[]
    {
      ("rtsp", instance.Ports["mediamtx.rtsp"], "TCP"),
      ("webrtc", instance.Ports["mediamtx.webrtc"], "TCP"),
      ("api", instance.Ports["mediamtx.api"], "TCP"),
      ("rtp", instance.Ports["mediamtx.rtp-udp"], "UDP"),
      ("rtcp", instance.Ports["mediamtx.rtcp-udp"], "UDP"),
      ("ice", instance.Ports["mediamtx.ice-udp"], "UDP"),
    };
    var sb = new StringBuilder();
    sb.AppendLine("apiVersion: apps/v1");
    sb.AppendLine("kind: Deployment");
    sb.AppendLine("metadata:");
    sb.AppendLine($"  name: {name}");
    sb.AppendLine($"  namespace: {ns}");
    sb.AppendLine("  labels:");
    sb.AppendLine($"    app: {name}");
    sb.AppendLine($"    treealarm.dev/slot: {slot}");
    sb.AppendLine("spec:");
    sb.AppendLine("  replicas: 1");
    sb.AppendLine("  selector:");
    sb.AppendLine("    matchLabels:");
    sb.AppendLine($"      app: {name}");
    sb.AppendLine("  template:");
    sb.AppendLine("    metadata:");
    sb.AppendLine("      labels:");
    sb.AppendLine($"        app: {name}");
    sb.AppendLine($"        treealarm.dev/slot: {slot}");
    sb.AppendLine("    spec:");
    sb.AppendLine("      containers:");
    sb.AppendLine("      - name: mediamtx");
    sb.AppendLine("        image: bluenviron/mediamtx:latest");
    sb.AppendLine("        ports:");
    foreach (var (portName, port, protocol) in ports)
    {
      sb.AppendLine($"        - name: {portName}");
      sb.AppendLine($"          containerPort: {port}");
      sb.AppendLine($"          protocol: {protocol}");
    }
    sb.AppendLine("        envFrom:");
    sb.AppendLine("        - secretRef:");
    sb.AppendLine($"            name: mediamtx-{slot}-env");
    sb.AppendLine("        volumeMounts:");
    sb.AppendLine("        - name: config");
    sb.AppendLine("          mountPath: /mediamtx.yml");
    sb.AppendLine("          subPath: mediamtx.yml");
    sb.AppendLine("          readOnly: true");
    sb.AppendLine("      volumes:");
    sb.AppendLine("      - name: config");
    sb.AppendLine("        configMap:");
    sb.AppendLine($"          name: mediamtx-{slot}-config");
    return sb.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
  }

  private static string RenderMediaMtxService(InstanceStatePlan instance, string ns)
  {
    var slot = instance.Slot;
    var name = $"mediamtx-{slot}";
    var ports = new (string Name, int Port, string Protocol)[]
    {
      ("rtsp", instance.Ports["mediamtx.rtsp"], "TCP"),
      ("webrtc", instance.Ports["mediamtx.webrtc"], "TCP"),
      ("api", instance.Ports["mediamtx.api"], "TCP"),
      ("rtp", instance.Ports["mediamtx.rtp-udp"], "UDP"),
      ("rtcp", instance.Ports["mediamtx.rtcp-udp"], "UDP"),
      ("ice", instance.Ports["mediamtx.ice-udp"], "UDP"),
    };
    var sb = new StringBuilder();
    sb.AppendLine("apiVersion: v1");
    sb.AppendLine("kind: Service");
    sb.AppendLine("metadata:");
    sb.AppendLine($"  name: {name}");
    sb.AppendLine($"  namespace: {ns}");
    sb.AppendLine("  labels:");
    sb.AppendLine($"    app: {name}");
    sb.AppendLine("spec:");
    sb.AppendLine("  type: ClusterIP");
    sb.AppendLine("  selector:");
    sb.AppendLine($"    app: {name}");
    sb.AppendLine("  ports:");
    foreach (var (portName, port, protocol) in ports)
    {
      sb.AppendLine($"  - name: {portName}");
      sb.AppendLine($"    port: {port}");
      sb.AppendLine($"    targetPort: {port}");
      sb.AppendLine($"    protocol: {protocol}");
    }
    return sb.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
  }

  private static string RenderPlacementDeployment(InstanceStatePlan instance, string ns)
  {
    var slot = instance.Slot;
    var name = $"placement-{slot}";
    var args = new[]
    {
      "./placement",
      "-port", instance.Ports["placement.grpc"].ToString(),
      "-listen-address", "0.0.0.0",
      "-healthz-port", instance.Ports["placement.healthz"].ToString(),
      "-healthz-listen-address", "0.0.0.0",
      "-metrics-port", instance.Ports["placement.metrics"].ToString(),
      "-metrics-listen-address", "0.0.0.0",
    };
    var sb = new StringBuilder();
    sb.AppendLine("apiVersion: apps/v1");
    sb.AppendLine("kind: Deployment");
    sb.AppendLine("metadata:");
    sb.AppendLine($"  name: {name}");
    sb.AppendLine($"  namespace: {ns}");
    sb.AppendLine("  labels:");
    sb.AppendLine($"    app: {name}");
    sb.AppendLine("spec:");
    sb.AppendLine("  replicas: 1");
    sb.AppendLine("  selector:");
    sb.AppendLine("    matchLabels:");
    sb.AppendLine($"      app: {name}");
    sb.AppendLine("  template:");
    sb.AppendLine("    metadata:");
    sb.AppendLine("      labels:");
    sb.AppendLine($"        app: {name}");
    sb.AppendLine("    spec:");
    sb.AppendLine("      containers:");
    sb.AppendLine("      - name: placement");
    sb.AppendLine("        image: daprio/dapr:latest");
    sb.AppendLine("        command: [" + string.Join(", ", args.Select(PlatformRenderers.Quote)) + "]");
    sb.AppendLine("        ports:");
    sb.AppendLine("        - name: grpc");
    sb.AppendLine($"          containerPort: {instance.Ports["placement.grpc"]}");
    sb.AppendLine("        - name: healthz");
    sb.AppendLine($"          containerPort: {instance.Ports["placement.healthz"]}");
    sb.AppendLine("        - name: metrics");
    sb.AppendLine($"          containerPort: {instance.Ports["placement.metrics"]}");
    return sb.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
  }

  private static IEnumerable<string> RenderNetworkPolicies(
    InstallationPlan plan, InstanceStatePlan instance, string ns)
  {
    var id = plan.InstallationId;
    yield return NetworkPolicyDoc(ns, "default-deny", null, ["policyTypes: [Ingress, Egress]"]);
    yield return NetworkPolicyDoc(ns, "allow-same-namespace", null,
    [
      "ingress:",
      "- from:",
      "  - podSelector: {}",
      "egress:",
      "- to:",
      "  - podSelector: {}",
    ]);
    yield return NetworkPolicyDoc(ns, "allow-dns", null,
    [
      "egress:",
      "- to:",
      "  - namespaceSelector:",
      "      matchLabels:",
      "        kubernetes.io/metadata.name: kube-system",
      "  ports:",
      "  - protocol: UDP",
      "    port: 53",
      "  - protocol: TCP",
      "    port: 53",
    ]);
    yield return NetworkPolicyDoc(ns, "allow-dapr-control-plane", null,
    [
      "egress:",
      "- to:",
      "  - namespaceSelector:",
      "      matchLabels:",
      "        kubernetes.io/metadata.name: dapr-system",
      "  ports:",
      "  - protocol: TCP",
      "    port: 50005",
      "  - protocol: TCP",
      "    port: 50001",
      "  - protocol: TCP",
      "    port: 443",
      "  - protocol: TCP",
      "    port: 80",
    ]);
    yield return NetworkPolicyDoc(ns, "allow-infrastructure", null,
    [
      "egress:",
      "- to:",
      "  - namespaceSelector:",
      "      matchLabels:",
      $"        treealarm.dev/installation: {PlatformRenderers.Quote(id)}",
      "        treealarm.dev/tier: infrastructure",
      "  ports:",
      "  - protocol: TCP",
      "    port: 5432",
      "  - protocol: TCP",
      "    port: 5672",
    ]);

    foreach (var service in instance.Services.Where(s => s.Key == "web-vms"))
      yield return NetworkPolicyDoc(ns, "allow-web-ingress", $"app: {service.Key}",
      [
        "ingress:",
        "- ports:",
        "  - protocol: TCP",
        $"    port: {instance.Ports[$"{service.Key}.app"]}",
      ]);
    if (instance.Role == "site" && instance.Ports.TryGetValue("keycloak.http", out var keycloakPort))
      yield return NetworkPolicyDoc(ns, "allow-keycloak-ingress", $"app: keycloak-{instance.Slot}",
      [
        "ingress:",
        "- from:",
        "  - namespaceSelector:",
        "      matchLabels:",
        $"        treealarm.dev/installation: {PlatformRenderers.Quote(id)}",
        "        treealarm.dev/tier: slot",
        "  ports:",
        "  - protocol: TCP",
        $"    port: {keycloakPort}",
      ]);
    if (instance.Role == "node" && instance.MediaMtx)
      yield return NetworkPolicyDoc(ns, "allow-mediamtx-ingress", $"app: mediamtx-{instance.Slot}",
      [
        "ingress:",
        "- from:",
        "  - namespaceSelector:",
        "      matchLabels:",
        $"        treealarm.dev/installation: {PlatformRenderers.Quote(id)}",
        "        treealarm.dev/tier: slot",
        "  ports:",
        "  - protocol: TCP",
        $"    port: {instance.Ports["mediamtx.rtsp"]}",
        "  - protocol: TCP",
        $"    port: {instance.Ports["mediamtx.webrtc"]}",
        "  - protocol: TCP",
        $"    port: {instance.Ports["mediamtx.api"]}",
        "  - protocol: UDP",
        $"    port: {instance.Ports["mediamtx.rtp-udp"]}",
        "  - protocol: UDP",
        $"    port: {instance.Ports["mediamtx.rtcp-udp"]}",
        "  - protocol: UDP",
        $"    port: {instance.Ports["mediamtx.ice-udp"]}",
      ]);
  }

  private static string NamespaceDoc(string name, string installationId, string tier, string? slot)
  {
    var sb = new StringBuilder();
    sb.AppendLine("apiVersion: v1");
    sb.AppendLine("kind: Namespace");
    sb.AppendLine("metadata:");
    sb.AppendLine($"  name: {name}");
    sb.AppendLine("  labels:");
    sb.AppendLine("    app.kubernetes.io/managed-by: treealarm");
    sb.AppendLine($"    treealarm.dev/installation: {installationId}");
    sb.AppendLine($"    treealarm.dev/tier: {tier}");
    if (slot is not null) sb.AppendLine($"    treealarm.dev/slot: {slot}");
    return sb.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
  }

  private static string SecretDoc(string ns, string name, SortedDictionary<string, string> values)
  {
    var sb = new StringBuilder();
    sb.AppendLine("apiVersion: v1");
    sb.AppendLine("kind: Secret");
    sb.AppendLine("metadata:");
    sb.AppendLine($"  name: {name}");
    sb.AppendLine($"  namespace: {ns}");
    sb.AppendLine("  labels:");
    sb.AppendLine("    app.kubernetes.io/managed-by: treealarm");
    sb.AppendLine("type: Opaque");
    sb.AppendLine("data:");
    foreach (var (key, value) in values)
      sb.AppendLine($"  {key}: {Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}");
    return sb.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
  }

  private static string ConfigMapDoc(string ns, string name, string key, string content)
  {
    var indented = string.Join('\n', content.ReplaceLineEndings("\n").TrimEnd('\n')
      .Split('\n').Select(line => "    " + line));
    return $"apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: {name}\n  namespace: {ns}\ndata:\n  {key}: |\n{indented}";
  }

  private static string PvcDoc(string ns, string name, string size, string accessMode)
  {
    return $$"""
      apiVersion: v1
      kind: PersistentVolumeClaim
      metadata:
        name: {{name}}
        namespace: {{ns}}
      spec:
        accessModes:
        - {{accessMode}}
        resources:
          requests:
            storage: {{size}}
      """.ReplaceLineEndings("\n");
  }

  private static string ServiceDoc(
    string ns, string name, string selectorApp, IReadOnlyList<(string Name, int Port, string Protocol)> ports)
  {
    var sb = new StringBuilder();
    sb.AppendLine("apiVersion: v1");
    sb.AppendLine("kind: Service");
    sb.AppendLine("metadata:");
    sb.AppendLine($"  name: {name}");
    sb.AppendLine($"  namespace: {ns}");
    sb.AppendLine("  labels:");
    sb.AppendLine("    app.kubernetes.io/managed-by: treealarm");
    sb.AppendLine("spec:");
    sb.AppendLine("  type: ClusterIP");
    sb.AppendLine("  selector:");
    sb.AppendLine($"    app: {selectorApp}");
    sb.AppendLine("  ports:");
    foreach (var (portName, port, protocol) in ports)
    {
      sb.AppendLine($"  - name: {portName}");
      sb.AppendLine($"    port: {port}");
      sb.AppendLine($"    targetPort: {port}");
      sb.AppendLine($"    protocol: {protocol}");
    }
    return sb.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
  }

  private static string DeploymentDoc(
    string ns, string name, string selectorApp, string image, int containerPort, int servicePort,
    IReadOnlyList<(string Key, string Value)> env,
    IReadOnlyList<(string MountPath, string Claim)> mounts,
    IReadOnlyList<string> volumes,
    IReadOnlyList<(int Port, string Name)>? extraPorts = null,
    bool strategyRecreate = false)
  {
    var sb = new StringBuilder();
    sb.AppendLine("apiVersion: apps/v1");
    sb.AppendLine("kind: Deployment");
    sb.AppendLine("metadata:");
    sb.AppendLine($"  name: {name}");
    sb.AppendLine($"  namespace: {ns}");
    sb.AppendLine("  labels:");
    sb.AppendLine($"    app: {selectorApp}");
    sb.AppendLine("spec:");
    sb.AppendLine("  replicas: 1");
    if (strategyRecreate)
    {
      sb.AppendLine("  strategy:");
      sb.AppendLine("    type: Recreate");
    }
    sb.AppendLine("  selector:");
    sb.AppendLine("    matchLabels:");
    sb.AppendLine($"      app: {selectorApp}");
    sb.AppendLine("  template:");
    sb.AppendLine("    metadata:");
    sb.AppendLine("      labels:");
    sb.AppendLine($"        app: {selectorApp}");
    sb.AppendLine("    spec:");
    sb.AppendLine("      containers:");
    sb.AppendLine("      - name: " + name);
    sb.AppendLine($"        image: {image}");
    sb.AppendLine("        ports:");
    sb.AppendLine("        - containerPort: " + containerPort);
    if (extraPorts is not null)
    {
      foreach (var (port, portName) in extraPorts)
      {
        sb.AppendLine("        - name: " + portName);
        sb.AppendLine("          containerPort: " + port);
      }
    }
    sb.AppendLine("        env:");
    foreach (var (key, value) in env)
    {
      sb.AppendLine($"        - name: {key}");
      if (value.StartsWith("secret:", StringComparison.Ordinal))
      {
        var parts = value.Split(':');
        sb.AppendLine("          valueFrom:");
        sb.AppendLine("            secretKeyRef:");
        sb.AppendLine($"              name: {parts[1]}");
        sb.AppendLine($"              key: {parts[2]}");
      }
      else
      {
        sb.AppendLine($"          value: {PlatformRenderers.Quote(value)}");
      }
    }
    sb.AppendLine("        volumeMounts:");
    foreach (var (mountPath, claim) in mounts)
    {
      sb.AppendLine($"        - name: {claim}");
      sb.AppendLine($"          mountPath: {mountPath}");
    }
    sb.AppendLine("      volumes:");
    foreach (var volume in volumes)
    {
      sb.AppendLine($"      - name: {volume}");
      sb.AppendLine("        persistentVolumeClaim:");
      sb.AppendLine($"          claimName: {volume}");
    }
    return sb.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
  }

  private static string NetworkPolicyDoc(string ns, string name, string? podSelector, IReadOnlyList<string> body)
  {
    var sb = new StringBuilder();
    sb.AppendLine("apiVersion: networking.k8s.io/v1");
    sb.AppendLine("kind: NetworkPolicy");
    sb.AppendLine("metadata:");
    sb.AppendLine($"  name: {name}");
    sb.AppendLine($"  namespace: {ns}");
    sb.AppendLine("spec:");
    if (podSelector is null) sb.AppendLine("  podSelector: {}");
    else
    {
      sb.AppendLine("  podSelector:");
      sb.AppendLine($"    matchLabels: {{ {podSelector} }}");
    }
    foreach (var line in body) sb.AppendLine("  " + line);
    return sb.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
  }

  private static string RenderStateStoreYamlDoc(string? yaml) =>
    yaml ?? throw new ManifestException("the instance has no state database; statestore component cannot be rendered");

  private static string RenderPubSubYamlDoc(string yaml) => yaml;

  private static string WithNamespace(string yaml, string ns)
  {
    var pattern = new Regex(@"^(metadata:\r?\n  name:[^\r\n]+)$", RegexOptions.Multiline);
    if (!pattern.IsMatch(yaml))
      throw new ManifestException("a generated Dapr component has no metadata.name");
    return pattern.Replace(yaml, $"$1\n  namespace: {ns}", 1).ReplaceLineEndings("\n");
  }

  private static string RequireSecret(RenderContext context, string relativePath) =>
    context.ReadSecret(relativePath)
    ?? throw new ManifestException(
      $"secret '{relativePath}' is missing under {context.Root}: run apply/materialize before rendering Kubernetes Secrets");

  /// <summary>Structural validation of rendered manifests: every document has apiVersion, kind and
  /// a DNS-label name; namespaced documents carry a namespace; no duplicate object; every
  /// secretKeyRef/secretRef/claimName points at an object of the same namespace; every namespace
  /// has a default-deny NetworkPolicy; a slot with mediaMtx disabled renders no MediaMTX objects
  /// and a mediaMtx-enabled node renders them.</summary>
  public static IReadOnlyList<string> Validate(IReadOnlyList<RenderedFile> files, InstallationPlan plan)
  {
    var errors = new List<string>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var objects = new List<KubeObject>();
    foreach (var file in files)
    {
      foreach (var raw in file.Content.ReplaceLineEndings("\n").Split("\n---\n"))
      {
        var doc = raw.Trim('\n');
        if (doc.Length == 0) continue;
        var apiVersion = Field(doc, "apiVersion");
        var kind = Field(doc, "kind");
        var name = NestedField(doc, "metadata", "name");
        var ns = NestedField(doc, "metadata", "namespace");
        if (apiVersion is null) errors.Add($"{file.RelativePath}: a document has no apiVersion");
        if (kind is null) { errors.Add($"{file.RelativePath}: a document has no kind"); continue; }
        if (name is null) { errors.Add($"{file.RelativePath}: {kind} has no metadata.name"); continue; }
        if (!DnsLabel().IsMatch(name))
          errors.Add($"{file.RelativePath}: {kind} name '{name}' is not a DNS label");
        if (kind != "Namespace" && ns is null)
          errors.Add($"{file.RelativePath}: {kind}/{name} has no namespace");
        if (ns is not null && !DnsLabel().IsMatch(ns))
          errors.Add($"{file.RelativePath}: namespace '{ns}' is not a DNS label");
        var key = $"{kind}/{ns ?? ""}/{name}";
        if (!seen.Add(key)) errors.Add($"{file.RelativePath}: duplicate {key}");
        foreach (Match top in TopLevelKeyPattern().Matches(doc))
        {
          var topKey = top.Groups[1].Value;
          if (topKey is not ("apiVersion" or "kind" or "metadata" or "spec" or "type" or "data" or "stringData"))
            errors.Add($"{file.RelativePath}: {kind}/{name} has a top-level key '{topKey}' outside spec");
        }
        objects.Add(new KubeObject(kind, ns ?? "", name, doc));
      }
    }

    var secretsByNs = objects.Where(o => o.Kind == "Secret")
      .GroupBy(o => o.Namespace).ToDictionary(g => g.Key, g => g.Select(o => o.Name).ToHashSet());
    var pvcsByNs = objects.Where(o => o.Kind == "PersistentVolumeClaim")
      .GroupBy(o => o.Namespace).ToDictionary(g => g.Key, g => g.Select(o => o.Name).ToHashSet());

    foreach (var obj in objects.Where(o => o.Kind != "Namespace"))
    {
      foreach (Match match in SecretRefPattern().Matches(obj.Yaml))
      {
        var secretName = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        if (!secretsByNs.TryGetValue(obj.Namespace, out var secrets) || !secrets.Contains(secretName))
          errors.Add($"{obj.Kind}/{obj.Name} references missing Secret '{secretName}' in '{obj.Namespace}'");
      }
      foreach (Match match in ClaimPattern().Matches(obj.Yaml))
      {
        var claim = match.Groups[1].Value;
        if (!pvcsByNs.TryGetValue(obj.Namespace, out var pvcs) || !pvcs.Contains(claim))
          errors.Add($"{obj.Kind}/{obj.Name} references missing PersistentVolumeClaim '{claim}' in '{obj.Namespace}'");
      }
    }

    var namespaces = objects.Where(o => o.Kind == "Namespace").Select(o => o.Name).ToHashSet();
    foreach (var ns in namespaces)
    {
      if (!objects.Any(o => o.Namespace == ns && o.Kind == "NetworkPolicy" && o.Name == "default-deny"))
        errors.Add($"namespace '{ns}' has no default-deny NetworkPolicy");
    }
    foreach (var instance in plan.Instances)
    {
      var ns = InstanceNamespace(plan, instance);
      foreach (var kind in new[] { "Namespace", "Secret", "Service", "NetworkPolicy" })
      {
        if (!objects.Any(o => o.Kind == kind && (kind == "Namespace" ? o.Name == ns : o.Namespace == ns)))
          errors.Add($"instance {instance.Key}: namespace '{ns}' renders no {kind}");
      }
      if (!objects.Any(o => o.Namespace == ns && o.Kind == "PersistentVolumeClaim"))
        errors.Add($"instance {instance.Key}: namespace '{ns}' renders no PersistentVolumeClaim");
      var mediaMtxObjects = objects.Where(o => o.Namespace == ns &&
        (o.Name.StartsWith($"mediamtx-{instance.Slot}", StringComparison.Ordinal))).ToList();
      if (instance.MediaMtx && mediaMtxObjects.Count == 0)
        errors.Add($"instance {instance.Key}: mediaMtx is enabled but no MediaMTX manifest was rendered");
      if (!instance.MediaMtx && mediaMtxObjects.Count > 0)
        errors.Add($"instance {instance.Key}: mediaMtx is disabled but MediaMTX manifests were rendered");
    }

    if (errors.Count > 0)
      throw new ManifestException("kubernetes manifest validation failed:\n  " + string.Join("\n  ", errors));
    return errors;
  }

  private static string? Field(string doc, string name)
  {
    var match = Regex.Match(doc, $@"^{Regex.Escape(name)}:[ \t]*(.+?)[ \t]*$", RegexOptions.Multiline);
    return match.Success ? Unquote(match.Groups[1].Value) : null;
  }

  private static string? NestedField(string doc, string map, string name)
  {
    var match = Regex.Match(doc,
      $@"^{Regex.Escape(map)}:\r?\n(?:[ \t]+.*\r?\n)*?[ \t]+{Regex.Escape(name)}:[ \t]*(.+?)[ \t]*$",
      RegexOptions.Multiline);
    return match.Success ? Unquote(match.Groups[1].Value) : null;
  }

  private static string Unquote(string value) =>
    value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;

  [GeneratedRegex(@"^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", RegexOptions.CultureInvariant)]
  private static partial Regex DnsLabel();

  [GeneratedRegex(@"secretKeyRef:\r?\n\s+name:[ \t]*[""']?([^""'\s]+)|secretRef:\r?\n\s+name:[ \t]*[""']?([^""'\s]+)")]
  private static partial Regex SecretRefPattern();

  [GeneratedRegex(@"claimName:[ \t]*[""']?([^""'\s]+)")]
  private static partial Regex ClaimPattern();

  [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9_.-]*):", RegexOptions.Multiline)]
  private static partial Regex TopLevelKeyPattern();

  private sealed record KubeObject(string Kind, string Namespace, string Name, string Yaml);
}

/// <summary>Ensures the infrastructure admin secrets Kubernetes manifests carry actually exist
/// and have stable values across renders.</summary>
public static class KubernetesMaterializer
{
  public static void Materialize(InstallationPlan plan, RenderContext context, SecretStore store)
  {
    var dir = $"installations/{plan.InstallationId}/infrastructure/secrets";
    store.EnsureSecret($"{dir}/postgres-admin.password");
    store.EnsureSecret($"{dir}/rabbitmq-admin.password");
  }
}
