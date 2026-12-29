using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TaVms.Install;

/// <summary>
/// Reconciles a restored Keycloak's administrator credentials with the target installation's
/// fresh secrets. Keycloak's bootstrap does not change an existing administrator, so a restore
/// runs a short-lived Keycloak bound to loopback only, creates a temporary bootstrap
/// administrator (deleted again before the process stops) and uses Keycloak's own Admin REST API
/// to reset the master-realm administrator and the application realm's initial administrator to
/// the target secrets. Users, roles, clients and realm keys of the application realm are kept;
/// the source's administrator passwords stop working.
/// </summary>
public static class KeycloakAdminReconciler
{
  public const string KeycloakBinVariable = "TAVMS_KEYCLOAK_BIN";
  /// <summary>Environment variable carrying the temporary bootstrap administrator's password to
  /// the Keycloak CLI, so the secret is never passed on a command line.</summary>
  public const string BootstrapPasswordVariable = "TAVMS_KEYCLOAK_BOOTSTRAP_PASSWORD";
  /// <summary>The application realm's initial administrator username rendered from the realm
  /// template; its password is the Site's KEYCLOAK_REALM_ADMIN_PASSWORD secret.</summary>
  public const string RealmAdminUsername = "admin";
  private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(120);

  public sealed record Request(
    string KeycloakBin,
    string Host,
    int PostgresPort,
    string Database,
    string Role,
    string Password,
    string Realm,
    string ClientId,
    string MasterAdminUsername,
    string MasterAdminPassword,
    string RealmAdminPassword,
    string? KeycloakEnvFile,
    Func<string, string?> Environment);

  /// <summary>Test seam: schema-only tests replace the real Keycloak process and REST calls;
  /// production leaves it null.</summary>
  internal static Action<Request>? ReconcileOverride;

  public static void Reconcile(Request request, CancellationToken ct) =>
    ReconcileAsync(request, ct).GetAwaiter().GetResult();

