using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using TaVms.Install;

namespace TaVmsHost.Tests;

[Collection("BackupStaticHooks")]
public sealed class BackupBundleTests : IDisposable
{
  private const string BarrierAttempt = "33333333-3333-3333-3333-333333333333";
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
      BarrierConfirmed = true,
      BarrierAttemptId = BarrierAttempt,
      BarrierVersion = 1,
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

  [Fact]
  public void A_bundle_without_a_confirmed_barrier_is_never_written_as_consistent()
  {
    var manifest = Manifest();
    manifest.Consistency.BarrierConfirmed = false;
    var ex = Assert.Throws<ManifestException>(() =>
      BackupBundle.Write(Path.Combine(_work, "unproven.tvmb"), Key(), manifest,
        [new BackupInputPart("metadata/a.json", "metadata", null, [1])]));
    Assert.Contains("confirmed maintenance barrier", ex.Message);
    Assert.False(File.Exists(Path.Combine(_work, "unproven.tvmb")));
  }

  private sealed class FailingStream(Stream inner, long failAfter) : Stream
  {
    private long _written;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => inner.SetLength(value);
    public override void Flush() => inner.Flush();
    public override void Write(byte[] buffer, int offset, int count)
    {
      if (_written + count > failAfter) throw new IOException("No space left on device (ENOSPC)");
      inner.Write(buffer, offset, count);
      _written += count;
    }
    protected override void Dispose(bool disposing)
    {
      if (disposing) inner.Dispose();
      base.Dispose(disposing);
    }
  }

  [Fact]
  public void A_failed_bundle_write_cleans_its_own_temporary_file_and_keeps_the_previous_bundle()
  {
    var key = Key();
    var previousPath = Path.Combine(_work, "site-old.tvmb");
    BackupBundle.Write(previousPath, key, Manifest(),
      [new BackupInputPart("metadata/a.json", "metadata", null, [1])]);
    var previousBytes = File.ReadAllBytes(previousPath);
    var newPath = Path.Combine(_work, "site-new.tvmb");
    var originalFactory = BackupBundle.TempStreamFactory;
    BackupBundle.TempStreamFactory = path => new FailingStream(
      new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None), 256 * 1024);
    try
    {
      var ex = Assert.Throws<IOException>(() =>
        BackupBundle.Write(newPath, key, Manifest(),
          [new BackupInputPart("db/cfg.sql", "database", "cfg", new byte[1024 * 1024])]));
      Assert.Contains("No space left on device", ex.Message);
    }
    finally
    {
      BackupBundle.TempStreamFactory = originalFactory;
    }
    Assert.False(File.Exists(newPath));
    Assert.Equal(previousBytes, File.ReadAllBytes(previousPath));
    Assert.Equal([Path.GetFileName(previousPath)],
      Directory.GetFiles(_work).Select(Path.GetFileName).ToArray());
  }

  [Fact]
  public void A_bundle_over_two_gigabytes_streams_in_both_directions_with_bounded_memory()
  {
    const long PartSize = 2_150_000_000L;
    var key = Key();
    var bigPart = Path.Combine(_work, "big.sql");
    using (var source = new FileStream(bigPart, FileMode.CreateNew, FileAccess.Write))
      source.SetLength(PartSize);
    var bundlePath = Path.Combine(_work, "big.tvmb");
    var before = GC.GetAllocatedBytesForCurrentThread();
    BackupBundle.Write(bundlePath, key, Manifest(),
      [BackupInputPart.FromFile("db/big.sql", "database", "big", bigPart)]);
    using (var reader = BackupBundleReader.Open(bundlePath, key))
    {
      Assert.Equal(PartSize, reader.Manifest.Parts.Single().Size);
      Assert.True(reader.Manifest.Parts.Single().Size > int.MaxValue);
      reader.ValidateAll();
    }
    var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    Assert.True(new FileInfo(bundlePath).Length > int.MaxValue);
    Assert.True(allocated < 64L * 1024 * 1024,
      $"streaming a {PartSize}-byte bundle allocated {allocated} bytes on the test thread");
  }
}
