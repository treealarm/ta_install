using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;
using TaVms.Install;

namespace TaVmsHost;

// PostgreSQL and RabbitMQ run as Windows services of their own. The SCM dependency on them only
// waits for "running", which both report well before they accept a client — and daprd exits for
// good when a component cannot initialise. So nothing is started until each answers a real request.
internal static partial class Infrastructure
{
  private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
  private static readonly TimeSpan ReportEvery = TimeSpan.FromSeconds(30);
  public static readonly TimeSpan SlotInfraReadyTimeout = TimeSpan.FromSeconds(60);

  internal sealed record PostgresServer(string Host, int Port, string User, string Password)
  {
    public string Key => $"{User}@{Host}:{Port}";

    public string ConnectionString(string database) => new NpgsqlConnectionStringBuilder
    {
      Host = Host,
      Port = Port,
      Username = User,
      Password = Password,
      Database = database,
      Timeout = 5,
      Pooling = false,
    }.ConnectionString;
  }

  internal sealed record WantedDatabase(string Variable, string Name, PostgresServer Server);

  // Waits for every PostgreSQL server the environment names: on a node its own POSTGRES_FS_*
  // server (the one its databases are created on); on a core or standalone the shared server.
  public static Task WaitForPostgresAsync(StackConfig c, ILogger log, CancellationToken ct) =>
    WaitForServersAsync(WantedDatabases(c.Env, c.Role, log).Select(d => d.Server), log, ct);

  // Waits for the shared PostgreSQL (POSTGRES_HOST/PORT/USER/PASSWORD) even on a node, where it is
  // the core's: needed by the sidecars' state store and the shared databases, but not by the node's
  // own ta_fs.
  public static Task WaitForSharedPostgresAsync(StackConfig c, ILogger log, CancellationToken ct)
  {
    var server = new PostgresServer(
      c.Require("POSTGRES_HOST"), c.RequirePort("POSTGRES_PORT"),
      c.Require("POSTGRES_USER"), c.Require("POSTGRES_PASSWORD"));
    return WaitForServersAsync([server], log, ct);
  }

  private static async Task WaitForServersAsync(
    IEnumerable<PostgresServer> servers, ILogger log, CancellationToken ct, TimeSpan? timeout = null)
  {
    foreach (var server in servers.DistinctBy(s => s.Key))
      await RetryAsync($"PostgreSQL {server.Host}:{server.Port}", log, ct,
        token => ProbePostgresAsync(server, token), timeout);
  }

  private static async Task ProbePostgresAsync(PostgresServer server, CancellationToken token)
  {
    await using var conn = new NpgsqlConnection(server.ConnectionString("postgres"));
    await conn.OpenAsync(token);
    await using var cmd = new NpgsqlCommand("SELECT 1", conn);
    await cmd.ExecuteScalarAsync(token);
  }

  private static async Task ProbeDatabaseAsync(PostgresServer server, string database, CancellationToken token)
  {
    await using var conn = new NpgsqlConnection(server.ConnectionString(database));
    await conn.OpenAsync(token);
    await using var cmd = new NpgsqlCommand("SELECT 1", conn);
    await cmd.ExecuteScalarAsync(token);
  }

  // The RabbitMQ connection of a manifest slot uses the installation's user and the slot's own
  // vhost. The user is provisioned with permissions on that vhost only, so the default "/" would
  // refuse a fresh broker even when the slot is healthy.
  internal static ConnectionFactory SlotRabbitMqFactory(StackConfig c)
  {
    var slot = c.Slot ?? throw new InvalidOperationException("not a manifest slot");
    var vhost = slot.Plan.Broker.GetValueOrDefault("vhost");
    if (string.IsNullOrWhiteSpace(vhost))
      throw new InvalidOperationException(
        $"slot {slot.Slot} has no RabbitMQ vhost in its plan; refusing to fall back to '/'");
    return new ConnectionFactory
    {
      HostName = "127.0.0.1",
      Port = c.PlanRabbitMqPort,
      UserName = slot.RabbitMqUser,
      Password = slot.RabbitMqPassword,
      VirtualHost = vhost,
    };
  }

