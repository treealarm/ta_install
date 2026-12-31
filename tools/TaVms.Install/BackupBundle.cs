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

/// <summary>One Node owner's consistency checkpoint and, when that owner changed during the
/// export, how its journal tail covers the interval between the snapshot and the coordinated
/// final mark.</summary>
public sealed class BackupOwnerMark
{
  public string Owner { get; set; } = "";
  /// <summary>snapshot (must not change during export), journal (tail part replays after the
  /// snapshot) or replaceable (state whose later value is not part of the backup contract).</summary>
  public string Kind { get; set; } = "";
  public bool Coordinated { get; set; }
  public string SnapshotMark { get; set; } = "";
  public string FinalMark { get; set; } = "";
  public string Detail { get; set; } = "";
}

public sealed class BackupConsistencyMarks
{
  public bool Complete { get; set; }
  /// <summary>The scheduler proved the shared maintenance barrier for this export; a bundle
  /// without that proof is never marked consistent. Site bundles only: a Node has no Site
  /// maintenance pause and proves consistency through its own owners' marks instead.</summary>
  public bool BarrierConfirmed { get; set; }
  public string BarrierAttemptId { get; set; } = "";
  public ulong BarrierVersion { get; set; }
  public string Source { get; set; } = "site";
  public string SiteIdSource { get; set; } = "ta_cfg.deployment.site_id";
  /// <summary>True only for a Node bundle whose every owner reported a coordinated mark.</summary>
  public bool OwnersCoordinated { get; set; }
  public List<BackupOwnerMark> OwnerMarks { get; set; } = [];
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
  /// <summary>site or node: which identity and layout the bundle belongs to.</summary>
  public string OwnerKind { get; set; } = "site";
  /// <summary>The site_id (site) or server_id (node) of the owner; recovery never derives it
  /// from a path or address.</summary>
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

/// <summary>One part of a bundle. Small values may be held in memory; files (database dumps,
/// settings and secrets) are hashed and encrypted by streaming so the bundle size is not bounded
/// by the process memory.</summary>
public sealed class BackupInputPart
{
  public string Name { get; }
  public string Kind { get; }
  public string? DbKey { get; }
  public byte[]? Data { get; }
  public string? FilePath { get; }

  public BackupInputPart(string name, string kind, string? dbKey, byte[] data)
  {
    Name = name;
    Kind = kind;
    DbKey = dbKey;
    Data = data;
  }

  private BackupInputPart(string name, string kind, string? dbKey, string filePath)
  {
    Name = name;
    Kind = kind;
    DbKey = dbKey;
    FilePath = filePath;
  }

  public static BackupInputPart FromFile(string name, string kind, string? dbKey, string filePath) =>
    new(name, kind, dbKey, filePath);
}

public sealed record BackupBundleContent(BackupManifest Manifest, IReadOnlyDictionary<string, byte[]> Parts);

/// <summary>
/// Encrypted Site backup bundle, format v1, shared by 47b/47d/47j:
///   magic "TAVMSBK1" + format version + plaintext JSON header (owner/site/period metadata, KDF
///   salt, nonce prefix) followed by AES-256-GCM chunks. The plaintext stream is a length-prefixed
///   manifest JSON (schema versions, part list with sizes and SHA-256, consistency marks, recovery
///   journal) followed by the part bytes in manifest order. The key is HKDF-SHA256 of the separate
///   recovery key; every chunk authenticates the header and its index, so truncation, reordering or
///   a wrong key fails loudly.
/// Both directions stream through one chunk buffer: part sizes are 64-bit and no part is ever
/// copied wholly into memory.
/// </summary>
public static class BackupBundle
{
  public const int FormatVersion = 1;
  private const int DefaultChunkSize = 1024 * 1024;
  private const int TagSize = 16;
  private const int NonceSize = 12;
  private const int CopyBufferSize = 64 * 1024;
  internal const int MaxManifestBytes = 128 * 1024 * 1024;
  internal const int MaxHeaderBytes = 16 * 1024 * 1024;
  internal static readonly byte[] Magic = Encoding.ASCII.GetBytes("TAVMSBK1");
  internal static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = true,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  /// <summary>Test seam for writing the bundle's temporary file (for example to inject ENOSPC).</summary>
  internal static Func<string, Stream> TempStreamFactory = path =>
    new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize);

