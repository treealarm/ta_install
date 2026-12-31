using System.Text;

namespace TaVms.Install;

/// <summary>Renders native Linux systemd units from the same installation plan: one unit per
/// process and slot, each running as the slot's own system user with only the paths it needs, plus
/// installation-scoped PostgreSQL and RabbitMQ units, and an nftables file that keeps one slot's
/// loopback app/Dapr ports reachable only by that slot's user. No Docker or Compose is involved.</summary>
public sealed class SystemdRenderer : IPlatformRenderer
{
  public static readonly SystemdRenderer Instance = new();

  private const string DaprBinary = "dapr/daprd";
  private const string PlacementBinary = "dapr/placement";

  public string Platform => "systemd";

  public IReadOnlyList<RenderedFile> Render(InstallationPlan plan, RenderContext context)
  {
    if (context.LinkFixture is not null)
      throw new ManifestException("link fixture rendering is supported by the compose renderer only");
    var files = new List<RenderedFile>
    {
      new(InfraTargetPath(plan.InstallationId), RenderInfraTarget(plan)),
      new(InfraPostgresUnitPath(plan.InstallationId), RenderInfraPostgres(plan, context)),
      new(InfraRabbitMqUnitPath(plan.InstallationId), RenderInfraRabbitMq(plan, context)),
      new(InfraPostgresInitPath(plan.InstallationId), RenderPostgresInit(plan, context)),
      new(InfraRabbitMqInitPath(plan.InstallationId), RenderRabbitMqInit(plan, context)),
      new(InfraInstallPath(plan.InstallationId), RenderInfraInstall(plan, context)),
      new($"installations/{plan.InstallationId}/infrastructure/config/rabbitmq.conf",
        RenderRabbitMqConfig(plan)),
      new($"installations/{plan.InstallationId}/infrastructure/config/enabled_plugins", "[rabbitmq_management].\n"),
    };

    foreach (var instance in plan.Instances)
    {
      var dir = $"instances/{instance.Slot}/systemd";
      var unitNames = new List<string> { DbPrepareUnitName(instance), DaprResolverUnitName(instance) };
      files.Add(new(DbPrepareUnitPath(instance.Slot), RenderDbPrepareUnit(plan, instance, context)));
      files.Add(new($"{dir}/{DaprResolverUnitName(instance)}.service",
        RenderDaprResolverUnit(plan, instance, context)));
      files.Add(new($"{dir}/{DaprResolverScriptName(instance)}",
        RenderDaprResolverScript(instance, context)));
      foreach (var service in instance.Services)
      {
        unitNames.Add(AppUnitName(instance, service));
        files.Add(new($"{dir}/{AppUnitName(instance, service)}.service",
          RenderAppUnit(plan, instance, service, context)));
        unitNames.Add(SidecarUnitName(instance, service));
        files.Add(new($"{dir}/{SidecarUnitName(instance, service)}.service",
          RenderSidecarUnit(instance, service, context)));
      }
      if (instance.Services.Any(s => s.Placement) && instance.Ports.ContainsKey("placement.grpc"))
      {
        unitNames.Add(PlacementUnitName(instance));
        files.Add(new($"{dir}/{PlacementUnitName(instance)}.service", RenderPlacementUnit(instance, context)));
      }
      if (instance.Role == "node" && instance.MediaMtx)
      {
        unitNames.Add(MediaMtxUnitName(instance));
        files.Add(new($"{dir}/{MediaMtxUnitName(instance)}.service", RenderMediaMtxUnit(instance, context)));
        files.Add(new($"instances/{instance.Slot}/config/mediamtx.yml", context.ReadAsset("config/mediamtx.yml")));
      }
      if (instance.Role == "site" && instance.Databases.ContainsKey("keycloak"))
      {
        unitNames.Add(KeycloakUnitName(instance));
        files.Add(new($"{dir}/{KeycloakUnitName(instance)}.service", RenderKeycloakUnit(instance, context)));
        files.Add(new($"instances/{instance.Slot}/config/keycloak-realm.json",
          PlatformRenderers.RenderRealm(instance, context)));
      }

      // Every instance (Site and Node) has its own local backup task: a Node backup never waits
      // for Site and is driven by the Node's own VmsSingleton in the same way.
      files.Add(new($"{dir}/{BackupUnitName(instance)}.service",
        RenderBackupUnit(plan, instance, context)));
      files.Add(new($"{dir}/{BackupUnitName(instance)}.path",
        RenderBackupPathUnit(instance, context)));
      files.Add(new($"{dir}/{BackupCommandScriptName(instance)}",
        RenderBackupCommandScript(instance, context)));

      files.Add(new($"{dir}/{FirewallUnitName(instance)}.service", RenderFirewallUnit(instance, context)));
      files.Add(new($"{dir}/firewall.nft", RenderFirewallRules(instance)));
      files.Add(new(InstanceTargetPath(instance.Slot), RenderInstanceTarget(plan, instance, unitNames)));
      files.Add(new($"{dir}/install.sh",
        RenderInstanceInstall(plan, instance, context, unitNames)));
    }
    // No slot unit starts while an unfinished restore exists in the installation: the restore
    // writes the marker before the first database load and removes it only after verification.
    var gate = "ConditionPathExists=!" +
      context.Absolute($"installations/{plan.InstallationId}/{SiteBackupTask.RestoreGateFileName}");
    for (var i = 0; i < files.Count; i++)
    {
      var file = files[i];
      if (file.RelativePath.StartsWith("instances/", StringComparison.Ordinal) &&
          file.RelativePath.EndsWith(".service", StringComparison.Ordinal) &&
          file.Content.StartsWith("[Unit]\n", StringComparison.Ordinal))
      {
        files[i] = new RenderedFile(file.RelativePath,
          file.Content.Replace("[Unit]\n", "[Unit]\n" + gate + "\n"));
      }
    }
    return files;
  }

  public static string InfraTargetPath(string installationId) =>
    $"installations/{installationId}/infrastructure/systemd/tavms-infra-{installationId}.target";
  public static string InfraPostgresUnitPath(string installationId) =>
    $"installations/{installationId}/infrastructure/systemd/tavms-infra-{installationId}-postgres.service";
  public static string InfraRabbitMqUnitPath(string installationId) =>
    $"installations/{installationId}/infrastructure/systemd/tavms-infra-{installationId}-rabbitmq.service";
  public static string InfraPostgresInitPath(string installationId) =>
    $"installations/{installationId}/infrastructure/systemd/postgres-init.sh";
  public static string InfraRabbitMqInitPath(string installationId) =>
    $"installations/{installationId}/infrastructure/systemd/rabbitmq-init.sh";
  public static string InstalledPostgresInitPath(string installationId) =>
    $"/etc/treealarm/postgres-init-{installationId}.sh";
  public static string InstalledRabbitMqInitPath(string installationId) =>
    $"/etc/treealarm/rabbitmq-init-{installationId}.sh";
  public static string InfraInstallPath(string installationId) =>
    $"installations/{installationId}/infrastructure/systemd/install.sh";
  public static string InfraRabbitMqEnvPath(string installationId) =>
    $"installations/{installationId}/infrastructure/config/systemd-rabbitmq.env";
  public static string InstanceTargetPath(string slot) => $"instances/{slot}/systemd/tavms-{slot}.target";
  public static string DbPrepareEnvPath(string slot) => $"instances/{slot}/config/db-prepare.env";
  public static string DbPrepareUnitPath(string slot) => $"instances/{slot}/systemd/tavms-{slot}-db-prepare.service";

