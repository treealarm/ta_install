using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaVms.Install;

/// <summary>
/// The host-wide registry of installations, their reserved names/ports/paths and the journal of
/// operations in flight. It stores no secrets. One file per host (or per test/development root),
/// changed only under an exclusive lock and replaced atomically.
/// </summary>
public sealed class HostRegistryDocument
{
  public const int CurrentVersion = 1;

  public int FormatVersion { get; set; } = CurrentVersion;
  public List<RegistryInstallation> Installations { get; set; } = [];
  public List<RegistryReservation> Reservations { get; set; } = [];
  public List<RegistryOperation> Operations { get; set; } = [];

  public HostRegistryDocument Clone() => new()
  {
    FormatVersion = FormatVersion,
    Installations = Installations.Select(i => new RegistryInstallation
    {
      InstallationId = i.InstallationId,
      Profile = i.Profile,
      State = i.State,
      Instances = i.Instances.Select(n => new RegistryInstance
      {
        Role = n.Role,
        LocalName = n.LocalName,
        Slot = n.Slot,
        ServerId = n.ServerId,
        Contour = n.Contour,
      }).ToList(),
    }).ToList(),
    Reservations = Reservations.Select(r => new RegistryReservation
    {
      OwnerInstallationId = r.OwnerInstallationId,
      OperationId = r.OperationId,
      InstanceKey = r.InstanceKey,
      Kind = r.Kind,
      Value = r.Value,
    }).ToList(),
    Operations = Operations.Select(o => new RegistryOperation
    {
      OperationId = o.OperationId,
      Kind = o.Kind,
      InstallationId = o.InstallationId,
      Root = o.Root,
      State = o.State,
      StagingDir = o.StagingDir,
      CreatedInstallation = o.CreatedInstallation,
    }).ToList(),
  };

  public IEnumerable<RegistryReservation> ActiveReservations =>
    Reservations.Where(r => r.OperationId is null ||
      Operations.Any(o => o.OperationId == r.OperationId && o.State == RegistryOperation.Preparing));

  public bool SlotTaken(string slot) =>
    ActiveReservations.Any(r => r.Kind == ReservationKinds.Slot && r.Value == slot);

  public bool InstallationIdTaken(string id, string? exceptInstallationId = null) =>
    ActiveReservations.Any(r => r.Kind == ReservationKinds.InstallationId && r.Value == id &&
      !string.Equals(r.OwnerInstallationId, exceptInstallationId, StringComparison.Ordinal));

  public bool PortTaken(int port) =>
    ActiveReservations.Any(r =>
      (r.Kind == ReservationKinds.Port && int.TryParse(r.Value, out var p) && p == port) ||
      (r.Kind == ReservationKinds.PortBlock && int.TryParse(r.Value, out var b) &&
       port >= b && port < b + ResourcePlanner.PortBlockSize));

  public bool PortBlockOverlaps(int blockBase) =>
    ActiveReservations.Any(r =>
      (r.Kind == ReservationKinds.PortBlock && int.TryParse(r.Value, out var b) &&
       blockBase < b + ResourcePlanner.PortBlockSize && b < blockBase + ResourcePlanner.PortBlockSize) ||
      (r.Kind == ReservationKinds.Port && int.TryParse(r.Value, out var port) &&
       port >= blockBase && port < blockBase + ResourcePlanner.PortBlockSize));

  public bool PathTaken(string path, string? exceptInstallationId = null)
  {
    var candidate = NormalizePath(path);
    return ActiveReservations.Any(r =>
      r.Kind == ReservationKinds.Path &&
      !string.Equals(r.OwnerInstallationId, exceptInstallationId, StringComparison.Ordinal) &&
      PathsOverlap(candidate, NormalizePath(r.Value)));
  }

  public bool NameTaken(string? namespaceName, string value)
  {
    var kind = string.IsNullOrEmpty(namespaceName) ? ReservationKinds.Name : $"{ReservationKinds.Name}:{namespaceName}";
    return ActiveReservations.Any(r => r.Kind == kind && string.Equals(r.Value, value, StringComparison.OrdinalIgnoreCase));
  }

  public bool DatabaseTaken(string database) =>
    ActiveReservations.Any(r => r.Kind == ReservationKinds.Database &&
      string.Equals(r.Value, database, StringComparison.OrdinalIgnoreCase));

  public bool DatabaseRoleTaken(string role) =>
    ActiveReservations.Any(r => r.Kind == ReservationKinds.DatabaseRole &&
      string.Equals(r.Value, role, StringComparison.OrdinalIgnoreCase));

  public bool VhostTaken(string vhost) =>
    ActiveReservations.Any(r => r.Kind == ReservationKinds.Vhost &&
      string.Equals(r.Value, vhost, StringComparison.OrdinalIgnoreCase));

