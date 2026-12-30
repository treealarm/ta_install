namespace TaVmsHost.Tests;

/// <summary>
/// A live export/restore test that needs TAVMS_BACKUP_TEST_ADMIN_DSN pointing at an administrative
/// connection to a scratch PostgreSQL server. Without the variable it is reported as skipped, not
/// passed. VMS_TEST_REQUIRE_DATABASES=1 (the mandatory CI stand job) turns a missing DSN into a
/// test failure instead of a skip.
/// </summary>
public sealed class BackupPostgresFactAttribute : FactAttribute
{
  public const string DsnVariable = "TAVMS_BACKUP_TEST_ADMIN_DSN";
  public const string RequireVariable = "VMS_TEST_REQUIRE_DATABASES";

  public BackupPostgresFactAttribute()
  {
    if (BackupPostgresConfigured) return;
    if (RequireDatabases) return;
    Skip = $"{DsnVariable} is not set; live backup tests need a scratch PostgreSQL server";
  }

  private static bool BackupPostgresConfigured =>
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DsnVariable));

  private static bool RequireDatabases =>
    string.Equals(Environment.GetEnvironmentVariable(RequireVariable), "1", StringComparison.Ordinal);

  /// <summary>Fails with the missing variable's name when the scratch server is absent.</summary>
  public static void RequireDsn() =>
    Assert.True(BackupPostgresConfigured,
      $"{DsnVariable} is not set; live backup tests need a scratch PostgreSQL server");
}
