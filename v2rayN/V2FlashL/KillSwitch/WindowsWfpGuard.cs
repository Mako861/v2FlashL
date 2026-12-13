using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace V2FlashL.KillSwitch;

/// <summary>
/// Windows hard kill switch implemented with a WFP dynamic session. While the
/// process is alive the session filters only permit loopback, the TUN interface,
/// the Mihomo process, LAN and optionally DHCP; everything else is blocked.
/// A dynamic session disappears when the owner exits, which restores networking
/// after a crash. WFP enforcement needs a real Windows run with administrator
/// rights (docs/hard-kill-switch.md).
/// </summary>
public sealed class WindowsWfpGuard : IEgressGuard
{
    private const uint RpcAuthnWinnt = 10;
    private const uint SessionFlagDynamic = 1;
    private const uint ErrorSuccess = 0;
    private const string DisplayName = "v2FlashL hard kill switch";

    private static readonly Guid LayerConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
    private static readonly Guid LayerConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
    private static readonly Guid CondAppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
    private static readonly Guid CondRemoteAddress = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
    private static readonly Guid CondLocalInterface = new("4cd62a49-59c3-4969-b7f3-bda5d32890a4");
    private static readonly Guid CondIpProtocol = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7");
    private static readonly Guid CondRemotePort = new("c35a604d-d22b-4e1a-91b4-68f674ee674b");

    private const uint FwpMatchEqual = 0;
    private const uint FwpActionFlagTerminating = 0x00001000;
    private const uint FwpActionBlock = FwpActionFlagTerminating | 0x1;
    private const uint FwpActionPermit = FwpActionFlagTerminating | 0x2;

    // FWP_UINT8 weights select non-overlapping ranges (0–15). Within our
    // sublayer WFP evaluates a matching permit before the catch-all block.
    private const byte PermitWeight = 0x0F;
    private const byte BlockWeight = 0x01;
    private const uint FwpUint8 = 1;
    private const uint FwpUint16 = 2;
    private const uint FwpUint64 = 4;
    private const uint FwpByteBlobType = 12;
    private const uint FwpV4AddrMask = 0x100;
    private const uint FwpV6AddrMask = 0x101;

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private IntPtr _engine;
    private volatile bool _armed;

    public bool IsArmed => _armed;
    public string PlatformName => "windows/wfp";

    public async Task<EgressGuardResult> ArmAsync(EgressGuardOptions options)
    {
        await Gate.WaitAsync();
        try
        {
            return ArmCore(options);
        }
        finally
        {
            Gate.Release();
        }
    }

    private EgressGuardResult ArmCore(EgressGuardOptions options)
    {
        if (!OperatingSystem.IsWindows())
        {
            return EgressGuardResult.Failure("WFP guard is only available on Windows");
        }
        if (!IsAdministrator())
        {
            return EgressGuardResult.Failure("hard kill switch requires administrator rights");
        }

        // Never stack sessions: retain the old handle if closing it fails.
        if (_engine != IntPtr.Zero)
        {
            if (TryCloseEngine() is { } closeError)
            {
                return EgressGuardResult.Failure(closeError);
            }
            GuardMarker.Delete();
        }

        var transactionOpen = false;
        try
        {
            // The TUN interface and executable can be absent after a crash.
            // Omit unavailable permits, but fail if an actual filter add fails.
            var hasTun = ConvertInterfaceAliasToLuid(options.TunDeviceName, out var tunLuid) == ErrorSuccess && tunLuid != 0;
            var session = new FwpmSession0
            {
                displayData = new() { name = DisplayName },
                flags = SessionFlagDynamic,
                txnWaitTimeoutInMSec = 5000,
            };
            EnsureSuccess(FwpmEngineOpen0(null, RpcAuthnWinnt, IntPtr.Zero, in session, out var engine), nameof(FwpmEngineOpen0));
            _engine = engine;

            // Neither IPv4 nor IPv6 may go live before the whole ruleset succeeds.
            EnsureSuccess(FwpmTransactionBegin0(_engine, 0), nameof(FwpmTransactionBegin0));
            transactionOpen = true;
            var subLayer = new FwpmSubLayer0
            {
                subLayerKey = Guid.NewGuid(),
                displayData = new() { name = DisplayName },
                weight = 0x0F,
            };
            EnsureSuccess(FwpmSubLayerAdd0(_engine, in subLayer, IntPtr.Zero), nameof(FwpmSubLayerAdd0));

            if (hasTun)
            {
                AddPermitForTun(tunLuid, subLayer.subLayerKey);
            }
            AddPermitForApp(options.MihomoPath, subLayer.subLayerKey);
            AddPermitsForAddresses(subLayer.subLayerKey, options);
            AddBlockAll(subLayer.subLayerKey);
            EnsureSuccess(FwpmTransactionCommit0(_engine), nameof(FwpmTransactionCommit0));
            transactionOpen = false;

            _armed = true;
            GuardMarker.Write();
            return EgressGuardResult.Success("WFP guard armed");
        }
        catch (Exception ex)
        {
            var message = ex is Win32Exception ? ex.Message : $"WFP guard failed: {ex.GetType().Name}";
            var abortError = transactionOpen
                ? TryWfpCleanup(() => FwpmTransactionAbort0(_engine), nameof(FwpmTransactionAbort0))
                : null;
            if (TryCloseEngine() is { } closeError)
            {
                if (abortError is not null)
                {
                    message += $"; {abortError}";
                }
                message += $"; {closeError}";
            }
            return EgressGuardResult.Failure(message);
        }
    }

