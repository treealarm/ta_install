using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;

namespace TaVmsHost;

// Per-slot local loopback isolation through the Windows Filtering Platform.
//
// Windows Defender Firewall does not filter loopback traffic, so another local account could
// otherwise connect to a slot's app, Dapr API or metrics ports on 127.0.0.1. Two WFP sublayers are
// installed per slot: a high-weight permit sublayer allowing the slot's service SID (and the other
// services of the same installation that legitimately use the shared infrastructure) to reach the
// slot's loopback ports, and a low-weight block sublayer denying every other local SID. A slot only
// gets its ports covered after the elevated installer has applied these filters and recorded the
// state file; the host refuses to start a second slot when that proof is missing.
internal static class WfpIsolation
{
  private static readonly Guid LayerAleAuthConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
  private static readonly Guid LayerAleAuthConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
  private static readonly Guid ConditionIpRemoteAddress = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
  private static readonly Guid ConditionIpRemotePort = new("c35a604d-d22b-4e1a-91b4-68f674ee674b");
  private static readonly Guid ConditionAleUserId = new("af043a0a-b34d-4f86-979c-c90371af6e66");

  private const uint FwpActionPermit = 0x00001002;
  private const uint FwpActionBlock = 0x00001001;
  private const uint FwpMatchEqual = 0;
  private const uint FwpUint16 = 2;
  private const uint FwpUint32 = 3;
  private const uint FwpByteArray16 = 11;
  private const uint FwpSid = 13;
  private const int FilterBufferSize = 256;
  private const int ConditionSize = 40;

  public static string StatePath(StackConfig config) =>
    Path.Combine(config.Data, "windows", "wfp-filters.json");

  public sealed class WfpState
  {
    public string InstallationId { get; set; } = "";
    public string Slot { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public List<Guid> PermitFilters { get; set; } = [];
    public List<Guid> BlockFilters { get; set; } = [];
    public List<Guid> PermitSubLayers { get; set; } = [];
    public List<Guid> BlockSubLayers { get; set; } = [];
    public List<string> PermitSids { get; set; } = [];
    public List<int> Ports { get; set; } = [];
  }

  public sealed record PortRule(int Port, IReadOnlyList<string> PermitServiceNames);

