namespace ServiceLib.V2FlashL;

/// <summary>
/// Constants shared by the upstream seams and the v2FlashL implementation.
/// Keep these free of UI/DB dependencies.
/// </summary>
public static class V2FlashLConstants
{
    public const string ProductName = "v2FlashL";
    public const string BaseVersion = "8.0.4";
    public const string DisplayVersion = BaseVersion + "-01";
    public const string UserAgentPrefix = "v2FlashL/";
    public const string LegacyUserAgentPrefix = "v2rayN/";

    public const string UserRulesMarker = "USER_CUSTOM_RULES";

    /// <summary>
    /// Alpha builds disable the GUI updater: the current ZIP layout is not
    /// compatible with the bundled AmazTool, and an in-app update could corrupt
    /// the installation. Users update by unpacking a fresh ZIP manually.
    /// Flip to false once packaging + updater are fixed and tested.
    /// </summary>
    public const bool DisableGuiUpdate = true;

    /// <summary>
    /// Sentinel stored in SubItem/ProfileItem.PreSocksPort for v2FlashL
    /// subscriptions before the runtime bridge port is allocated.
    /// </summary>
    public const int PreSocksSentinel = -1;
    public const string BridgeInboundTag = "v2fl-bridge";
    public const string ProtectOutboundTag = "v2fl-protect";
    public const string ProtectProxyName = "→ Xray";

    public static string UserAgentV2FlashL => $"{UserAgentPrefix}{DisplayVersion}";
    public static string UserAgentV2RayN => $"{LegacyUserAgentPrefix}{BaseVersion}";

    public static bool IsV2FlashLUserAgent(string? userAgent)
        => userAgent?.StartsWith(UserAgentPrefix, StringComparison.OrdinalIgnoreCase) == true;
}
