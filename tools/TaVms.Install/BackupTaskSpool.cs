using System.Text.Json;

namespace TaVms.Install;

public sealed record BackupTaskResult(bool Ok, string BundlePath, string Error);

/// <summary>
/// Request/result files between the local backup task's dispatcher (started by VmsSingleton as
/// the slot user) and the dedicated task unit (running as the backup user). The dispatcher writes
/// one <c>req-&lt;id&gt;.json</c>, the task unit processes it and writes <c>result-&lt;id&gt;.json</c>;
/// neither side ever passes secrets, only the operation, root, installation, target and period.
/// </summary>
public static class BackupTaskSpool
{
  public const string RequestPrefix = "req-";
  public const string ResultPrefix = "result-";
  private const string CommandBackup = "backup";
  private const string CommandVerifyTarget = "verify-target";

  private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
  private static readonly TimeSpan StaleResultAge = TimeSpan.FromHours(24);
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = false,
  };

  private sealed class Request
  {
    public string Id { get; set; } = "";
    public string Command { get; set; } = "";
    public string Root { get; set; } = "";
    public string InstallationId { get; set; } = "";
    public string Target { get; set; } = "";
    public string PeriodKey { get; set; } = "";
    public string AttemptId { get; set; } = "";
    public ulong BarrierVersion { get; set; }
    /// <summary>site (default) or node: which backup task and consistency proof the request uses.</summary>
    public string Role { get; set; } = "site";
  }

  /// <summary>
  /// Runs in the slot user's process: turns one task command line into a request file and waits
  /// for the task unit to publish its result. The parent process bounds the wait and kills the
  /// dispatcher on timeout, so this loop has no own deadline.
  /// </summary>
  public static BackupTaskResult Dispatch(string spoolDirectory, IReadOnlyList<string> arguments)
  {
    if (arguments.Count == 0)
      return new BackupTaskResult(false, "", "usage: ta-install dispatch --spool <dir> -- backup|verify-target --root <dir> --installation <id> --target <dir> [--period <key> --attempt <id> --barrier-version <n>]");
    var command = arguments[0];
    if (command is not (CommandBackup or CommandVerifyTarget))
      return new BackupTaskResult(false, "", $"unsupported backup task command '{command}'");
    var options = ParseOptions(arguments.Skip(1).ToList());
    if (options.Error is { } parseError)
      return new BackupTaskResult(false, "", parseError);
    if (Required(options.Values, "root") is not { } root)
      return Failure("--root is required");
    if (Required(options.Values, "installation") is not { } installation)
      return Failure("--installation is required");
    if (Required(options.Values, "target") is not { } target)
      return Failure("--target is required");
    var role = options.Values.GetValueOrDefault("role") ?? "site";
    if (role is not ("site" or "node"))
      return Failure("--role must be site or node");
    var period = "";
    var attempt = "";
    ulong barrierVersion = 0;
    if (command == CommandBackup)
    {
      if (Required(options.Values, "period") is not { } requiredPeriod)
        return Failure("--period is required");
      period = requiredPeriod;
      if (Required(options.Values, "attempt") is not { } requiredAttempt)
        return Failure("--attempt is required");
      if (!Guid.TryParse(requiredAttempt, out var parsedAttempt) || parsedAttempt == Guid.Empty)
        return Failure("--attempt must be a non-empty UUID");
      attempt = parsedAttempt.ToString();
      if (role == "node")
      {
        if (options.Values.ContainsKey("barrier-version"))
          return Failure("--barrier-version is only valid for a Site backup; a Node proves consistency with its owners' marks");
      }
      else
      {
        if (Required(options.Values, "barrier-version") is not { } requiredVersion)
          return Failure("--barrier-version is required");
        if (!ulong.TryParse(requiredVersion, System.Globalization.NumberStyles.None,
              System.Globalization.CultureInfo.InvariantCulture, out barrierVersion) || barrierVersion == 0)
          return Failure("--barrier-version must be a positive integer");
      }
    }
    else if (options.Values.ContainsKey("attempt") || options.Values.ContainsKey("barrier-version"))
    {
      return Failure("--attempt and --barrier-version are only valid for backup");
    }

    var fullSpool = Path.GetFullPath(spoolDirectory);
    if (!Directory.Exists(fullSpool))
      return Failure($"backup task spool directory '{fullSpool}' is missing");
    var id = Guid.NewGuid().ToString("N");
    var requestPath = Path.Combine(fullSpool, RequestPathName(id));
    var temporaryPath = Path.Combine(fullSpool, $".{RequestPathName(id)}.{Environment.ProcessId}.tmp");
    try
    {
      File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new Request
      {
        Id = id,
        Command = command,
        Root = Path.GetFullPath(root),
        InstallationId = installation,
        Target = target,
        PeriodKey = period,
        AttemptId = attempt,
        BarrierVersion = barrierVersion,
        Role = role,
      }, Json));
      SetMode(temporaryPath, ownerReadWrite: true, groupRead: true);
      File.Move(temporaryPath, requestPath, overwrite: false);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      TryDelete(temporaryPath);
      return Failure($"could not submit the backup task request: {ex.Message}");
    }

    var resultPath = Path.Combine(fullSpool, ResultPathName(id));
    while (true)
    {
      if (File.Exists(resultPath))
      {
        try
        {
          var text = File.ReadAllText(resultPath);
          var result = JsonSerializer.Deserialize<BackupTaskResult>(text, Json);
          TryDelete(resultPath);
          if (result is not null) return result;
          return Failure("backup task result is empty");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
          return Failure($"could not read the backup task result: {ex.Message}");
        }
      }
      Thread.Sleep(PollInterval);
    }
  }

  /// <summary>
  /// Runs in the dedicated backup task unit: processes every pending request in the spool as
  /// the task user and publishes one result file per request. Never throws for a request-level
  /// failure; the error is returned to the caller in the result file.
  /// </summary>
  public static int RunPendingRequests(
    string root, string installationId, string spoolDirectory, Func<string, string?>? environment = null)
  {
    var env = environment ?? Environment.GetEnvironmentVariable;
    var fullSpool = Path.GetFullPath(spoolDirectory);
    if (!Directory.Exists(fullSpool))
      throw new ManifestException($"backup task spool directory '{fullSpool}' is missing");
    CleanupStaleResults(fullSpool);
    var handled = new HashSet<string>(StringComparer.Ordinal);
    var processed = 0;
    while (true)
    {
      var pending = Directory.EnumerateFiles(fullSpool, $"{RequestPrefix}*.json")
        .Where(path => !handled.Contains(Path.GetFileName(path)))
        .OrderBy(path => path, StringComparer.Ordinal)
        .ToList();
      if (pending.Count == 0) break;
      foreach (var path in pending)
      {
        handled.Add(Path.GetFileName(path));
        Process(fullSpool, path, root, installationId, env);
        processed++;
      }
    }
    return processed;
  }

  private static void Process(
    string spool, string requestPath, string root, string installationId, Func<string, string?> env)
  {
    var fileName = Path.GetFileName(requestPath);
    var id = fileName[RequestPrefix.Length..^".json".Length];
    var result = new BackupTaskResult(false, "", "invalid backup task request");
    try
    {
      if (!IsValidId(id))
        throw new InvalidDataException("request id is invalid");
      Request request;
      try
      {
        request = JsonSerializer.Deserialize<Request>(File.ReadAllText(requestPath), Json)
          ?? throw new InvalidDataException("request is empty");
      }
      catch (JsonException ex)
      {
        throw new InvalidDataException($"backup task request is not valid JSON: {ex.Message}", ex);
      }
      if (!string.Equals(request.Id, id, StringComparison.Ordinal))
        throw new InvalidDataException("request id does not match its file name");
      if (!SamePath(request.Root, Path.GetFullPath(root)) ||
          !string.Equals(request.InstallationId, installationId, StringComparison.Ordinal))
        throw new InvalidDataException("request is for another installation");
      var role = string.IsNullOrEmpty(request.Role) ? "site" : request.Role;
      if (role is not ("site" or "node"))
        throw new InvalidDataException($"backup task request has an unsupported role '{role}'");
      if (request.Command == CommandBackup)
      {
        if (!Guid.TryParse(request.AttemptId, out var attemptId) || attemptId == Guid.Empty)
          throw new InvalidDataException("backup task request has no valid attempt id");
        if (role == "node")
        {
          var outcome = NodeBackupTask.Backup(root, installationId, request.Target, request.PeriodKey, env);
          result = new BackupTaskResult(outcome.Ok, outcome.BundlePath, outcome.Error);
        }
        else
        {
          if (request.BarrierVersion == 0)
            throw new InvalidDataException("backup task request has no barrier version");
          var outcome = SiteBackupTask.Backup(root, installationId, request.Target, request.PeriodKey, env,
            new BackupBarrierProof(attemptId.ToString(), request.BarrierVersion));
          result = new BackupTaskResult(outcome.Ok, outcome.BundlePath, outcome.Error);
        }
      }
      else if (request.Command == CommandVerifyTarget)
      {
        if (role == "node")
        {
          var outcome = NodeBackupTask.VerifyTarget(root, installationId, request.Target, env);
          result = new BackupTaskResult(outcome.Ok, "", outcome.Error);
        }
        else
        {
          var outcome = SiteBackupTask.VerifyTarget(root, installationId, request.Target, env);
          result = new BackupTaskResult(outcome.Ok, "", outcome.Error);
        }
      }
      else
      {
        throw new InvalidDataException($"unsupported backup task command '{request.Command}'");
      }
    }
    catch (Exception ex)
    {
      result = new BackupTaskResult(false, "", ex.Message);
    }
    if (!IsValidId(id))
    {
      TryDelete(requestPath);
      return;
    }
    var resultPath = Path.Combine(spool, ResultPathName(id));
    var temporaryPath = Path.Combine(spool, $".{ResultPathName(id)}.{Environment.ProcessId}.tmp");
    try
    {
      File.WriteAllText(temporaryPath, JsonSerializer.Serialize(result, Json));
      SetMode(temporaryPath, ownerReadWrite: true, groupRead: true);
      File.Move(temporaryPath, resultPath, overwrite: true);
    }
    finally
    {
      TryDelete(temporaryPath);
      TryDelete(requestPath);
    }
  }

  private static void CleanupStaleResults(string spool)
  {
    var cutoff = DateTime.UtcNow - StaleResultAge;
    foreach (var path in Directory.EnumerateFiles(spool, $"{ResultPrefix}*.json"))
    {
      try
      {
        if (File.GetLastWriteTimeUtc(path) < cutoff) File.Delete(path);
      }
      catch (IOException) { }
      catch (UnauthorizedAccessException) { }
    }
  }

  private static bool IsValidId(string id) =>
    id.Length == 32 && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

  private static string RequestPathName(string id) => $"{RequestPrefix}{id}.json";
  private static string ResultPathName(string id) => $"{ResultPrefix}{id}.json";

  private static bool SamePath(string left, string right) =>
    string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

  private static void SetMode(string path, bool ownerReadWrite, bool groupRead)
  {
    if (OperatingSystem.IsWindows()) return;
    var mode = UnixFileMode.None;
    if (ownerReadWrite) mode |= UnixFileMode.UserRead | UnixFileMode.UserWrite;
    if (groupRead) mode |= UnixFileMode.GroupRead;
    File.SetUnixFileMode(path, mode);
  }

  private static void TryDelete(string path)
  {
    try { File.Delete(path); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
  }

  private static BackupTaskResult Failure(string error) => new(false, "", error);

  private static string? Required(Dictionary<string, string> options, string key) =>
    options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

  private sealed record ParsedOptions(Dictionary<string, string> Values, string? Error);

  private static ParsedOptions ParseOptions(IReadOnlyList<string> arguments)
  {
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 0; i < arguments.Count; i++)
    {
      var arg = arguments[i];
      if (!arg.StartsWith("--", StringComparison.Ordinal) || arg.Length <= 2)
        return new ParsedOptions(values, $"unexpected argument '{arg}'");
      var key = arg[2..];
      string value;
      if (i + 1 < arguments.Count && !arguments[i + 1].StartsWith("--", StringComparison.Ordinal))
        value = arguments[++i];
      else
        return new ParsedOptions(values, $"option '{arg}' requires a value");
      if (key is not ("root" or "installation" or "target" or "period" or "attempt" or "barrier-version" or "role"))
        return new ParsedOptions(values, $"unsupported option '{arg}'");
      values[key] = value;
    }
    return new ParsedOptions(values, null);
  }
}
