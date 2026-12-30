using System.Security.Cryptography;
using System.Text;

namespace TaVms.Install;

/// <summary>The protected files of one installation root: secrets generated once and kept on
/// repeated applies, environment/component files written atomically with owner-only modes.</summary>
public sealed class SecretStore
{
  public string Root { get; }

  public SecretStore(string root) => Root = Path.GetFullPath(root);

  public string Resolve(string relativePath)
  {
    if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
      throw new ManifestException($"'{relativePath}' is not a relative path inside the installation root");
    var candidate = Path.GetFullPath(Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
    var prefix = Root.EndsWith(Path.DirectorySeparatorChar) ? Root : Root + Path.DirectorySeparatorChar;
    if (!candidate.StartsWith(prefix, StringComparison.Ordinal))
      throw new ManifestException($"'{relativePath}' escapes the installation root");
    return candidate;
  }

  public void EnsureDirectory(string relativePath, bool secret = false)
  {
    var path = Resolve(relativePath);
    // A directory that already exists may carry ACLs and modes written by an install script
    // (execute-only traversal for service users, group read for the backup task); a chmod here
    // would reset the POSIX ACL mask and lock those users out. Only a newly created directory
    // gets the default private mode.
    EnsureDirectoryPath(path, secret);
  }

  private static void EnsureDirectoryPath(string path, bool secret)
  {
    if (Directory.Exists(path)) return;
    var parent = Path.GetDirectoryName(path);
    if (!string.IsNullOrEmpty(parent)) EnsureDirectoryPath(parent, secret);
    Directory.CreateDirectory(path);
    SetDirectoryMode(path, secret);
  }

  public string EnsureSecret(string relativePath, SecretKind kind = SecretKind.Hex)
  {
    var path = Resolve(relativePath);
    if (File.Exists(path))
    {
      var existing = File.ReadAllText(path).Trim();
      // Keep the installed ownership and mode of a secret that is already there.
      if (existing.Length > 0) return existing;
    }
    var value = kind switch
    {
      SecretKind.Base64Key => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
      _ => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
    };
    WriteFile(relativePath, value + "\n", secret: true);
    return value;
  }

  public string? TryReadSecret(string relativePath)
  {
    var path = Resolve(relativePath);
    if (!File.Exists(path)) return null;
    var value = File.ReadAllText(path).Trim();
    return value.Length > 0 ? value : null;
  }

  public string ReadSecret(string relativePath) =>
    TryReadSecret(relativePath)
    ?? throw new ManifestException($"secret '{relativePath}' is missing under {Root}");

  public void WriteFile(string relativePath, string content, bool secret = true)
  {
    var path = Resolve(relativePath);
    EnsureDirectoryPath(Path.GetDirectoryName(path)!, secret);
    var bytes = new UTF8Encoding(false).GetBytes(content.ReplaceLineEndings("\n"));
    UnixFileMode? existingMode = null;
    if (File.Exists(path))
    {
      try
      {
        if (File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return;
        if (!OperatingSystem.IsWindows()) existingMode = File.GetUnixFileMode(path);
      }
      catch (IOException) { }
      catch (UnauthorizedAccessException) { }
    }
    var tmp = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
    using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    {
      stream.Write(bytes, 0, bytes.Length);
      stream.Flush(flushToDisk: true);
    }
    SetFileMode(tmp, secret);
    if (existingMode is { } mode && !OperatingSystem.IsWindows())
      File.SetUnixFileMode(tmp, mode);
    File.Move(tmp, path, overwrite: true);
    if (existingMode is { } keep && !OperatingSystem.IsWindows())
      File.SetUnixFileMode(path, keep);
    else
      SetFileMode(path, secret);
  }

  private static void SetDirectoryMode(string path, bool secret)
  {
    if (OperatingSystem.IsWindows()) return;
    try
    {
      File.SetUnixFileMode(path, secret
        ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
          UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
  }

  private static void SetFileMode(string path, bool secret)
  {
    if (OperatingSystem.IsWindows()) return;
    try
    {
      File.SetUnixFileMode(path, secret
        ? UnixFileMode.UserRead | UnixFileMode.UserWrite
        : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
  }
}

public enum SecretKind
{
  Hex,
  Base64Key,
}
