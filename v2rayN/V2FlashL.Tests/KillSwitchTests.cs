using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using V2FlashL.KillSwitch;

namespace V2FlashL.Tests;

public class KillSwitchTests
{
    private static EgressGuardOptions Options(bool lan = true, bool dhcp = true, string tun = "v2flashl_tun")
        => new(tun, "/opt/v2flashl/bin/mihomo/mihomo", lan, dhcp);

    [Test]
    public async Task NftablesScriptAllowsLoopbackTunRootLanAndDropsTheRest()
    {
        var script = KillSwitchRuleBuilder.BuildNftablesScript(Options());

        await Assert.That(script).Contains("table inet v2flashl");
        await Assert.That(script).Contains("policy drop;");
        await Assert.That(script).Contains("oifname \"lo\" accept");
        await Assert.That(script).Contains("oifname \"v2flashl_tun\" accept");
        await Assert.That(script).Contains("meta skuid 0 accept");
        await Assert.That(script).Contains("10.0.0.0/8");
        await Assert.That(script).Contains("192.168.0.0/16");
        await Assert.That(script).Contains("udp dport { 67, 68 } accept");
        await Assert.That(script).Contains("fc00::/7");
    }

    [Test]
    public async Task NftablesScriptRespectsLanAndDhcpFlags()
    {
        var script = KillSwitchRuleBuilder.BuildNftablesScript(Options(lan: false, dhcp: false));

        await Assert.That(script).DoesNotContain("10.0.0.0/8");
        await Assert.That(script).DoesNotContain("udp dport");
        await Assert.That(script).Contains("policy drop;");
    }

    [Test]
    public async Task InterfaceNameCannotInjectAdditionalRules()
    {
        var script = KillSwitchRuleBuilder.BuildNftablesScript(Options(tun: "tun0\"; accept; #"));

        await Assert.That(script).DoesNotContain("accept; #");
        await Assert.That(script).Contains("oifname \"tun0accept\" accept");
    }

    [Test]
    public async Task PfRulesBlockOutboundAndAllowLoopbackRootAndLan()
    {
        var rules = KillSwitchRuleBuilder.BuildPfRules(Options());

        await Assert.That(rules).Contains("block drop out quick all");
        await Assert.That(rules).Contains("pass out quick on lo0 all");
        await Assert.That(rules).Contains("pass out quick user root all");
        await Assert.That(rules).Contains("pass out quick to 192.168.0.0/16 all");
        await Assert.That(rules).Contains("pass out quick proto udp from any port 68 to any port 67");
    }

    [Test]
    public async Task FactorySelectsPlatformGuard()
    {
        var guard = EgressGuardFactory.Create();
        if (OperatingSystem.IsLinux())
        {
            await Assert.That(guard).IsTypeOf<LinuxNftablesGuard>();
            await Assert.That(guard.PlatformName).IsEqualTo("linux/nftables");
        }
        else if (OperatingSystem.IsWindows())
        {
            await Assert.That(guard).IsTypeOf<WindowsWfpGuard>();
        }
        else if (OperatingSystem.IsMacOS())
        {
            await Assert.That(guard).IsTypeOf<MacOsPfGuard>();
        }
    }

    [Test]
    public async Task WfpActionsAreTerminatingAndPermitsOutrankTheBlock()
    {
        await Assert.That(WfpConstant<uint>("FwpActionFlagTerminating")).IsEqualTo(0x1000u);
        await Assert.That(WfpConstant<uint>("FwpActionBlock")).IsEqualTo(0x1001u);
        await Assert.That(WfpConstant<uint>("FwpActionPermit")).IsEqualTo(0x1002u);

        var permit = WfpConstant<byte>("PermitWeight");
        var block = WfpConstant<byte>("BlockWeight");
        await Assert.That(block < permit && permit <= 15).IsTrue();
    }

    [Test]
    public async Task WfpInteropMatchesWindowsAbiForCurrentPointerSize()
    {
        var is64Bit = IntPtr.Size == 8;
        var session = WfpStruct("FwpmSession0");
        await Assert.That(Marshal.SizeOf(session)).IsEqualTo(is64Bit ? 72 : 48);
        await Assert.That(Marshal.OffsetOf(session, "sid").ToInt32()).IsEqualTo(is64Bit ? 48 : 36);
        await Assert.That(Marshal.OffsetOf(session, "username").ToInt32()).IsEqualTo(is64Bit ? 56 : 40);
        await Assert.That(session.GetField("username")!.FieldType == typeof(IntPtr)).IsTrue();
        await Assert.That(Marshal.OffsetOf(session, "kernelMode").ToInt32()).IsEqualTo(is64Bit ? 64 : 44);
        await Assert.That(session.GetField("kernelMode")!.GetCustomAttribute<MarshalAsAttribute>()!.Value)
            .IsEqualTo(UnmanagedType.Bool);

        await Assert.That(Marshal.SizeOf(WfpStruct("FwpmSubLayer0"))).IsEqualTo(is64Bit ? 72 : 44);
        await Assert.That(Marshal.SizeOf(WfpStruct("FwpmAction0"))).IsEqualTo(20);
        await Assert.That(Marshal.SizeOf(WfpStruct("FwpmFilterCondition0"))).IsEqualTo(is64Bit ? 40 : 28);
        var filter = WfpStruct("FwpmFilter0");
        await Assert.That(Marshal.SizeOf(filter)).IsEqualTo(is64Bit ? 200 : 152);
        await Assert.That(Marshal.OffsetOf(filter, "context").ToInt32()).IsEqualTo(is64Bit ? 152 : 112);
        await Assert.That(Marshal.OffsetOf(filter, "filterId").ToInt32()).IsEqualTo(is64Bit ? 176 : 136);
    }

