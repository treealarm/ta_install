using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace TaVmsHost;

// Administrator-defined integration instances placed on this machine (ta_vms, Integration
// instances plan, stage 3). The definition and its placement live in VmsCfg and are read through
// the local web; this command makes the supervisor's process list match them.
//
//   TaVmsHost instances apply [--no-restart] [--definitions-file <file>]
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

  private sealed record Ports(int App, int DaprHttp, int DaprGrpc, int DaprInternal, int Metrics)
  {
    public IEnumerable<int> All => [App, DaprHttp, DaprGrpc, DaprInternal, Metrics];
  }

  public static async Task<int> ApplyAsync(
    StackConfig config, string? definitionsFile, bool restart, TextWriter output)
  {
    var node = DeploymentNode(config);
    var adapters = LoadAdapters(config.Home);
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    var token = await TokenAsync(config, http);

    var definitions = await DefinitionsAsync(config, http, token, node, definitionsFile);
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

    var ports = Allocate(config.Data, running.Select(d => d.AppId).ToArray());

    // A deployment over several machines needs a Sentry token and a Consul configuration per
    // sidecar. Both are written before anything runs, so a refusal leaves the processes as they were.
    if (config.Role != Role.Standalone)
    {
      foreach (var definition in running)
      {
        await EnsureTokenAsync(config, http, token, definition.AppId);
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


  private static async Task<List<Definition>> DefinitionsAsync(
    StackConfig config, HttpClient http, string? token, string node, string? file)
  {
    if (file is not null)
    {
      using var document = JsonDocument.Parse(await File.ReadAllTextAsync(file));
      return ReadDefinitions(document.RootElement, node, integrationId: null);
    }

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
  private static Dictionary<string, Ports> Allocate(string data, IReadOnlyList<string> appIds)
  {
    Directory.CreateDirectory(DirOf(data));
    var path = PortsPath(data);
    var ports = File.Exists(path)
      ? JsonSerializer.Deserialize<Dictionary<string, Ports>>(File.ReadAllText(path), Json)
        ?? throw new FormatException($"{path}: empty port allocation")
      : new Dictionary<string, Ports>(StringComparer.Ordinal);

    var used = ports.Values.SelectMany(p => p.All).ToHashSet();
    var next = PortsStart;
    foreach (var app in appIds.Order(StringComparer.Ordinal))
    {
      if (ports.ContainsKey(app)) continue;
      while (Enumerable.Range(next, PortBlock).Any(used.Contains))
      {
        next += PortBlock;
        if (next + PortBlock > PortsLimit)
          throw new InvalidOperationException(
            $"no free port block of {PortBlock} below {PortsLimit}: remove old entries from {path}");
      }
      var block = new Ports(next, next + 1, next + 2, next + 3, next + 4);
      ports[app] = block;
      foreach (var port in block.All) used.Add(port);
      next += PortBlock;
    }

    var tmp = path + ".tmp";
    File.WriteAllText(tmp, JsonSerializer.Serialize(ports, JsonOut) + "\n");
    File.Move(tmp, path, overwrite: true);
    return ports;
  }

  // The Sentry token of an instance's sidecar: the core signs it, asked through this machine's web
  // (an administrator's token). Tokens do not expire, so one already written is reused.
  private static async Task EnsureTokenAsync(StackConfig config, HttpClient http, string? token, string appId)
  {
    var path = config.TokenPath(appId);
    if (File.Exists(path) && new FileInfo(path).Length > 0) return;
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
