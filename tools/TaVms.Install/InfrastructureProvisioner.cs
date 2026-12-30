using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace TaVms.Install;

/// <summary>Provisions the databases/roles and RabbitMQ vhost/users named by a manifest plan on
/// an existing installation-level PostgreSQL and RabbitMQ. Idempotent: a repeated call verifies
/// what exists and never changes a saved password. Administrative credentials come only from the
/// caller's environment, never from app/service env files.</summary>
public static class InfrastructureProvisioner
{
  public static void Provision(InstallationPlan plan, SecretStore store, Func<string, string?> environment)
  {
    if (plan.Legacy)
      throw new ManifestException("a legacy layout is not provisioned from a manifest; it keeps its existing PostgreSQL and RabbitMQ");
    ProvisionPostgres(plan, store, environment);
    ProvisionRabbitMq(plan, store, environment);
  }

  /// <summary>Provisions the installation's PostgreSQL roles, databases and the extensions the
  /// service migrations expect (PostGIS, pgcrypto, pg_trgm, pgvector). Public so the restore and
  /// backup checks exercise the same administrative step a real installation runs.</summary>
  public static void ProvisionPostgres(InstallationPlan plan, SecretStore store, Func<string, string?> environment)
  {
    var host = Require(environment, "TAVMS_PROVISION_POSTGRES_HOST");
    var port = RequirePort(environment, "TAVMS_PROVISION_POSTGRES_PORT");
    var user = Require(environment, "TAVMS_PROVISION_POSTGRES_USER");
    var password = Require(environment, "TAVMS_PROVISION_POSTGRES_PASSWORD");
    var admin = new NpgsqlConnectionStringBuilder
    {
      Host = host, Port = port, Username = user, Password = password,
      Database = "postgres", Pooling = false, Timeout = 10,
    }.ConnectionString;

    using var connection = new NpgsqlConnection(admin);
    connection.Open();

    foreach (var instance in plan.Instances)
    {
      foreach (var (dbKey, dbName) in instance.Databases)
      {
        var role = instance.DatabaseRoles[dbKey];
        var secretName = $"POSTGRES_{dbKey.ToUpperInvariant()}_PASSWORD";
        var rolePassword = instance.SecretRefs.TryGetValue(secretName, out var secretPath)
          ? store.ReadSecret(secretPath)
          : throw new ManifestException($"instance '{instance.Key}' has no secret reference for {secretName}");
        EnsureRole(connection, role, rolePassword);
        EnsureDatabase(connection, dbName, role);
        EnsureExtensions(connection, dbName, dbKey, host, port, user, password);
      }
    }
  }

  /// <summary>
  /// PostGIS and pgvector are not trusted extensions: the database owner cannot create them from
  /// the service migration. The administrative provisioning step creates them in the database
  /// that needs them, so the service's own role runs its idempotent CREATE EXTENSION as a no-op.
  /// </summary>
  private static void EnsureExtensions(
    NpgsqlConnection _, string database, string dbKey, string host, int port, string user, string password)
  {
    var extensions = dbKey switch
    {
      "map" => new[] { "postgis", "pg_trgm" },
      "analytics" => new[] { "vector" },
      "cfg" => new[] { "pgcrypto", "pg_trgm" },
      _ => Array.Empty<string>(),
    };
    if (extensions.Length == 0) return;
    var builder = new NpgsqlConnectionStringBuilder
    {
      Host = host, Port = port, Username = user, Password = password,
      Database = database, Pooling = false, Timeout = 10,
    };
    using var connection = new NpgsqlConnection(builder.ConnectionString);
    connection.Open();
    foreach (var extension in extensions)
    {
      try
      {
        using var create = new NpgsqlCommand($"CREATE EXTENSION IF NOT EXISTS {QuoteIdentifier(extension)};", connection);
        create.ExecuteNonQuery();
      }
      catch (PostgresException ex)
      {
        throw new ManifestException(
          $"database '{database}' needs the '{extension}' extension, which the provisioning PostgreSQL could not create: {ex.MessageText}");
      }
    }
  }

  private static void EnsureRole(NpgsqlConnection connection, string role, string password)
  {
    using (var exists = new NpgsqlCommand("SELECT 1 FROM pg_roles WHERE rolname = @name", connection))
    {
      exists.Parameters.AddWithValue("name", role);
      if (exists.ExecuteScalar() is not null)
      {
        // Never touch the password of an existing role: repeat apply keeps saved credentials.
        using var alter = new NpgsqlCommand(
          $"ALTER ROLE {QuoteIdentifier(role)} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE " +
          $"CONNECTION LIMIT {InfrastructureLimits.PostgresRoleConnectionLimit}", connection);
        alter.ExecuteNonQuery();
        return;
      }
    }
    using var create = new NpgsqlCommand(
      $"CREATE ROLE {QuoteIdentifier(role)} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE " +
      $"CONNECTION LIMIT {InfrastructureLimits.PostgresRoleConnectionLimit} PASSWORD {QuoteLiteral(password)}",
      connection);
    create.ExecuteNonQuery();
  }