  internal sealed class BackupHeader
  {
    public int FormatVersion { get; set; } = BackupBundle.FormatVersion;
    public string Algorithm { get; set; } = "AES-256-GCM";
    public int ChunkSize { get; set; } = DefaultChunkSize;
    public string OwnerKind { get; set; } = "site";
    public string OwnerId { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string InstallationId { get; set; } = "";
    public string PeriodKey { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public string Salt { get; set; } = "";
    public string NoncePrefix { get; set; } = "";
  }

  public static string Write(
    string path, byte[] recoveryKey, BackupManifest manifest, IReadOnlyList<BackupInputPart> parts,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(path);
    ValidateKey(recoveryKey);
    if (string.IsNullOrWhiteSpace(manifest.OwnerId))
      throw new ManifestException("backup bundle requires a non-empty owner id");
    if (manifest.OwnerKind == "node")
    {
      if (string.IsNullOrWhiteSpace(manifest.InstallationId))
        throw new ManifestException("a node backup bundle requires an installation id");
    }
    else if (string.IsNullOrWhiteSpace(manifest.SiteId))
      throw new ManifestException("backup bundle requires a non-empty owner id and site id");
    if (string.IsNullOrWhiteSpace(manifest.PeriodKey))
      throw new ManifestException("backup bundle requires a period key");
    ValidateConsistency(manifest.Consistency, forWrite: true, manifest.OwnerKind);

    var fullPath = Path.GetFullPath(path);
    if (File.Exists(fullPath))
      throw new ManifestException($"backup bundle '{fullPath}' already exists; a previous bundle is never overwritten");

    var builtParts = BuildParts(parts, cancellationToken);
    manifest.Parts = builtParts;
    manifest.FormatVersion = FormatVersion;

    var header = new BackupHeader
    {
      FormatVersion = FormatVersion,
      ChunkSize = DefaultChunkSize,
      OwnerKind = manifest.OwnerKind,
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
    if (manifestBytes.Length > MaxManifestBytes)
      throw new ManifestException("backup bundle manifest is too large");

    var key = DeriveKey(recoveryKey, header.Salt);
    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
    var tag = SafeTempTag(manifest.Consistency.BarrierAttemptId);
    var tmp = fullPath + $".{tag}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
    var published = false;
    try
    {
      using (var output = TempStreamFactory(tmp))
      {
        output.Write(Magic);
        WriteUInt32(output, (uint)header.FormatVersion);
        WriteUInt32(output, (uint)headerBytes.Length);
        output.Write(headerBytes);
        var encryptor = new ChunkedEncryptingWriter(output, key, header, headerBytes);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, manifestBytes.Length);
        encryptor.Write(len);
        encryptor.Write(manifestBytes);
        var buffer = new byte[CopyBufferSize];
        foreach (var part in parts)
        {
          cancellationToken.ThrowIfCancellationRequested();
          if (part.Data is not null)
          {
            encryptor.Write(part.Data);
            continue;
          }
          using var input = new FileStream(part.FilePath!, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize);
          int read;
          while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
          {
            cancellationToken.ThrowIfCancellationRequested();
            encryptor.Write(buffer.AsSpan(0, read));
          }
        }
        encryptor.Finish();
        output.Flush();
        if (output is FileStream fs) fs.Flush(flushToDisk: true);
      }
      if (File.Exists(fullPath))
        throw new ManifestException($"backup bundle '{fullPath}' already exists; a previous bundle is never overwritten");
      File.Move(tmp, fullPath);
      published = true;
      SetOwnerOnly(fullPath);
      return fullPath;
    }
    finally
    {
      if (!published && File.Exists(tmp))
        try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
  }

  internal static void ValidateConsistency(
    BackupConsistencyMarks consistency, bool forWrite, string ownerKind = "site")
  {
    if (!consistency.Complete)
    {
      if (forWrite)
        throw new ManifestException("an incomplete backup bundle is never written as successful");
      throw new InvalidDataException("backup bundle manifest marks the bundle incomplete");
    }
    if (string.Equals(ownerKind, "node", StringComparison.Ordinal))
    {
      // A Node has no Site maintenance pause: its slice is consistent only when every backed-up
      // owner reported a coordinated checkpoint (and, where needed, a complete journal tail).
      if (!consistency.OwnersCoordinated || consistency.OwnerMarks.Count == 0 ||
          consistency.OwnerMarks.Any(m =>
            string.IsNullOrWhiteSpace(m.Owner) || !m.Coordinated || string.IsNullOrWhiteSpace(m.Kind)))
      {
        if (forWrite)
          throw new ManifestException("a node backup bundle without coordinated owner marks is never written as successful");
        throw new InvalidDataException("node backup bundle consistency mark lacks coordinated owner marks");
      }
      return;
    }
    if (!consistency.BarrierConfirmed ||
        string.IsNullOrWhiteSpace(consistency.BarrierAttemptId) ||
        consistency.BarrierVersion == 0)
    {
      if (forWrite)
        throw new ManifestException("a backup bundle without a confirmed maintenance barrier is never written as successful");
      throw new InvalidDataException("backup bundle consistency mark lacks a confirmed maintenance barrier");
    }
  }

  private static List<BackupPart> BuildParts(IReadOnlyList<BackupInputPart> parts, CancellationToken ct)
  {
    var builtParts = new List<BackupPart>(parts.Count);
    var names = new HashSet<string>(StringComparer.Ordinal);
    var buffer = new byte[CopyBufferSize];
    foreach (var part in parts)
    {
      ct.ThrowIfCancellationRequested();
      if (string.IsNullOrWhiteSpace(part.Name) || !names.Add(part.Name))
        throw new ManifestException($"backup part name '{part.Name}' is empty or duplicated");
      long size;
      string sha256;
      if (part.Data is not null)
      {
        size = part.Data.LongLength;
        sha256 = Convert.ToHexString(SHA256.HashData(part.Data)).ToLowerInvariant();
      }
      else
      {
        if (string.IsNullOrWhiteSpace(part.FilePath))
          throw new ManifestException($"backup part '{part.Name}' has no data source");
        try
        {
          using var input = new FileStream(part.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize);
          using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
          size = 0;
          int read;
          while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
          {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
            size += read;
          }
          sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
          throw new ManifestException($"cannot read backup part '{part.Name}' from '{part.FilePath}': {ex.Message}", ex);
        }
      }
      builtParts.Add(new BackupPart
      {
        Name = part.Name,
        Kind = part.Kind,
        DbKey = part.DbKey,
        Size = size,
        Sha256 = sha256,
      });
    }
    return builtParts;
  }

  public static BackupBundleContent Read(string path, byte[] recoveryKey)
  {
    using var reader = BackupBundleReader.Open(path, recoveryKey);
    var resultParts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    foreach (var part in reader.Manifest.Parts)
    {
      if (part.Size > int.MaxValue)
        throw new InvalidDataException($"backup part '{part.Name}' is too large for the in-memory reader");
      using var output = new MemoryStream((int)part.Size);
      reader.CopyNextPart(output);
      resultParts[part.Name] = output.ToArray();
    }
    reader.EnsureEnd();
    return new BackupBundleContent(reader.Manifest, resultParts);
  }

  private static string SafeTempTag(string value)
  {
    var safe = new string(value.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(48).ToArray());
    return safe.Length > 0 ? safe : "bundle";
  }

  private sealed class ChunkedEncryptingWriter
  {
    private readonly Stream _output;
    private readonly AesGcm _aes;
    private readonly BackupHeader _header;
    private readonly byte[] _aadPrefix;
    private readonly byte[] _aad;
    private readonly byte[] _plainChunk;
    private readonly byte[] _cipherChunk;
    private readonly byte[] _tag = new byte[TagSize];
    private readonly byte[] _nonce = new byte[NonceSize];
    private readonly byte[] _noncePrefix;
    private int _buffered;
    private ulong _index;

    public ChunkedEncryptingWriter(Stream output, byte[] key, BackupHeader header, byte[] aadPrefix)
    {
      _output = output;
      _aes = new AesGcm(key, TagSize);
      _header = header;
      _aadPrefix = aadPrefix;
      _aad = new byte[aadPrefix.Length + 8];
      aadPrefix.CopyTo(_aad, 0);
      _plainChunk = new byte[header.ChunkSize];
      _cipherChunk = new byte[header.ChunkSize];
      _noncePrefix = Convert.FromBase64String(header.NoncePrefix);
      if (_noncePrefix.Length != 4)
        throw new InvalidDataException("backup header nonce prefix has the wrong length");
      _noncePrefix.CopyTo(_nonce, 0);
    }

    public void Write(ReadOnlySpan<byte> data)
    {
      while (data.Length > 0)
      {
        var room = _plainChunk.Length - _buffered;
        var take = Math.Min(room, data.Length);
        data[..take].CopyTo(_plainChunk.AsSpan(_buffered));
        _buffered += take;
        data = data[take..];
        if (_buffered == _plainChunk.Length)
          WriteChunk(_plainChunk.AsSpan(0, _buffered));
      }
    }

    public void Finish()
    {
      if (_buffered > 0)
        WriteChunk(_plainChunk.AsSpan(0, _buffered));
      else if (_index == 0)
        WriteChunk(ReadOnlySpan<byte>.Empty);
      _aes.Dispose();
    }

    private void WriteChunk(ReadOnlySpan<byte> plain)
    {
      WriteIndex(_nonce, _index);
      BinaryPrimitives.WriteUInt64BigEndian(_aad.AsSpan(_aadPrefix.Length), _index);
      if (plain.Length > 0)
        _aes.Encrypt(_nonce, plain, _cipherChunk.AsSpan(0, plain.Length), _tag, _aad);
      else
        _aes.Encrypt(_nonce, ReadOnlySpan<byte>.Empty, Span<byte>.Empty, _tag, _aad);
      WriteUInt32(_output, (uint)(plain.Length + TagSize));
      if (plain.Length > 0)
        _output.Write(_cipherChunk, 0, plain.Length);
      _output.Write(_tag, 0, _tag.Length);
      _index++;
      _buffered = 0;
    }
  }

  internal sealed class ChunkedDecryptingStream : Stream
  {
    private readonly Stream _inner;
    private readonly AesGcm _aes;
    private readonly int _chunkSize;
    private readonly byte[] _aadPrefix;
    private readonly byte[] _aad;
    private readonly byte[] _frame;
    private readonly byte[] _plainChunk;
    private readonly byte[] _nonce = new byte[NonceSize];
    private int _chunkPos;
    private int _chunkLen;
    private ulong _index;
    private bool _eof;

    public ChunkedDecryptingStream(Stream inner, byte[] key, BackupHeader header, byte[] aadPrefix)
    {
      _inner = inner;
      _aes = new AesGcm(key, TagSize);
      _chunkSize = header.ChunkSize;
      _aadPrefix = aadPrefix;
      _aad = new byte[aadPrefix.Length + 8];
      aadPrefix.CopyTo(_aad, 0);
      _frame = new byte[header.ChunkSize + TagSize];
      _plainChunk = new byte[header.ChunkSize];
      var noncePrefix = Convert.FromBase64String(header.NoncePrefix);
      if (noncePrefix.Length != 4)
        throw new InvalidDataException("backup header nonce prefix has the wrong length");
      noncePrefix.CopyTo(_nonce, 0);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) =>
      Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> destination)
    {
      if (destination.Length == 0) return 0;
      while (_chunkPos == _chunkLen)
      {
        if (!ReadNextChunk()) return 0;
      }
      var take = Math.Min(destination.Length, _chunkLen - _chunkPos);
      _plainChunk.AsSpan(_chunkPos, take).CopyTo(destination);
      _chunkPos += take;
      return take;
    }

    private bool ReadNextChunk()
    {
      if (_eof) return false;
      Span<byte> lenBuf = stackalloc byte[4];
      var read = ReadFullyAllowEof(lenBuf);
      if (read == 0)
      {
        _eof = true;
        if (_index == 0)
          throw new InvalidDataException("backup bundle has no encrypted payload");
        return false;
      }
      if (read != 4)
        throw new InvalidDataException("backup bundle is truncated");
      var frameLen = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
      if (frameLen < TagSize || frameLen > (uint)(_chunkSize + TagSize))
        throw new InvalidDataException("backup bundle has a corrupt chunk");
      if (ReadFullyAllowEof(_frame.AsSpan(0, (int)frameLen)) != (int)frameLen)
        throw new InvalidDataException("backup bundle is truncated");
      var cipherLen = (int)frameLen - TagSize;
      WriteIndex(_nonce, _index);
      BinaryPrimitives.WriteUInt64BigEndian(_aad.AsSpan(_aadPrefix.Length), _index);
      try
      {
        if (cipherLen > 0)
          _aes.Decrypt(_nonce, _frame.AsSpan(0, cipherLen), _frame.AsSpan(cipherLen, TagSize),
            _plainChunk.AsSpan(0, cipherLen), _aad);
        else
          _aes.Decrypt(_nonce, ReadOnlySpan<byte>.Empty, _frame.AsSpan(0, TagSize),
            Span<byte>.Empty, _aad);
      }
      catch (CryptographicException ex)
      {
        throw new InvalidDataException("backup bundle could not be decrypted: wrong recovery key or corrupted data", ex);
      }
      _chunkLen = cipherLen;
      _chunkPos = 0;
      _index++;
      return true;
    }

    private int ReadFullyAllowEof(Span<byte> destination)
    {
      var total = 0;
      while (total < destination.Length)
      {
        var read = _inner.Read(destination[total..]);
        if (read == 0) break;
        total += read;
      }
      return total;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
      if (disposing) _aes.Dispose();
      base.Dispose(disposing);
    }
  }

  internal static byte[] DeriveKey(byte[] recoveryKey, string saltBase64)
  {
    var salt = Convert.FromBase64String(saltBase64);
    return HKDF.DeriveKey(HashAlgorithmName.SHA256, recoveryKey, 32, salt,
      Encoding.UTF8.GetBytes("tavms-backup-v1"));
  }

  private static void WriteIndex(byte[] nonce, ulong index) =>
    BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), index);

