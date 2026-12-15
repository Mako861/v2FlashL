namespace ServiceLib.Services;

public partial class UpdateService(DownloadService downloadService, Config config, Func<bool, string, Task> updateFunc)
{
    private readonly Config? _config = config;
    private readonly Func<bool, string, Task>? _updateFunc = updateFunc;
    private static readonly string _tag = "UpdateService";
    private static readonly bool _guiUpdateDisabled = V2FlashLConstants.DisableGuiUpdate;

    private GitHubReleaseSource ReleaseSource => field ??= new(downloadService, progress => UpdateFunc(false, GetProgressMsg(progress)));

    internal sealed record GuiUpdateTarget(string Rid, string Name);
    private sealed record GuiReleaseDownload(GitHubRelease Release, GitHubReleaseAsset Asset, string Page);

    public Task<string?> CheckUpdateGuiN(bool preRelease, CancellationToken cancellationToken = default) =>
        CheckUpdateGuiN(preRelease, GetInstalledGuiVersion(), GetGuiUpdateTarget(),
            () => Utils.GetTempPath(Utils.GetGuid() + ".zip"), cancellationToken);

    internal async Task<string?> CheckUpdateGuiN(bool preRelease, SemanticVersion installedVersion, GuiUpdateTarget? target,
        Func<string> getTemporaryPath, CancellationToken cancellationToken = default)
    {
        var releasePage = GetGuiCoreInfo().Url!;
        if (_guiUpdateDisabled)
        {
            await UpdateFunc(false, WithManualUpdate("Автообновление отключено в этой сборке.", releasePage));
            return null;
        }

        try
        {
            await UpdateFunc(false, string.Format(ResUI.MsgStartUpdating, V2FlashLConstants.ProductName));
            var (status, download) = await FindGuiRelease(preRelease, installedVersion, target, cancellationToken);
            if (download is null)
            {
                await UpdateFunc(false, status.Msg!);
                return null;
            }

            releasePage = download.Page;
            await UpdateFunc(false, string.Format(ResUI.MsgParsingSuccessfully, V2FlashLConstants.ProductName));
            using var client = new HttpClient(downloadService.Handler, false)
            {
                Timeout = Global.ProxyFetch,
                MaxResponseContentBufferSize = 1024 * 1024,
            };
            var expectedSha256 = await GetExpectedGuiSha256(client, download, target!, cancellationToken);
            await UpdateFunc(false, $"{ResUI.Downloading} {download.Asset.Name}");
            var filePath = getTemporaryPath();
            await DownloadVerifiedGuiZip(client, download.Asset, expectedSha256, filePath, cancellationToken);
            return filePath;
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            Logging.SaveLog(_tag, ex);
            await UpdateFunc(false, "Обновление v2Flux отменено.");
            throw;
        }
        catch (Exception ex)
        {
            var detail = ex is InvalidDataException ? ex.Message : $"Не удалось загрузить обновление v2Flux: {ex.Message}";
            var message = WithManualUpdate(detail, releasePage);
            Logging.SaveLog($"{_tag}: {message}", ex);
            await UpdateFunc(false, message);
            return null;
        }
    }

    internal static GuiUpdateTarget? GetGuiUpdateTarget(OSPlatform platform, Architecture architecture, bool windowsDesktop)
    {
        var (arch, fileArch) = architecture switch
        {
            Architecture.X64 => ("x64", "64"),
            Architecture.Arm64 => ("arm64", "arm64"),
            Architecture.RiscV64 when platform == OSPlatform.Linux => ("riscv64", "riscv64"),
            Architecture.LoongArch64 when platform == OSPlatform.Linux => ("loong64", "loong64"),
            _ => (null, null),
        };
        if (arch is null)
        {
            return null;
        }

        if (platform == OSPlatform.Windows)
        {
            var suffix = windowsDesktop ? "-desktop" : "";
#if V2RAYN_IS_AOT
            suffix += "-aot";
#endif
            return new($"win-{arch}", $"v2FlashL-windows-{fileArch}{suffix}.zip");
        }
        if (platform == OSPlatform.Linux)
        {
            return new($"linux-{arch}", $"v2FlashL-linux-{fileArch}.zip");
        }
        if (platform == OSPlatform.OSX)
        {
            return new($"osx-{arch}", $"v2FlashL-macos-{fileArch}.zip");
        }
        return null;
    }