  // Waits for the installation's PostgreSQL and RabbitMQ and verifies each of this slot's
  // databases answers to its own least-privilege owner role (provisioned by the installer). A
  // manifest slot never uses the administrative account to create or inspect databases here.
  // The whole wait is bounded: a slot whose broker has the wrong vhost or whose database is
  // missing must fail with a diagnostic instead of hanging the service in a restart loop.
  public static async Task WaitForSlotInfrastructureAsync(
    StackConfig c, ILogger log, CancellationToken ct, TimeSpan? timeout = null)
  {
    var slot = c.Slot ?? throw new InvalidOperationException("not a manifest slot");
    var plan = slot.Plan;
    var limit = timeout ?? SlotInfraReadyTimeout;
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    TimeSpan Remaining(string step)
    {
      var remaining = limit - elapsed.Elapsed;
      if (remaining <= TimeSpan.Zero)
        throw new InvalidOperationException(
          $"slot {slot.Slot} infrastructure did not become ready within {limit.TotalSeconds:0}s " +
          $"(while waiting for {step})");
      return remaining;
    }
    var adminPassword = File.Exists(slot.PostgresAdminSecretPath)
      ? File.ReadAllText(slot.PostgresAdminSecretPath).Trim()
      : throw new InvalidOperationException(
        $"{slot.PostgresAdminSecretPath} is missing: run the installation materialize step first");
    var admin = new PostgresServer("127.0.0.1", c.PlanPostgresPort, ComposeMaterializer.PostgresAdminUser, adminPassword);
    await WaitForServersAsync([admin], log, ct, Remaining("PostgreSQL"));

    foreach (var (dbKey, dbName) in plan.Databases)
    {
      var secretName = $"POSTGRES_{dbKey.ToUpperInvariant()}_PASSWORD";
      if (!plan.SecretRefs.TryGetValue(secretName, out var relative))
        throw new InvalidOperationException($"slot {slot.Slot} has no secret reference for {secretName}");
      var password = File.ReadAllText(slot.Absolute(relative)).Trim();
      var role = plan.DatabaseRoles[dbKey];
      var server = new PostgresServer("127.0.0.1", c.PlanPostgresPort, role, password);
      await RetryAsync($"database {dbName} as {role}", log, ct,
        token => ProbeDatabaseAsync(server, dbName, token), Remaining($"database {dbName}"));
    }

    var factory = SlotRabbitMqFactory(c);
    var rabbit = $"RabbitMQ user {slot.RabbitMqUser} on vhost {factory.VirtualHost} at " +
      $"127.0.0.1:{factory.Port}";
    await RetryAsync(rabbit, log, ct, async token =>
    {
      await using var conn = await factory.CreateConnectionAsync(token);
    }, Remaining(rabbit));
  }

  public static async Task WaitForRabbitMqAsync(StackConfig c, ILogger log, CancellationToken ct)
  {
    var factory = new ConnectionFactory
    {
      HostName = c.Require("RABBITMQ_HOST"),
      Port = c.RequirePort("RABBITMQ_PORT"),
      UserName = c.Require("RABBITMQ_DEFAULT_USER"),
      Password = c.Require("RABBITMQ_DEFAULT_PASS"),
    };
    // A login, not a port probe: a wrong password is the failure daprd would otherwise only log
    // once and then carry on with a bus that never delivers.
    await RetryAsync("RabbitMQ", log, ct, async token =>
    {
      await using var conn = await factory.CreateConnectionAsync(token);
    });
  }

  // The same rule scripts/prepare-databases.sh applies in Docker: every POSTGRES_<NAME>_DB in the
  // environment names a database this stack owns, and a missing one is created. POSTGRES_DB itself
  // does not match — it needs at least one character between the prefix and the suffix. A node owns
  // only its own local databases — the filesystem one and the reactions journal: the core's
  // POSTGRES_*_DB names arrive in its packaged .env and must not be created or checked on the
  // core's server.
  [GeneratedRegex(@"^POSTGRES_[A-Z0-9_]+_DB$")]
  private static partial Regex DatabaseVariable();

  internal static IReadOnlyList<(string Variable, string Name)> DatabaseNames(
    IReadOnlyDictionary<string, string> env, ILogger log, Role role = Role.Standalone)
  {
    var names = new List<(string, string)>();
    foreach (var (key, value) in env.Where(kv => DatabaseVariable().IsMatch(kv.Key)).OrderBy(kv => kv.Key, StringComparer.Ordinal))
    {
      if (role == Role.Node
          && !key.StartsWith("POSTGRES_FS_", StringComparison.Ordinal)
          && !key.StartsWith("POSTGRES_REACTIONS_", StringComparison.Ordinal))
        continue;
      if (string.IsNullOrWhiteSpace(value))
      {
        if (role == Role.Node)
          throw new InvalidOperationException(
            $"{key} is set but empty: a node requires its own local database name");
        log.LogWarning("{Variable} is set but empty, skipped", key);
        continue;
      }
      names.Add((key, value));
    }
    if (names.Count == 0)
      throw new InvalidOperationException(role == Role.Node
        ? "No POSTGRES_FS_DB or POSTGRES_REACTIONS_DB variable in the environment: a node creates only its own local databases"
        : "No POSTGRES_*_DB variables in the environment: nothing names the databases");
    return names;
  }