  internal static bool ReadExactly(Stream stream, Span<byte> destination)
  {
    var total = 0;
    while (total < destination.Length)
    {
      var read = stream.Read(destination[total..]);
      if (read == 0) return false;
      total += read;
    }
    return true;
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

/// <summary>
/// Streaming reader of a format-v1 bundle: opens the header, decrypts and validates the manifest,
/// then hands out parts in manifest order with bounded buffers and SHA-256 verification.
/// </summary>
public sealed class BackupBundleReader : IDisposable
{
  private const int CopyBufferSize = 64 * 1024;
  private readonly FileStream _file;
  private readonly BackupBundle.ChunkedDecryptingStream _plain;
  private readonly byte[] _copyBuffer = new byte[CopyBufferSize];
  private int _nextPart;

  public BackupManifest Manifest { get; }
  public int RemainingParts => Manifest.Parts.Count - _nextPart;

  private BackupBundleReader(FileStream file, BackupBundle.ChunkedDecryptingStream plain, BackupManifest manifest)
  {
    _file = file;
    _plain = plain;
    Manifest = manifest;
  }

  public static BackupBundleReader Open(string path, byte[] recoveryKey)
  {
    ArgumentNullException.ThrowIfNull(path);
    if (recoveryKey.Length != 32)
      throw new ArgumentException("the recovery key must be 32 bytes", nameof(recoveryKey));
    FileStream file;
    try
    {
      file = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      throw new ManifestException($"cannot read backup bundle '{path}': {ex.Message}", ex);
    }
    BackupBundle.ChunkedDecryptingStream? plain = null;
    try
    {
      var magic = new byte[BackupBundle.Magic.Length];
      if (!BackupBundle.ReadExactly(file, magic) || !magic.AsSpan().SequenceEqual(BackupBundle.Magic))
        throw new InvalidDataException("not a TreeAlarm VMS backup bundle (bad magic)");
      var fixedBytes = new byte[8];
      if (!BackupBundle.ReadExactly(file, fixedBytes))
        throw new InvalidDataException("backup bundle header is truncated");
      var format = BinaryPrimitives.ReadUInt32BigEndian(fixedBytes.AsSpan(0, 4));
      if (format != BackupBundle.FormatVersion)
        throw new InvalidDataException($"unsupported backup bundle format version {format}");
      var headerLen = BinaryPrimitives.ReadUInt32BigEndian(fixedBytes.AsSpan(4, 4));
      if (headerLen > BackupBundle.MaxHeaderBytes)
        throw new InvalidDataException("backup bundle header is truncated");
      var headerBytes = new byte[headerLen];
      if (!BackupBundle.ReadExactly(file, headerBytes))
        throw new InvalidDataException("backup bundle header is truncated");
      BackupBundle.BackupHeader? header;
      try
      {
        header = JsonSerializer.Deserialize<BackupBundle.BackupHeader>(headerBytes, BackupBundle.Json);
      }
      catch (JsonException ex)
      {
        throw new InvalidDataException($"backup bundle header is invalid: {ex.Message}", ex);
      }
      if (header is null || header.FormatVersion != BackupBundle.FormatVersion ||
          header.Algorithm != "AES-256-GCM" || header.ChunkSize is <= 0 or > 16 * 1024 * 1024)
        throw new InvalidDataException("backup bundle header names an unsupported format");
      var key = BackupBundle.DeriveKey(recoveryKey, header.Salt);
      plain = new BackupBundle.ChunkedDecryptingStream(file, key, header, headerBytes);
      var manifest = ReadManifest(plain, header);
      return new BackupBundleReader(file, plain, manifest);
    }
    catch
    {
      plain?.Dispose();
      file.Dispose();
      throw;
    }
  }

  private static BackupManifest ReadManifest(Stream plain, BackupBundle.BackupHeader header)
  {
    var lenBuf = new byte[4];
    if (!BackupBundle.ReadExactly(plain, lenBuf))
      throw new InvalidDataException("backup bundle payload is incomplete");
    var manifestLen = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
    if (manifestLen <= 0)
      throw new InvalidDataException("backup bundle manifest is incomplete");
    if (manifestLen > BackupBundle.MaxManifestBytes)
      throw new InvalidDataException("backup bundle manifest is too large");
    var manifestBytes = new byte[manifestLen];
    if (!BackupBundle.ReadExactly(plain, manifestBytes))
      throw new InvalidDataException("backup bundle manifest is incomplete");
    BackupManifest manifest;
    try
    {
      manifest = JsonSerializer.Deserialize<BackupManifest>(manifestBytes, BackupBundle.Json)
        ?? throw new InvalidDataException("backup bundle manifest is empty");
    }
    catch (JsonException ex)
    {
      throw new InvalidDataException($"backup bundle manifest is invalid: {ex.Message}", ex);
    }
    if (manifest.FormatVersion != BackupBundle.FormatVersion)
      throw new InvalidDataException($"unsupported backup manifest version {manifest.FormatVersion}");
    if (!string.Equals(manifest.OwnerKind, string.IsNullOrEmpty(header.OwnerKind) ? "site" : header.OwnerKind, StringComparison.Ordinal))
      throw new InvalidDataException("backup bundle header and manifest disagree on the owner kind");
    if (manifest.OwnerKind is not ("site" or "node"))
      throw new InvalidDataException($"backup bundle names an unsupported owner kind '{manifest.OwnerKind}'");
    BackupBundle.ValidateConsistency(manifest.Consistency, forWrite: false, manifest.OwnerKind);
    if (manifest.OwnerId != header.OwnerId || manifest.SiteId != header.SiteId ||
        manifest.PeriodKey != header.PeriodKey || manifest.InstallationId != header.InstallationId)
      throw new InvalidDataException("backup bundle header and manifest disagree on owner or period");
    var names = new HashSet<string>(StringComparer.Ordinal);
    foreach (var part in manifest.Parts)
    {
      if (string.IsNullOrWhiteSpace(part.Name))
        throw new InvalidDataException("backup part name is empty");
      if (!names.Add(part.Name))
        throw new InvalidDataException($"backup part '{part.Name}' is duplicated");
      if (part.Size < 0)
        throw new InvalidDataException($"backup part '{part.Name}' has an invalid size");
    }
    return manifest;
  }

  /// <summary>Reads the next manifest part in order into <paramref name="destination"/> (or
  /// discards it for <see cref="Stream.Null"/>) and verifies its size and SHA-256.</summary>
  public BackupPart CopyNextPart(Stream destination, long? maxBytes = null, CancellationToken cancellationToken = default)
  {
    if (_nextPart >= Manifest.Parts.Count)
      throw new InvalidDataException("backup bundle has no more parts");
    var part = Manifest.Parts[_nextPart];
    if (maxBytes is { } limit && part.Size > limit)
      throw new InvalidDataException($"backup part '{part.Name}' is too large for this operation");
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var remaining = part.Size;
    while (remaining > 0)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var want = (int)Math.Min(_copyBuffer.Length, remaining);
      var read = _plain.Read(_copyBuffer, 0, want);
      if (read <= 0)
        throw new InvalidDataException($"backup part '{part.Name}' is truncated or missing");
      hash.AppendData(_copyBuffer, 0, read);
      if (!ReferenceEquals(destination, Stream.Null))
        destination.Write(_copyBuffer, 0, read);
      remaining -= read;
    }
    var sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    if (!string.Equals(sha, part.Sha256, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException($"backup part '{part.Name}' failed its SHA-256 check");
    _nextPart++;
    return part;
  }

  public void ValidateAll(CancellationToken cancellationToken = default)
  {
    while (_nextPart < Manifest.Parts.Count)
      CopyNextPart(Stream.Null, null, cancellationToken);
    EnsureEnd();
  }

  public void EnsureEnd()
  {
    if (_nextPart != Manifest.Parts.Count)
      throw new InvalidDataException("backup bundle is missing part data");
    var extra = new byte[1];
    if (_plain.Read(extra, 0, 1) > 0)
      throw new InvalidDataException("backup bundle has unexpected trailing data");
  }

  public void Dispose()
  {
    _plain.Dispose();
    _file.Dispose();
  }
}