    private static GuiUpdateTarget? GetGuiUpdateTarget()
    {
        var architecture = RuntimeInformation.ProcessArchitecture;
        if (Utils.IsWindows())
        {
            var desktop = File.Exists(Path.Combine(Utils.GetBaseDirectory(), "libHarfBuzzSharp.dll"));
            return GetGuiUpdateTarget(OSPlatform.Windows, architecture, desktop);
        }
        if (Utils.IsLinux())
        {
            return GetGuiUpdateTarget(OSPlatform.Linux, architecture, false);
        }
        return Utils.IsMacOS() ? GetGuiUpdateTarget(OSPlatform.OSX, architecture, false) : null;
    }

    private static CoreInfo GetGuiCoreInfo() => CoreInfoManager.Instance.GetCoreInfo(ECoreType.v2rayN)!;

    private static SemanticVersion GetInstalledGuiVersion() => SemanticVersion.ParseOrZero(Utils.GetVersionInfoFull());

    private static string WithManualUpdate(string message, string page) =>
        $"{message} Откройте страницу релиза и обновитесь вручную: {page}";

    private static bool IsHttpsUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0;

    private async Task<(UpdateResult Status, GuiReleaseDownload? Download)> FindGuiRelease(bool preRelease,
        SemanticVersion installedVersion, GuiUpdateTarget? target, CancellationToken cancellationToken)
    {
        var coreInfo = GetGuiCoreInfo();
        var release = await ReleaseSource.GetLatestGuiRelease(coreInfo, preRelease, cancellationToken);
        if (release is null || !SemanticVersion.TryParse(release.TagName, out var remoteVersion) || remoteVersion is null)
        {
            return Unavailable("Не удалось определить версию релиза v2Flux.", coreInfo.Url!);
        }
        if (installedVersion >= remoteVersion)
        {
            return (new UpdateResult(false, string.Format(ResUI.IsLatestN, V2FlashLConstants.ProductName, installedVersion.ToStandardVersionString("v"))), null);
        }

        var page = IsHttpsUrl(release.HtmlUrl) ? release.HtmlUrl! : $"{coreInfo.Url}/tag/{Uri.EscapeDataString(release.TagName!)}";
        if (target is null)
        {
            return Unavailable("Встроенное обновление для этой платформы недоступно.", page);
        }
        var asset = release.Assets?.Find(a => string.Equals(a.Name, target.Name, StringComparison.Ordinal)
            && (a.State is null or "uploaded") && a.Size > 0 && IsHttpsUrl(a.BrowserDownloadUrl));
        if (asset is null)
        {
            return Unavailable($"В релизе {release.TagName} нет файла {target.Name} ({target.Rid}).", page);
        }

        return (new UpdateResult(true, remoteVersion) { Url = asset.BrowserDownloadUrl }, new(release, asset, page));

        static (UpdateResult, GuiReleaseDownload?) Unavailable(string reason, string page)
        {
            var message = WithManualUpdate(reason, page);
            Logging.SaveLog($"{_tag}: {message}");
            return (new UpdateResult(false, message), null);
        }
    }

