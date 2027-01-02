using Microsoft.Extensions.Logging.Abstractions;

namespace TaVmsHost.Tests;

public sealed class InfrastructureTests
{
  private const string Database = "ta_fs";
  private const string ReactionsDatabase = "ta_reactions";
  private const string StateDatabase = "ta_state";
  private const string NodeHost = "127.0.0.1";
  private const string NodePort = "5432";
  private const string NodeUser = "postgres";
  private const string NodePassword = "node-password";
  private const string CoreHost = "core-pg";
  private const string CorePort = "5433";
  private const string CoreUser = "core-user";
  private const string CorePassword = "core-password";

  [Fact]
  public void A_node_finds_only_its_own_local_databases_in_its_environment()
  {
    var env = NodeEnv();
    env["POSTGRES_CFG_DB"] = "ta_cfg";
    env["POSTGRES_MAP_DB"] = "ta_map";
    env["POSTGRES_ANALYTICS_DB"] = "ta_analytics";
    env["POSTGRES_STATE_DB"] = StateDatabase;
    env["POSTGRES_KEYCLOAK_DB"] = "ta_keycloak";

    var names = Infrastructure.DatabaseNames(env, NullLogger.Instance, Role.Node);

    Assert.Equal(
      [("POSTGRES_FS_DB", Database), ("POSTGRES_REACTIONS_DB", ReactionsDatabase)], names);
  }

  [Fact]
  public void A_node_without_any_local_database_name_fails_fast()
  {
    var env = new Dictionary<string, string>
    {
      ["POSTGRES_CFG_DB"] = "ta_cfg",
    };

    var error = Assert.Throws<InvalidOperationException>(
      () => Infrastructure.DatabaseNames(env, NullLogger.Instance, Role.Node));

    Assert.Contains("POSTGRES_FS_DB", error.Message);
    Assert.Contains("POSTGRES_REACTIONS_DB", error.Message);
  }

  [Fact]
  public void A_node_resolves_its_filesystem_database_from_its_own_block()
  {
    var env = NodeEnv();
    env["POSTGRES_HOST"] = CoreHost;
    env["POSTGRES_PORT"] = CorePort;
    env["POSTGRES_USER"] = CoreUser;
    env["POSTGRES_PASSWORD"] = CorePassword;

    var server = Infrastructure.ResolveServer(env, Role.Node, "POSTGRES_FS_DB");

    Assert.Equal(NodeHost, server.Host);
    Assert.Equal(int.Parse(NodePort), server.Port);
    Assert.Equal(NodeUser, server.User);
    Assert.Equal(NodePassword, server.Password);
  }

  [Theory]
  [InlineData("POSTGRES_FS_HOST")]
  [InlineData("POSTGRES_FS_PORT")]
  [InlineData("POSTGRES_FS_USER")]
  [InlineData("POSTGRES_FS_PASSWORD")]
  public void A_node_fails_fast_naming_each_missing_block_variable_instead_of_falling_back(string missing)
  {
    var env = NodeEnv();
    env.Remove(missing);

    var error = Assert.Throws<InvalidOperationException>(
      () => Infrastructure.ResolveServer(env, Role.Node, "POSTGRES_FS_DB"));

    Assert.Contains(missing, error.Message);
  }

  [Fact]
  public void A_core_resolves_a_partial_block_override_and_falls_back_to_the_shared_values()
  {
    var env = new Dictionary<string, string>
    {
      ["POSTGRES_HOST"] = CoreHost,
      ["POSTGRES_PORT"] = CorePort,
      ["POSTGRES_USER"] = CoreUser,
      ["POSTGRES_PASSWORD"] = CorePassword,
      ["POSTGRES_FS_DB"] = Database,
      ["POSTGRES_FS_HOST"] = "fs-host",
      ["POSTGRES_CFG_DB"] = "ta_cfg",
    };

    var fs = Infrastructure.ResolveServer(env, Role.Standalone, "POSTGRES_FS_DB");
    Assert.Equal("fs-host", fs.Host);
    Assert.Equal(int.Parse(CorePort), fs.Port);
    Assert.Equal(CoreUser, fs.User);
    Assert.Equal(CorePassword, fs.Password);

    var cfg = Infrastructure.ResolveServer(env, Role.Core, "POSTGRES_CFG_DB");
    Assert.Equal(CoreHost, cfg.Host);
  }

  [Fact]
  public void A_core_finds_every_database_the_environment_names()
  {
    var env = new Dictionary<string, string>
    {
      ["POSTGRES_HOST"] = CoreHost,
      ["POSTGRES_PORT"] = CorePort,
      ["POSTGRES_USER"] = CoreUser,
      ["POSTGRES_PASSWORD"] = CorePassword,
      ["POSTGRES_FS_DB"] = Database,
      ["POSTGRES_STATE_DB"] = StateDatabase,
    };

    var wanted = Infrastructure.WantedDatabases(env, Role.Core, NullLogger.Instance);

    Assert.Equal(["ta_fs", StateDatabase], wanted.Select(d => d.Name));
    Assert.All(wanted, d => Assert.Equal(CoreHost, d.Server.Host));
  }

  [Fact]
  public void A_node_with_an_empty_filesystem_database_name_fails_fast()
  {
    var env = NodeEnv();
    env["POSTGRES_FS_DB"] = string.Empty;

    var error = Assert.Throws<InvalidOperationException>(
      () => Infrastructure.DatabaseNames(env, NullLogger.Instance, Role.Node));

    Assert.Contains("POSTGRES_FS_DB", error.Message);
  }

  [Fact]
  public void A_node_resolves_its_reactions_database_from_its_own_block()
  {
    var env = NodeEnv();
    env["POSTGRES_HOST"] = CoreHost;
    env["POSTGRES_PORT"] = CorePort;
    env["POSTGRES_USER"] = CoreUser;
    env["POSTGRES_PASSWORD"] = CorePassword;
    env["POSTGRES_REACTIONS_USER"] = "reactions-user";
    env["POSTGRES_REACTIONS_PASSWORD"] = "reactions-password";

    var server = Infrastructure.ResolveServer(env, Role.Node, "POSTGRES_REACTIONS_DB");

    Assert.Equal(NodeHost, server.Host);
    Assert.Equal(int.Parse(NodePort), server.Port);
    Assert.Equal("reactions-user", server.User);
    Assert.Equal("reactions-password", server.Password);
  }

  [Fact]
  public void A_node_block_with_a_non_numeric_port_is_refused()
  {
    var env = NodeEnv();
    env["POSTGRES_FS_PORT"] = "not-a-port";

    var error = Assert.Throws<InvalidOperationException>(
      () => Infrastructure.ResolveServer(env, Role.Node, "POSTGRES_FS_DB"));

    Assert.Contains("POSTGRES_FS_PORT", error.Message);
  }

  private static Dictionary<string, string> NodeEnv() => new()
  {
    ["POSTGRES_FS_HOST"] = NodeHost,
    ["POSTGRES_FS_PORT"] = NodePort,
    ["POSTGRES_FS_USER"] = NodeUser,
    ["POSTGRES_FS_PASSWORD"] = NodePassword,
    ["POSTGRES_FS_DB"] = Database,
    ["POSTGRES_REACTIONS_HOST"] = NodeHost,
    ["POSTGRES_REACTIONS_PORT"] = NodePort,
    ["POSTGRES_REACTIONS_USER"] = NodeUser,
    ["POSTGRES_REACTIONS_PASSWORD"] = NodePassword,
    ["POSTGRES_REACTIONS_DB"] = ReactionsDatabase,
  };
}