  private static string AppUnitName(InstanceStatePlan instance, PlannedService service) =>
    $"tavms-{instance.Slot}-{service.Key}";
  private static string SidecarUnitName(InstanceStatePlan instance, PlannedService service) =>
    $"tavms-{instance.Slot}-{service.Key}-dapr";
  private static string DbPrepareUnitName(InstanceStatePlan instance) => $"tavms-{instance.Slot}-db-prepare";
  private static string DaprResolverUnitName(InstanceStatePlan instance) => $"tavms-{instance.Slot}-dapr-resolver";
  private static string DaprResolverScriptName(InstanceStatePlan instance) => $"tavms-{instance.Slot}-dapr-resolver.sh";
  private static string PlacementUnitName(InstanceStatePlan instance) => $"tavms-{instance.Slot}-placement";
  private static string MediaMtxUnitName(InstanceStatePlan instance) => $"tavms-{instance.Slot}-mediamtx";
  private static string KeycloakUnitName(InstanceStatePlan instance) => $"tavms-{instance.Slot}-keycloak";
  private static string FirewallUnitName(InstanceStatePlan instance) => $"tavms-{instance.Slot}-firewall";
  private static string BackupUnitName(InstanceStatePlan instance) => $"tavms-{instance.Slot}-backup";
  private static string BackupCommandScriptName(InstanceStatePlan instance) =>
    $"tavms-{instance.Slot}-backup-command";
  private static string BackupTaskUser(InstanceStatePlan instance) => instance.Names["osUser"] + "-backup";
  private static string BackupSpoolPath(InstanceStatePlan instance) =>
    $"instances/{instance.Slot}/backup";
  public static string InstalledBackupCommandPath(string slot) =>
    $"/etc/treealarm/ta-install-backup-{slot}";

