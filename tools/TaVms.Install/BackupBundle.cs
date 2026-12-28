using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TaVms.Install;

public sealed class BackupPart
{
  public string Name { get; set; } = "";
  public string Kind { get; set; } = "";
  public string? DbKey { get; set; }
  public long Size { get; set; }
  public string Sha256 { get; set; } = "";
}

public sealed class BackupConsistencyMarks
{
  public bool Complete { get; set; }
  public string Source { get; set; } = "site";
  public string SiteIdSource { get; set; } = "ta_cfg.deployment.site_id";
  public DateTime StartedAtUtc { get; set; }
  public DateTime FinishedAtUtc { get; set; }
}

public sealed class RecoveryJournalEntry
{
  public DateTime AtUtc { get; set; }
  public string Action { get; set; } = "";
  public bool Success { get; set; }
  public string Detail { get; set; } = "";
}

public sealed class BackupManifest
{
  public int FormatVersion { get; set; } = 1;
  /// <summary>The site_id of the owner; recovery never derives it from a path or address.</summary>
  public string OwnerId { get; set; } = "";
  public string SiteId { get; set; } = "";
  public string InstallationId { get; set; } = "";
  public string PeriodKey { get; set; } = "";
  public DateTime CreatedAtUtc { get; set; }
  public Dictionary<string, List<string>> SchemaVersions { get; set; } = new(StringComparer.Ordinal);
  public List<BackupPart> Parts { get; set; } = [];
  public BackupConsistencyMarks Consistency { get; set; } = new();
  public List<RecoveryJournalEntry> RecoveryJournal { get; set; } = [];
}

public sealed record BackupInputPart(string Name, string Kind, string? DbKey, byte[] Data);

public sealed record BackupBundleContent(BackupManifest Manifest, IReadOnlyDictionary<string, byte[]> Parts);