    [Test]
    public async Task WfpDhcpPermitsUseUdpAndFamilySpecificPortsAndDestinations()
    {
        // Inspect the same managed rules that Arm uses, without loading a Windows DLL.
        var permits = WfpDhcpPermits(Options());
        var v4 = new Guid("c38d57d1-05a7-4c33-904f-7fbceee60e82");
        var v6 = new Guid("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
        (Guid Layer, string Address, byte Prefix, ushort Port)[] expected =
        [
            (v4, "255.255.255.255", 32, 67),
            (v4, "255.255.255.255", 32, 68),
            (v6, "ff02::1:2", 128, 546),
            (v6, "ff02::1:2", 128, 547),
        ];
        await Assert.That(permits.Length).IsEqualTo(expected.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            var rule = (ITuple)permits.GetValue(i)!;
            await Assert.That((Guid)rule[0]!).IsEqualTo(expected[i].Layer);
            await Assert.That((string)rule[1]!).IsEqualTo(expected[i].Address);
            await Assert.That((byte)rule[2]!).IsEqualTo(expected[i].Prefix);

            var conditions = (Array)rule[3]!;
            await Assert.That(conditions.Length).IsEqualTo(2);
            await AssertWfpCondition(conditions.GetValue(0)!, new Guid("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7"), 1, 17);
            await AssertWfpCondition(conditions.GetValue(1)!, new Guid("c35a604d-d22b-4e1a-91b4-68f674ee674b"), 2, expected[i].Port);
        }
    }

    [Test]
    public async Task WfpDhcpPermitsRequireLanAndDhcpFlags()
    {
        await Assert.That(WfpDhcpPermits(Options(dhcp: false)).Length).IsEqualTo(0);
        await Assert.That(WfpDhcpPermits(Options(lan: false)).Length).IsEqualTo(0);
    }

    private static Array WfpDhcpPermits(EgressGuardOptions options)
        => (Array)typeof(WindowsWfpGuard).GetMethod("BuildDhcpPermits", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [options])!;

    private static T WfpConstant<T>(string name)
        => (T)typeof(WindowsWfpGuard).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    private static Type WfpStruct(string name) => typeof(WindowsWfpGuard).GetNestedType(name, BindingFlags.NonPublic)!;

    private static T WfpField<T>(object instance, string name) => (T)instance.GetType().GetField(name)!.GetValue(instance)!;

    private static async Task AssertWfpCondition(object condition, Guid key, uint type, long value)
    {
        await Assert.That(WfpField<Guid>(condition, "fieldKey")).IsEqualTo(key);
        await Assert.That(WfpField<uint>(condition, "matchType")).IsEqualTo(0u);
        var conditionValue = WfpField<object>(condition, "conditionValue");
        await Assert.That(WfpField<uint>(conditionValue, "type")).IsEqualTo(type);
        await Assert.That(WfpField<IntPtr>(conditionValue, "value").ToInt64()).IsEqualTo(value);
    }

    [Test]
    public async Task WfpGuardRefusesToArmOutsideWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var result = await new WindowsWfpGuard().ArmAsync(Options());
        await Assert.That(result.Ok).IsFalse();
        await Assert.That(result.Message).Contains("Windows");
    }

    [Test]
    public async Task PfRulesPermitBeforeTheQuickCatchAll()
    {
        var rules = KillSwitchRuleBuilder.BuildPfRules(Options());
        var lines = rules.Split('\n').Where(l => l.Trim().Length > 0).ToList();

        var blockIndex = lines.FindIndex(l => l.Trim().StartsWith("block drop out quick all", StringComparison.Ordinal));
        var lastPassIndex = lines.FindLastIndex(l => l.Trim().StartsWith("pass out quick", StringComparison.Ordinal));
        await Assert.That(blockIndex).IsGreaterThan(lastPassIndex);
    }

    [Test]
    public async Task PfAnchorIsReachableFromStockMacOsRuleset()
    {
        var anchor = KillSwitchRuleBuilder.PfAnchor;
        const string mainRules = """
            scrub-anchor "com.apple/*" all fragment reassemble
            nat-anchor "com.apple/*" all
            rdr-anchor "com.apple/*" all
            dummynet-anchor "com.apple/*" all
            anchor "com.apple/*" all
            load anchor "com.apple" from "/etc/pf.anchors/com.apple"
            """;
        await Assert.That(KillSwitchRuleBuilder.IsPfAnchorReachable(anchor, mainRules)).IsTrue();
    }

    [Test]
    public async Task OldRootLevelPfAnchorIsNotReachable()
    {
        const string mainRules = "anchor \"com.apple/*\" all";
        await Assert.That(KillSwitchRuleBuilder.IsPfAnchorReachable("v2flashl", mainRules)).IsFalse();
        await Assert.That(KillSwitchRuleBuilder.IsPfAnchorReachable(KillSwitchRuleBuilder.PfAnchor, mainRules)).IsTrue();
    }

    [Test]
    public async Task PfAnchorReachabilityFailsWhenAQuickPassPrecedesTheAnchor()
    {
        const string mainRules = """
            pass out quick all
            anchor "com.apple/*" all
            """;
        await Assert.That(KillSwitchRuleBuilder.IsPfAnchorReachable(KillSwitchRuleBuilder.PfAnchor, mainRules)).IsFalse();
    }

    [Test]
    public async Task PfAnchorReachabilityFailsWithoutAnyAnchorReference()
    {
        await Assert.That(KillSwitchRuleBuilder.IsPfAnchorReachable(KillSwitchRuleBuilder.PfAnchor, "")).IsFalse();
        await Assert.That(KillSwitchRuleBuilder.IsPfAnchorReachable(KillSwitchRuleBuilder.PfAnchor, "pass out all")).IsFalse();
    }
}