  public bool BrokerUserTaken(string user) =>
    ActiveReservations.Any(r => r.Kind == ReservationKinds.BrokerUser &&
      string.Equals(r.Value, user, StringComparison.OrdinalIgnoreCase));

  public string FirstFreeSlot()
  {
    for (var n = 1; n < 100_000; n++)
    {
      var slot = $"ta{n}";
      if (!SlotTaken(slot)) return slot;
    }
    throw new ManifestException("no free host slot ta<N> remains");
  }

  public int FirstFreePortBlock()
  {
    for (var basePort = ResourcePlanner.PortRangeStart;
         basePort + ResourcePlanner.PortBlockSize <= ResourcePlanner.PortRangeEndExclusive;
         basePort += ResourcePlanner.PortBlockSize)
    {
      if (!PortBlockOverlaps(basePort)) return basePort;
    }
    throw new ManifestException(
      $"no free port block of {ResourcePlanner.PortBlockSize} in " +
      $"{ResourcePlanner.PortRangeStart}..{ResourcePlanner.PortRangeEndExclusive - 1}");
  }

  internal static string NormalizePath(string path) =>
    path.Replace('\\', '/').TrimEnd('/');

  internal static bool PathsOverlap(string left, string right) =>
    string.Equals(left, right, StringComparison.OrdinalIgnoreCase) ||
    left.StartsWith(right + "/", StringComparison.OrdinalIgnoreCase) ||
    right.StartsWith(left + "/", StringComparison.OrdinalIgnoreCase);
}

public sealed class RegistryInstallation
{
  public string InstallationId { get; set; } = "";
  public string? Profile { get; set; }
  public string State { get; set; } = "active";
  public List<RegistryInstance> Instances { get; set; } = [];
}

public sealed class RegistryInstance
{
  public string Role { get; set; } = "";
  public string LocalName { get; set; } = "";
  public string Slot { get; set; } = "";
  public string? ServerId { get; set; }
  public string? Contour { get; set; }
}

public sealed class RegistryReservation
{
  public string OwnerInstallationId { get; set; } = "";
  public string? OperationId { get; set; }
  public string? InstanceKey { get; set; }
  public string Kind { get; set; } = "";
  public string Value { get; set; } = "";
}

public sealed class RegistryOperation
{
  public const string Preparing = "preparing";
  public const string Committed = "committed";
  public const string Aborted = "aborted";

  public string OperationId { get; set; } = "";
  public string Kind { get; set; } = "";
  public string InstallationId { get; set; } = "";

  /// <summary>Canonical absolute installation root the operation writes to. Recovery may only
  /// touch operations bound to its own root.</summary>
  public string? Root { get; set; }

  public string State { get; set; } = Preparing;
  public string? StagingDir { get; set; }
  public bool CreatedInstallation { get; set; }
}

public static class ReservationKinds
{
  public const string InstallationId = "installation-id";
  public const string Slot = "slot";
  public const string Port = "port";
  public const string PortBlock = "port-block";
  public const string Path = "path";
  public const string Name = "name";
  public const string Database = "database";
  public const string DatabaseRole = "database-role";
  public const string Vhost = "vhost";
  public const string BrokerUser = "broker-user";
  public const string KeycloakRealm = "keycloak-realm";
  public const string KeycloakClient = "keycloak-client";
}

/// <summary>The registry file and its lock file. The lock combines an in-process semaphore with an
/// OS file lock, so it serializes different threads and different processes.</summary>
public static class HostRegistry
{
  private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> ProcessLocks =
    new(StringComparer.Ordinal);

  private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> OperationLocks =
    new(StringComparer.Ordinal);

  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  public static string FileName => "registry.json";
  public static string LockName => "registry.lock";

  public static string FilePath(string directory) => Path.Combine(directory, FileName);
  public static string LockPath(string directory) => Path.Combine(directory, LockName);
  public static string OperationsDir(string directory) => Path.Combine(directory, "operations");
  public static string OperationLockPath(string directory, string operationId) =>
    Path.Combine(OperationsDir(directory), operationId + ".lock");

