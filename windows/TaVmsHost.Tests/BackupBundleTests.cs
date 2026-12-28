using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using TaVms.Install;

namespace TaVmsHost.Tests;

public sealed class BackupBundleTests : IDisposable
{
  private readonly string _work = Directory.CreateTempSubdirectory("tavms-bundle").FullName;

  public void Dispose()
  {
    try { Directory.Delete(_work, true); } catch (IOException) { }
  }

  private static BackupManifest Manifest(bool complete = true) => new()
  {
    OwnerId = "11111111-1111-1111-1111-111111111111",
    SiteId = "11111111-1111-1111-1111-111111111111",
    InstallationId = "pc-1",
    PeriodKey = "p7-1",
    CreatedAtUtc = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc),
    SchemaVersions = new Dictionary<string, List<string>>(StringComparer.Ordinal)
    {
      ["cfg"] = ["0000_init.sql", "0014_site_backup_and_maintenance.sql"],
    },
    Consistency = new BackupConsistencyMarks
    {
      Complete = complete,
      StartedAtUtc = new DateTime(2026, 12, 28, 9, 59, 0, DateTimeKind.Utc),
      FinishedAtUtc = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc),
    },
  };

  private static byte[] Key() => RandomNumberGenerator.GetBytes(32);

  [Fact]
  public void A_bundle_round_trips_encrypted_parts_with_hashes_consistency_and_recovery_journal()
  {
    var path = Path.Combine(_work, "site.tvmb");
    var key = Key();
    var manifest = Manifest();
    manifest.RecoveryJournal.Add(new RecoveryJournalEntry
    {
      AtUtc = DateTime.UtcNow, Action = "bundle-created", Success = true, Detail = "period p7-1",
    });

    var written = BackupBundle.Write(path, key,
      manifest,
      [
        new BackupInputPart("db/cfg.sql", "database", "cfg", Encoding.UTF8.GetBytes("secret-sql-payload")),
        new BackupInputPart("metadata/verification.json", "metadata", null, Encoding.UTF8.GetBytes("{\"ok\":true}")),
      ]);

    Assert.Equal(Path.GetFullPath(path), written);
    var raw = File.ReadAllBytes(path);
    Assert.StartsWith("TAVMSBK1", Encoding.ASCII.GetString(raw, 0, 8));
    // The DB payload and hashes are inside the encrypted payload, not in the plaintext header.
    var rawText = Encoding.Latin1.GetString(raw);
    Assert.DoesNotContain("secret-sql-payload", rawText);
    Assert.DoesNotContain("db/cfg.sql", rawText);
    if (!OperatingSystem.IsWindows())
      Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));

    var content = BackupBundle.Read(path, key);
    Assert.Equal(manifest.SiteId, content.Manifest.SiteId);
    Assert.Equal(manifest.OwnerId, content.Manifest.OwnerId);
    Assert.Equal(manifest.PeriodKey, content.Manifest.PeriodKey);
    Assert.Equal(manifest.SchemaVersions["cfg"], content.Manifest.SchemaVersions["cfg"]);
    Assert.True(content.Manifest.Consistency.Complete);
    Assert.Equal("bundle-created", assertSuccessEntry(content));
    Assert.Equal(2, content.Manifest.Parts.Count);
    Assert.All(content.Manifest.Parts, p => Assert.Equal(64, p.Sha256.Length));
    Assert.Equal("secret-sql-payload", Encoding.UTF8.GetString(content.Parts["db/cfg.sql"]));
    Assert.Equal("{\"ok\":true}", Encoding.UTF8.GetString(content.Parts["metadata/verification.json"]));
  }

  private static string assertSuccessEntry(BackupBundleContent content)
  {
    var entry = Assert.Single(content.Manifest.RecoveryJournal);
    Assert.True(entry.Success);
    return entry.Action;
  }

  [Fact]
  public void An_incomplete_bundle_is_never_written_as_successful()
  {
    var ex = Assert.Throws<ManifestException>(() =>
      BackupBundle.Write(Path.Combine(_work, "incomplete.tvmb"), Key(), Manifest(complete: false),
        [new BackupInputPart("metadata/a.json", "metadata", null, [1])]));
    Assert.Contains("incomplete", ex.Message);
    Assert.False(File.Exists(Path.Combine(_work, "incomplete.tvmb")));
  }

  [Fact]
  public void A_bundle_is_never_overwritten_and_needs_owner_and_site_identity()
  {
    var path = Path.Combine(_work, "site.tvmb");
    var key = Key();
    BackupBundle.Write(path, key, Manifest(),
      [new BackupInputPart("metadata/a.json", "metadata", null, [1])]);

    var ex = Assert.Throws<ManifestException>(() =>
      BackupBundle.Write(path, key, Manifest(),
        [new BackupInputPart("metadata/a.json", "metadata", null, [1])]));
    Assert.Contains("already exists", ex.Message);

    var noIdentity = Manifest();
    noIdentity.OwnerId = "";
    Assert.Throws<ManifestException>(() =>
      BackupBundle.Write(Path.Combine(_work, "no-id.tvmb"), key, noIdentity,
        [new BackupInputPart("metadata/a.json", "metadata", null, [1])]));
  }

  [Fact]
  public void Wrong_key_tampering_and_truncation_all_fail_loudly()
  {
    var path = Path.Combine(_work, "site.tvmb");
    var key = Key();
    BackupBundle.Write(path, key, Manifest(),
      [new BackupInputPart("db/cfg.sql", "database", "cfg", Encoding.UTF8.GetBytes("payload"))]);

    var wrongKey = Assert.Throws<InvalidDataException>(() => BackupBundle.Read(path, Key()));
    Assert.Contains("wrong recovery key", wrongKey.Message);

    var bytes = File.ReadAllBytes(path);
    var tampered = (byte[])bytes.Clone();
    tampered[^1] ^= 0x01;
    var tamperedPath = Path.Combine(_work, "tampered.tvmb");
    File.WriteAllBytes(tamperedPath, tampered);
    Assert.Throws<InvalidDataException>(() => BackupBundle.Read(tamperedPath, key));

    var truncatedPath = Path.Combine(_work, "truncated.tvmb");
    File.WriteAllBytes(truncatedPath, bytes[..(bytes.Length - 5)]);
    Assert.Throws<InvalidDataException>(() => BackupBundle.Read(truncatedPath, key));

    var badMagic = Path.Combine(_work, "bad.tvmb");
    var bad = (byte[])bytes.Clone();
    bad[0] = (byte)'X';
    File.WriteAllBytes(badMagic, bad);
    Assert.Throws<InvalidDataException>(() => BackupBundle.Read(badMagic, key));
  }

  [Fact]
  public void The_recovery_key_separate_from_service_secrets_decrypts_the_bundle()
  {
    var key = Key();
    var path = Path.Combine(_work, "site.tvmb");
    BackupBundle.Write(path, key, Manifest(),
      [new BackupInputPart("secrets/db-cfg.password", "secret", null, Encoding.UTF8.GetBytes("old-db-password"))]);

    // A service secret is not the recovery key: it cannot decrypt the bundle.
    var serviceSecret = SHA256.HashData(Encoding.UTF8.GetBytes("old-db-password"));
    Assert.Throws<InvalidDataException>(() => BackupBundle.Read(path, serviceSecret));
    var content = BackupBundle.Read(path, key);
    Assert.True(content.Parts.ContainsKey("secrets/db-cfg.password"));
  }
}