  public static string Apply(
    string statePath, string installationId, string slot, string serviceName,
    IEnumerable<PortRule> rules)
  {
    if (!OperatingSystem.IsWindows())
      throw new PlatformNotSupportedException("WFP isolation is only available on Windows");
    var baseSids = new List<string>
    {
      new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
      new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value,
    };
    string RequireOwnSid(string name) => ResolveServiceSid(name);
    bool TryOtherSid(string name, out string sid)
    {
      if (string.Equals(name, serviceName, StringComparison.OrdinalIgnoreCase))
      {
        sid = RequireOwnSid(name);
        return true;
      }
      try { sid = ResolveServiceSid(name); return true; }
      catch (IdentityNotMappedException) { sid = ""; return false; }
      catch (SystemException) { sid = ""; return false; }
    }
    var ruleList = rules
      .GroupBy(r => r.Port)
      .Select(g =>
      {
        var names = new List<string>();
        foreach (var name in g.SelectMany(r => r.PermitServiceNames).Distinct(StringComparer.OrdinalIgnoreCase))
        {
          if (TryOtherSid(name, out var sid) && sid.Length > 0) names.Add(sid);
          else if (string.Equals(name, serviceName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"cannot resolve the service SID of {name}");
        }
        return (Port: g.Key, Sids: baseSids.Concat(names).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
      })
      .OrderBy(r => r.Port)
      .ToList();
    var portList = ruleList.Select(r => r.Port).ToList();
    var sids = ruleList.SelectMany(r => r.Sids).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // Remove a previous generation of this slot's filters first, so a repeated install is safe.
    if (File.Exists(statePath))
      Remove(statePath);

    var state = new WfpState
    {
      InstallationId = installationId,
      Slot = slot,
      ServiceName = serviceName,
      PermitSids = sids,
      Ports = portList,
    };
    var permitSubLayer = DeterministicGuid($"tavms-wfp|{installationId}|{slot}|permit");
    var blockSubLayer = DeterministicGuid($"tavms-wfp|{installationId}|{slot}|block");
    state.PermitSubLayers.Add(permitSubLayer);
    state.BlockSubLayers.Add(blockSubLayer);

    OnWindows(() =>
    {
      Check(FwpmEngineOpen0(IntPtr.Zero, 10 /* RPC_C_AUTHN_WINNT */, IntPtr.Zero, IntPtr.Zero, out var engine),
        "FwpmEngineOpen0");
      var allocated = new List<IntPtr>();
      try
      {
        Check(FwpmTransactionBegin0(engine, 0), "FwpmTransactionBegin0");
        try
        {
          AddSubLayer(engine, permitSubLayer, 0x8000, $"TreeAlarm VMS {slot} permit");
          AddSubLayer(engine, blockSubLayer, 0x1000, $"TreeAlarm VMS {slot} block");

          var sidCache = sids.ToDictionary(s => s, Sids, StringComparer.OrdinalIgnoreCase);
          foreach (var rule in ruleList)
          {
            var port = rule.Port;
            var sidsBytes = rule.Sids.Select(s => sidCache[s]).ToList();
            foreach (var layer in new[] { (LayerAleAuthConnectV4, false), (LayerAleAuthConnectV6, true) })
            {
              foreach (var sid in sidsBytes)
              {
                var key = DeterministicGuid($"tavms-wfp|{installationId}|{slot}|permit|{layer.Item2}|{port}|{sid.Key}");
                AddFilter(engine, key, permitSubLayer, FwpActionPermit, layer.Item1, layer.Item2, port, sid.Bytes, allocated);
                state.PermitFilters.Add(key);
              }
              var blockKey = DeterministicGuid($"tavms-wfp|{installationId}|{slot}|block|{layer.Item2}|{port}");
              AddFilter(engine, blockKey, blockSubLayer, FwpActionBlock, layer.Item1, layer.Item2, port, null, allocated);
              state.BlockFilters.Add(blockKey);
            }
          }
          Check(FwpmTransactionCommit0(engine), "FwpmTransactionCommit0");
        }
        catch
        {
          FwpmTransactionAbort0(engine);
          throw;
        }
      }
      finally
      {
        foreach (var ptr in allocated) Marshal.FreeHGlobal(ptr);
        FwpmEngineClose0(engine);
      }
      Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
      var tmp = statePath + ".tmp";
      File.WriteAllText(tmp, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }) + "\n");
      File.Move(tmp, statePath, overwrite: true);
      return 0;
    }, out _, out var error);
    if (error is not null) throw new InvalidOperationException(error);
    return statePath;
  }

  private sealed record SidValue(string Key, byte[] Bytes);

  private static SidValue Sids(string sidString)
  {
    var sid = new SecurityIdentifier(sidString);
    var bytes = new byte[sid.BinaryLength];
    sid.GetBinaryForm(bytes, 0);
    return new SidValue(sidString, bytes);
  }

  public static void Remove(string statePath)
  {
    if (!File.Exists(statePath)) return;
    if (!OperatingSystem.IsWindows())
      throw new PlatformNotSupportedException("WFP isolation is only available on Windows");
    var state = JsonSerializer.Deserialize<WfpState>(File.ReadAllText(statePath))
      ?? throw new InvalidDataException($"{statePath}: empty WFP state");
    OnWindows(() =>
    {
      Check(FwpmEngineOpen0(IntPtr.Zero, 10, IntPtr.Zero, IntPtr.Zero, out var engine), "FwpmEngineOpen0");
      try
      {
        Check(FwpmTransactionBegin0(engine, 0), "FwpmTransactionBegin0");
        try
        {
          foreach (var key in state.PermitFilters.Concat(state.BlockFilters))
          {
            var guid = key;
            var rc = FwpmFilterDeleteByKey0(engine, ref guid);
            if (!IsNotFoundOrOk(rc))
              throw new Win32Exception(unchecked((int)rc), $"FwpmFilterDeleteByKey0 {key}");
          }
          foreach (var key in state.PermitSubLayers.Concat(state.BlockSubLayers))
          {
            var guid = key;
            var rc = FwpmSubLayerDeleteByKey0(engine, ref guid);
            if (!IsNotFoundOrOk(rc))
              throw new Win32Exception(unchecked((int)rc), $"FwpmSubLayerDeleteByKey0 {key}");
          }
          Check(FwpmTransactionCommit0(engine), "FwpmTransactionCommit0");
        }
        catch
        {
          FwpmTransactionAbort0(engine);
          throw;
        }
      }
      finally
      {
        FwpmEngineClose0(engine);
      }
      File.Delete(statePath);
      return 0;
    }, out _, out var error);
    if (error is not null) throw new InvalidOperationException(error);
  }