  /// <summary>Non-blocking inter-process ownership of one operation. The apply process holds it
  /// from before the operation is recorded until it commits or fails; a recover process takes it
  /// only for an operation whose owner is gone (a crash) and never touches a live operation.</summary>
  public static IDisposable? TryAcquireOperationLock(string directory, string operationId)
  {
    if (string.IsNullOrWhiteSpace(operationId) ||
        operationId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
      throw new ManifestException($"invalid operation id '{operationId}'");
    Directory.CreateDirectory(OperationsDir(directory));
    var path = OperationLockPath(directory, operationId);
    var gate = OperationLocks.GetOrAdd(Path.GetFullPath(path), _ => new SemaphoreSlim(1, 1));
    if (!gate.Wait(0)) return null;
    try
    {
      var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      return new OperationLease(stream, gate);
    }
    catch (IOException)
    {
      gate.Release();
      return null;
    }
    catch
    {
      gate.Release();
      throw;
    }
  }

  public static HostRegistryDocument Load(string directory)
  {
    var path = FilePath(directory);
    if (!File.Exists(path)) return new HostRegistryDocument();
    return ParseJson(File.ReadAllText(path), path);
  }

  public static HostRegistryDocument ParseJson(string json, string source)
  {
    try
    {
      var document = JsonSerializer.Deserialize<HostRegistryDocument>(json, Json)
        ?? new HostRegistryDocument();
      if (document.FormatVersion != HostRegistryDocument.CurrentVersion)
        throw new ManifestException(
          $"{source}: unsupported host registry formatVersion {document.FormatVersion}");
      return document;
    }
    catch (JsonException ex)
    {
      throw new ManifestException($"{source}: invalid host registry: {ex.Message}", ex);
    }
  }

  public static void Save(string directory, HostRegistryDocument document)
  {
    Directory.CreateDirectory(directory);
    var path = FilePath(directory);
    var tmp = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
    var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Json);
    using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    {
      stream.Write(bytes, 0, bytes.Length);
      stream.WriteByte((byte)'\n');
      stream.Flush(flushToDisk: true);
    }
    File.Move(tmp, path, overwrite: true);
  }

  /// <summary>Serializes two applies to the same canonical root for their whole duration, so a
  /// concurrent auto-named apply waits and then reuses the installation the first one created
  /// instead of allocating a second installation with a second set of slots.</summary>
  public static IDisposable AcquireRootApplyLock(
    string registryDir, string canonicalRoot, TimeSpan? timeout = null)
  {
    var directory = Path.Combine(registryDir, "roots");
    Directory.CreateDirectory(directory);
    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRoot)))
      .ToLowerInvariant();
    var path = Path.Combine(directory, hash + ".lock");
    var limit = timeout ?? TimeSpan.FromMinutes(5);
    var gate = ProcessLocks.GetOrAdd(Path.GetFullPath(path), _ => new SemaphoreSlim(1, 1));
    if (!gate.Wait(limit))
      throw new ManifestException(
        $"{path}: could not acquire the root apply lock within the timeout; another apply for '{canonicalRoot}' is still running");
    try
    {
      var deadline = DateTime.UtcNow + limit;
      while (true)
      {
        try
        {
          var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
          return new RegistryLease(stream, gate);
        }
        catch (IOException) when (DateTime.UtcNow < deadline)
        {
          Thread.Sleep(25);
        }
        catch (IOException ex)
        {
          throw new ManifestException(
            $"{path}: could not acquire the root apply lock within the timeout: {ex.Message}", ex);
        }
      }
    }
    catch
    {
      gate.Release();
      throw;
    }
  }

  public static IDisposable AcquireLock(string directory, TimeSpan? timeout = null)
  {
    Directory.CreateDirectory(directory);
    var path = LockPath(directory);
    var limit = timeout ?? TimeSpan.FromSeconds(30);
    var gate = ProcessLocks.GetOrAdd(Path.GetFullPath(path), _ => new SemaphoreSlim(1, 1));
    if (!gate.Wait(limit))
      throw new ManifestException($"{path}: could not acquire the in-process registry lock within the timeout");
    try
    {
      var deadline = DateTime.UtcNow + limit;
      while (true)
      {
        try
        {
          var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
          return new RegistryLease(stream, gate);
        }
        catch (IOException) when (DateTime.UtcNow < deadline)
        {
          Thread.Sleep(25);
        }
        catch (IOException ex)
        {
          throw new ManifestException($"{path}: could not acquire the host registry lock within the timeout: {ex.Message}", ex);
        }
      }
    }
    catch
    {
      gate.Release();
      throw;
    }
  }

  private sealed class RegistryLease(FileStream stream, SemaphoreSlim gate) : IDisposable
  {
    private int _disposed;

    public void Dispose()
    {
      if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
      stream.Dispose();
      gate.Release();
    }
  }

  private sealed class OperationLease(FileStream stream, SemaphoreSlim gate) : IDisposable
  {
    private int _disposed;

    public void Dispose()
    {
      if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
      stream.Dispose();
      gate.Release();
    }
  }

  public static T WithLock<T>(string directory, Func<HostRegistryDocument, T> action, TimeSpan? timeout = null)
  {
    using var lease = AcquireLock(directory, timeout);
    var document = Load(directory);
    var result = action(document);
    Save(directory, document);
    return result;
  }

  public static T ReadLocked<T>(string directory, Func<HostRegistryDocument, T> action, TimeSpan? timeout = null)
  {
    using var lease = AcquireLock(directory, timeout);
    return action(Load(directory));
  }

  public static void WithLock(string directory, Action<HostRegistryDocument> action, TimeSpan? timeout = null)
  {
    using var lease = AcquireLock(directory, timeout);
    var document = Load(directory);
    action(document);
    Save(directory, document);
  }
}
