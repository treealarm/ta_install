using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TaVms.Install;

namespace TaVmsHost;

// Administrator-defined integration instances placed on this machine (ta_vms, Integration
// instances plan, stage 3). The definition and its placement live in VmsCfg. On a Node this
// command reads the protected local export of the verified assignment written by the Node's
// VmsCfg (data\node-config\process-assignment.json, or --assignment-file): no web, token or
// administrator login is involved. A legacy Node without that export, the core and standalone
// installations still read the definitions through the local web. In both cases the export names
// only integration ids, app ids and desired states; the adapter registry below decides the image,
// executable, protocol and port variable, so no path, command or image is taken from the snapshot.
//
//   TaVmsHost instances apply [--no-restart] [--assignment-file <file>] [--definitions-file <file>]
//
// What it writes, and what reads it:
//   config\instances\adapters.json             which image / exe an integration runs as
//   data\instances\ports.json                  each app id's block of five ports, kept stable
//   data\instances\services.instances.json     the apps to run; StackConfig merges them with
//                                              services.json at every start
//   data\dapr\<app id>.yaml                    a core or node: the sidecar's Consul configuration
//   data\distributed\tokens\<app id>.token     a core or node: the Sentry token of its sidecar
//
// A definition whose desired_state is stopped is simply absent here, so the process is not
// started; a definition no longer placed on this machine vanishes from the file the same way.
// In v1 the host is restarted afterwards (--no-restart only writes): adding and removing
// processes in a running Supervisor is a later step, and the restart is recorded in README.md.
//
// Ports come from one range for both platforms (scripts/instances.sh): 5200 up, a block of five
// per instance, below the Windows dynamic range and the Linux ephemeral range.
internal static class Instances
{
  private const int PortsStart = 5200;
  private const int PortsLimit = 32768;
  private const int PortBlock = 5;
  private const string Bacnet = "bacnet";
  private const string AssignmentDirectory = "node-config";
  private const string AssignmentFileName = "process-assignment.json";
  private const int MaxAssignmentBytes = 1024 * 1024;