  // FWP_E_* object-not-found codes live in 0x80320001..0x80320008 (0x80320009 is ALREADY_EXISTS);
  // any of the not-found range means the object was already gone (interrupted install, WFP reset,
  // or repeated apply).
  private static bool IsNotFoundOrOk(uint status) => status == 0 || (status >= 0x80320001 && status <= 0x80320008);

  private static string ResolveServiceSid(string serviceName)
  {
    var account = new NTAccount("NT SERVICE", serviceName);
    var sid = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
    return sid.Value;
  }

  private static Guid DeterministicGuid(string input)
  {
    var hash = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(input));
    return new Guid(hash);
  }

  private static void AddSubLayer(IntPtr engine, Guid key, ushort weight, string displayName)
  {
    var name = Marshal.StringToHGlobalUni(displayName);
    var desc = Marshal.StringToHGlobalUni(displayName);
    var buffer = Marshal.AllocHGlobal(72);
    try
    {
      Span<byte> zeros = stackalloc byte[72];
      Marshal.Copy(zeros.ToArray(), 0, buffer, 72);
      CopyGuid(key, buffer, 0);
      Marshal.WriteIntPtr(buffer, 16, name);
      Marshal.WriteIntPtr(buffer, 24, desc);
      Marshal.WriteInt32(buffer, 32, 0);
      Marshal.WriteIntPtr(buffer, 40, IntPtr.Zero);
      Marshal.WriteInt32(buffer, 48, 0);
      Marshal.WriteIntPtr(buffer, 56, IntPtr.Zero);
      Marshal.WriteInt16(buffer, 64, unchecked((short)weight));
      Check(FwpmSubLayerAdd0(engine, buffer, IntPtr.Zero), $"FwpmSubLayerAdd0 {displayName}");
    }
    finally
    {
      Marshal.FreeHGlobal(buffer);
      Marshal.FreeHGlobal(name);
      Marshal.FreeHGlobal(desc);
    }
  }

  private static void AddFilter(
    IntPtr engine, Guid key, Guid subLayerKey, uint action, Guid layerKey, bool ipv6, int port,
    byte[]? sid, List<IntPtr> allocated)
  {
    var conditionCount = sid is null ? 2 : 3;
    var conditions = Marshal.AllocHGlobal(ConditionSize * conditionCount);
    allocated.Add(conditions);
    Span<byte> zeroCond = stackalloc byte[ConditionSize];
    for (var i = 0; i < conditionCount; i++)
      Marshal.Copy(zeroCond.ToArray(), 0, conditions + i * ConditionSize, ConditionSize);

    // 1. remote address: 127.0.0.1 (host byte order) or ::1.
    WriteCondition(conditions, 0, ConditionIpRemoteAddress,
      ipv6 ? FwpByteArray16 : FwpUint32, ipv6 ? 0u : 0x7F000001u, ipv6, sid: null, allocated);
    // 2. remote port.
    WriteCondition(conditions, ConditionSize, ConditionIpRemotePort, FwpUint16, (uint)port, false, null, allocated);
    // 3. user SID, for the permit filters only.
    if (sid is not null)
      WriteCondition(conditions, ConditionSize * 2, ConditionAleUserId, FwpSid, 0, false, sid, allocated);

    var buffer = Marshal.AllocHGlobal(FilterBufferSize);
    allocated.Add(buffer);
    var zeros = new byte[FilterBufferSize];
    Marshal.Copy(zeros, 0, buffer, FilterBufferSize);
    CopyGuid(key, buffer, 0);
    var name = Marshal.StringToHGlobalUni($"TreeAlarm VMS {key}");
    allocated.Add(name);
    Marshal.WriteIntPtr(buffer, 16, name);
    Marshal.WriteIntPtr(buffer, 24, IntPtr.Zero);
    Marshal.WriteInt32(buffer, 32, 0);
    Marshal.WriteIntPtr(buffer, 40, IntPtr.Zero);
    Marshal.WriteInt32(buffer, 48, 0);
    Marshal.WriteIntPtr(buffer, 56, IntPtr.Zero);
    CopyGuid(layerKey, buffer, 64);
    CopyGuid(subLayerKey, buffer, 80);
    Marshal.WriteInt32(buffer, 96, (int)FwpUint16);
    Marshal.WriteInt16(buffer, 104, unchecked((short)0xFFFF));
    Marshal.WriteInt32(buffer, 112, conditionCount);
    Marshal.WriteIntPtr(buffer, 120, conditions);
    Marshal.WriteInt32(buffer, 128, unchecked((int)action));
    Check(FwpmFilterAdd0(engine, buffer, IntPtr.Zero, out _), $"FwpmFilterAdd0 {key}");
  }