    private static async Task<string> GetExpectedGuiSha256(HttpClient client, GuiReleaseDownload download,
        GuiUpdateTarget target, CancellationToken cancellationToken)
    {
        var manifest = download.Release.Assets?.Find(asset => asset.Name == "release-manifest.json");
        if (manifest is null)
        {
            var digest = download.Asset.Digest;
            if (digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && IsSha256(digest[7..]))
            {
                return digest[7..];
            }
            throw new InvalidDataException("Целостность ZIP не подтверждена: в релизе нет release-manifest.json и GitHub не указал SHA-256 файла.");
        }
        if (manifest.State is not (null or "uploaded") || !IsHttpsUrl(manifest.BrowserDownloadUrl))
        {
            throw new InvalidDataException("Не удалось получить release-manifest.json этого релиза.");
        }

        using var json = JsonDocument.Parse(await client.GetStringAsync(manifest.BrowserDownloadUrl, cancellationToken));
        if (json.RootElement.ValueKind != JsonValueKind.Object
            || GetJsonString(json.RootElement, "tag") != download.Release.TagName
            || !json.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Некорректный release-manifest.json или манифест другого релиза.");
        }

        var matches = assets.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object
            && GetJsonString(a, "rid") == target.Rid && GetJsonString(a, "name") == target.Name).ToList();
        if (matches.Count != 1)
        {
            throw new InvalidDataException($"В release-manifest.json нет однозначной записи для {target.Name} ({target.Rid}).");
        }
        var entry = matches[0];
        if (!entry.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number
            || !size.TryGetInt64(out var expectedSize) || expectedSize != download.Asset.Size)
        {
            throw new InvalidDataException($"Размер {target.Name} в release-manifest.json не совпадает с данными GitHub.");
        }
        var sha256 = GetJsonString(entry, "sha256");
        if (!IsSha256(sha256))
        {
            throw new InvalidDataException($"В release-manifest.json нет корректного SHA-256 для {target.Name}.");
        }
        return sha256!;
    }

    private static string? GetJsonString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private async Task DownloadVerifiedGuiZip(HttpClient client, GitHubReleaseAsset asset, string expectedSha256,
        string filePath, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        var token = timeout.Token;
        var created = false;
        try
        {
            using var response = await client.GetAsync(asset.BrowserDownloadUrl, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(token);
            await using var destination = new FileStream(filePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true);
            created = true;
            var buffer = new byte[81920];
            var progress = Stopwatch.StartNew();
            long received = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, token)) > 0)
            {
                received += read;
                if (received > asset.Size)
                {
                    throw new InvalidDataException($"Размер скачанного ZIP {asset.Name} превышает ожидаемый ({asset.Size} байт).");
                }
                await destination.WriteAsync(buffer.AsMemory(0, read), token);
                if (progress.Elapsed >= TimeSpan.FromSeconds(1))
                {
                    await UpdateFunc(false, $"{ResUI.Downloading} {Utils.HumanFy(received / 1024)}/{Utils.HumanFy(asset.Size / 1024)}");
                    progress.Restart();
                }
            }
            if (received != asset.Size)
            {
                throw new InvalidDataException($"Размер скачанного ZIP {asset.Name} не совпадает с ожидаемым ({received} вместо {asset.Size} байт).");
            }

            destination.Position = 0;
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(destination, token));
            if (!hash.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SHA-256 скачанного ZIP {asset.Name} не совпадает с ожидаемым.");
            }
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            if (created)
            {
                DeleteGuiUpdateFile(filePath);
            }
            throw;
        }
    }

    internal static void DeleteGuiUpdateFile(string filePath)
    {
        try
        {
            File.Delete(filePath);
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: {filePath}", ex);
        }
    }

    public async Task CheckUpdateCore(ECoreType type, bool preRelease, CancellationToken cancellationToken = default)
    {
        var url = string.Empty;
        var fileName = string.Empty;

        downloadService.UpdateCompleted += (sender2, args) =>
        {
            if (args.Success)
            {
                _ = UpdateFunc(false, ResUI.MsgDownloadV2rayCoreSuccessfully);
                _ = UpdateFunc(false, ResUI.MsgUnpacking);

                try
                {
                    _ = UpdateFunc(true, fileName);
                }
                catch (Exception ex)
                {
                    _ = UpdateFunc(false, ex.Message);
                }
            }
            else
            {
                _ = UpdateFunc(false, args.Msg);
            }
        };
        downloadService.Error += (sender2, args) =>
        {
            var ex = args.GetException();
            var message = ex.Message;
            if (ex.InnerException != null)
            {
                message += " | " + ex.InnerException.Message;
            }
            _ = UpdateFunc(false, message);
        };

        await UpdateFunc(false, string.Format(ResUI.MsgStartUpdating, type));
        var result = await CheckUpdateAsync(type, preRelease, cancellationToken);
        if (result.Success)
        {
            await UpdateFunc(false, string.Format(ResUI.MsgParsingSuccessfully, type));
            await UpdateFunc(false, result.Msg);

            url = result.Url!;
            var ext = url.Contains(".tar.gz") ? ".tar.gz" : Path.GetExtension(url);
            fileName = Utils.GetTempPath(Utils.GetGuid() + ext);
            await downloadService.DownloadFileAsync(new() { FileUrl = url, FilePath = fileName }, cancellationToken);
        }
        else
        {
            if (!result.Msg.IsNullOrEmpty())
            {
                await UpdateFunc(false, result.Msg);
            }
        }
    }

    public async Task<UpdateResult> CheckHasUpdateOnly(ECoreType type, bool preRelease, CancellationToken cancellationToken = default)
    {
        if (!CoreInfoManager.Instance.IsCheckUpdateSupported(type))
        {
            return new UpdateResult(false, ResUI.MsgNotSupport);
        }

        var checkPreRelease = CoreInfoManager.Instance.GetCheckPreRelease(type, preRelease);
        if (type == ECoreType.v2rayN)
        {
            try
            {
                var (status, _) = await FindGuiRelease(checkPreRelease, GetInstalledGuiVersion(), GetGuiUpdateTarget(), cancellationToken);
                return status;
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                Logging.SaveLog(_tag, ex);
                throw;
            }
            catch (Exception ex)
            {
                Logging.SaveLog(_tag, ex);
                return new UpdateResult(false, WithManualUpdate($"Не удалось проверить обновление v2Flux: {ex.Message}", GetGuiCoreInfo().Url!));
            }
        }
        return await CheckUpdateAsync(type, checkPreRelease, cancellationToken);
    }

    public async Task<List<string>> CheckHasUpdateOnlyAll(CancellationToken cancellationToken = default)
    {
        var msgs = new List<string>();
        foreach (var type in CoreInfoManager.Instance.GetCheckUpdateCoreTypes())
        {
            if (!(_config.CheckUpdateItem.SelectedCoreTypes?.Contains(type.ToString()) ?? true))
            {
                continue;
            }

            var preRelease = _config.CheckUpdateItem.CheckPreReleaseCoreTypes?.Contains(type.ToString()) ?? false;
            var result = await CheckHasUpdateOnly(type, preRelease, cancellationToken);
            if (result.Success && result.Version != null)
            {
                var msg = string.Format(ResUI.MsgCheckUpdateHasNewVersion, type, result.Version);
                msgs.Add(msg);
                AppManager.Instance.SetLastCheckUpdateResult(type, msg);
            }
            else
            {
                AppManager.Instance.SetLastCheckUpdateResult(type, result.Msg);
            }
        }
        return msgs;
    }

    public async Task UpdateGeoFileAll(CancellationToken cancellationToken = default)
    {
        var requests = new List<FileDownloadRequest>();
        requests.AddRange(GetGeoFilesRequest());
        requests.AddRange(GetOtherFilesRequest());
        requests.AddRange(await GetSrsFileAllRequest());
        // NOTE: srs files are more small, so we reverse the order to ensure a good download experience for the user.
        requests.Reverse();
        await DownloadGeoFiles(requests, cancellationToken);
        await UpdateFunc(true, string.Format(ResUI.MsgDownloadGeoFileSuccessfully, "geo"));
    }

    #region CheckUpdate private

    private async Task<UpdateResult> CheckUpdateAsync(ECoreType type, bool preRelease, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await GetRemoteVersion(type, preRelease, cancellationToken);
            if (!result.Success || result.Version is null)
            {
                return result;
            }
            return await ParseDownloadUrl(type, result, cancellationToken);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            await UpdateFunc(false, ex.Message);
            return new UpdateResult(false, ex.Message);
        }
    }

    private async Task<UpdateResult> GetRemoteVersion(ECoreType type, bool preRelease, CancellationToken cancellationToken = default)
    {
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(type);
        if (coreInfo == null)
        {
            return new UpdateResult(false, "");
        }

        var tagName = await ReleaseSource.GetLatestTag(coreInfo, preRelease, cancellationToken);
        if (string.IsNullOrEmpty(tagName))
        {
            return new UpdateResult(false, "");
        }
        return new UpdateResult(true, SemanticVersion.ParseOrZero(tagName));
    }

    private static string GetProgressMsg(GitHubReleaseProgress progress)
    {
        switch (progress.Stage)
        {
            case EGitHubReleaseStage.LatestRedirect:
                return string.Format(ResUI.MsgCheckUpdateViaLatest, progress.CoreType);
            case EGitHubReleaseStage.ReleasesApi:
                return string.Format(ResUI.MsgCheckUpdateViaApi, progress.CoreType);
            case EGitHubReleaseStage.ReleasesApiFailed:
                return string.Format(ResUI.MsgCheckUpdateViaApiFailed, progress.CoreType);
            case EGitHubReleaseStage.GitRefs:
                return string.Format(ResUI.MsgCheckUpdateViaGitRefs, progress.CoreType);
            case EGitHubReleaseStage.GitRefsFailed:
                return string.Format(ResUI.MsgCheckUpdateViaGitRefsFailed, progress.CoreType);
            default:
                return string.Empty;
        }
    }

    [GeneratedRegex(@"v?(?<version>\d+\.\d+\.\d+(?:-[0-9a-zA-Z.-]+)?(?:\+[0-9a-zA-Z.-]+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex SemVerRegex();

    private async Task<SemanticVersion> GetCoreVersion(ECoreType type, CancellationToken cancellationToken = default)
    {
        try
        {
            var coreInfo = CoreInfoManager.Instance.GetCoreInfo(type);
            var filePath = string.Empty;
            foreach (var name in coreInfo.CoreExes)
            {
                var vName = Utils.GetBinPath(Utils.GetExeName(name), coreInfo.CoreType.ToString());
                if (File.Exists(vName))
                {
                    filePath = vName;
                    break;
                }
            }

            if (!File.Exists(filePath))
            {
                var msg = string.Format(ResUI.NotFoundCore, @"", "", "");
                //ShowMsg(true, msg);
                return SemanticVersion.Zero;
            }

            var result = await Utils.GetCliWrapOutput(filePath, coreInfo.VersionArg, cancellationToken);
            var echo = result ?? "";
            var version = SemVerRegex().Match(echo).Groups["version"].Value;
            return SemanticVersion.ParseOrZero(version);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            await UpdateFunc(false, ex.Message);
            return SemanticVersion.Zero;
        }
    }

    private async Task<UpdateResult> ParseDownloadUrl(ECoreType type, UpdateResult result, CancellationToken cancellationToken = default)
    {
        try
        {
            var version = result.Version ?? new SemanticVersion(0, 0, 0);
            var coreInfo = CoreInfoManager.Instance.GetCoreInfo(type);
            var coreUrl = await GetUrlFromCore(coreInfo) ?? string.Empty;
            SemanticVersion curVersion;
            string message;
            string? url;
            switch (type)
            {
                case ECoreType.v2fly:
                case ECoreType.Xray:
                case ECoreType.v2fly_v5:
                case ECoreType.mihomo:
                    {
                        curVersion = await GetCoreVersion(type, cancellationToken);
                        message = string.Format(ResUI.IsLatestCore, type, curVersion.ToStandardVersionString("v"));
                        url = string.Format(coreUrl, version);
                        break;
                    }

                case ECoreType.sing_box:
                    {
                        curVersion = await GetCoreVersion(type, cancellationToken);
                        message = string.Format(ResUI.IsLatestCore, type, curVersion.ToStandardVersionString("v"));
                        url = string.Format(coreUrl, version, version.ToString().RemovePrefix("v"));
                        break;
                    }
                default:
                    throw new ArgumentException("Type");
            }

            if (curVersion >= version && !version.Equals(new SemanticVersion(0, 0, 0)))
            {
                return new UpdateResult(false, message);
            }

            result.Url = url;
            return result;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            await UpdateFunc(false, ex.Message);
            return new UpdateResult(false, ex.Message);
        }
    }

    private async Task<string?> GetUrlFromCore(CoreInfo? coreInfo)
    {
        if (Utils.IsWindows())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => coreInfo?.DownloadUrlWinArm64,
                Architecture.X64 => coreInfo?.DownloadUrlWin64,
                _ => null,
            };
        }
        else if (Utils.IsLinux())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => coreInfo?.DownloadUrlLinuxArm64,
                Architecture.RiscV64 => coreInfo?.DownloadUrlLinuxRiscV64,
                Architecture.LoongArch64 => coreInfo?.DownloadUrlLinuxLoong64,
                Architecture.X64 => coreInfo?.DownloadUrlLinux64,
                _ => null,
            };
        }
        else if (Utils.IsMacOS())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => coreInfo?.DownloadUrlOSXArm64,
                Architecture.X64 => coreInfo?.DownloadUrlOSX64,
                _ => null,
            };
        }
        return await Task.FromResult("");
    }

    #endregion CheckUpdate private

    #region Geo private

    private List<FileDownloadRequest> GetGeoFilesRequest()
    {
        var geoUrl = string.IsNullOrEmpty(_config?.RoutingBasicItem.GeoSourceUrl)
            ? Global.GeoUrl
            : _config.RoutingBasicItem.GeoSourceUrl;

        List<string> files = ["geosite", "geoip"];
        return
        [
            .. from geoName in files
            let fileName = $"{geoName}.dat"
            let targetPath = Utils.GetBinPath($"{fileName}")
            let url = string.Format(geoUrl, geoName)
            select new FileDownloadRequest()
            {
                FileUrl = url,
                FilePath = targetPath,
                DisplayFileName = fileName,
            },
        ];
    }

    private List<FileDownloadRequest> GetOtherFilesRequest()
    {
        //If it is not in China area, no update is required
        if (_config.RoutingBasicItem.GeoSourceUrl.IsNotEmpty())
        {
            return [];
        }

        return
        [
            .. Global.OtherGeoUrls.Select(url =>
            {
                var fileName = Path.GetFileName(url);
                var targetPath = Utils.GetBinPath($"{fileName}");
                return new FileDownloadRequest()
                {
                    FileUrl = url,
                    FilePath = targetPath,
                    DisplayFileName = fileName,
                };
            }),
        ];
    }

    private async Task<List<FileDownloadRequest>> GetSrsFileAllRequest()
    {
        var geoipFiles = new List<string>();
        var geoSiteFiles = new List<string>();

        // Collect from routing rules
        var routingItems = await ConfigDbQuery.RoutingItems();
        foreach (var routing in routingItems)
        {
            var rules = JsonUtils.Deserialize<List<RulesItem>>(routing.RuleSet);
            foreach (var item in rules ?? [])
            {
                AddPrefixedItems(item.Ip, Global.GeoIPPrefix, geoipFiles);
                AddPrefixedItems(item.Domain, Global.GeoSitePrefix, geoSiteFiles);
            }
        }

        // Collect from DNS configuration
        var dnsItem = await ConfigDbQuery.GetDNSItem(ECoreType.sing_box);
        if (dnsItem != null)
        {
            ExtractDnsRuleSets(dnsItem.NormalDNS, geoipFiles, geoSiteFiles);
            ExtractDnsRuleSets(dnsItem.TunDNS, geoipFiles, geoSiteFiles);
        }

        // Append default items
        geoSiteFiles.AddRange(["google", "cn", "geolocation-cn", "category-ads-all"]);

        // Download files
        var path = Utils.GetBinPath("srss");
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
        }

        return
        [
            .. geoipFiles.Distinct().Select(f => (type: "geoip", file: f))
                .Concat(geoSiteFiles.Distinct().Select(f => (type: "geosite", file: f)))
                .Select(item => GetSrsFileRequest(item.type, item.file)),
        ];
    }

    private void AddPrefixedItems(List<string>? items, string prefix, List<string> output)
    {
        if (items == null)
        {
            return;
        }

        foreach (var item in items)
        {
            if (item.StartsWith(prefix))
            {
                output.Add(item.Substring(prefix.Length));
            }
        }
    }

    private void ExtractDnsRuleSets(string? dnsJson, List<string> geoipFiles, List<string> geoSiteFiles)
    {
        if (string.IsNullOrEmpty(dnsJson))
        {
            return;
        }

        try
        {
            var dns = JsonUtils.Deserialize<Dns4Sbox>(dnsJson);
            if (dns?.rules != null)
            {
                foreach (var rule in dns.rules)
                {
                    ExtractSrsRuleSets(rule, geoipFiles, geoSiteFiles);
                }
            }
        }
        catch { }
    }

    private void ExtractSrsRuleSets(Rule4Sbox? rule, List<string> geoipFiles, List<string> geoSiteFiles)
    {
        if (rule == null)
        {
            return;
        }

        AddPrefixedItems(rule.rule_set, "geosite-", geoSiteFiles);
        AddPrefixedItems(rule.rule_set, "geoip-", geoipFiles);

        // Handle nested rules recursively
        if (rule.rules != null)
        {
            foreach (var nestedRule in rule.rules)
            {
                ExtractSrsRuleSets(nestedRule, geoipFiles, geoSiteFiles);
            }
        }
    }

    private FileDownloadRequest GetSrsFileRequest(string type, string srsName)
    {
        var srsUrl = string.IsNullOrEmpty(_config.RoutingBasicItem.SrsSourceUrl)
                        ? Global.SingboxRulesetUrl
                        : _config.RoutingBasicItem.SrsSourceUrl;

        var fileName = $"{type}-{srsName}.srs";
        var targetPath = Path.Combine(Utils.GetBinPath("srss"), fileName);
        var url = string.Format(srsUrl, type, $"{type}-{srsName}", srsName);

        return new FileDownloadRequest()
        {
            FileUrl = url,
            FilePath = targetPath,
            DisplayFileName = fileName,
        };
    }

    private async Task DownloadGeoFiles(List<FileDownloadRequest> requests, CancellationToken cancellationToken = default)
    {
        var tmpFilePathDict = new Dictionary<string, string>();
        var tmpFileRequests = new List<FileDownloadRequest>();
        foreach (var request in requests)
        {
            var tmpFilePath = Utils.GetTempPath(Utils.GetGuid());
            tmpFilePathDict[request.FilePath] = tmpFilePath;
            tmpFileRequests.Add(request with
            {
                FilePath = tmpFilePath,
            });
        }

        downloadService.UpdateCompleted += (sender2, args) =>
        {
            if (args.Success)
            {
                //_ = UpdateFunc(false, string.Format(ResUI.MsgDownloadGeoFileSuccessfully, fileName));

                foreach (var request in requests)
                {
                    try
                    {
                        //if (File.Exists(tmpFileName))
                        //{
                        //    File.Copy(tmpFileName, targetPath, true);

                        //    File.Delete(tmpFileName);
                        //    //await    UpdateFunc(true, "");
                        //}
                        var tmpFileName = tmpFilePathDict[request.FilePath];
                        if (File.Exists(tmpFileName))
                        {
                            File.Copy(tmpFileName, request.FilePath, true);
                            File.Delete(tmpFileName);
                        }
                    }
                    catch (Exception ex)
                    {
                        _ = UpdateFunc(false, ex.Message);
                    }
                }
            }
            else
            {
                _ = UpdateFunc(false, args.Msg);
            }
        };
        downloadService.Error += (sender2, args) =>
        {
            var ex = args.GetException();
            var message = ex.Message;
            if (ex.InnerException != null)
            {
                message += " | " + ex.InnerException.Message;
            }
            _ = UpdateFunc(false, message);
        };

        await downloadService.DownloadSmallFilesAsync(tmpFileRequests, cancellationToken);
    }

    #endregion Geo private

    private async Task UpdateFunc(bool notify, string msg)
    {
        await _updateFunc?.Invoke(notify, msg);
    }
}