  private static readonly Regex IdentifierPattern =
    new("^[a-z][a-z0-9._-]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
  private static readonly Regex Sha256Pattern =
    new("^[0-9a-f]{64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

  private static readonly JsonSerializerOptions ExportJson = new()
  {
    PropertyNameCaseInsensitive = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    ReadCommentHandling = JsonCommentHandling.Disallow,
    AllowTrailingCommas = false,
  };

  private static string AdaptersPath(string home) => Path.Combine(home, "config", "instances", "adapters.json");

  public static string DirOf(string data) => Path.Combine(data, "instances");
  public static string PortsPath(string data) => Path.Combine(DirOf(data), "ports.json");
  public static string ManifestPath(string data) => Path.Combine(DirOf(data), "services.instances.json");

  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = true,
  };

  private static readonly JsonSerializerOptions JsonOut = new(Json) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

  /// <summary>The instance list as StackConfig merges it: the same shape as services.json's apps.</summary>
  internal sealed record InstanceManifest(string Node, IReadOnlyList<DaprApp> Apps)
  {
    public static InstanceManifest Load(string path)
    {
      var manifest = JsonSerializer.Deserialize<InstanceManifest>(File.ReadAllText(path), Json)
        ?? throw new FormatException($"{path}: empty instances manifest");
      if (string.IsNullOrWhiteSpace(manifest.Node))
        throw new FormatException($"{path}: no node");
      if (manifest.Apps is null)
        throw new FormatException($"{path}: no apps");
      return manifest;
    }
  }

  private sealed record Adapter(string Image, string Exe, string Protocol, string PortEnv);

  private sealed record Definition(string IntegrationId, string AppId, string DesiredState);

  private sealed record AssignmentExport(
    [property: JsonPropertyName("formatVersion")] int? FormatVersion,
    [property: JsonPropertyName("serverId")] string? ServerId,
    [property: JsonPropertyName("generation")] long? Generation,
    [property: JsonPropertyName("sha256")] string? Sha256,
    [property: JsonPropertyName("instances")] IReadOnlyList<AssignmentInstance>? Instances);

  private sealed record AssignmentInstance(
    [property: JsonPropertyName("integrationId")] string? IntegrationId,
    [property: JsonPropertyName("appId")] string? AppId,
    [property: JsonPropertyName("desiredState")] string? DesiredState);

  private sealed record Ports(int App, int DaprHttp, int DaprGrpc, int DaprInternal, int Metrics)
  {
    public IEnumerable<int> All => [App, DaprHttp, DaprGrpc, DaprInternal, Metrics];
  }

  public static async Task<int> ApplyAsync(
    StackConfig config, string? definitionsFile, bool restart, TextWriter output,
    string? assignmentFile = null)
  {
    var node = DeploymentNode(config);
    var adapters = LoadAdapters(config.Home);
    var exportPath = definitionsFile is null
      ? ResolveAssignmentExport(config, assignmentFile)
      : null;
    var useExport = exportPath is not null;
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    var token = useExport ? null : await TokenAsync(config, http);

    var definitions = await DefinitionsAsync(
      config, http, token, node, definitionsFile, exportPath);
    var running = definitions.Where(d => d.DesiredState == "running").ToArray();

    // An adapter with one local context (BACnet/IP and its fixed UDP port) runs once per machine.
    // Both app ids are named; nothing is started.
    var bacnet = running.Where(d => d.IntegrationId == Bacnet).Select(d => d.AppId).ToArray();
    if (bacnet.Length > 1)
      throw new InvalidOperationException(
        $"only one bacnet instance may run on {node} (the adapter holds one local BACnet/IP context " +
        $"and a fixed UDP port); refusing to apply {string.Join(", ", bacnet)}");

    // Every adapter must exist before a port is assigned or any file is written.
    foreach (var definition in running)
      AdapterOf(adapters, definition.IntegrationId);

    var ports = Allocate(config, running.Select(d => d.AppId).ToArray());

    // A deployment over several machines needs a Sentry token and a Consul configuration per
    // sidecar. Both are written before anything runs, so a refusal leaves the processes as they were.
    if (config.Role != Role.Standalone)
    {
      foreach (var definition in running)
      {
        await EnsureTokenAsync(config, http, token, definition.AppId, allowWeb: !useExport);
        WriteSidecarConfig(config, definition.AppId, ports[definition.AppId].DaprHttp);
      }
    }

    var apps = running.Select(definition =>
    {
      var adapter = AdapterOf(adapters, definition.IntegrationId);
      var block = ports[definition.AppId];
      return new DaprApp(
        definition.AppId,
        adapter.Exe,
        adapter.Protocol,
        Num(block.App),
        block.DaprHttp,
        block.DaprGrpc,
        block.DaprInternal,
        block.Metrics,
        Placement: false,
        Env: new Dictionary<string, string> { [adapter.PortEnv] = Num(block.App) },
        Roles: null);
    }).ToList();

    // The merged list must be valid for this role before it is written: an app id that shadows a
    // service of the installation would stop the host at its next start, with the file already in
    // place. ForRole names the clash.
    try
    {
      (config.Services with { Apps = [.. config.Services.Apps, .. apps] }).ForRole(config.Role, config.Env);
    }
    catch (FormatException ex)
    {
      throw new InvalidOperationException(
        $"an instance app id collides with a service of this installation: {ex.Message}", ex);
    }

    Directory.CreateDirectory(DirOf(config.Data));
    var path = ManifestPath(config.Data);
    var tmp = path + ".tmp";
    File.WriteAllText(tmp, JsonSerializer.Serialize(new InstanceManifest(node, apps), JsonOut) + "\n");
    File.Move(tmp, path, overwrite: true);

    output.WriteLine($"Applied integration instances on {node}:");
    if (apps.Count == 0) output.WriteLine("  (none)");
    foreach (var app in apps.OrderBy(a => a.AppId, StringComparer.Ordinal))
      output.WriteLine($"  {app.AppId} -> {app.Exe} (app port {app.AppPort})");

    if (restart) RestartHost(output);
    else output.WriteLine("Restart the TreeAlarm VMS service to apply the change.");
    return 0;
  }

  /// <summary>What a placement row calls this machine: a node is vms-&lt;name&gt;, everything else vms.</summary>
  public static string DeploymentNode(StackConfig config) =>
    config.Role == Role.Node ? "vms" + config.Env["TAVMS_NODE_SUFFIX"] : "vms";

  private static Dictionary<string, Adapter> LoadAdapters(string home)
  {
    var path = AdaptersPath(home);
    if (!File.Exists(path))
      throw new FileNotFoundException($"{path} is missing: it names the image, exe, protocol and port variable of every integration that may be applied");
    var adapters = JsonSerializer.Deserialize<Dictionary<string, Adapter>>(File.ReadAllText(path), Json)
      ?? throw new FormatException($"{path}: empty adapter registry");
    foreach (var (id, adapter) in adapters)
    {
      if (string.IsNullOrWhiteSpace(adapter.Image) || string.IsNullOrWhiteSpace(adapter.Exe)
        || string.IsNullOrWhiteSpace(adapter.Protocol) || string.IsNullOrWhiteSpace(adapter.PortEnv))
        throw new FormatException($"{path}: '{id}' must name image, exe, protocol and port_env");
    }
    return adapters;
  }

  private static Adapter AdapterOf(Dictionary<string, Adapter> adapters, string integrationId) =>
    adapters.TryGetValue(integrationId, out var adapter)
      ? adapter
      : throw new InvalidOperationException(
          $"integration '{integrationId}' has no adapter in {Path.Combine("config", "instances", "adapters.json")}: " +
          "add its image, exe, protocol and port_env before defining an instance of it");


  // A Node's local VmsCfg writes the protected verified process assignment export beneath the
  // instance's data directory. --assignment-file or TAVMS_NODE_ASSIGNMENT_FILE names it
  // explicitly; a rendered Node profile requires it, while a legacy Node keeps the old web path
  // until an export exists or a rendered profile is declared.
  private static string? ResolveAssignmentExport(StackConfig config, string? assignmentFile)
  {
    if (assignmentFile is not null)
    {
      if (config.Role != Role.Node)
        throw new InvalidOperationException(
          $"--assignment-file is only for a Node's verified assignment (this machine is {config.Role.Name()})");
      return assignmentFile;
    }
    if (config.Role != Role.Node) return null;

    var configured = config.Env.GetValueOrDefault("TAVMS_NODE_ASSIGNMENT_FILE");
    if (!string.IsNullOrWhiteSpace(configured)) return configured;
    var dataDirectory = config.Env.GetValueOrDefault("TAVMS_DATA_DIR");
    if (string.IsNullOrWhiteSpace(dataDirectory)) dataDirectory = config.Data;
    var candidate = Path.Combine(dataDirectory, AssignmentDirectory, AssignmentFileName);
    var profile = config.Env.GetValueOrDefault("TAVMS_INSTALLATION_PROFILE");
    if (!string.IsNullOrWhiteSpace(profile) || File.Exists(candidate)) return candidate;
    return null;
  }

  // Reads the protected local export strictly: regular owner-only file, exact schema with no
  // extra fields, the local deployment node name and valid definitions. Adapter images, paths,
  // commands and configuration never come from here.
  private static List<Definition> ReadAssignmentExport(string path, string node)
  {
    if (!File.Exists(path))
      throw new InvalidOperationException(
        $"no verified node assignment export at {path}: the Node's local VmsCfg writes it only after a verified configuration is applied (unprovisioned or corrupt nodes have none)");
    var info = new FileInfo(path);
    if (info.LinkTarget is not null)
      throw new InvalidOperationException($"node assignment export {path} is a symbolic link; refusing it");
    if ((info.Attributes & FileAttributes.Directory) != 0)
      throw new InvalidOperationException($"node assignment export {path} is not a regular file");
    if (info.Length <= 0 || info.Length > MaxAssignmentBytes)
      throw new InvalidOperationException(
        $"node assignment export {path} has an invalid size ({info.Length} bytes)");
    if (!OperatingSystem.IsWindows())
    {
      var mode = File.GetUnixFileMode(path);
      var expected = UnixFileMode.UserRead | UnixFileMode.UserWrite;
      if (mode != expected)
        throw new InvalidOperationException(
          $"node assignment export {path} must be owner-only (0600), found mode {Convert.ToString((int)mode, 8)}");
    }

    AssignmentExport? parsed;
    try
    {
      parsed = JsonSerializer.Deserialize<AssignmentExport>(File.ReadAllText(path), ExportJson);
    }
    catch (JsonException ex)
    {
      throw new InvalidOperationException(
        $"node assignment export {path} is invalid or carries unexpected fields: {ex.Message}", ex);
    }
    if (parsed is null)
      throw new InvalidOperationException($"node assignment export {path} is empty");
    if (parsed.FormatVersion is not 1)
      throw new InvalidOperationException(
        $"node assignment export {path} has unsupported format version {parsed.FormatVersion?.ToString() ?? "<missing>"}");
    if (parsed.Generation is not { } generation || generation < 0)
      throw new InvalidOperationException(
        $"node assignment export {path} has an invalid or missing generation");
    if (parsed.Sha256 is null || !Sha256Pattern.IsMatch(parsed.Sha256))
      throw new InvalidOperationException(
        $"node assignment export {path} has an invalid sha256");
    if (!string.Equals(parsed.ServerId, node, StringComparison.Ordinal))
      throw new InvalidOperationException(
        $"node assignment export {path} was written for '{parsed.ServerId}', but this machine is '{node}'");
    if (parsed.Instances is null)
      throw new InvalidOperationException($"node assignment export {path} has no instances list");

    var definitions = new List<Definition>();
    var appIds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var instance in parsed.Instances)
    {
      if (instance.IntegrationId is null || !IdentifierPattern.IsMatch(instance.IntegrationId))
        throw new InvalidOperationException(
          $"node assignment export {path} has a malformed integration id '{instance.IntegrationId}'");
      if (instance.AppId is null || !IdentifierPattern.IsMatch(instance.AppId))
        throw new InvalidOperationException(
          $"node assignment export {path} has a malformed app id '{instance.AppId}'");
      if (instance.DesiredState is not ("running" or "stopped"))
        throw new InvalidOperationException(
          $"node assignment export {path} has an invalid desired state '{instance.DesiredState}'");
      if (!appIds.Add(instance.AppId))
        throw new InvalidOperationException(
          $"node assignment export {path} lists app id '{instance.AppId}' twice");
      definitions.Add(new Definition(
        instance.IntegrationId, instance.AppId, instance.DesiredState));
    }
    return definitions;
  }