  private static void WriteCondition(
    IntPtr conditions, int offset, Guid fieldKey, uint valueType, uint value, bool ipv6,
    byte[]? sid, List<IntPtr> allocated)
  {
    CopyGuid(fieldKey, conditions + offset, 0);
    Marshal.WriteInt32(conditions, offset + 16, (int)FwpMatchEqual);
    Marshal.WriteInt32(conditions, offset + 24, (int)valueType);
    if (sid is not null)
    {
      var sidPtr = Marshal.AllocHGlobal(sid.Length);
      allocated.Add(sidPtr);
      Marshal.Copy(sid, 0, sidPtr, sid.Length);
      Marshal.WriteIntPtr(conditions, offset + 32, sidPtr);
    }
    else if (ipv6)
    {
      var address = Marshal.AllocHGlobal(16);
      allocated.Add(address);
      var bytes = new byte[16];
      bytes[15] = 1;
      Marshal.Copy(bytes, 0, address, 16);
      Marshal.WriteIntPtr(conditions, offset + 32, address);
    }
    else if (valueType == FwpUint16)
    {
      Marshal.WriteInt16(conditions, offset + 32, unchecked((short)(ushort)value));
    }
    else
    {
      Marshal.WriteInt32(conditions, offset + 32, unchecked((int)value));
    }
  }

  private static void CopyGuid(Guid value, IntPtr buffer, int offset) =>
    Marshal.Copy(value.ToByteArray(), 0, buffer + offset, 16);

  private static void Check(uint status, string what)
  {
    if (status != 0)
      throw new Win32Exception(unchecked((int)status), $"{what} failed with 0x{status:X8}");
  }

  private static bool OnWindows(Func<int> action, out int result, out string? error)
  {
    error = null;
    result = 0;
    try
    {
      result = action();
      return true;
    }
    catch (Exception ex)
    {
      error = ex.Message;
      return false;
    }
  }

  [DllImport("fwpuclnt.dll")]
  private static extern uint FwpmEngineOpen0(IntPtr serverName, uint authnService, IntPtr authIdentity, IntPtr session, out IntPtr engine);

  [DllImport("fwpuclnt.dll")]
  private static extern uint FwpmEngineClose0(IntPtr engine);

  [DllImport("fwpuclnt.dll")]
  private static extern uint FwpmTransactionBegin0(IntPtr engine, uint flags);

  [DllImport("fwpuclnt.dll")]
  private static extern uint FwpmTransactionCommit0(IntPtr engine);

  [DllImport("fwpuclnt.dll")]
  private static extern uint FwpmTransactionAbort0(IntPtr engine);

  [DllImport("fwpuclnt.dll")]
  private static extern uint FwpmSubLayerAdd0(IntPtr engine, IntPtr subLayer, IntPtr sd);

  [DllImport("fwpuclnt.dll")]
  private static extern uint FwpmSubLayerDeleteByKey0(IntPtr engine, ref Guid key);

  [DllImport("fwpuclnt.dll")]
  private static extern uint FwpmFilterAdd0(IntPtr engine, IntPtr filter, IntPtr sd, out ulong id);

  [DllImport("fwpuclnt.dll")]
  private static extern uint FwpmFilterDeleteByKey0(IntPtr engine, ref Guid key);
}
