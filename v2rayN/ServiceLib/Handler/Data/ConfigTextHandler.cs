using ServiceLib.V2Flux;

namespace ServiceLib.Handler.Data;

public static class ConfigTextHandler
{
    private static readonly string _configRes = Global.ConfigFileName;
    private static readonly string _tag = "ConfigTextHandler";
    private static readonly SemaphoreSlim SaveConfigLock = new(1, 1);

    public static Config Config
    {
        get => ConfigState.Instance.Current;
        private set => ConfigState.Instance.SetCurrent(value);
    }

    #region Init

    public static bool Init()
    {
        var config = LoadConfig();
        if (config == null)
        {
            return false;
        }

        Config = config;
        return true;
    }

    /// <summary>
    /// Load the application configuration file
    /// If the file exists, deserialize it from JSON
    /// If not found, create a new Config object with default settings
    /// Initialize default values for missing configuration sections
    /// </summary>
    /// <returns>Config object containing application settings or null if there's an error</returns>
    /// <summary>
    /// Pre-rename user configs stored the mod settings under a legacy V2Fl*Item
    /// key. Move that object to the current V2FluxItem key without keeping the
    /// old brand in source; all other keys are untouched.
    /// </summary>
    private static string MigrateLegacyConfigKeys(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root) return json;
            var legacy = root.Select(pair => pair.Key)
                .FirstOrDefault(key => key != "V2FluxItem"
                    && key.StartsWith("V2Fl", StringComparison.Ordinal)
                    && key.EndsWith("Item", StringComparison.Ordinal));
            if (legacy is null) return json;
            var value = root[legacy];
            root.Remove(legacy);
            if (!root.ContainsKey("V2FluxItem")) root["V2FluxItem"] = value;
            return root.ToJsonString();
        }
        catch
        {
            Logging.SaveLog("MigrateLegacyConfigKeys Exception");
            return json;
        }
    }

    private static Config? LoadConfig()
    {
        Config? config = null;
        var result = EmbedUtils.LoadResource(Utils.GetConfigPath(_configRes));
        if (result.IsNotEmpty())
        {
            result = MigrateLegacyConfigKeys(result);
            config = JsonUtils.Deserialize<Config>(result);
        }
        else
        {
            if (File.Exists(Utils.GetConfigPath(_configRes)))
            {
                Logging.SaveLog("LoadConfig Exception");
                return null;
            }
        }

        config ??= new Config();

        config.CoreBasicItem ??= new()
        {
            LogEnabled = false,
            Loglevel = "warning",
        };

        if (config.Inbound == null)
        {
            config.Inbound = [];
            InItem inItem = new()
            {
                Protocol = nameof(EInboundProtocol.socks),
                LocalPort = 10808,
                UdpEnabled = true,
                SniffingEnabled = true,
                RouteOnly = false,
            };

            config.Inbound.Add(inItem);
        }
        else
        {
            if (config.Inbound.Count > 0)
            {
                config.Inbound.First().Protocol = nameof(EInboundProtocol.socks);
            }
        }

        config.RoutingBasicItem ??= new();
        if (config.RoutingBasicItem.DomainStrategy.IsNullOrEmpty())
        {
            config.RoutingBasicItem.DomainStrategy = Global.DomainStrategies.First();
        }

        config.KcpItem ??= new KcpItem
        {
            Mtu = 1350,
            Tti = 50,
            UplinkCapacity = 12,
            DownlinkCapacity = 100,
            CwndMultiplier = 1,
            MaxSendingWindow = 2 * 1024 * 1024,
        };
        config.KcpItem.CwndMultiplier = config.KcpItem.CwndMultiplier <= 0 ? 1 : config.KcpItem.CwndMultiplier;
        config.KcpItem.MaxSendingWindow = config.KcpItem.MaxSendingWindow <= 0 ? (2 * 1024 * 1024) : config.KcpItem.MaxSendingWindow;
        config.GrpcItem ??= new GrpcItem
        {
            IdleTimeout = 60,
            HealthCheckTimeout = 20,
            PermitWithoutStream = false,
            InitialWindowsSize = 0,
        };
        config.TunModeItem ??= new TunModeItem
        {
            EnableTun = false,
            Mtu = 9000,
            IcmpRouting = Global.TunIcmpRoutingPolicies.First(),
            // v2Flux replaces the stock pre-core with Mihomo; the legacy
            // sing-box protect path is not used.
            EnableLegacyProtect = false,
        };
        config.V2FluxItem ??= new();
        if (!config.V2FluxItem.GlobalRulesDefaultSeeded)
        {
            // Seed the built-in Russian bypass once; a user-cleared set stays empty.
            config.V2FluxItem.GlobalRulesDefaultSeeded = true;
            if (config.V2FluxItem.GlobalRulesText.IsNullOrEmpty())
            {
                config.V2FluxItem.GlobalRulesText = V2FluxConstants.DefaultGlobalRulesText;
            }
        }
        config.GuiItem ??= new();
        if (!Global.RootCertProviders.Contains(config.GuiItem.RootCertProvider))
        {
            config.GuiItem.RootCertProvider = Global.RootCertProviders.First();
        }
        config.MsgUIItem ??= new();
        config.SubscriptionWorkflowItem ??= new();

        config.UiItem ??= new();
        if (!config.V2FluxItem.ThemeDefaultApplied)
        {
            config.V2FluxItem.ThemeDefaultApplied = true;
            if (config.UiItem.CurrentTheme.IsNullOrEmpty()
                || config.UiItem.CurrentTheme.Equals(nameof(ETheme.FollowSystem), StringComparison.OrdinalIgnoreCase))
            {
                config.UiItem.CurrentTheme = nameof(ETheme.V2Flux);
            }
        }
        // The custom theme member was renamed with the rebrand; map any stale or
        // unknown persisted value to a current theme and canonicalize its casing.
        config.UiItem.CurrentTheme = ThemeMigration.Normalize(config.UiItem.CurrentTheme);
        if (!config.V2FluxItem.DoubleClickDefaultApplied)
        {
            config.V2FluxItem.DoubleClickDefaultApplied = true;
            config.UiItem.DoubleClick2Activate = true;
        }
        config.UiItem.MainColumnItem ??= [];
        config.UiItem.WindowSizeItem ??= [];
        if (config.UiItem.FrozenColumnCount == null)
        {
            var lvColumnItem = config.UiItem.MainColumnItem.OrderBy(t => t.Index).ToList();
            if (lvColumnItem.Count == 0
                || (lvColumnItem.Count >= 2
                    && lvColumnItem[0].Name.Equals("ConfigType")
                    && lvColumnItem[1].Name.Equals("Remarks")))
            {
                config.UiItem.FrozenColumnCount = 2;
            }
            else
            {
                config.UiItem.FrozenColumnCount = 0;
            }
        }

        config.SimpleDNSItem ??= ConfigDbHandler.InitBuiltinSimpleDNS();
        config.SimpleDNSItem.BlockAAAAQuery ??= false;
        config.SimpleDNSItem.FakeIPRange ??= Global.FakeIPRanges.FirstOrDefault();
        config.SimpleDNSItem.FakeIPv6 ??= false;
        config.SimpleDNSItem.FakeIPv6Range ??= Global.FakeIPv6Ranges.First();
        config.SimpleDNSItem.GlobalFakeIp ??= true;
        config.SimpleDNSItem.BootstrapDNS ??= Global.DomainPureIPDNSAddress.FirstOrDefault();
        config.SimpleDNSItem.ServeStale ??= false;
        config.SimpleDNSItem.ParallelQuery ??= false;
        config.SimpleDNSItem.EnableHappyEyeballs ??= false;

        config.SpeedTestItem ??= new();
        if (config.SpeedTestItem.SpeedTestTimeout < 10)
        {
            config.SpeedTestItem.SpeedTestTimeout = 10;
        }
        if (config.SpeedTestItem.SpeedTestUrl.IsNullOrEmpty())
        {
            config.SpeedTestItem.SpeedTestUrl = Global.SpeedTestUrls.First();
        }
        if (config.SpeedTestItem.SpeedPingTestUrl.IsNullOrEmpty())
        {
            config.SpeedTestItem.SpeedPingTestUrl = Global.SpeedPingTestUrls.First();
        }
        config.SpeedTestItem.MixedConcurrencyCount = Math.Max(config.SpeedTestItem.MixedConcurrencyCount, Global.SpeedTestConcurrencyCountMin);
        if (config.SpeedTestItem.UdpTestTarget.IsNullOrEmpty())
        {
            config.SpeedTestItem.UdpTestTarget = Global.UdpTestTargets.First();
        }

        config.Mux4RayItem ??= new()
        {
            Concurrency = 8,
            XudpConcurrency = 16,
            XudpProxyUDP443 = "reject"
        };

        config.Mux4SboxItem ??= new()
        {
            Protocol = Global.SingboxMuxs.First(),
            MaxConnections = 8
        };

        config.HysteriaItem ??= new()
        {
            UpMbps = 100,
            DownMbps = 100
        };
        config.ClashUIItem ??= new();
        config.ClashUIItem.ConnectionsColumnItem ??= [];
        config.SystemProxyItem ??= new();
        config.WebDavItem ??= new();
        config.CheckUpdateItem ??= new();
        config.Fragment4RayItem ??= new()
        {
            Packets = "tlshello",
        };
        config.Fragment4RayItem.MaxSplit ??= "0";

        config.HappyEyeballs4RayItem ??= new()
        {
            TryDelayMs = 250,
            PrioritizeIPv6 = false,
            Interleave = 1,
            MaxConcurrentTry = 4,
        };
        if ((config.Fragment4RayItem.Lengths ?? []).Count == 0)
        {
            config.Fragment4RayItem.Lengths = [config.Fragment4RayItem.Length ?? "50-100"];
        }
        if ((config.Fragment4RayItem.Delays ?? []).Count == 0)
        {
            config.Fragment4RayItem.Delays = [config.Fragment4RayItem.Interval ?? "10-20"];
        }
        config.GlobalHotkeys ??= [];

        if (config.SystemProxyItem.SystemProxyExceptions.IsNullOrEmpty())
        {
            config.SystemProxyItem.SystemProxyExceptions = Utils.IsWindows() ? Global.SystemProxyExceptionsWindows : Global.SystemProxyExceptionsLinux;
        }

        return config;
    }

    /// <summary>
    /// Save the configuration to a file
    /// First writes to a temporary file, then replaces the original file
    /// </summary>
    /// <param name="_config">Configuration object to be saved</param>
    /// <returns>0 if successful, -1 if failed</returns>
    public static async Task<int> SaveConfig()
    {
        await SaveConfigLock.WaitAsync();
        try
        {
            //save temp file
            var resPath = Utils.GetConfigPath(_configRes);
            var tempPath = $"{resPath}_temp";

            var content = JsonUtils.Serialize(Config, true, true);
            if (content.IsNullOrEmpty())
            {
                return -1;
            }
            await Utils.WriteSensitiveTextAsync(tempPath, content);

            //rename
            File.Move(tempPath, resPath, true);
            Utils.RestrictSensitiveFile(resPath);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return -1;
        }
        finally
        {
            SaveConfigLock.Release();
        }

        return 0;
    }

    #endregion Init

    #region UIItem

    public static WindowSizeItem? GetWindowSizeItem(string typeName)
    {
        var sizeItem = Config?.UiItem?.WindowSizeItem?.FirstOrDefault(t => t.TypeName == typeName);
        if (sizeItem == null || sizeItem.Width <= 0 || sizeItem.Height <= 0)
        {
            return null;
        }

        return sizeItem;
    }

    public static int SaveWindowSizeItem(string typeName, double width, double height)
    {
        var sizeItem = Config?.UiItem?.WindowSizeItem?.FirstOrDefault(t => t.TypeName == typeName);
        if (sizeItem == null)
        {
            sizeItem = new WindowSizeItem { TypeName = typeName };
            Config.UiItem.WindowSizeItem.Add(sizeItem);
        }

        sizeItem.Width = (int)width;
        sizeItem.Height = (int)height;

        return 0;
    }

    public static int SaveMainGirdHeight(double height1, double height2)
    {
        var uiItem = Config.UiItem ?? new();

        uiItem.MainGirdHeight1 = (int)(height1 + 0.1);
        uiItem.MainGirdHeight2 = (int)(height2 + 0.1);

        return 0;
    }

    #endregion UIItem

    #region DefaultServer

    public static async Task<int> ResetDefaultServer()
    {
        return await SetDefaultServerIndex(Config.IndexId);
    }

    /// <summary>
    /// Set the default server by its index ID
    /// Updates the configuration to use the specified server as default
    /// </summary>
    /// <param name="indexId">Index ID of the server to set as default</param>
    /// <returns>0 if successful, -1 if failed</returns>
    public static async Task<int> SetDefaultServerIndex(string? indexId)
    {
        if (indexId.IsNullOrEmpty())
        {
            return -1;
        }

        Config.PreIndexId = Config.IndexId;
        Config.IndexId = indexId;

        await SaveConfig();

        return 0;
    }

    /// <summary>
    /// Set a default server from the provided list of profiles
    /// Ensures there's always a valid default server selected
    /// </summary>
    /// <param name="lstProfile">List of profile models to choose from</param>
    /// <returns>Result of SetDefaultServerIndex operation</returns>
    public static async Task<int> SetDefaultServer(List<ProfileItemModel> lstProfile)
    {
        if (lstProfile.Exists(t => t.IndexId == Config.IndexId))
        {
            return 0;
        }

        if (await SQLiteHelper.Instance.TableAsync<ProfileItem>().FirstOrDefaultAsync(t => t.IndexId == Config.IndexId) != null)
        {
            return 0;
        }
        // Custom profiles (including managed subscriptions) may legitimately
        // have no port. Use the same fallback as Reload when the list is empty.
        if (lstProfile.Count > 0)
        {
            return await SetDefaultServerIndex(lstProfile[0].IndexId);
        }

        return await GetDefaultServer() is null ? -1 : 0;
    }

    /// <summary>
    /// Get the current default server profile
    /// If the current default is invalid, selects a new default
    /// </summary>
    /// <returns>The default profile item or null if none exists</returns>
    public static async Task<ProfileItem?> GetDefaultServer()
    {
        var item = await ConfigDbQuery.GetProfileItem(Config.IndexId);
        if (item is null)
        {
            var item2 = await SQLiteHelper.Instance.TableAsync<ProfileItem>().FirstOrDefaultAsync();
            await SetDefaultServerIndex(item2?.IndexId);
            return item2;
        }

        return item;
    }

    #endregion DefaultServer

    #region Migrate

    public static async Task MigrateConfigText()
    {
        if (Config?.ConstItem != null)
        {
            Config.GuiItem ??= new GUIItem();
            Config.RoutingBasicItem ??= new RoutingBasicItem();

            Config.GuiItem.SubConvertUrl ??= Config.ConstItem.SubConvertUrl;

            Config.RoutingBasicItem.GeoSourceUrl ??= Config.ConstItem.GeoSourceUrl;
            Config.RoutingBasicItem.SrsSourceUrl ??= Config.ConstItem.SrsSourceUrl;
            Config.RoutingBasicItem.RouteRulesTemplateSourceUrl ??= Config.ConstItem.RouteRulesTemplateSourceUrl;

            Config?.ConstItem = null;

            await SaveConfig();
        }

        if ((Config?.GuiItem?.AutoUpdateInterval ?? 0) != 0)
        {
            Config?.RoutingBasicItem?.AutoUpdateInterval = Config.GuiItem.AutoUpdateInterval;

            Config.GuiItem.AutoUpdateInterval = 0;

            await SaveConfig();
        }
    }

    #endregion Migrate
}