  private static async Task<List<Definition>> DefinitionsAsync(
    StackConfig config, HttpClient http, string? token, string node, string? file,
    string? assignmentPath)
  {
    if (file is not null)
    {
      using var document = JsonDocument.Parse(await File.ReadAllTextAsync(file));
      return ReadDefinitions(document.RootElement, node, integrationId: null);
    }
    if (assignmentPath is not null)
      return ReadAssignmentExport(assignmentPath, node);

    var web = WebUrl(config);
    using var integrations = await GetArrayAsync(http, $"{web}/api/integrations", token);
    var definitions = new List<Definition>();
    foreach (var integration in integrations.RootElement.EnumerateArray())
    {
      if (integration.TryGetProperty("builtin", out var builtin) && builtin.GetBoolean()) continue;
      var id = integration.GetProperty("id").GetString()
        ?? throw new InvalidOperationException("an integration in /api/integrations has no id");
      using var instances = await GetArrayAsync(http, $"{web}/api/integrations/{id}/instances", token);
      definitions.AddRange(ReadDefinitions(instances.RootElement, node, id));
    }
    return definitions;
  }

  // The same two fields the web writes: managed_by = defined and a placement naming this machine.
  // A builtin projection or an adapter that registered by itself is not a definition to apply.
  private static List<Definition> ReadDefinitions(JsonElement instances, string node, string? integrationId)
  {
    var result = new List<Definition>();
    foreach (var instance in instances.EnumerateArray())
    {
      var placement = instance.TryGetProperty("placementNode", out var p) ? p.GetString() : null;
      var managedBy = instance.TryGetProperty("managedBy", out var m) ? m.GetString() : null;
      if (managedBy != "defined" || placement != node) continue;
      var id = integrationId
        ?? (instance.TryGetProperty("integrationId", out var i) ? i.GetString() : null)
        ?? throw new InvalidOperationException($"instance '{instance.GetProperty("appId").GetString()}' names no integration");
      result.Add(new Definition(
        id,
        instance.GetProperty("appId").GetString() ?? throw new InvalidOperationException("an instance has no appId"),
        instance.TryGetProperty("desiredState", out var d) ? d.GetString() ?? "running" : "running"));
    }
    return result;
  }