    public Task<EgressGuardResult> DisarmAsync() => RemoveGuardAsync("WFP guard already disarmed");

    // A previous process's dynamic WFP session is gone; only its marker can remain.
    public Task<EgressGuardResult> RecoverStaleAsync() => RemoveGuardAsync("no stale WFP session");

    private async Task<EgressGuardResult> RemoveGuardAsync(string noSessionMessage)
    {
        await Gate.WaitAsync();
        try
        {
            var hadEngine = _engine != IntPtr.Zero;
            if (TryCloseEngine() is { } closeError)
            {
                return EgressGuardResult.Failure(closeError);
            }
            GuardMarker.Delete();
            return EgressGuardResult.Success(hadEngine ? "WFP guard disarmed" : noSessionMessage);
        }
        finally
        {
            Gate.Release();
        }
    }

    private void AddPermitForTun(ulong luid, Guid subLayerKey)
    {
        var luidPtr = Marshal.AllocHGlobal(sizeof(ulong));
        try
        {
            Marshal.WriteInt64(luidPtr, unchecked((long)luid));
            foreach (var layer in new[] { LayerConnectV4, LayerConnectV6 })
            {
                var condition = new FwpmFilterCondition0
                {
                    fieldKey = CondLocalInterface,
                    matchType = FwpMatchEqual,
                    conditionValue = new FwpConditionValue0 { type = FwpUint64, value = luidPtr },
                };
                AddPermit(layer, subLayerKey, [condition]);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(luidPtr);
        }
    }

    private void AddPermitForApp(string mihomoPath, Guid subLayerKey)
    {
        if (string.IsNullOrWhiteSpace(mihomoPath) || !File.Exists(mihomoPath)
            || FwpmGetAppIdFromFileName0(mihomoPath, out var appId) != ErrorSuccess)
        {
            return;
        }
        try
        {
            foreach (var layer in new[] { LayerConnectV4, LayerConnectV6 })
            {
                var condition = new FwpmFilterCondition0
                {
                    fieldKey = CondAppId,
                    matchType = FwpMatchEqual,
                    conditionValue = new FwpConditionValue0 { type = FwpByteBlobType, value = appId },
                };
                AddPermit(layer, subLayerKey, [condition]);
            }
        }
        finally
        {
            FwpmFreeMemory0(ref appId);
        }
    }

    private void AddPermitsForAddresses(Guid subLayerKey, EgressGuardOptions options)
    {
        // Loopback is always allowed; it also carries the protected bridge.
        AddAddressPermit(LayerConnectV4, "127.0.0.0", 8, subLayerKey);
        AddAddressPermit(LayerConnectV6, "::1", 128, subLayerKey);
        if (options.AllowLan)
        {
            AddAddressPermit(LayerConnectV4, "10.0.0.0", 8, subLayerKey);
            AddAddressPermit(LayerConnectV4, "172.16.0.0", 12, subLayerKey);
            AddAddressPermit(LayerConnectV4, "192.168.0.0", 16, subLayerKey);
            AddAddressPermit(LayerConnectV4, "169.254.0.0", 16, subLayerKey);
            AddAddressPermit(LayerConnectV4, "224.0.0.0", 4, subLayerKey);
            AddAddressPermit(LayerConnectV6, "fc00::", 7, subLayerKey);
            AddAddressPermit(LayerConnectV6, "fe80::", 10, subLayerKey);
            AddAddressPermit(LayerConnectV6, "ff02::", 16, subLayerKey);
        }

        foreach (var (layer, address, prefix, conditions) in BuildDhcpPermits(options))
        {
            AddAddressPermit(layer, address, prefix, subLayerKey, conditions);
        }
    }

    private static (Guid Layer, string Address, byte Prefix, FwpmFilterCondition0[] Conditions)[] BuildDhcpPermits(EgressGuardOptions options)
    {
        if (!options.AllowLan || !options.AllowDhcp)
        {
            return [];
        }

        // Unicast to permitted LAN ranges already works. The DHCP-specific
        // rules only target the limited broadcast or link-local DHCP multicast.
        return
        [
            (LayerConnectV4, "255.255.255.255", 32, BuildDhcpConditions(67)),
            (LayerConnectV4, "255.255.255.255", 32, BuildDhcpConditions(68)),
            (LayerConnectV6, "ff02::1:2", 128, BuildDhcpConditions(546)),
            (LayerConnectV6, "ff02::1:2", 128, BuildDhcpConditions(547)),
        ];
    }

    private static FwpmFilterCondition0[] BuildDhcpConditions(ushort port) =>
    [
        new()
        {
            fieldKey = CondIpProtocol,
            matchType = FwpMatchEqual,
            conditionValue = new FwpConditionValue0 { type = FwpUint8, value = (IntPtr)(byte)ProtocolType.Udp },
        },
        new()
        {
            fieldKey = CondRemotePort,
            matchType = FwpMatchEqual,
            conditionValue = new FwpConditionValue0 { type = FwpUint16, value = (IntPtr)port },
        },
    ];

    private void AddAddressPermit(Guid layer, string address, byte prefix, Guid subLayerKey, params FwpmFilterCondition0[] conditions)
    {
        var bytes = IPAddress.Parse(address).GetAddressBytes();
        var isV4 = layer == LayerConnectV4;
        // FWP_V4_ADDR_AND_MASK contains two UINT32s in host order;
        // FWP_V6_ADDR_AND_MASK contains a 16-byte address and a UINT8 prefix.
        var mem = Marshal.AllocHGlobal(isV4 ? 8 : 17);
        try
        {
            if (isV4)
            {
                var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
                Marshal.WriteInt32(mem, 0, unchecked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes)));
                Marshal.WriteInt32(mem, 4, unchecked((int)mask));
            }
            else
            {
                Marshal.Copy(bytes, 0, mem, 16);
                Marshal.WriteByte(mem, 16, prefix);
            }
            var addressCondition = new FwpmFilterCondition0
            {
                fieldKey = CondRemoteAddress,
                matchType = FwpMatchEqual,
                conditionValue = new FwpConditionValue0 { type = isV4 ? FwpV4AddrMask : FwpV6AddrMask, value = mem },
            };
            AddPermit(layer, subLayerKey, [addressCondition, .. conditions]);
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
    }