  private static string RenderInfraTarget(InstallationPlan plan)
  {
    var id = plan.InstallationId;
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS infrastructure for installation {id}",
      $"Wants=tavms-infra-{id}-postgres.service tavms-infra-{id}-rabbitmq.service",
      "After=network.target",
      "",
      "[Install]",
      "WantedBy=multi-user.target",
    ]);
  }

  private static string RenderInfraPostgres(InstallationPlan plan, RenderContext context)
  {
    var id = plan.InstallationId;
    var names = plan.Resources.Names;
    var paths = plan.Resources.Paths;
    var port = plan.Resources.Ports["postgres"];
    var data = context.Absolute(paths["postgres"]);
    var bin = context.InstallPrefix.TrimEnd('/') + "/pgsql/bin";
    // The installed copy under /etc/treealarm, not the source under the installation root: the
    // postgres user needs only the protected executable and its own chain, not the root tree.
    var initScript = InstalledPostgresInitPath(id);
    var runtime = $"tavms-pg-{id}";
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS PostgreSQL for installation {id}",
      "After=network.target",
      "PartOf=" + $"tavms-infra-{id}.target",
      "",
      "[Service]",
      "Type=simple",
      $"User={names["postgresOsUser"]}",
      $"Group={names["postgresOsUser"]}",
      $"ExecStartPre=/bin/sh {SystemdArg(initScript)}",
      $"ExecStart={SystemdArg(bin + "/postgres")} -D {SystemdArg(data)} -p {port} " +
        "-c listen_addresses=127.0.0.1 -c unix_socket_directories=/run/" + runtime +
        $" -c max_connections={InfrastructureLimits.PostgresMaxConnections}",
      $"RuntimeDirectory={runtime}",
      "RuntimeDirectoryMode=0700",
      "Restart=on-failure",
      "NoNewPrivileges=true",
      "PrivateTmp=true",
      "ProtectSystem=strict",
      "ProtectHome=yes",
      $"ReadWritePaths={SystemdArg(data)} /run/{runtime}",
    ]);
  }

  private static string RenderInfraRabbitMq(InstallationPlan plan, RenderContext context)
  {
    var id = plan.InstallationId;
    var names = plan.Resources.Names;
    var paths = plan.Resources.Paths;
    var data = context.Absolute(paths["rabbitmq"]);
    var logs = context.Absolute(paths["logs"]);
    var envFile = context.Absolute(InfraRabbitMqEnvPath(id));
    var prefix = context.InstallPrefix.TrimEnd('/');
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS RabbitMQ for installation {id}",
      "After=network.target",
      "PartOf=" + $"tavms-infra-{id}.target",
      "",
      "[Service]",
      "Type=simple",
      $"User={names["rabbitmqOsUser"]}",
      $"Group={names["rabbitmqOsUser"]}",
      $"WorkingDirectory={SystemdArg(data)}",
      $"EnvironmentFile={SystemdArg(envFile)}",
      $"ExecStartPre=/bin/sh {SystemdArg(InstalledRabbitMqInitPath(id))}",
      $"ExecStart={SystemdArg(prefix + "/rabbitmq/sbin/rabbitmq-server")}",
      "Restart=on-failure",
      "NoNewPrivileges=true",
      "PrivateTmp=true",
      "ProtectSystem=strict",
      "ProtectHome=yes",
      $"ReadWritePaths={SystemdArg(data)} {SystemdArg(logs)}",
    ]);
  }

  private static string RenderPostgresInit(InstallationPlan plan, RenderContext context)
  {
    var id = plan.InstallationId;
    var paths = plan.Resources.Paths;
    var data = context.Absolute(paths["postgres"]);
    var secret = context.Absolute(paths["secrets"] + "/postgres-admin.password");
    var bin = context.InstallPrefix.TrimEnd('/') + "/pgsql/bin";
    return RenderText.Join([
      "#!/bin/sh",
      $"# Initialises the PostgreSQL cluster of installation {id} on its first start.",
      "set -eu",
      $"DATA={ShellQuote(data)}",
      $"SECRET={ShellQuote(secret)}",
      $"BIN={ShellQuote(bin)}",
      "if [ ! -f \"$DATA/PG_VERSION\" ]; then",
      "  PW=$(mktemp)",
      "  trap 'rm -f \"$PW\"' EXIT",
      "  cat \"$SECRET\" > \"$PW\"",
      "  \"$BIN/initdb\" -D \"$DATA\" -U postgres --pwfile=\"$PW\" -E UTF8 --locale=C -A scram-sha-256",
      "  rm -f \"$PW\"",
      "fi",
    ]);
  }

  private static string RenderRabbitMqInit(InstallationPlan plan, RenderContext context)
  {
    var id = plan.InstallationId;
    var paths = plan.Resources.Paths;
    var baseConfig = context.Absolute($"installations/{id}/infrastructure/config/rabbitmq.conf");
    var adminEnv = context.Absolute(paths["secrets"] + "/rabbitmq-admin.env");
    var outConfig = context.Absolute(paths["rabbitmq"] + "/rabbitmq.conf");
    return RenderText.Join([
      "#!/bin/sh",
      $"# Builds the effective RabbitMQ configuration of installation {id} before every start:",
      "# the rendered settings plus the prepared administrator credentials, so the broker bootstraps",
      "# its administrator on the first start with the password provisioning expects.",
      "set -eu",
      $"BASE={ShellQuote(baseConfig)}",
      $"ADMIN={ShellQuote(adminEnv)}",
      $"OUT={ShellQuote(outConfig)}",
      "set -a",
      ". \"$ADMIN\"",
      "set +a",
      "if [ -z \"${RABBITMQ_DEFAULT_USER:-}\" ] || [ -z \"${RABBITMQ_DEFAULT_PASS:-}\" ]; then",
      "  echo \"rabbitmq-init: RABBITMQ_DEFAULT_USER/PASS are missing in $ADMIN\" >&2",
      "  exit 1",
      "fi",
      "umask 077",
      "tmp=\"$OUT.tmp.$$\"",
      "{",
      "  cat \"$BASE\"",
      "  printf 'default_user = %s\\n' \"$RABBITMQ_DEFAULT_USER\"",
      "  printf 'default_pass = %s\\n' \"$RABBITMQ_DEFAULT_PASS\"",
      "  printf 'default_permissions.configure = .*\\n'",
      "  printf 'default_permissions.read = .*\\n'",
      "  printf 'default_permissions.write = .*\\n'",
      "} > \"$tmp\"",
      "mv \"$tmp\" \"$OUT\"",
    ]);
  }

  private static string RenderRabbitMqConfig(InstallationPlan plan)
  {
    var ports = plan.Resources.Ports;
    return RenderText.Join([
      "# Generated by ta-install from the installation manifest.",
      $"listeners.tcp.1 = 127.0.0.1:{ports["rabbitmq"]}",
      "management.tcp.ip = 127.0.0.1",
      $"management.tcp.port = {ports["rabbitmq-management"]}",
      .. InfrastructureLimits.RabbitMqDistributionConfigLines(ports["erlang-distribution"]),
      .. InfrastructureLimits.RabbitMqBrokerConfigLines(),
    ]);
  }

  private static string RenderInfraInstall(InstallationPlan plan, RenderContext context)
  {
    var id = plan.InstallationId;
    var names = plan.Resources.Names;
    var paths = plan.Resources.Paths;
    var rootDir = context.Root.TrimEnd('/', '\\');
    var infraDir = context.Absolute($"installations/{id}/infrastructure");
    var installationDir = context.Absolute($"installations/{id}");
    var installationsDir = context.Absolute("installations");
    var unitDir = context.Absolute($"installations/{id}/infrastructure/systemd");
    var pgData = context.Absolute(paths["postgres"]);
    var rmqData = context.Absolute(paths["rabbitmq"]);
    var logs = context.Absolute(paths["logs"]);
    var secrets = context.Absolute(paths["secrets"]);
    var config = context.Absolute($"installations/{id}/infrastructure/config");
    var lines = new List<string>
    {
      "#!/bin/sh",
      $"# Installs the shared infrastructure units of installation {id}. Run as root.",
      "set -eu",
      $"PGRUN={ShellQuote(names["postgresOsUser"])}",
      $"RMQUSER={ShellQuote(names["rabbitmqOsUser"])}",
      // Tighten the directories on the chain and grant traverse-only ACLs for the two service
      // users: each one reaches its own files without listing or traversing the rest of the root.
      $"chmod 0700 {ShellQuote(rootDir)} {ShellQuote(installationsDir)} {ShellQuote(installationDir)} " +
        $"{ShellQuote(infraDir)} {ShellQuote(secrets)} 2>/dev/null || true",
    };
    lines.AddRange(GrantTraverseLines());
    lines.AddRange([
      "for u in \"$PGRUN\" \"$RMQUSER\"; do",
      "  id -u \"$u\" >/dev/null 2>&1 || useradd --system --home-dir /nonexistent --shell /usr/sbin/nologin \"$u\"",
      "done",
      $"grant_traverse \"$PGRUN\" {ShellQuote(secrets)}",
      $"grant_traverse \"$RMQUSER\" {ShellQuote(secrets)}",
      $"chown -R \"$PGRUN:$PGRUN\" {ShellQuote(pgData)}",
      $"chmod 0700 {ShellQuote(pgData)}",
      $"chown \"root:$PGRUN\" {ShellQuote(secrets + "/postgres-admin.password")}",
      $"chmod 0640 {ShellQuote(secrets + "/postgres-admin.password")}",
      $"chown -R \"$RMQUSER:$RMQUSER\" {ShellQuote(rmqData)} {ShellQuote(logs)} {ShellQuote(config)}",
      $"chmod 0700 {ShellQuote(rmqData)} {ShellQuote(logs)} {ShellQuote(config)}",
      // chmod 0700 resets the POSIX ACL mask on config. The Site's slot installer grants the backup
      // task read access there; re-grant it here as well so running only the infrastructure
      // installer after a re-render or repair cannot lock the task user out of the settings it
      // reads (the slot installer may have run before this script last time).
      .. plan.Instances.SelectMany(instance =>
      {
        var backupUser = BackupTaskUser(instance);
        return new[]
        {
          $"if getent passwd {ShellQuote(backupUser)} >/dev/null 2>&1; then",
          $"  grant_traverse {ShellQuote(backupUser)} {ShellQuote(config)}",
          $"  if command -v setfacl >/dev/null 2>&1; then setfacl -R -m {ShellQuote("u:" + backupUser + ":rX")} {ShellQuote(config)}; fi",
          "fi",
        };
      }),
      $"chown root:\"$RMQUSER\" {ShellQuote(secrets + "/rabbitmq-admin.password")} " +
        $"{ShellQuote(secrets + "/rabbitmq-admin.env")}",
      $"chmod 0640 {ShellQuote(secrets + "/rabbitmq-admin.password")} " +
        $"{ShellQuote(secrets + "/rabbitmq-admin.env")}",
      $"install -m 0644 {ShellQuote(unitDir)}/*.service {ShellQuote(unitDir)}/*.target /etc/systemd/system/",
      $"install -D -m 0755 {ShellQuote(unitDir + "/postgres-init.sh")} {ShellQuote(InstalledPostgresInitPath(id))}",
      $"install -D -m 0755 {ShellQuote(unitDir + "/rabbitmq-init.sh")} {ShellQuote(InstalledRabbitMqInitPath(id))}",
      "systemctl daemon-reload",
      $"systemctl enable tavms-infra-{id}.target",
      // restart, not start: re-installing after a re-render must apply changed units and settings.
      $"systemctl restart tavms-infra-{id}.target",
    ]);
    return RenderText.Join(lines);
  }

  // Ensures a service user can pass through every directory on the chain up to / without
  // listing it. A named POSIX ACL entry (execute-only) is the normal path; where the filesystem
  // tooling is missing, execute-only for others is the fallback.
  private static IEnumerable<string> GrantTraverseLines() =>
  [
    "grant_traverse() {",
    "  _user=$1; _path=$2",
    "  while [ -n \"$_path\" ] && [ \"$_path\" != \"/\" ]; do",
    "    if [ -d \"$_path\" ]; then",
    "      if command -v setfacl >/dev/null 2>&1; then",
    "        setfacl -m \"u:$_user:--x\" \"$_path\" 2>/dev/null || chmod o+x \"$_path\" 2>/dev/null || true",
    "      else",
    "        chmod o+x \"$_path\" 2>/dev/null || true",
    "      fi",
    "    fi",
    "    _path=$(dirname \"$_path\")",
    "  done",
    "}",
  ];

  private static string RenderAppUnit(
    InstallationPlan plan, InstanceStatePlan instance, PlannedService service, RenderContext context)
  {
    var platform = PlatformCatalog.For(service.Key);
    var prefix = context.InstallPrefix.TrimEnd('/');
    var envFile = context.Absolute(instance.Paths["config"] + $"/{service.Key}.env");
    var mounts = instance.Mounts.Where(m => m.Service == service.Key && m.Mode == "rw" &&
      m.Target != "/run/secrets/env").Select(m => context.Absolute(m.Source)).Distinct().ToList();
    var lines = new List<string>
    {
      "[Unit]",
      $"Description=TreeAlarm VMS {instance.Slot} {service.Key} ({service.AppId})",
      "After=network.target tavms-infra-" + plan.InstallationId + ".target " + DbPrepareUnitName(instance) + ".service",
      "Requires=" + DbPrepareUnitName(instance) + ".service",
      "PartOf=" + $"tavms-{instance.Slot}.target",
      "",
      "[Service]",
      "Type=simple",
      $"User={instance.Names["osUser"]}",
      $"Group={instance.Names["osUser"]}",
      $"WorkingDirectory={SystemdArg(context.Root.TrimEnd('/'))}",
      $"EnvironmentFile={SystemdArg(envFile)}",
    };
    if (service.Key == "vmssingleton")
    {
      // The scheduled Site/Node backup drives the local installer task through its spool; the
      // task itself runs as a separate backup user, so VmsSingleton gets neither the secrets nor
      // the task's sandbox, only the dispatcher path and its own request directory.
      lines.Add($"Environment={SystemdArg("TAVMS_INSTALL_ROOT=" + context.Root.TrimEnd('/'))}");
      lines.Add($"Environment={SystemdArg("TAVMS_BACKUP_COMMAND=" + InstalledBackupCommandPath(instance.Slot))}");
      lines.Add($"SupplementaryGroups={BackupTaskUser(instance)}");
      mounts.Add(context.Absolute(BackupSpoolPath(instance)));
    }
    if (service.Key == "web-vms")
    {
      // The unit works in the slot root (so every service shares one working directory), while the
      // built SPA lives in the web server's publish directory; static files are served from
      // ContentRoot/wwwroot unless the webroot is named explicitly.
      var webAppDir = Path.GetDirectoryName(platform.LinuxExecutable)!.Replace('\\', '/');
      lines.Add($"Environment={SystemdArg("ASPNETCORE_WEBROOT=" + prefix + "/" + webAppDir + "/wwwroot")}");
    }
    lines.AddRange(new[]
    {
      $"ExecStart={SystemdArg(prefix + "/" + platform.LinuxExecutable)}",
      "Restart=on-failure",
      "RestartSec=2s",
      "NoNewPrivileges=true",
      "PrivateTmp=true",
      "ProtectSystem=strict",
      "ProtectHome=yes",
      "RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX",
    });
    if (mounts.Count > 0)
      lines.Add("ReadWritePaths=" + string.Join(' ', mounts.Select(SystemdArg)));
    lines.Add("[Install]");
    lines.Add($"WantedBy=tavms-{instance.Slot}.target");
    return RenderText.Join(lines);
  }

  private static string RenderSidecarUnit(
    InstanceStatePlan instance, PlannedService service, RenderContext context)
  {
    var prefix = context.InstallPrefix.TrimEnd('/');
    var root = context.Absolute($"instances/{instance.Slot}");
    var envFile = context.Absolute(instance.Paths["config"] + $"/{service.Key}.dapr.env");
    var components = context.Absolute(instance.Paths["components"]);
    var config = context.Absolute(Path.GetDirectoryName(instance.Paths["components"])!.Replace('\\', '/') + "/config.yaml");
    var appPort = instance.Ports[$"{service.Key}.app"];
    var args = new List<string>
    {
      SystemdArg(prefix + "/" + DaprBinary),
      "--app-id", service.AppId,
      "--app-port", appPort.ToString(),
      "--app-protocol", service.Protocol,
      "--dapr-http-port", instance.Ports[$"{service.Key}.dapr-http"].ToString(),
      "--dapr-grpc-port", instance.Ports[$"{service.Key}.dapr-grpc"].ToString(),
      "--dapr-internal-grpc-port", instance.Ports[$"{service.Key}.dapr-internal"].ToString(),
      "--dapr-listen-addresses", "127.0.0.1",
      "--dapr-internal-grpc-listen-address", "127.0.0.1",
      "--metrics-port", instance.Ports[$"{service.Key}.metrics"].ToString(),
      "--metrics-listen-address", "127.0.0.1",
      "--resources-path", SystemdArg(components),
      "--config", SystemdArg(config),
      "--log-level", "info",
    };
    if (service.Placement && instance.Ports.TryGetValue("placement.grpc", out var placementPort))
    {
      args.Add("--placement-host-address");
      args.Add($"127.0.0.1:{placementPort}");
    }
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS {instance.Slot} {service.AppId} Dapr sidecar",
      $"After=tavms-{instance.Slot}-{service.Key}.service {DaprResolverUnitName(instance)}.service",
      $"Requires={DaprResolverUnitName(instance)}.service",
      "PartOf=" + $"tavms-{instance.Slot}.target",
      "",
      "[Service]",
      "Type=simple",
      $"User={instance.Names["osUser"]}",
      $"Group={instance.Names["osUser"]}",
      $"WorkingDirectory={SystemdArg(root)}",
      $"EnvironmentFile={SystemdArg(envFile)}",
      "ExecStart=" + string.Join(' ', args),
      "Restart=on-failure",
      "RestartSec=2s",
      "NoNewPrivileges=true",
      "PrivateTmp=true",
      "ProtectSystem=strict",
      "ProtectHome=yes",
      "RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX",
      $"ReadWritePaths={SystemdArg(context.Absolute($"instances/{instance.Slot}/dapr"))}",
      "[Install]",
      $"WantedBy=tavms-{instance.Slot}.target",
    ]);
  }

  // All sidecars of a slot share one SQLite resolver database and migrate it on first start; two
  // sidecars migrating at the same moment fail with SQLITE_BUSY (seen with daprd 1.18.3). This
  // one-shot unit runs a short-lived sidecar first, bounded in time, so later migrations are
  // no-ops and every sidecar starts after it.
  private static string RenderDaprResolverUnit(
    InstallationPlan plan, InstanceStatePlan instance, RenderContext context)
  {
    var script = context.Absolute($"instances/{instance.Slot}/systemd/{DaprResolverScriptName(instance)}");
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS {instance.Slot} SQLite Dapr resolver preparation",
      $"After=network.target tavms-infra-{plan.InstallationId}.target",
      "PartOf=" + $"tavms-{instance.Slot}.target",
      "",
      "[Service]",
      "Type=oneshot",
      "RemainAfterExit=yes",
      $"User={instance.Names["osUser"]}",
      $"Group={instance.Names["osUser"]}",
      $"WorkingDirectory={SystemdArg(context.Absolute($"instances/{instance.Slot}"))}",
      $"ExecStart=/bin/sh {SystemdArg(script)}",
      "TimeoutStartSec=45",
      "NoNewPrivileges=true",
      "PrivateTmp=true",
      "ProtectSystem=strict",
      "ProtectHome=yes",
      "RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX",
      $"ReadWritePaths={SystemdArg(context.Absolute($"instances/{instance.Slot}/dapr"))}",
      "[Install]",
      $"WantedBy=tavms-{instance.Slot}.target",
    ]);
  }

  private static string RenderDaprResolverScript(InstanceStatePlan instance, RenderContext context)
  {
    var prefix = context.InstallPrefix.TrimEnd('/');
    var config = context.Absolute(Path.GetDirectoryName(instance.Paths["components"])!.Replace('\\', '/') + "/config.yaml");
    var components = context.Absolute(instance.Paths["components"]);
    var log = context.Absolute($"instances/{instance.Slot}/dapr/resolver-init.log");
    var service = instance.Services[0];
    return RenderText.Join([
      "#!/bin/sh",
      $"# Prepares the SQLite resolver database of slot {instance.Slot} before any sidecar starts.",
      "# One short-lived daprd runs the Dapr migration once; the loop is bounded so a stuck",
      "# resolver fails the slot target with a diagnostic instead of hanging.",
      "set -eu",
      $"DAPRD={ShellQuote(prefix + "/" + DaprBinary)}",
      $"CONFIG={ShellQuote(config)}",
      $"COMPONENTS={ShellQuote(components)}",
      $"LOG={ShellQuote(log)}",
      "deadline=$(( $(date +%s) + 35 ))",
      "attempt=0",
      "while [ \"$(date +%s)\" -lt \"$deadline\" ]; do",
      "  attempt=$((attempt + 1))",
      "  : > \"$LOG\"",
      "  \"$DAPRD\" --app-id dapr-resolver-init --app-port " + instance.Ports[$"{service.Key}.app"] +
        " --dapr-http-port " + instance.Ports[$"{service.Key}.dapr-http"] +
        " --dapr-grpc-port " + instance.Ports[$"{service.Key}.dapr-grpc"] +
        " --dapr-internal-grpc-port " + instance.Ports[$"{service.Key}.dapr-internal"] +
        " --dapr-internal-grpc-listen-address 127.0.0.1 --dapr-listen-addresses 127.0.0.1" +
        " --metrics-port " + instance.Ports[$"{service.Key}.metrics"] +
        " --metrics-listen-address 127.0.0.1" +
        " --resources-path \"$COMPONENTS\" --config \"$CONFIG\" > \"$LOG\" 2>&1 &",
      "  pid=$!",
      "  i=0",
      "  while [ \"$i\" -lt 100 ]; do",
      "    if grep -q 'Initialized name resolution to sqlite' \"$LOG\" 2>/dev/null; then",
      "      kill \"$pid\" 2>/dev/null || true",
      "      wait \"$pid\" 2>/dev/null || true",
      "      exit 0",
      "    fi",
      "    if ! kill -0 \"$pid\" 2>/dev/null; then break; fi",
      "    i=$((i + 1))",
      "    sleep 0.2",
      "  done",
      "  kill \"$pid\" 2>/dev/null || true",
      "  wait \"$pid\" 2>/dev/null || true",
      "  sleep 0.5",
      "done",
      "echo \"dapr-resolver-init: SQLite resolver of slot " + instance.Slot + " was not initialised in time\" >&2",
      "cat \"$LOG\" >&2 2>/dev/null || true",
      "exit 1",
    ]);
  }

  // Every database of the slot is checked (and, with administrative rights, created) with the
  // same scripts/prepare-databases.sh Docker uses, given the slot's own complete per-database
  // blocks from the manifest plan instead of one hardcoded POSTGRES_FS_* block. Services require
  // this unit, so it finishes (or fails loudly with the missing parameter) before any app starts.
  private static string RenderDbPrepareUnit(InstallationPlan plan, InstanceStatePlan instance, RenderContext context)
  {
    var prefix = context.InstallPrefix.TrimEnd('/');
    var envFile = context.Absolute(DbPrepareEnvPath(instance.Slot));
    var script = prefix + "/scripts/prepare-databases.sh";
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS {instance.Slot} database preparation",
      "After=tavms-infra-" + plan.InstallationId + ".target",
      "PartOf=" + $"tavms-{instance.Slot}.target",
      "",
      "[Service]",
      "Type=oneshot",
      "RemainAfterExit=yes",
      $"User={instance.Names["osUser"]}",
      $"Group={instance.Names["osUser"]}",
      $"Environment=PATH={prefix}/pgsql/bin:/usr/local/bin:/usr/bin:/bin",
      $"EnvironmentFile={SystemdArg(envFile)}",
      $"ExecStart=/bin/bash {SystemdArg(script)}",
      "[Install]",
      $"WantedBy=tavms-{instance.Slot}.target",
    ]);
  }

  private static string RenderPlacementUnit(InstanceStatePlan instance, RenderContext context)
  {
    var prefix = context.InstallPrefix.TrimEnd('/');
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS {instance.Slot} Dapr placement",
      "After=network.target",
      "PartOf=" + $"tavms-{instance.Slot}.target",
      "",
      "[Service]",
      "Type=simple",
      $"User={instance.Names["osUser"]}",
      $"Group={instance.Names["osUser"]}",
      $"ExecStart={SystemdArg(prefix + "/" + PlacementBinary)} --port {instance.Ports["placement.grpc"]} " +
        "--listen-address 127.0.0.1 --healthz-port " + instance.Ports["placement.healthz"] +
        " --healthz-listen-address 127.0.0.1 --metrics-port " + instance.Ports["placement.metrics"] +
        " --metrics-listen-address 127.0.0.1 --initial-cluster dapr-placement-0=127.0.0.1:" +
        instance.Ports["placement.raft"],
      "Restart=on-failure",
      "RestartSec=2s",
      "NoNewPrivileges=true",
      "PrivateTmp=true",
      "ProtectSystem=strict",
      "ProtectHome=yes",
      "[Install]",
      $"WantedBy=tavms-{instance.Slot}.target",
    ]);
  }

  private static string RenderMediaMtxUnit(InstanceStatePlan instance, RenderContext context)
  {
    var prefix = context.InstallPrefix.TrimEnd('/');
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS {instance.Slot} MediaMTX",
      "After=network.target",
      "PartOf=" + $"tavms-{instance.Slot}.target",
      "",
      "[Service]",
      "Type=simple",
      $"User={instance.Names["osUser"]}",
      $"Group={instance.Names["osUser"]}",
      $"EnvironmentFile={SystemdArg(context.Absolute(instance.Paths["config"] + "/mediamtx.env"))}",
      $"ExecStart={SystemdArg(prefix + "/mediamtx/mediamtx")} " +
        SystemdArg(context.Absolute($"instances/{instance.Slot}/config/mediamtx.yml")),
      "Restart=on-failure",
      "RestartSec=2s",
      "NoNewPrivileges=true",
      "PrivateTmp=true",
      "ProtectSystem=strict",
      "ProtectHome=yes",
      $"ReadWritePaths={SystemdArg(context.Absolute(instance.Paths["logs"]))}",
      "[Install]",
      $"WantedBy=tavms-{instance.Slot}.target",
    ]);
  }

  private static string RenderKeycloakUnit(InstanceStatePlan instance, RenderContext context)
  {
    var prefix = context.InstallPrefix.TrimEnd('/');
    var root = context.Absolute($"instances/{instance.Slot}");
    var realm = context.Absolute($"instances/{instance.Slot}/config/keycloak-realm.json");
    var markerDir = root + "/keycloak";
    var marker = markerDir + "/imported";
    var kc = SystemdArg(prefix + "/keycloak/bin/kc.sh");
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS {instance.Slot} Keycloak ({instance.Keycloak["realm"]})",
      "After=network.target tavms-infra-" + instance.InstallationId + ".target " + DbPrepareUnitName(instance) + ".service",
      "Requires=" + DbPrepareUnitName(instance) + ".service",
      "PartOf=" + $"tavms-{instance.Slot}.target",
      "",
      "[Service]",
      "Type=simple",
      $"User={instance.Names["osUser"]}",
      $"Group={instance.Names["osUser"]}",
      $"WorkingDirectory={SystemdArg(markerDir)}",
      $"EnvironmentFile={SystemdArg(context.Absolute(instance.Paths["config"] + "/keycloak.env"))}",
      $"Environment=JAVA_HOME={context.InstallPrefix.TrimEnd('/')}/jre",
      // --optimized: the pre-built Keycloak distribution lives on a read-only prefix in the unit's
      // sandbox (ProtectSystem=strict); without it kc.sh import tries to rebuild and fails.
      $"ExecStartPre=/bin/sh -c 'if [ ! -f \"{marker}\" ]; then {kc} import --optimized --file \"{realm}\" && mkdir -p \"{markerDir}\" && touch \"{marker}\"; fi'",
      $"ExecStart={kc} start --optimized",
      "Restart=on-failure",
      "RestartSec=5s",
      "NoNewPrivileges=true",
      "PrivateTmp=true",
      "ProtectSystem=strict",
      "ProtectHome=yes",
      $"ReadWritePaths={SystemdArg(markerDir)}",
      "[Install]",
      $"WantedBy=tavms-{instance.Slot}.target",
    ]);
  }

  private static string RenderFirewallRules(InstanceStatePlan instance)
  {
    var tcp = new SortedSet<int>();
    var udp = new SortedSet<int>();
    foreach (var service in instance.Services)
    {
      // The web UI's app port is reached by the operator under its own auth; its Dapr ports stay
      // restricted like every other service's.
      if (service.Key != "web-vms") tcp.Add(instance.Ports[$"{service.Key}.app"]);
      tcp.Add(instance.Ports[$"{service.Key}.dapr-http"]);
      tcp.Add(instance.Ports[$"{service.Key}.dapr-grpc"]);
      tcp.Add(instance.Ports[$"{service.Key}.dapr-internal"]);
      tcp.Add(instance.Ports[$"{service.Key}.metrics"]);
    }
    if (instance.Ports.TryGetValue("placement.grpc", out var placement))
    {
      tcp.Add(placement);
      tcp.Add(instance.Ports["placement.healthz"]);
      tcp.Add(instance.Ports["placement.metrics"]);
      tcp.Add(instance.Ports["placement.raft"]);
    }
    if (instance.Ports.TryGetValue("analytics-worker.rtsp", out var workerRtsp))
      tcp.Add(workerRtsp);
    if (instance.Role == "site" && instance.Ports.TryGetValue("keycloak.http", out var kc))
      tcp.Add(kc);
    // Everything above is internal to the contour; only MediaMTX ports are meant for the LAN.
    var internalTcp = new SortedSet<int>(tcp);
    if (instance.MediaMtx)
    {
      tcp.Add(instance.Ports["mediamtx.rtsp"]);
      tcp.Add(instance.Ports["mediamtx.webrtc"]);
      tcp.Add(instance.Ports["mediamtx.api"]);
      udp.Add(instance.Ports["mediamtx.rtp-udp"]);
      udp.Add(instance.Ports["mediamtx.rtcp-udp"]);
      udp.Add(instance.Ports["mediamtx.ice-udp"]);
    }
    var user = instance.Names["osUser"];
    var lines = new List<string>
    {
      "# Generated by ta-install. Only this slot's system user (and root) may connect to its",
      "# internal loopback ports; another local account and other hosts are refused by the kernel.",
      $"table inet {FirewallTable(instance)} {{",
      "  chain output {",
      "    type filter hook output priority filter; policy accept;",
    };
    if (tcp.Count > 0)
      lines.Add($"    oifname \"lo\" meta skuid != {PlatformRenderers.Quote(user)} meta skuid != 0 tcp dport {{ {string.Join(", ", tcp)} }} drop");
    if (udp.Count > 0)
      lines.Add($"    oifname \"lo\" meta skuid != {PlatformRenderers.Quote(user)} meta skuid != 0 udp dport {{ {string.Join(", ", udp)} }} drop");
    lines.Add("  }");
    if (internalTcp.Count > 0)
    {
      // Dapr placement's healthz endpoint always binds the wildcard address regardless of its
      // --healthz-listen-address flag; no contour-internal port may be reached from outside.
      lines.Add("  chain input {");
      lines.Add("    type filter hook input priority filter; policy accept;");
      lines.Add($"    iifname != \"lo\" tcp dport {{ {string.Join(", ", internalTcp)} }} drop");
      lines.Add("  }");
    }
    lines.Add("}");
    return RenderText.Join(lines);
  }

  private static string FirewallTable(InstanceStatePlan instance) =>
    "tavms_" + instance.Slot.Replace('-', '_');

  private static string RenderFirewallUnit(InstanceStatePlan instance, RenderContext context)
  {
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS {instance.Slot} loopback firewall rules",
      "After=network.target",
      "",
      "[Service]",
      "Type=oneshot",
      "RemainAfterExit=yes",
      "ExecStart=/usr/sbin/nft -f " +
        SystemdArg(context.Absolute($"instances/{instance.Slot}/systemd/firewall.nft")),
      $"ExecStop=-/usr/sbin/nft delete table inet {FirewallTable(instance)}",
      "[Install]",
      "WantedBy=multi-user.target",
    ]);
  }

  private static string RenderBackupUnit(
    InstallationPlan plan, InstanceStatePlan instance, RenderContext context)
  {
    var prefix = context.InstallPrefix.TrimEnd('/');
    var root = context.Root.TrimEnd('/');
    var spool = context.Absolute(BackupSpoolPath(instance));
    var backupUser = BackupTaskUser(instance);
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS {instance.Slot} local backup task (dedicated task user)",
      $"After=network.target tavms-infra-{plan.InstallationId}.target {DbPrepareUnitName(instance)}.service",
      $"PartOf=tavms-{instance.Slot}.target",
      "",
      "[Service]",
      "Type=oneshot",
      $"User={backupUser}",
      $"Group={backupUser}",
      $"WorkingDirectory={SystemdArg(root)}",
      $"Environment=PATH={prefix}/pgsql/bin:/usr/local/bin:/usr/bin:/bin",
      $"Environment={PrivateTmpVariable}=1",
      $"ExecStart={SystemdArg(prefix + "/ta-install")} task-runner --root {SystemdArg(root)} --installation {SystemdArg(plan.InstallationId)} --spool {SystemdArg(spool)}",
      "NoNewPrivileges=true",
      // The task may write only where Unix permissions allow the backup user (the configured
      // backup target); /usr, /boot and /etc stay read-only and its /tmp is private.
      "ProtectSystem=full",
      "ProtectHome=yes",
      "PrivateTmp=true",
      "RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX",
      "[Install]",
      $"WantedBy=tavms-{instance.Slot}.target",
    ]);
  }

  private const string PrivateTmpVariable = "TAVMS_BACKUP_PRIVATE_TMP";

  private static string RenderBackupPathUnit(InstanceStatePlan instance, RenderContext context)
  {
    var spool = context.Absolute(BackupSpoolPath(instance));
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS {instance.Slot} local backup task request watcher",
      $"PartOf=tavms-{instance.Slot}.target",
      "",
      "[Path]",
      $"PathExistsGlob={spool}/req-*.json",
      $"Unit={BackupUnitName(instance)}.service",
      "",
      "[Install]",
      $"WantedBy=tavms-{instance.Slot}.target",
    ]);
  }

  private static string RenderBackupCommandScript(InstanceStatePlan instance, RenderContext context)
  {
    var prefix = context.InstallPrefix.TrimEnd('/');
    var spool = context.Absolute(BackupSpoolPath(instance));
    return RenderText.Join([
      "#!/bin/sh",
      $"# Dispatches one backup task request for slot {instance.Slot} to the dedicated task unit.",
      $"exec {ShellQuote(prefix + "/ta-install")} dispatch --spool {ShellQuote(spool)} -- \"$@\"",
    ]);
  }

  private static string RenderInstanceTarget(
    InstallationPlan plan, InstanceStatePlan instance, IReadOnlyList<string> unitNames)
  {
    var id = plan.InstallationId;
    var all = unitNames.Select(n => n + ".service").ToList();
    all.Add(BackupUnitName(instance) + ".path");
    all.Add(FirewallUnitName(instance) + ".service");
    return RenderText.Join([
      "[Unit]",
      $"Description=TreeAlarm VMS slot {instance.Slot} ({instance.Key})",
      $"Wants=tavms-infra-{id}.target {string.Join(' ', all)}",
      $"After=tavms-infra-{id}.target network.target",
      "",
      "[Install]",
      "WantedBy=multi-user.target",
    ]);
  }

  private static string RenderInstanceInstall(
    InstallationPlan plan, InstanceStatePlan instance, RenderContext context, IReadOnlyList<string> unitNames)
  {
    var dir = context.Absolute($"instances/{instance.Slot}/systemd");
    var root = context.Absolute($"instances/{instance.Slot}");
    var instancesDir = context.Absolute("instances");
    var rootDir = context.Root.TrimEnd('/', '\\');
    var user = instance.Names["osUser"];
    // Both Site and Node instances get their own local backup task user and units.
    var site = true;
    var backupUser = BackupTaskUser(instance);
    var installationDir = context.Absolute($"installations/{plan.InstallationId}");
    var infraConfig = context.Absolute($"installations/{plan.InstallationId}/infrastructure/config");
    var config = context.Absolute(instance.Paths["config"]);
    var components = context.Absolute(instance.Paths["components"]);
    var daprDir = Path.GetDirectoryName(components)!.Replace('\\', '/');
    var secrets = context.Absolute(instance.Paths["secrets"]);
    var spool = context.Absolute(BackupSpoolPath(instance));
    var all = unitNames.Select(n => n + ".service").ToList();
    all.Add(BackupUnitName(instance) + ".path");
    all.Add(FirewallUnitName(instance) + ".service");
    all.Add($"tavms-{instance.Slot}.target");
    var enable = string.Join(' ', all);
    var lines = new List<string>
    {
      "#!/bin/sh",
      $"# Installs slot {instance.Slot} ({instance.Key}) as systemd units. Run as root.",
      "set -eu",
      $"USER={ShellQuote(user)}",
    };
    if (site)
    {
      lines.Add($"BACKUP_USER={ShellQuote(backupUser)}");
      lines.Add($"BACKUP_GROUP={ShellQuote(backupUser)}");
    }
    lines.AddRange([
      // The slot user owns only its own tree; ancestors are execute-only for it (ACL), never
      // readable or listable, so another slot or local account cannot enter.
      $"chmod 0700 {ShellQuote(rootDir)} {ShellQuote(instancesDir)} 2>/dev/null || true",
    ]);
    lines.AddRange(GrantTraverseLines());
    if (site)
    {
      lines.AddRange([
        "getent group \"$BACKUP_GROUP\" >/dev/null || groupadd --system \"$BACKUP_GROUP\"",
        "id -u \"$BACKUP_USER\" >/dev/null 2>&1 || useradd --system --home-dir /nonexistent --shell /usr/sbin/nologin -g \"$BACKUP_GROUP\" \"$BACKUP_USER\"",
      ]);
    }
    lines.AddRange([
      "id -u \"$USER\" >/dev/null 2>&1 || useradd --system --home-dir /nonexistent --shell /usr/sbin/nologin \"$USER\"",
      $"grant_traverse \"$USER\" {ShellQuote(instancesDir)}",
      // The backup task reads its own secrets/config under instances/<slot>; like the slot user,
      // it needs execute-only traversal through the closed instances directory chain.
      ..(site ? new[] { $"grant_traverse \"$BACKUP_USER\" {ShellQuote(instancesDir)}" } : Array.Empty<string>()),
      $"chown -R \"$USER:$USER\" {ShellQuote(root)}",
      $"chmod 0700 {ShellQuote(root)}",
    ]);
    if (site)
    {
      lines.AddRange([
        // The slot keeps ownership of its process tree; the backup group may only pass through.
        $"chgrp {ShellQuote(backupUser)} {ShellQuote(root)}",
        $"chmod 0710 {ShellQuote(root)}",
        // Secrets belong to the backup task user, read-only: no service reads this directory
        // directly (services get their values in their own env/component files), and VmsSingleton
        // never gains access to them.
        $"chown -R {ShellQuote(backupUser + ":" + backupUser)} {ShellQuote(secrets)}",
        $"chmod -R u=rX,go= {ShellQuote(secrets)}",
        // Settings and Dapr components stay owned by the slot, group-readable by the backup task.
        $"chgrp -R {ShellQuote(backupUser)} {ShellQuote(config)} {ShellQuote(components)}",
        $"chmod -R g+rX,o-rwx {ShellQuote(config)} {ShellQuote(components)}",
        // chmod's group bits update only the ACL mask when a named entry exists; grant the task
        // user explicit read/list on its config and components so a traverse-only ACL cannot
        // leave the backup task unable to enumerate them.
        $"if command -v setfacl >/dev/null 2>&1; then setfacl -R -m \"u:\"$BACKUP_USER\":rX\" {ShellQuote(config)} {ShellQuote(components)}; fi",
        $"chgrp {ShellQuote(backupUser)} {ShellQuote(daprDir)}",
        $"chmod g+x {ShellQuote(daprDir)}",
        // Shared request/result spool between the slot user (dispatcher) and the backup user.
        $"install -d -m 2770 -o \"$USER\" -g \"$BACKUP_GROUP\" {ShellQuote(spool)}",
        // The installation manifest and its infrastructure settings are read-only to the task
        // user through its own group; the root tree itself is never opened to the slot user.
        $"grant_traverse \"$BACKUP_USER\" {ShellQuote(installationDir)}",
        $"if [ -f {ShellQuote(installationDir + "/manifest.json")} ]; then",
        $"  chgrp \"$BACKUP_GROUP\" {ShellQuote(installationDir + "/manifest.json")}",
        $"  chmod 0640 {ShellQuote(installationDir + "/manifest.json")}",
        "fi",
        $"if [ -d {ShellQuote(infraConfig)} ]; then",
        $"  grant_traverse \"$BACKUP_USER\" {ShellQuote(infraConfig)}",
        $"  chgrp -R \"$BACKUP_GROUP\" {ShellQuote(infraConfig)}",
        $"  chmod -R g+rX,o-rwx {ShellQuote(infraConfig)}",
        $"  if command -v setfacl >/dev/null 2>&1; then setfacl -R -m \"u:\"$BACKUP_USER\":rX\" {ShellQuote(infraConfig)}; fi",
        "fi",
        $"install -D -m 0755 {ShellQuote(dir + "/" + BackupCommandScriptName(instance))} {ShellQuote(InstalledBackupCommandPath(instance.Slot))}",
        $"install -m 0644 {ShellQuote(dir)}/*.service {ShellQuote(dir)}/*.path {ShellQuote(dir)}/*.target /etc/systemd/system/",
      ]);
    }
    else
    {
      lines.Add($"install -m 0644 {ShellQuote(dir)}/*.service {ShellQuote(dir)}/*.target /etc/systemd/system/");
    }
    lines.AddRange([
      "systemctl daemon-reload",
      $"systemctl enable {enable}",
      // restart, not start: re-running the installer after a re-render (repair) must apply
      // changed units, environment files and secrets to services that are already running.
      $"systemctl restart tavms-{instance.Slot}.target",
    ]);
    return RenderText.Join(lines);
  }

  private static string SystemdArg(string value) =>
    value.Any(c => char.IsWhiteSpace(c) || c == '"') ? PlatformRenderers.Quote(value) : value;

  private static string ShellQuote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

  /// <summary>Writes the secret-bearing files systemd units need: infrastructure passwords and the
  /// per-installation RabbitMQ cookie. The unit files themselves stay secret-free.</summary>
  public static class SystemdMaterializer
  {
    public static void Materialize(InstallationPlan plan, RenderContext context, SecretStore store)
    {
      var id = plan.InstallationId;
      var paths = plan.Resources.Paths;
      var ports = plan.Resources.Ports;
      var names = plan.Resources.Names;
      var infraSecrets = paths["secrets"];
      var postgresPassword = store.EnsureSecret($"{infraSecrets}/postgres-admin.password");
      var rabbitPassword = store.EnsureSecret($"{infraSecrets}/rabbitmq-admin.password");
      var cookiePath = $"{paths["rabbitmq"]}/.erlang.cookie";
      var cookie = store.TryReadSecret(cookiePath);
      if (cookie is null)
      {
        cookie = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToUpperInvariant();
        store.WriteFile(cookiePath, cookie + "\n", secret: true);
      }

      foreach (var instance in plan.Instances.Where(i => i.Role == "site" &&
                 i.Databases.ContainsKey("keycloak")))
        store.EnsureDirectory($"instances/{instance.Slot}/keycloak", secret: false);
      foreach (var instance in plan.Instances)
      {
        var dbEnv = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
          ["TAVMS_DATABASE_STRICT"] = "1",
          ["TAVMS_DATABASE_SKIP_COMPONENT_CHECK"] = "1",
        };
        var secrets = ServiceMaterializer.ResolveSecrets(instance, store.ReadSecret);
        foreach (var (dbKey, dbName) in instance.Databases)
        {
          var upper = dbKey.ToUpperInvariant();
          dbEnv[$"POSTGRES_{upper}_HOST"] = "127.0.0.1";
          dbEnv[$"POSTGRES_{upper}_PORT"] = ports["postgres"].ToString();
          dbEnv[$"POSTGRES_{upper}_USER"] = instance.DatabaseRoles[dbKey];
          dbEnv[$"POSTGRES_{upper}_PASSWORD"] = secrets[$"POSTGRES_{upper}_PASSWORD"];
          dbEnv[$"POSTGRES_{upper}_DB"] = dbName;
        }
        store.WriteFile(SystemdRenderer.DbPrepareEnvPath(instance.Slot),
          ServiceMaterializer.FormatEnv(dbEnv), secret: true);
      }
      var env = new SortedDictionary<string, string>(StringComparer.Ordinal)
      {
        ["HOME"] = context.Absolute(paths["rabbitmq"]),
        ["RABBITMQ_NODENAME"] = names["rabbitNodename"],
        ["RABBITMQ_NODE_PORT"] = ports["rabbitmq"].ToString(),
        ["RABBITMQ_CONFIG_FILE"] = context.Absolute(paths["rabbitmq"] + "/rabbitmq.conf"),
        ["RABBITMQ_ENABLED_PLUGINS_FILE"] = context.Absolute($"installations/{id}/infrastructure/config/enabled_plugins"),
        ["RABBITMQ_MNESIA_BASE"] = context.Absolute(paths["rabbitmq"] + "/mnesia"),
        ["RABBITMQ_LOG_BASE"] = context.Absolute(paths["logs"]),
        ["RABBITMQ_LOGS"] = context.Absolute(paths["logs"] + "/rabbitmq.log"),
        ["RABBITMQ_SASL_LOGS"] = context.Absolute(paths["logs"] + "/rabbitmq-sasl.log"),
        ["ERLANG_HOME"] = context.InstallPrefix.TrimEnd('/') + "/erlang",
        ["PATH"] = context.InstallPrefix.TrimEnd('/') + "/erlang/bin:/usr/local/bin:/usr/bin:/bin",
        ["ERL_EPMD_ADDRESS"] = "127.0.0.1",
        ["ERL_EPMD_PORT"] = ports["epmd"].ToString(),
        ["SERVER_ADDITIONAL_ERL_ARGS"] =
          $"-kernel inet_dist_use_interface {{127,0,0,1}} -kernel inet_dist_listen_min {ports["erlang-distribution"]} " +
          $"-kernel inet_dist_listen_max {ports["erlang-distribution"]}",
      };
      store.WriteFile(SystemdRenderer.InfraRabbitMqEnvPath(id), ServiceMaterializer.FormatEnv(env), secret: true);

      // The admin credentials the installer/provisioner needs, kept outside the app env files.
      store.WriteFile($"{infraSecrets}/postgres-admin.env",
        ServiceMaterializer.FormatEnv(new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
          ["POSTGRES_USER"] = ComposeMaterializer.PostgresAdminUser,
          ["POSTGRES_PASSWORD"] = postgresPassword,
        }), secret: true);
      store.WriteFile($"{infraSecrets}/rabbitmq-admin.env",
        ServiceMaterializer.FormatEnv(new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
          ["RABBITMQ_DEFAULT_USER"] = ComposeMaterializer.RabbitMqAdminUser(id),
          ["RABBITMQ_DEFAULT_PASS"] = rabbitPassword,
        }), secret: true);
      _ = cookie;
    }
  }
}