  // One app id keeps the block it was first given; a new one takes the first free block. The file
  // is rewritten only after every block is assigned, so a failure leaves the old allocation.
  private static Dictionary<string, Ports> Allocate(StackConfig config, IReadOnlyList<string> appIds)
  {
    Directory.CreateDirectory(DirOf(config.Data));
    var path = PortsPath(config.Data);
    var registryDir = RegistryDir(config);
    var owner = config.Env.GetValueOrDefault("TAVMS_INSTALLATION_ID") is { Length: > 0 } id
      ? id
      : $"{config.Role.Name()}:{config.Data}";
    var reserved = InstancePorts.Reserve(registryDir, owner, DeploymentNode(config), path, appIds,
      PortsStart, PortsLimit, PortBlock);
    return reserved.ToDictionary(
      kv => kv.Key,
      kv => new Ports(kv.Value.App, kv.Value.DaprHttp, kv.Value.DaprGrpc, kv.Value.DaprInternal, kv.Value.Metrics),
      StringComparer.Ordinal);
  }

  private static string RegistryDir(StackConfig config)
  {
    if (config.Env.TryGetValue("TAVMS_REGISTRY_DIR", out var configured) && !string.IsNullOrWhiteSpace(configured))
      return configured;
    return OperatingSystem.IsWindows()
      ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TreeAlarm", "Registry")
      : "/var/lib/treealarm/registry";
  }