    private void AddPermit(Guid layer, Guid subLayerKey, FwpmFilterCondition0[] conditions)
        => AddFilter(layer, subLayerKey, FwpActionPermit, PermitWeight, conditions);

    private void AddBlockAll(Guid subLayerKey)
    {
        AddFilter(LayerConnectV4, subLayerKey, FwpActionBlock, BlockWeight, []);
        AddFilter(LayerConnectV6, subLayerKey, FwpActionBlock, BlockWeight, []);
    }

    private void AddFilter(Guid layer, Guid subLayerKey, uint action, byte weight, FwpmFilterCondition0[] conditions)
    {
        var conditionSize = Marshal.SizeOf<FwpmFilterCondition0>();
        var conditionsMem = conditions.Length == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(conditions.Length * conditionSize);
        try
        {
            for (var i = 0; i < conditions.Length; i++)
            {
                Marshal.StructureToPtr(conditions[i], conditionsMem + (i * conditionSize), false);
            }
            var filter = new FwpmFilter0
            {
                filterKey = Guid.NewGuid(),
                displayData = new() { name = DisplayName },
                layerKey = layer,
                subLayerKey = subLayerKey,
                weight = new FwpValue0 { type = FwpUint8, value = (IntPtr)weight },
                numFilterConditions = (uint)conditions.Length,
                filterCondition = conditionsMem,
                action = new FwpmAction0 { type = action },
            };
            var result = FwpmFilterAdd0(_engine, in filter, IntPtr.Zero, out _);
            if (result != ErrorSuccess)
            {
                EnsureSuccess(result, $"{nameof(FwpmFilterAdd0)} (layer {layer}, action 0x{action:X})");
            }
        }
        finally
        {
            if (conditionsMem != IntPtr.Zero) Marshal.FreeHGlobal(conditionsMem);
        }
    }