  private static void EnsureDatabase(NpgsqlConnection connection, string database, string owner)
  {
    using (var exists = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @name", connection))
    {
      exists.Parameters.AddWithValue("name", database);
      if (exists.ExecuteScalar() is null)
      {
        using var create = new NpgsqlCommand(
          $"CREATE DATABASE {QuoteIdentifier(database)} OWNER {QuoteIdentifier(owner)}", connection);
        create.ExecuteNonQuery();
      }
    }
    // Public cannot connect to a database of another contour; only the owning role (and the
    // administrative account) reaches it. Keeping this on every run repairs a manual drift too.
    using (var revoke = new NpgsqlCommand(
      $"REVOKE ALL ON DATABASE {QuoteIdentifier(database)} FROM PUBLIC", connection))
      revoke.ExecuteNonQuery();
    using (var grant = new NpgsqlCommand(
      $"GRANT CONNECT, TEMPORARY ON DATABASE {QuoteIdentifier(database)} TO {QuoteIdentifier(owner)}", connection))
      grant.ExecuteNonQuery();
    using (var ownerCommand = new NpgsqlCommand(
      $"ALTER DATABASE {QuoteIdentifier(database)} OWNER TO {QuoteIdentifier(owner)}", connection))
      ownerCommand.ExecuteNonQuery();
  }

  private static void ProvisionRabbitMq(InstallationPlan plan, SecretStore store, Func<string, string?> environment)
  {
    var managementUrl = Require(environment, "TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL");
    var uri = new Uri(managementUrl, UriKind.Absolute);
    var userInfo = uri.UserInfo.Split(':', 2);
    if (userInfo.Length != 2)
      throw new ManifestException(
        "TAVMS_PROVISION_RABBITMQ_MANAGEMENT_URL must include http://user:password@host:port");
    using var http = new HttpClient { BaseAddress = new Uri(uri.GetLeftPart(UriPartial.Authority)), Timeout = TimeSpan.FromSeconds(15) };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
      Convert.ToBase64String(Encoding.UTF8.GetBytes(
        $"{Uri.UnescapeDataString(userInfo[0])}:{Uri.UnescapeDataString(userInfo[1])}")));

    foreach (var instance in plan.Instances)
    {
      var vhost = instance.Broker.GetValueOrDefault("vhost");
      var user = instance.Broker.GetValueOrDefault("user");
      if (string.IsNullOrEmpty(vhost) || string.IsNullOrEmpty(user))
        throw new ManifestException(
          $"instance '{instance.Key}' has no broker vhost/user in its plan; cannot provision RabbitMQ");
      var password = instance.SecretRefs.TryGetValue("RABBITMQ_DEFAULT_PASS", out var secretPath)
        ? store.ReadSecret(secretPath)
        : throw new ManifestException($"instance '{instance.Key}' has no secret reference for RABBITMQ_DEFAULT_PASS");
      Put(http, $"/api/vhosts/{Uri.EscapeDataString(vhost)}", null);
      Put(http, $"/api/users/{Uri.EscapeDataString(user)}",
        JsonSerializer.Serialize(new { password, tags = "" }));
      Put(http, $"/api/permissions/{Uri.EscapeDataString(vhost)}/{Uri.EscapeDataString(user)}",
        JsonSerializer.Serialize(new { configure = ".*", write = ".*", read = ".*" }));
      Put(http, $"/api/user-limits/{Uri.EscapeDataString(user)}/max-connections",
        JsonSerializer.Serialize(new { value = InfrastructureLimits.RabbitMqUserMaxConnections }));
      Put(http, $"/api/user-limits/{Uri.EscapeDataString(user)}/max-channels",
        JsonSerializer.Serialize(new { value = InfrastructureLimits.RabbitMqUserMaxChannels }));
    }
  }

  private static void Put(HttpClient http, string path, string? json)
  {
    using var request = new HttpRequestMessage(HttpMethod.Put, path);
    if (json is not null)
      request.Content = new StringContent(json, Encoding.UTF8, "application/json");
    using var response = http.Send(request);
    if (response.IsSuccessStatusCode) return;
    var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
    throw new ManifestException($"RabbitMQ management API {path}: HTTP {(int)response.StatusCode}: {body}");
  }

  private static string Require(Func<string, string?> environment, string name) =>
    environment(name) is { Length: > 0 } value
      ? value
      : throw new ManifestException($"Required environment variable '{name}' is not set");

  private static int RequirePort(Func<string, string?> environment, string name)
  {
    var raw = Require(environment, name);
    return int.TryParse(raw, out var port) && port is > 0 and < 65536
      ? port
      : throw new ManifestException($"{name}='{raw}' is not a port number");
  }

  private static string QuoteIdentifier(string value) =>
    "\"" + value.Replace("\"", "\"\"") + "\"";

  private static string QuoteLiteral(string value) =>
    "'" + value.Replace("'", "''") + "'";
}