  // The Sentry token of an instance's sidecar: the core signs it, asked through this machine's web
  // (an administrator's token). Tokens do not expire, so one already written is reused.
  private static async Task EnsureTokenAsync(
    StackConfig config, HttpClient http, string? token, string appId, bool allowWeb)
  {
    var path = config.TokenPath(appId);
    if (File.Exists(path) && new FileInfo(path).Length > 0) return;
    if (!allowWeb)
      throw new InvalidOperationException(
        $"the verified node assignment export carries no credentials and a Node does not call the web: sidecar token {path} is missing");
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    using var response = await SendAsync(http, HttpMethod.Post, $"{WebUrl(config)}/api/deployment/app-token",
      token, JsonContent.Create(new { appId }));
    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var value = document.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null;
    if (string.IsNullOrWhiteSpace(value))
      throw new InvalidOperationException($"the web returned no Sentry token for '{appId}'");
    File.WriteAllText(path, value);
    DirectoryAcl.AllowServiceRead(path);
  }

  // As scripts/distributed.sh writes it: the sidecar registers itself with Consul, whose health
  // check is the sidecar's own HTTP API.
  private static void WriteSidecarConfig(StackConfig config, string appId, int daprHttpPort)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(config.SidecarConfigPath(appId))!);
    File.WriteAllText(config.SidecarConfigPath(appId), $"""
      apiVersion: dapr.io/v1alpha1
      kind: Configuration
      metadata:
        name: {appId}
      spec:
        nameResolution:
          component: "consul"
          configuration:
            client:
              address: "127.0.0.1:8500"
            selfRegister: true
            selfDeregister: true
            useCache: true
            checks:
              - name: "Dapr Health Status"
                checkID: "daprHealth:{appId}"
                interval: "5s"
                http: "http://127.0.0.1:{Num(daprHttpPort)}/v1.0/healthz"
      """.ReplaceLineEndings("\n") + "\n");
  }

  private static string WebUrl(StackConfig config) =>
    $"http://127.0.0.1:{config.Require("WEB_VMS_PORT")}";

  // An administrator's token for the web's admin API. Without Keycloak the admin actions are open
  // and there is no token to fetch.
  private static async Task<string?> TokenAsync(StackConfig config, HttpClient http)
  {
    var keycloak = config.Env.GetValueOrDefault("KEYCLOAK_URL");
    if (string.IsNullOrWhiteSpace(keycloak)) return null;

    var user = Environment.GetEnvironmentVariable("TAVMS_INSTANCES_USER")
      ?? Environment.GetEnvironmentVariable("TAVMS_JOIN_USER");
    var password = Environment.GetEnvironmentVariable("TAVMS_INSTANCES_PASSWORD")
      ?? Environment.GetEnvironmentVariable("TAVMS_JOIN_PASSWORD");
    if (string.IsNullOrEmpty(user))
    {
      if (Console.IsInputRedirected)
        throw new InvalidOperationException(
          "set TAVMS_INSTANCES_USER and TAVMS_INSTANCES_PASSWORD to an administrator's user name and password");
      Console.Write("Administrator: ");
      user = Console.ReadLine() ?? throw new InvalidOperationException("no user name entered");
      Console.Write("Password: ");
      password = ReadPassword();
    }

    using var response = await http.PostAsync(
      $"{keycloak.TrimEnd('/')}/realms/{config.Require("KEYCLOAK_REALM_NAME")}/protocol/openid-connect/token",
      new FormUrlEncodedContent(new Dictionary<string, string>
      {
        ["grant_type"] = "password",
        ["client_id"] = config.Require("KEYCLOAK_CLIENT_ID"),
        ["username"] = user!,
        ["password"] = password ?? "",
      }));
    if (!response.IsSuccessStatusCode)
      throw new InvalidOperationException(
        $"Keycloak at {keycloak} did not issue a token ({(int)response.StatusCode}): check the administrator's user name and password");
    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    return document.RootElement.TryGetProperty("access_token", out var token) && !string.IsNullOrEmpty(token.GetString())
      ? token.GetString()
      : throw new InvalidOperationException("Keycloak answered without an access token");
  }

  private static string ReadPassword()
  {
    var text = new System.Text.StringBuilder();
    while (true)
    {
      var key = Console.ReadKey(intercept: true);
      if (key.Key == ConsoleKey.Enter)
      {
        Console.WriteLine();
        return text.ToString();
      }
      if (key.Key == ConsoleKey.Backspace && text.Length > 0) text.Length--;
      else if (key.KeyChar != '\0') text.Append(key.KeyChar);
    }
  }

  private static async Task<JsonDocument> GetArrayAsync(HttpClient http, string url, string? token)
  {
    using var response = await SendAsync(http, HttpMethod.Get, url, token, null);
    var text = await response.Content.ReadAsStringAsync();
    if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException($"{url} answered with no body");
    return JsonDocument.Parse(text);
  }

  private static async Task<HttpResponseMessage> SendAsync(
    HttpClient http, HttpMethod method, string url, string? token, HttpContent? content)
  {
    using var request = new HttpRequestMessage(method, url) { Content = content };
    if (token is not null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
    var response = await http.SendAsync(request);
    if (!response.IsSuccessStatusCode)
    {
      var status = (int)response.StatusCode;
      var body = await response.Content.ReadAsStringAsync();
      var reason = body.Length > 0 ? body : response.ReasonPhrase;
      response.Dispose();
      throw new InvalidOperationException($"{method} {url}: HTTP {status}: {reason}");
    }
    return response;
  }

  // v1: the whole stack, through the service manager. Adding and removing processes in a running
  // Supervisor would touch its locking and failure handling; the restart is recorded in README.md.
  private static void RestartHost(TextWriter output)
  {
    if (!OperatingSystem.IsWindows())
    {
      output.WriteLine("Not on Windows: wrote the instance list; restart the host to apply it.");
      return;
    }
    if (!ServiceRunning())
    {
      output.WriteLine("TaVmsHost is not running: the next start reads the instance list.");
      return;
    }
    output.WriteLine("Restarting the TreeAlarm VMS service to apply the change...");
    var (stopCode, stopText) = Run("sc.exe", "stop TaVmsHost");
    if (stopCode != 0)
      throw new InvalidOperationException(
        $"the instance list was written, but the TreeAlarm VMS service could not be stopped " +
        $"({stopCode}: {stopText.Trim()}); run this from an elevated console, or start the service by hand");
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
    while (!ServiceStopped() && DateTime.UtcNow < deadline) Thread.Sleep(500);
    if (!ServiceStopped())
      throw new InvalidOperationException(
        $"the TreeAlarm VMS service did not stop within 60 s ({stopText.Trim()}); start it by hand to apply the change");
    var (startCode, startText) = Run("sc.exe", "start TaVmsHost");
    if (startCode != 0)
      throw new InvalidOperationException(
        $"the instance list was written, but the service did not start ({startCode}: {startText.Trim()}); " +
        "start the TreeAlarm VMS service to apply it");
  }

  private static bool ServiceRunning() => ServiceState("RUNNING");

  private static bool ServiceStopped() => ServiceState("STOPPED");

  private static bool ServiceState(string state)
  {
    var (code, text) = Run("sc.exe", "query TaVmsHost");
    return code == 0 && text.Contains(" " + state, StringComparison.Ordinal);
  }

  private static (int Code, string Text) Run(string file, string arguments)
  {
    try
    {
      using var process = Process.Start(new ProcessStartInfo(file, arguments)
      {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
      }) ?? throw new InvalidOperationException($"cannot start {file}");
      var text = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
      process.WaitForExit();
      return (process.ExitCode, text);
    }
    catch (Exception ex)
    {
      throw new InvalidOperationException($"could not run '{file} {arguments}': {ex.Message}", ex);
    }
  }

  private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);
}