/// <summary>
/// Encrypted Site backup bundle, format v1, shared by 47b/47d/47j:
///   magic "TAVMSBK1" + format version + plaintext JSON header (owner/site/period metadata, KDF
///   salt, nonce prefix) followed by AES-256-GCM chunks. The plaintext stream is a length-prefixed
///   manifest JSON (schema versions, part list with sizes and SHA-256, consistency marks, recovery
///   journal) followed by the part bytes in manifest order. The key is HKDF-SHA256 of the separate
///   recovery key; every chunk authenticates the header and its index, so truncation, reordering or
///   a wrong key fails loudly.
/// </summary>
public static class BackupBundle
{
  public const int FormatVersion = 1;
  private const int DefaultChunkSize = 1024 * 1024;
  private const int TagSize = 16;
  private const int NonceSize = 12;
  private static readonly byte[] Magic = Encoding.ASCII.GetBytes("TAVMSBK1");
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = true,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  private sealed class BackupHeader
  {
    public int FormatVersion { get; set; } = BackupBundle.FormatVersion;
    public string Algorithm { get; set; } = "AES-256-GCM";
    public int ChunkSize { get; set; } = DefaultChunkSize;
    public string OwnerId { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string InstallationId { get; set; } = "";
    public string PeriodKey { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public string Salt { get; set; } = "";
    public string NoncePrefix { get; set; } = "";
  }

  public static string Write(
    string path, byte[] recoveryKey, BackupManifest manifest, IReadOnlyList<BackupInputPart> parts)
  {
    ArgumentNullException.ThrowIfNull(path);
    ValidateKey(recoveryKey);
    if (string.IsNullOrWhiteSpace(manifest.OwnerId) || string.IsNullOrWhiteSpace(manifest.SiteId))
      throw new ManifestException("backup bundle requires a non-empty owner id and site id");
    if (string.IsNullOrWhiteSpace(manifest.PeriodKey))
      throw new ManifestException("backup bundle requires a period key");
    if (!manifest.Consistency.Complete)
      throw new ManifestException("an incomplete backup bundle is never written as successful");

    var builtParts = new List<BackupPart>();
    var names = new HashSet<string>(StringComparer.Ordinal);
    foreach (var part in parts)
    {
      if (string.IsNullOrWhiteSpace(part.Name) || !names.Add(part.Name))
        throw new ManifestException($"backup part name '{part.Name}' is empty or duplicated");
      builtParts.Add(new BackupPart
      {
        Name = part.Name,
        Kind = part.Kind,
        DbKey = part.DbKey,
        Size = part.Data.LongLength,
        Sha256 = Convert.ToHexString(SHA256.HashData(part.Data)).ToLowerInvariant(),
      });
    }
    manifest.Parts = builtParts;
    manifest.FormatVersion = FormatVersion;

    var header = new BackupHeader
    {
      FormatVersion = FormatVersion,
      ChunkSize = DefaultChunkSize,
      OwnerId = manifest.OwnerId,
      SiteId = manifest.SiteId,
      InstallationId = manifest.InstallationId,
      PeriodKey = manifest.PeriodKey,
      CreatedAtUtc = DateTime.SpecifyKind(manifest.CreatedAtUtc, DateTimeKind.Utc),
      Salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
      NoncePrefix = Convert.ToBase64String(RandomNumberGenerator.GetBytes(4)),
    };
    var headerBytes = JsonSerializer.SerializeToUtf8Bytes(header, Json);
    var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);

    long plainLength = 4 + manifestBytes.LongLength + parts.Sum(p => (long)p.Data.Length);
    if (plainLength > int.MaxValue)
      throw new ManifestException("backup bundle is too large for the in-memory v1 writer");

    using var plain = new MemoryStream((int)plainLength);
    Span<byte> len = stackalloc byte[4];
    BinaryPrimitives.WriteInt32BigEndian(len, manifestBytes.Length);
    plain.Write(len);
    plain.Write(manifestBytes);
    foreach (var part in parts)
      plain.Write(part.Data);
    plain.Position = 0;

    var key = DeriveKey(recoveryKey, header.Salt);
    var fullPath = Path.GetFullPath(path);
    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
    var tmp = fullPath + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
    try
    {
      using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      {
        output.Write(Magic);
        WriteUInt32(output, (uint)header.FormatVersion);
        WriteUInt32(output, (uint)headerBytes.Length);
        output.Write(headerBytes);
        EncryptStream(plain, output, key, header, headerBytes);
        output.Flush(flushToDisk: true);
      }
      if (File.Exists(fullPath))
        throw new ManifestException($"backup bundle '{fullPath}' already exists; a previous bundle is never overwritten");
      File.Move(tmp, fullPath);
      SetOwnerOnly(fullPath);
      return fullPath;
    }
    finally
    {
      if (File.Exists(tmp))
        try { File.Delete(tmp); } catch (IOException) { }
    }
  }

  public static BackupBundleContent Read(string path, byte[] recoveryKey)
  {
    ValidateKey(recoveryKey);
    byte[] bytes;
    try
    {
      bytes = File.ReadAllBytes(path);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      throw new ManifestException($"cannot read backup bundle '{path}': {ex.Message}", ex);
    }
    if (bytes.Length < Magic.Length + 8 || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
      throw new InvalidDataException("not a TreeAlarm VMS backup bundle (bad magic)");
    var offset = Magic.Length;
    var format = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
    offset += 4;
    if (format != FormatVersion)
      throw new InvalidDataException($"unsupported backup bundle format version {format}");
    var headerLen = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
    offset += 4;
    if (headerLen > bytes.Length - offset)
      throw new InvalidDataException("backup bundle header is truncated");
    var headerBytes = bytes.AsSpan(offset, (int)headerLen).ToArray();
    offset += (int)headerLen;
    BackupHeader? header;
    try
    {
      header = JsonSerializer.Deserialize<BackupHeader>(headerBytes, Json);
    }
    catch (JsonException ex)
    {
      throw new InvalidDataException($"backup bundle header is invalid: {ex.Message}", ex);
    }
    if (header is null || header.FormatVersion != FormatVersion ||
        header.Algorithm != "AES-256-GCM" || header.ChunkSize is <= 0 or > 16 * 1024 * 1024)
      throw new InvalidDataException("backup bundle header names an unsupported format");

    var key = DeriveKey(recoveryKey, header.Salt);
    using var plain = new MemoryStream();
    DecryptStream(bytes.AsSpan(offset), plain, key, header, headerBytes);

    var plainBytes = plain.ToArray();
    if (plainBytes.Length < 4)
      throw new InvalidDataException("backup bundle payload is incomplete");
    var manifestLen = BinaryPrimitives.ReadInt32BigEndian(plainBytes.AsSpan(0, 4));
    if (manifestLen <= 0 || manifestLen > plainBytes.Length - 4)
      throw new InvalidDataException("backup bundle manifest is incomplete");
    BackupManifest manifest;
    try
    {
      manifest = JsonSerializer.Deserialize<BackupManifest>(plainBytes.AsSpan(4, manifestLen), Json)
        ?? throw new InvalidDataException("backup bundle manifest is empty");
    }
    catch (JsonException ex)
    {
      throw new InvalidDataException($"backup bundle manifest is invalid: {ex.Message}", ex);
    }
    if (manifest.FormatVersion != FormatVersion)
      throw new InvalidDataException($"unsupported backup manifest version {manifest.FormatVersion}");
    if (!manifest.Consistency.Complete)
      throw new InvalidDataException("backup bundle manifest marks the bundle incomplete");
    if (manifest.OwnerId != header.OwnerId || manifest.SiteId != header.SiteId ||
        manifest.PeriodKey != header.PeriodKey || manifest.InstallationId != header.InstallationId)
      throw new InvalidDataException("backup bundle header and manifest disagree on owner or period");

    var position = 4 + manifestLen;
    var resultParts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    foreach (var part in manifest.Parts)
    {
      if (part.Size < 0 || part.Size > plainBytes.Length - position)
        throw new InvalidDataException($"backup part '{part.Name}' is truncated or missing");
      var data = plainBytes.AsSpan(position, checked((int)part.Size)).ToArray();
      position += (int)part.Size;
      if (resultParts.ContainsKey(part.Name))
        throw new InvalidDataException($"backup part '{part.Name}' is duplicated");
      var hash = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
      if (!string.Equals(hash, part.Sha256, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException($"backup part '{part.Name}' failed its SHA-256 check");
      resultParts[part.Name] = data;
    }
    if (position != plainBytes.Length)
      throw new InvalidDataException("backup bundle has unexpected trailing data");

    return new BackupBundleContent(manifest, resultParts);
  }

  private static void EncryptStream(
    Stream plain, Stream output, byte[] key, BackupHeader header, byte[] aadPrefix)
  {
    var noncePrefix = Convert.FromBase64String(header.NoncePrefix);
    if (noncePrefix.Length != 4)
      throw new InvalidDataException("backup header nonce prefix has the wrong length");
    using var aes = new AesGcm(key, TagSize);
    var buffer = new byte[header.ChunkSize];
    var nonce = new byte[NonceSize];
    noncePrefix.CopyTo(nonce, 0);
    var index = 0UL;
    while (true)
    {
      var read = ReadFully(plain, buffer);
      if (read == 0 && index > 0)
        break;
      var ciphertext = new byte[read];
      var tag = new byte[TagSize];
      WriteIndex(nonce, index);
      var aad = ChunkAad(aadPrefix, index);
      aes.Encrypt(nonce, buffer.AsSpan(0, read), ciphertext, tag, aad);
      WriteUInt32(output, (uint)(ciphertext.Length + tag.Length));
      output.Write(ciphertext);
      output.Write(tag);
      index++;
      if (read < buffer.Length)
        break;
    }
  }

  private static void DecryptStream(
    ReadOnlySpan<byte> payload, Stream plain, byte[] key, BackupHeader header, byte[] aadPrefix)
  {
    var noncePrefix = Convert.FromBase64String(header.NoncePrefix);
    if (noncePrefix.Length != 4)
      throw new InvalidDataException("backup header nonce prefix has the wrong length");
    using var aes = new AesGcm(key, TagSize);
    var nonce = new byte[NonceSize];
    noncePrefix.CopyTo(nonce, 0);
    var offset = 0;
    var index = 0UL;
    while (offset < payload.Length)
    {
      if (payload.Length - offset < 4)
        throw new InvalidDataException("backup bundle is truncated");
      var frameLen = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(offset, 4));
      offset += 4;
      if (frameLen < TagSize || frameLen > (uint)(header.ChunkSize + TagSize) ||
          frameLen > payload.Length - offset)
        throw new InvalidDataException("backup bundle has a corrupt chunk");
      var frame = payload.Slice(offset, (int)frameLen);
      offset += (int)frameLen;
      var cipherLen = frame.Length - TagSize;
      var ciphertext = frame[..cipherLen];
      var tag = frame[cipherLen..];
      var chunk = new byte[cipherLen];
      WriteIndex(nonce, index);
      try
      {
        aes.Decrypt(nonce, ciphertext, tag, chunk, ChunkAad(aadPrefix, index));
      }
      catch (CryptographicException ex)
      {
        throw new InvalidDataException("backup bundle could not be decrypted: wrong recovery key or corrupted data", ex);
      }
      plain.Write(chunk);
      index++;
    }
    if (index == 0)
      throw new InvalidDataException("backup bundle has no encrypted payload");
  }

  private static byte[] DeriveKey(byte[] recoveryKey, string saltBase64)
  {
    var salt = Convert.FromBase64String(saltBase64);
    return HKDF.DeriveKey(HashAlgorithmName.SHA256, recoveryKey, 32, salt,
      Encoding.UTF8.GetBytes("tavms-backup-v1"));
  }

  private static byte[] ChunkAad(byte[] headerBytes, ulong index)
  {
    var aad = new byte[headerBytes.Length + 8];
    headerBytes.CopyTo(aad, 0);
    BinaryPrimitives.WriteUInt64BigEndian(aad.AsSpan(headerBytes.Length), index);
    return aad;
  }

  private static void WriteIndex(byte[] nonce, ulong index) =>
    BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), index);

  private static int ReadFully(Stream stream, byte[] buffer)
  {
    var total = 0;
    while (total < buffer.Length)
    {
      var read = stream.Read(buffer, total, buffer.Length - total);
      if (read == 0) break;
      total += read;
    }
    return total;
  }

  private static void WriteUInt32(Stream stream, uint value)
  {
    Span<byte> bytes = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
    stream.Write(bytes);
  }

  private static void ValidateKey(byte[] key)
  {
    if (key.Length != 32)
      throw new ArgumentException("the recovery key must be 32 bytes", nameof(key));
  }

  private static void SetOwnerOnly(string path)
  {
    if (OperatingSystem.IsWindows()) return;
    try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
  }
}
