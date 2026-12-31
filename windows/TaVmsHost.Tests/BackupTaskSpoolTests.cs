using System.Text.Json;
using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class BackupTaskSpoolTests : IDisposable
{
  private const string InstallationId = "spool-site";
  private const string ManifestJson = """{ "formatVersion": 1, "installationId": "spool-site", "profile": "site" }""";
  private readonly string _work = Directory.CreateTempSubdirectory("tavms-backup-spool").FullName;

  public void Dispose()
  {
    try { Directory.Delete(_work, true); } catch (IOException) { }
  }

  private (string Root, string Spool, string Target) Prepare()
  {
    var root = Path.Combine(_work, "root");
    var registry = Path.Combine(_work, "registry");
    InstallationApplier.Apply(
      ManifestReader.Parse(ManifestJson),
      new ApplyOptions(registry, root, "host-spool", CheckHostPorts: false, Environment: _ => null));
    var spool = Path.Combine(root, "instances", "ta1", "backup");
    Directory.CreateDirectory(spool);
    return (root, spool, Path.Combine(_work, "backups"));
  }

  private static async Task WaitForRequestAsync(string spool)
  {
    var deadline = DateTime.UtcNow.AddSeconds(10);
    while (DateTime.UtcNow < deadline)
    {
      if (Directory.EnumerateFiles(spool, $"{BackupTaskSpool.RequestPrefix}*.json").Any()) return;
      await Task.Delay(25);
    }
    Assert.Fail("the dispatcher did not write a request");
  }

  [Fact]
  public async Task Dispatcher_and_task_runner_exchange_one_request_and_remove_both_files()
  {
    var (root, spool, target) = Prepare();
    var dispatch = Task.Run(() => BackupTaskSpool.Dispatch(spool,
      ["verify-target", "--root", root, "--installation", InstallationId, "--target", target]));
    await WaitForRequestAsync(spool);
    var processed = BackupTaskSpool.RunPendingRequests(root, InstallationId, spool,
      name => name == SiteBackupTask.PrivateTmpVariable ? null : Environment.GetEnvironmentVariable(name));
    var result = await dispatch;
    Assert.Equal(1, processed);
    Assert.True(result.Ok, result.Error);
    Assert.Empty(Directory.GetFiles(spool));
  }

  [Fact]
  public async Task Private_tmp_targets_are_refused_with_the_tasks_clear_reason()
  {
    var (root, spool, _) = Prepare();
    var temporaryTarget = Path.Combine(Path.GetTempPath(), $"tavms-private-target-{Guid.NewGuid():N}");
    var dispatch = Task.Run(() => BackupTaskSpool.Dispatch(spool,
      ["verify-target", "--root", root, "--installation", InstallationId, "--target", temporaryTarget]));
    await WaitForRequestAsync(spool);
    BackupTaskSpool.RunPendingRequests(root, InstallationId, spool,
      name => name == SiteBackupTask.PrivateTmpVariable ? "1" : null);
    var result = await dispatch;
    Assert.False(result.Ok);
    Assert.Contains("temporary directory", result.Error);
    Assert.False(Directory.Exists(temporaryTarget));
    Assert.Empty(Directory.GetFiles(spool));
  }

  [Fact]
  public void Dispatcher_rejects_unknown_commands_and_missing_or_unknown_options_without_writing()
  {
    var (_, spool, target) = Prepare();
    var unknown = BackupTaskSpool.Dispatch(spool,
      ["restore", "--root", "/srv", "--installation", InstallationId, "--target", target]);
    Assert.False(unknown.Ok);
    Assert.Contains("unsupported", unknown.Error);

    var missingPeriod = BackupTaskSpool.Dispatch(spool,
      ["backup", "--root", "/srv", "--installation", InstallationId, "--target", target]);
    Assert.False(missingPeriod.Ok);
    Assert.Contains("--period", missingPeriod.Error);

    var missingAttempt = BackupTaskSpool.Dispatch(spool,
      ["backup", "--root", "/srv", "--installation", InstallationId, "--target", target, "--period", "p1"]);
    Assert.False(missingAttempt.Ok);
    Assert.Contains("--attempt", missingAttempt.Error);

    var missingBarrier = BackupTaskSpool.Dispatch(spool,
      ["backup", "--root", "/srv", "--installation", InstallationId, "--target", target,
        "--period", "p1", "--attempt", "77777777-7777-7777-7777-777777777777"]);
    Assert.False(missingBarrier.Ok);
    Assert.Contains("--barrier-version", missingBarrier.Error);

    var barrierOnVerify = BackupTaskSpool.Dispatch(spool,
      ["verify-target", "--root", "/srv", "--installation", InstallationId, "--target", target,
        "--attempt", "77777777-7777-7777-7777-777777777777", "--barrier-version", "1"]);
    Assert.False(barrierOnVerify.Ok);
    Assert.Contains("only valid for backup", barrierOnVerify.Error);

    var unknownOption = BackupTaskSpool.Dispatch(spool,
      ["verify-target", "--root", "/srv", "--installation", InstallationId, "--target", target, "--secret", "x"]);
    Assert.False(unknownOption.Ok);
    Assert.Contains("unsupported option", unknownOption.Error);

    var nodeBarrier = BackupTaskSpool.Dispatch(spool,
      ["backup", "--root", "/srv", "--installation", InstallationId, "--target", target, "--period", "p1",
        "--attempt", "77777777-7777-7777-7777-777777777777", "--barrier-version", "1", "--role", "node"]);
    Assert.False(nodeBarrier.Ok);
    Assert.Contains("only valid for a Site backup", nodeBarrier.Error);

    var badRole = BackupTaskSpool.Dispatch(spool,
      ["verify-target", "--root", "/srv", "--installation", InstallationId, "--target", target, "--role", "core"]);
    Assert.False(badRole.Ok);
    Assert.Contains("--role must be site or node", badRole.Error);
    Assert.Empty(Directory.GetFiles(spool));
  }

  [Fact]
  public void Task_runner_refuses_requests_for_another_installation_and_malformed_files()
  {
    var (root, spool, target) = Prepare();
    var id = Guid.NewGuid().ToString("N");
    var request = $$"""
      {"id":"{{id}}","command":"verify-target","root":"{{root.Replace("\\", "\\\\")}}","installationId":"other-site","target":"{{target.Replace("\\", "\\\\")}}","periodKey":""}
      """;
    File.WriteAllText(Path.Combine(spool, $"{BackupTaskSpool.RequestPrefix}{id}.json"), request);
    var badId = "0123456789abcdef0123456789abcdef";
    File.WriteAllText(Path.Combine(spool, $"{BackupTaskSpool.RequestPrefix}{badId}.json"), "{ not json");
    var processed = BackupTaskSpool.RunPendingRequests(root, InstallationId, spool, _ => null);
    Assert.Equal(2, processed);
    Assert.Empty(Directory.EnumerateFiles(spool, $"{BackupTaskSpool.RequestPrefix}*.json"));

    var resultPath = Path.Combine(spool, $"{BackupTaskSpool.ResultPrefix}{id}.json");
    Assert.True(File.Exists(resultPath));
    using var first = JsonDocument.Parse(File.ReadAllText(resultPath));
    Assert.False(first.RootElement.GetProperty("ok").GetBoolean());
    Assert.Contains("another installation", first.RootElement.GetProperty("error").GetString());
    var badResultPath = Path.Combine(spool, $"{BackupTaskSpool.ResultPrefix}{badId}.json");
    Assert.True(File.Exists(badResultPath));
    using var second = JsonDocument.Parse(File.ReadAllText(badResultPath));
    Assert.False(second.RootElement.GetProperty("ok").GetBoolean());
    Assert.Contains("JSON", second.RootElement.GetProperty("error").GetString());
  }
}