  // The connection of one POSTGRES_<NAME>_DB: its own POSTGRES_<NAME>_HOST/PORT/USER/PASSWORD
  // block if set, otherwise the shared POSTGRES_* values. A node is given its own block and must
  // not fall back to the shared values, which are the core's.
  internal static PostgresServer ResolveServer(
    IReadOnlyDictionary<string, string> env, Role role, string variable)
  {
    var prefix = variable[..^"_DB".Length];

    string Field(string suffix, string sharedVariable)
    {
      var blockVariable = $"{prefix}_{suffix}";
      if (role == Role.Node)
      {
        if (!env.TryGetValue(blockVariable, out var block) || string.IsNullOrWhiteSpace(block))
          throw new InvalidOperationException(
            $"TAVMS_ROLE=node requires the node's database block: '{blockVariable}' is not set (needed for {variable})");
        return block;
      }
      if (env.TryGetValue(blockVariable, out var overridden) && !string.IsNullOrWhiteSpace(overridden))
        return overridden;
      if (env.TryGetValue(sharedVariable, out var shared) && !string.IsNullOrWhiteSpace(shared))
        return shared;
      throw new InvalidOperationException($"Required environment variable '{sharedVariable}' is not set");
    }

    var host = Field("HOST", "POSTGRES_HOST");
    var portVariable = role == Role.Node ? $"{prefix}_PORT" : "POSTGRES_PORT";
    var portValue = Field("PORT", portVariable);
    if (!int.TryParse(portValue, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is <= 0 or > 65535)
      throw new InvalidOperationException($"{portVariable} value '{portValue}' is not a port number");
    return new PostgresServer(host, port, Field("USER", "POSTGRES_USER"), Field("PASSWORD", "POSTGRES_PASSWORD"));
  }

  internal static IReadOnlyList<WantedDatabase> WantedDatabases(
    IReadOnlyDictionary<string, string> env, Role role, ILogger log) =>
    DatabaseNames(env, log, role)
      .Select(d => new WantedDatabase(d.Variable, d.Name, ResolveServer(env, role, d.Variable)))
      .ToList();

  // Returns how many are still missing (always 0 unless checkOnly).
  public static async Task<int> EnsureDatabasesAsync(StackConfig c, bool checkOnly, ILogger log, CancellationToken ct)
  {
    var wanted = WantedDatabases(c.Env, c.Role, log);
    var missing = 0;
    foreach (var server in wanted.Select(d => d.Server).DistinctBy(s => s.Key))
    {
      var databases = wanted.Where(d => d.Server.Key == server.Key).ToList();
      await using var conn = new NpgsqlConnection(server.ConnectionString("postgres"));
      await conn.OpenAsync(ct);

      var existing = new HashSet<string>(StringComparer.Ordinal);
      await using (var cmd = new NpgsqlCommand("SELECT datname FROM pg_database", conn))
      await using (var reader = await cmd.ExecuteReaderAsync(ct))
      {
        while (await reader.ReadAsync(ct)) existing.Add(reader.GetString(0));
      }

      foreach (var (variable, name, _) in databases)
      {
        if (existing.Contains(name))
        {
          log.LogInformation("[ ok ] database {Name} ({Variable})", name, variable);
        }
        else if (checkOnly)
        {
          log.LogWarning("[MISSING] database {Name} ({Variable})", name, variable);
          missing++;
          continue;
        }
        else
        {
          try
          {
            // Quoted, so that a tenant-stamped name with mixed case or dashes still works.
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name.Replace("\"", "\"\"")}\"", conn);
            await create.ExecuteNonQueryAsync(ct);
          }
          catch (PostgresException ex)
          {
            throw new InvalidOperationException(
              $"Cannot create database '{name}' ({variable}) on {server.Host}:{server.Port}: {ex.Message} " +
              $"(the account '{server.User}' needs the CREATE DATABASE privilege)", ex);
          }
          existing.Add(name);
          log.LogInformation("[ new ] database {Name} created ({Variable})", name, variable);
        }
        await VerifyDatabaseAsync(server, variable, name, ct);
      }
    }
    return missing;
  }

  // The account must reach the database itself, not only the maintenance one.
  private static async Task VerifyDatabaseAsync(
    PostgresServer server, string variable, string name, CancellationToken ct)
  {
    try
    {
      await using var conn = new NpgsqlConnection(server.ConnectionString(name));
      await conn.OpenAsync(ct);
      await using var cmd = new NpgsqlCommand("SELECT 1", conn);
      await cmd.ExecuteScalarAsync(ct);
    }
    catch (NpgsqlException ex)
    {
      throw new InvalidOperationException(
        $"Cannot connect to database '{name}' ({variable}) on {server.Host}:{server.Port}: {ex.Message}", ex);
    }
  }

  // `TaVmsHost check-db` for a manifest slot: reports only, creating nothing. Each database must
  // answer to its own owner role; the administrative connection only proves the server is there.
  public static async Task<int> CheckSlotDatabasesAsync(
    StackConfig c, ILogger log, CancellationToken ct)
  {
    var slot = c.Slot ?? throw new InvalidOperationException("not a manifest slot");
    var plan = slot.Plan;
    var missing = 0;
    try
    {
      if (!File.Exists(slot.PostgresAdminSecretPath))
        throw new InvalidOperationException($"{slot.PostgresAdminSecretPath} is missing");
      var admin = new PostgresServer("127.0.0.1", c.PlanPostgresPort, ComposeMaterializer.PostgresAdminUser,
        File.ReadAllText(slot.PostgresAdminSecretPath).Trim());
      await using (var conn = new NpgsqlConnection(admin.ConnectionString("postgres")))
      {
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT 1", conn);
        await cmd.ExecuteScalarAsync(ct);
      }
    }
    catch (Exception ex)
    {
      log.LogWarning("[MISSING] PostgreSQL {Host}:{Port}: {Error}", "127.0.0.1", c.PlanPostgresPort, ex.Message);
      return plan.Databases.Count == 0 ? 1 : plan.Databases.Count;
    }
    foreach (var (dbKey, dbName) in plan.Databases)
    {
      var secretName = $"POSTGRES_{dbKey.ToUpperInvariant()}_PASSWORD";
      if (!plan.SecretRefs.TryGetValue(secretName, out var relative))
      {
        log.LogWarning("[MISSING] database {Name}: no {Secret}", dbName, secretName);
        missing++;
        continue;
      }
      var role = plan.DatabaseRoles[dbKey];
      var password = File.Exists(slot.Absolute(relative))
        ? File.ReadAllText(slot.Absolute(relative)).Trim()
        : null;
      if (password is null)
      {
        log.LogWarning("[MISSING] database {Name}: secret {Path} is missing", dbName, slot.Absolute(relative));
        missing++;
        continue;
      }
      var server = new PostgresServer("127.0.0.1", c.PlanPostgresPort, role, password);
      try
      {
        await using var conn = new NpgsqlConnection(server.ConnectionString(dbName));
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT 1", conn);
        await cmd.ExecuteScalarAsync(ct);
        log.LogInformation("[ ok ] database {Name} as {Role}", dbName, role);
      }
      catch (Exception ex)
      {
        log.LogWarning("[MISSING] database {Name} as {Role}: {Error}", dbName, role, ex.Message);
        missing++;
      }
    }
    return missing;
  }

  internal static async Task RetryAsync(
    string what, ILogger log, CancellationToken ct, Func<CancellationToken, Task> attempt, TimeSpan? timeout = null)
  {
    var started = DateTime.UtcNow;
    var lastReport = started;
    string? lastError = null;
    using var timeoutSource = timeout is { } limit ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
    if (timeoutSource is not null) timeoutSource.CancelAfter(timeout!.Value);
    var token = timeoutSource?.Token ?? ct;
    InvalidOperationException TimedOut() => new(
      $"{what} did not become ready within {timeout!.Value.TotalSeconds:0}s: {lastError ?? "cancelled"}");
    while (true)
    {
      try
      {
        await attempt(token);
        log.LogInformation("{What} is ready", what);
        return;
      }
      catch (Exception ex)
      {
        // Keep cancellation observable as OperationCanceledException: a connect that fails in the
        // same instant the token fires must not surface as a transport error.
        ct.ThrowIfCancellationRequested();
        if (ex is not OperationCanceledException || lastError is null)
          lastError = ex.Message;
        if (timeout is not null && token.IsCancellationRequested)
          throw TimedOut();
        if (DateTime.UtcNow - lastReport >= ReportEvery || lastReport == started)
        {
          log.LogWarning("Waiting for {What} ({Elapsed:0}s so far): {Error}",
            what, (DateTime.UtcNow - started).TotalSeconds, ex.Message);
          lastReport = DateTime.UtcNow;
        }
      }
      try
      {
        await Task.Delay(RetryDelay, token);
      }
      catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout is not null)
      {
        throw TimedOut();
      }
    }
  }
}