    private static void EnsureSuccess(uint status, string operation)
    {
        if (status != ErrorSuccess)
        {
            throw new Win32Exception(unchecked((int)status), $"{operation} failed: 0x{status:X8}");
        }
    }

    private static string? TryWfpCleanup(Func<uint> cleanup, string operation)
    {
        try
        {
            var status = cleanup();
            return status == ErrorSuccess ? null : $"{operation} failed: 0x{status:X8}";
        }
        catch (Exception ex)
        {
            return $"{operation} failed: {ex.GetType().Name}";
        }
    }

    private string? TryCloseEngine()
    {
        if (_engine != IntPtr.Zero
            && TryWfpCleanup(() => FwpmEngineClose0(_engine), nameof(FwpmEngineClose0)) is { } closeError)
        {
            // Do not claim disarm or forget a potentially active handle.
            return closeError;
        }
        _engine = IntPtr.Zero;
        _armed = false;
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    #region WFP interop

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FwpmDisplayData0
    {
        public string? name;
        public string? description;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpmSession0
    {
        public Guid sessionKey;
        public FwpmDisplayData0 displayData;
        public uint flags;
        public uint txnWaitTimeoutInMSec;
        public uint processId;
        public IntPtr sid;
        public IntPtr username;
        [MarshalAs(UnmanagedType.Bool)] public bool kernelMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpByteBlob
    {
        public uint size;
        public IntPtr data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpmSubLayer0
    {
        public Guid subLayerKey;
        public FwpmDisplayData0 displayData;
        public uint flags;
        public IntPtr providerKey;
        public FwpByteBlob providerData;
        public ushort weight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpValue0
    {
        public uint type;
        public IntPtr value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpConditionValue0
    {
        public uint type;
        public IntPtr value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpmFilterCondition0
    {
        public Guid fieldKey;
        public uint matchType;
        public FwpConditionValue0 conditionValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpmAction0
    {
        public uint type;
        public Guid filterType;
    }

    // Model the union so the CLR applies its native UINT64 alignment.
    [StructLayout(LayoutKind.Explicit)]
    private struct FwpFilterContext0
    {
        [FieldOffset(0)] public ulong rawContext;
        [FieldOffset(0)] public Guid providerContextKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpmFilter0
    {
        public Guid filterKey;
        public FwpmDisplayData0 displayData;
        public uint flags;
        public IntPtr providerKey;
        public FwpByteBlob providerData;
        public Guid layerKey;
        public Guid subLayerKey;
        public FwpValue0 weight;
        public uint numFilterConditions;
        public IntPtr filterCondition;
        public FwpmAction0 action;
        public FwpFilterContext0 context;
        public IntPtr reserved;
        public ulong filterId;
        public FwpValue0 effectiveWeight;
    }

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint FwpmEngineOpen0(string? serverName, uint authnService, IntPtr authIdentity, in FwpmSession0 session, out IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineClose0(IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionBegin0(IntPtr engineHandle, uint flags);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionCommit0(IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionAbort0(IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerAdd0(IntPtr engineHandle, in FwpmSubLayer0 subLayer, IntPtr sd);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterAdd0(IntPtr engineHandle, in FwpmFilter0 filter, IntPtr sd, out ulong id);

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint FwpmGetAppIdFromFileName0(string fileName, out IntPtr appId);

    [DllImport("fwpuclnt.dll")]
    private static extern void FwpmFreeMemory0(ref IntPtr p);

    [DllImport("iphlpapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ConvertInterfaceAliasToLuid(string interfaceAlias, out ulong luid);

    #endregion
}