  private static async Task ReconcileAsync(Request request, CancellationToken ct)
  {
    ArgumentNullException.ThrowIfNull(request);
    if (ReconcileOverride is { } hook)
    {
      hook(request);
      return;
    }
    if (string.IsNullOrWhiteSpace(request.KeycloakBin))
      throw new ManifestException(
        $"restore needs Keycloak's CLI in {KeycloakBinVariable} to reconcile the restored administrative access");
    if (string.IsNullOrWhiteSpace(request.Realm))
      throw new ManifestException("Site manifest has no Keycloak realm name");
    if (string.IsNullOrWhiteSpace(request.MasterAdminUsername))
      throw new ManifestException("Site manifest has no Keycloak administrator username");
    if (string.IsNullOrWhiteSpace(request.MasterAdminPassword) ||
        string.IsNullOrWhiteSpace(request.RealmAdminPassword))
      throw new ManifestException("Site manifest has no Keycloak administrator password secrets");

    var port = FreeLoopbackPort();
    var tempUser = "restore-admin-" + Guid.NewGuid().ToString("N")[..12];
    var tempPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
    var workDir = Directory.CreateTempSubdirectory("tavms-kc-reconcile").FullName;
    var output = new BoundedOutput();
    HttpProcess? server = null;
    HttpClient? http = null;
    var secrets = new[] { tempPassword, request.MasterAdminPassword, request.RealmAdminPassword };
    try
    {
      // Keycloak's server bootstrap does not add another administrator while the restored master
      // realm already has one; its offline bootstrap-admin command does, so add the temporary
      // administrator to the database first and then start the isolated server without it.
      RunBootstrapAdmin(request, tempUser, tempPassword, output, ct);
      server = StartKeycloak(request, port, workDir, output);
      http = new HttpClient
      {
        BaseAddress = new Uri($"http://127.0.0.1:{port}"),
        Timeout = TimeSpan.FromSeconds(30),
      };
      WaitUntilReady(server.Process, http, output, ct, secrets);

      var tempToken = await GetTokenAsync(http, "master", "admin-cli", tempUser, tempPassword, ct)
        ?? throw new ManifestException(
          "the temporary Keycloak administrator could not log in against the restored database");
      var tempId = await FindUserIdAsync(http, tempToken, "master", tempUser, ct);
      Exception? failure = null;
      try
      {
        await ResetPasswordAsync(http, tempToken, "master", request.MasterAdminUsername,
          request.MasterAdminPassword, ct);
        if (await GetTokenAsync(http, "master", "admin-cli", request.MasterAdminUsername,
              request.MasterAdminPassword, ct) is null)
          throw new ManifestException(
            "the target Keycloak administrator cannot log in after password reconciliation");

        await ResetPasswordAsync(http, tempToken, request.Realm, RealmAdminUsername,
          request.RealmAdminPassword, ct);
        if (string.IsNullOrWhiteSpace(request.ClientId))
          throw new ManifestException("Site manifest has no Keycloak client id");
        if (await GetTokenAsync(http, request.Realm, request.ClientId, RealmAdminUsername,
              request.RealmAdminPassword, ct) is null)
          throw new ManifestException(
            $"the restored application realm administrator cannot log in to realm '{request.Realm}' after password reconciliation");
      }
      catch (Exception ex)
      {
        failure = ex;
        throw;
      }
      finally
      {
        // The temporary administrator must never survive a successful or a failed reconciliation:
        // the restored database is not declared verified while it could still grant master access.
        // Its removal is not tied to cancellation, so it is attempted even when the caller cancels.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
          await DeleteUserAsync(http, tempToken, "master", tempId, cleanup.Token);
        }
        catch (Exception ex)
        {
          var message =
            $"could not remove the temporary Keycloak administrator from the restored master realm: {Sanitize(ex.Message, [tempPassword])}";
          if (failure is not null)
            throw new ManifestException($"{failure.Message}; {message}", failure);
          throw new ManifestException(message);
        }
      }
    }
    finally
    {
      http?.Dispose();
      if (server is not null)
      {
        server.Stop();
        server.Dispose();
      }
      try { Directory.Delete(workDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
  }

  private static int FreeLoopbackPort()
  {
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
    finally { listener.Stop(); }
  }

  private static void RunBootstrapAdmin(
    Request request, string tempUser, string tempPassword, BoundedOutput output, CancellationToken ct)
  {
    var psi = new ProcessStartInfo
    {
      FileName = request.KeycloakBin,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    ApplyKeycloakEnvironment(psi, request);
    psi.Environment[BootstrapPasswordVariable] = tempPassword;
    foreach (var arg in new[]
             {
               "bootstrap-admin", "user", "--no-prompt", "--username", tempUser,
               "--password:env", BootstrapPasswordVariable,
             })
      psi.ArgumentList.Add(arg);
    using var process = Process.Start(psi)
      ?? throw new ManifestException($"could not start the Keycloak CLI '{request.KeycloakBin}'");
    var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
    var stderrTask = process.StandardError.ReadToEndAsync(ct);
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeout.CancelAfter(ReadyTimeout);
    try
    {
      process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
    }
    catch (OperationCanceledException)
    {
      try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { }
      if (ct.IsCancellationRequested) throw;
      throw new ManifestException(
        $"Keycloak bootstrap-admin did not finish within {ReadyTimeout.TotalSeconds:0}s: {Sanitize(output.Tail(), [tempPassword])}");
    }
    var text = (stdoutTask.GetAwaiter().GetResult() + "\n" + stderrTask.GetAwaiter().GetResult()).Trim();
    output.Add(text);
    if (process.ExitCode != 0)
      throw new ManifestException(
        $"Keycloak bootstrap-admin failed with exit code {process.ExitCode}: {Sanitize(text, [tempPassword])}");
  }

  private static void ApplyKeycloakEnvironment(ProcessStartInfo psi, Request request)
  {
    foreach (var (key, value) in ReadEnvFile(request.KeycloakEnvFile))
      psi.Environment[key] = value;
    psi.Environment.Remove("KC_BOOTSTRAP_ADMIN_USERNAME");
    psi.Environment.Remove("KC_BOOTSTRAP_ADMIN_PASSWORD");
    psi.Environment["KC_DB"] = "postgres";
    psi.Environment["KC_DB_URL"] = $"jdbc:postgresql://{request.Host}:{request.PostgresPort}/{request.Database}";
    psi.Environment["KC_DB_USERNAME"] = request.Role;
    psi.Environment["KC_DB_PASSWORD"] = request.Password;
  }

  private static HttpProcess StartKeycloak(
    Request request, int port, string workDir, BoundedOutput output)
  {
    var psi = new ProcessStartInfo
    {
      FileName = request.KeycloakBin,
      WorkingDirectory = workDir,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    psi.ArgumentList.Add("start-dev");
    ApplyKeycloakEnvironment(psi, request);
    psi.Environment["KC_HTTP_ENABLED"] = "true";
    psi.Environment["KC_HTTP_HOST"] = "127.0.0.1";
    psi.Environment["KC_HTTP_PORT"] = port.ToString();
    psi.Environment["KC_HOSTNAME_STRICT"] = "false";
    psi.Environment["KC_CACHE"] = "local";
    var process = Process.Start(psi)
      ?? throw new ManifestException($"could not start the Keycloak CLI '{request.KeycloakBin}'");
    process.OutputDataReceived += (_, e) => output.Add(e.Data);
    process.ErrorDataReceived += (_, e) => output.Add(e.Data);
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    return new HttpProcess(process);
  }

  private static void WaitUntilReady(
    Process process, HttpClient http, BoundedOutput output, CancellationToken ct, string[] secrets)
  {
    var deadline = DateTime.UtcNow + ReadyTimeout;
    while (DateTime.UtcNow < deadline)
    {
      ct.ThrowIfCancellationRequested();
      if (process.HasExited)
        throw new ManifestException(
          $"the isolated Keycloak exited with code {process.ExitCode} before it was ready: {Sanitize(output.Tail(), secrets)}");
      try
      {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(TimeSpan.FromSeconds(3));
        using var response = http.GetAsync("/realms/master/.well-known/openid-configuration", attempt.Token)
          .GetAwaiter().GetResult();
        if (response.IsSuccessStatusCode) return;
      }
      catch (OperationCanceledException) when (!ct.IsCancellationRequested)
      {
      }
      catch (HttpRequestException)
      {
      }
      Thread.Sleep(TimeSpan.FromSeconds(1));
    }
    throw new ManifestException(
      $"the isolated Keycloak did not become ready within {ReadyTimeout.TotalSeconds:0}s: {Sanitize(output.Tail(), secrets)}");
  }

  private static async Task<string?> GetTokenAsync(
    HttpClient http, string realm, string clientId, string username, string password, CancellationToken ct)
  {
    using var content = new FormUrlEncodedContent(new Dictionary<string, string>
    {
      ["grant_type"] = "password",
      ["client_id"] = clientId,
      ["username"] = username,
      ["password"] = password,
    });
    using var response = await http.PostAsync(
      $"/realms/{Uri.EscapeDataString(realm)}/protocol/openid-connect/token", content, ct);
    if (!response.IsSuccessStatusCode) return null;
    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    return document.RootElement.TryGetProperty("access_token", out var token)
      ? token.GetString()
      : null;
  }

  private static async Task<string> FindUserIdAsync(
    HttpClient http, string token, string realm, string username, CancellationToken ct)
  {
    using var request = new HttpRequestMessage(HttpMethod.Get,
      $"/admin/realms/{Uri.EscapeDataString(realm)}/users?username={Uri.EscapeDataString(username)}&exact=true");
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    using var response = await http.SendAsync(request, ct);
    var body = await response.Content.ReadAsStringAsync(ct);
    if (!response.IsSuccessStatusCode)
      throw new ManifestException(
        $"Keycloak admin API could not read user '{username}' of realm '{realm}': HTTP {(int)response.StatusCode}");
    using var document = JsonDocument.Parse(body);
    if (document.RootElement.ValueKind == JsonValueKind.Array)
    {
      foreach (var user in document.RootElement.EnumerateArray())
      {
        var name = user.TryGetProperty("username", out var u) ? u.GetString() : null;
        if (string.Equals(name, username, StringComparison.OrdinalIgnoreCase))
          return user.GetProperty("id").GetString()
            ?? throw new ManifestException($"Keycloak user '{username}' of realm '{realm}' has no id");
      }
    }
    throw new ManifestException($"user '{username}' is missing from Keycloak realm '{realm}'");
  }

  private static async Task ResetPasswordAsync(
    HttpClient http, string token, string realm, string username, string password, CancellationToken ct)
  {
    var userId = await FindUserIdAsync(http, token, realm, username, ct);
    using var request = new HttpRequestMessage(HttpMethod.Put,
      $"/admin/realms/{Uri.EscapeDataString(realm)}/users/{Uri.EscapeDataString(userId)}/reset-password");
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    request.Content = JsonContent.Create(new { type = "password", value = password, temporary = false });
    using var response = await http.SendAsync(request, ct);
    if (!response.IsSuccessStatusCode)
      throw new ManifestException(
        $"Keycloak admin API could not reset the password of '{username}' in realm '{realm}': HTTP {(int)response.StatusCode}");
  }

  private static async Task DeleteUserAsync(
    HttpClient http, string token, string realm, string userId, CancellationToken ct)
  {
    using var request = new HttpRequestMessage(HttpMethod.Delete,
      $"/admin/realms/{Uri.EscapeDataString(realm)}/users/{Uri.EscapeDataString(userId)}");
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    using var response = await http.SendAsync(request, ct);
    if (!response.IsSuccessStatusCode)
      throw new ManifestException($"Keycloak admin API returned HTTP {(int)response.StatusCode}");
  }

  private static Dictionary<string, string> ReadEnvFile(string? path)
  {
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return result;
    foreach (var raw in File.ReadAllLines(path))
    {
      var line = raw.Trim();
      if (line.Length == 0 || line.StartsWith('#')) continue;
      var split = line.IndexOf('=');
      if (split <= 0) continue;
      var key = line[..split].Trim();
      var value = line[(split + 1)..].Trim();
      if (value.Length >= 2 &&
          ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        value = value[1..^1];
      result[key] = value;
    }
    return result;
  }

  private static string Sanitize(string text, string[] secrets)
  {
    var sanitized = text;
    foreach (var secret in secrets)
    {
      if (!string.IsNullOrEmpty(secret)) sanitized = sanitized.Replace(secret, "***");
    }
    // Keep the diagnostic short: the last few Keycloak startup lines are enough.
    var lines = sanitized.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (lines.Length > 8) lines = lines[^8..];
    var joined = string.Join(" | ", lines);
    return joined.Length > 2000 ? joined[^2000..] : joined;
  }

  private sealed class BoundedOutput
  {
    private const int MaxLines = 40;
    private readonly Queue<string> _lines = new();
    private readonly object _gate = new();

    public void Add(string? line)
    {
      if (string.IsNullOrWhiteSpace(line)) return;
      lock (_gate)
      {
        _lines.Enqueue(line);
        while (_lines.Count > MaxLines) _lines.Dequeue();
      }
    }

    public string Tail()
    {
      lock (_gate) return string.Join('\n', _lines);
    }
  }

  private sealed class HttpProcess(Process process) : IDisposable
  {
    public Process Process { get; } = process;

    public void Stop()
    {
      try
      {
        if (!Process.HasExited)
        {
          Process.Kill(entireProcessTree: true);
          Process.WaitForExit(10_000);
        }
      }
      catch (InvalidOperationException) { }
      catch (System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
      Process.Dispose();
    }
  }
}
