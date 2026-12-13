using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using ServiceLib.Manager;
using ServiceLib.Models.Configs;
using ServiceLib.Models.Dto;
using ServiceLib.Services;
using ServiceLib.ViewModels;
using ServiceLib.V2FlashL;

namespace V2FlashL.Tests;

public class GuiUpdateTests
{
    private const string Tag = "v8.0.5.5";
    private const string Api = $"https://api.github.com/repos/{V2FlashLConstants.UpdateRepository}/releases";
    private const string Page = $"https://github.com/{V2FlashLConstants.UpdateRepository}/releases/tag/{Tag}";
    private const string DesktopX64 = "v2FlashL-windows-64-desktop.zip";
    private const string ManifestUrl = "https://example.test/manifest-from-api";
    private const string ZipUrl = "https://example.test/zip-from-api";
    private static readonly UpdateService.GuiUpdateTarget Target = new("win-x64", DesktopX64);
    private static readonly byte[] Zip = CreateZip();
    private static readonly string Sha256 = Convert.ToHexString(SHA256.HashData(Zip));

    [Test]
    [Arguments("WINDOWS", Architecture.X64, true, "win-x64", DesktopX64)]
    [Arguments("WINDOWS", Architecture.Arm64, true, "win-arm64", "v2FlashL-windows-arm64-desktop.zip")]
    [Arguments("WINDOWS", Architecture.X64, false, "win-x64", "v2FlashL-windows-64.zip")]
    [Arguments("LINUX", Architecture.X64, false, "linux-x64", "v2FlashL-linux-64.zip")]
    [Arguments("LINUX", Architecture.Arm64, false, "linux-arm64", "v2FlashL-linux-arm64.zip")]
    [Arguments("OSX", Architecture.Arm64, false, "osx-arm64", "v2FlashL-macos-arm64.zip")]
    public async Task MapsPlatformArchitectureAndDesktopToExpectedAsset(string os, Architecture arch, bool desktop,
        string expectedRid, string expectedName)
    {
        var target = UpdateService.GetGuiUpdateTarget(OSPlatform.Create(os), arch, desktop);
        await Assert.That(target?.Rid).IsEqualTo(expectedRid);
        await Assert.That(target?.Name).IsEqualTo(expectedName);
    }

    [Test]
    public async Task MissingMatchingAssetMakesNoDownloadRequest()
    {
        using var fixture = await Fixture.Create();
        fixture.MapRelease(Asset("v2FlashL-windows-64.zip", "https://example.test/wpf"),
            Asset("v2FlashL-windows-arm64-desktop.zip", "https://example.test/arm64"), ManifestAsset());

        var path = await fixture.Run();

        await Assert.That(path).IsNull();
        await Assert.That(fixture.Requests.Single()).IsEqualTo(Api + "/latest");
        await Assert.That(fixture.Messages.Last()).Contains(DesktopX64).And.Contains("обновитесь вручную").And.Contains(Page);
        await Assert.That(File.Exists(fixture.Path)).IsFalse();
    }

    [Test]
    public async Task VerifiedFilePathAndAmazToolArgumentRetainSpacesCyrillicAndLiteralPercentEscapes()
    {
        using var fixture = await Fixture.Create();
        fixture.MapRelease(Asset("v2FlashL-windows-64.zip", "https://example.test/wpf"),
            Asset(DesktopX64, ZipUrl), ManifestAsset());
        fixture.MapManifest(Sha256.ToLowerInvariant(), Zip.Length, Target.Rid);
        fixture.MapZip(Zip);

        var filePath = await fixture.Run();

        await Assert.That(filePath).IsEqualTo(fixture.Path);
        await Assert.That(File.Exists(filePath)).IsTrue();
        await Assert.That(fixture.Messages.Any(m => m.Contains(fixture.Path, StringComparison.Ordinal))).IsFalse();
        await Assert.That(string.Join("|", fixture.Requests)).IsEqualTo($"{Api}/latest|{ManifestUrl}|{ZipUrl}");
        var startInfo = CheckUpdateViewModel.CreateGuiUpgradeStartInfo("AmazTool test", filePath!, AppContext.BaseDirectory);
        await Assert.That(startInfo.FileName).IsEqualTo("AmazTool test");
        // AmazTool's backwards-compatible argument decoding must recover the same filesystem path.
        await Assert.That(Uri.UnescapeDataString(startInfo.ArgumentList.Single())).IsEqualTo(fixture.Path);
    }

    [Test]
    [Arguments(true, "SHA-256")]
    [Arguments(false, "Размер скачанного ZIP")]
    public async Task InvalidZipIsDeletedAndNeverReturnedForUpgrade(bool wrongSha, string message)
    {
        using var fixture = await Fixture.Create();
        fixture.MapRelease(Asset(DesktopX64, ZipUrl), ManifestAsset());
        fixture.MapManifest(Sha256, Zip.Length, Target.Rid);
        var responseZip = wrongSha ? Zip.ToArray() : Zip[..^1];
        if (wrongSha)
        {
            responseZip[^1] ^= 1;
        }
        fixture.MapZip(responseZip);

        var path = await fixture.Run();

        await Assert.That(path).IsNull();
        await Assert.That(File.Exists(fixture.Path)).IsFalse();
        await Assert.That(fixture.Requests.Last()).IsEqualTo(ZipUrl);
        await Assert.That(fixture.Messages.Last()).Contains(message).And.Contains(Page);
    }

    [Test]
    [Arguments(0, "win-arm64", "нет однозначной записи")]
    [Arguments(1, "win-x64", "не совпадает с данными GitHub")]
    public async Task InvalidManifestCannotBeBypassedByApiDigest(int sizeDifference, string rid, string message)
    {
        using var fixture = await Fixture.Create();
        fixture.MapRelease(Asset(DesktopX64, ZipUrl, "sha256:" + Sha256), ManifestAsset());
        fixture.MapManifest(Sha256, Zip.Length + sizeDifference, rid);

        var path = await fixture.Run();

        await Assert.That(path).IsNull();
        await Assert.That(string.Join("|", fixture.Requests)).IsEqualTo($"{Api}/latest|{ManifestUrl}");
        await Assert.That(fixture.Messages.Last()).Contains(message);
    }

    [Test]
    public async Task UsesApiDigestWhenThereIsNoManifest()
    {
        using var fixture = await Fixture.Create();
        fixture.MapRelease(Asset(DesktopX64, ZipUrl, "sha256:" + Sha256));
        fixture.MapZip(Zip);

        var path = await fixture.Run();

        await Assert.That(path).IsEqualTo(fixture.Path);
        await Assert.That(File.Exists(path)).IsTrue();
        await Assert.That(string.Join("|", fixture.Requests)).IsEqualTo($"{Api}/latest|{ZipUrl}");
    }

    [Test]
    [Arguments(null)]
    [Arguments("sha256:invalid")]
    public async Task MissingIntegrityMetadataDoesNotDownloadOrReturnZip(string? digest)
    {
        using var fixture = await Fixture.Create();
        fixture.MapRelease(Asset(DesktopX64, ZipUrl, digest));

        var path = await fixture.Run();

        await Assert.That(path).IsNull();
        await Assert.That(fixture.Requests.Single()).IsEqualTo(Api + "/latest");
        await Assert.That(fixture.Messages.Last()).Contains("Целостность ZIP не подтверждена").And.Contains(Page);
    }

    [Test]
    public async Task PrereleaseSelectionUsesPublishedApiReleasesNotDraftsOrPlainGitTags()
    {
        using var fixture = await Fixture.Create();
        fixture.MapPrereleases(Asset(DesktopX64, ZipUrl, "sha256:" + Sha256));
        fixture.MapZip(Zip);

        var path = await fixture.Run(preRelease: true);

        await Assert.That(path).IsEqualTo(fixture.Path);
        await Assert.That(string.Join("|", fixture.Requests)).IsEqualTo($"{Api}|{ZipUrl}");
    }

    [Test]
    public async Task CancellationWhileDownloadingDeletesPartialZip()
    {
        using var fixture = await Fixture.Create();
        using var cts = new CancellationTokenSource();
        fixture.MapRelease(Asset(DesktopX64, ZipUrl, "sha256:" + Sha256));
        fixture.MapInterruptedZip(Zip, cts);

        var canceled = false;
        try
        {
            await fixture.Run(cancellationToken: cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            canceled = true;
        }

        await Assert.That(canceled).IsTrue();
        await Assert.That(fixture.Requests.Last()).IsEqualTo(ZipUrl);
        await Assert.That(File.Exists(fixture.Path)).IsFalse();
        await Assert.That(fixture.Messages.Last()).Contains("отменено");
    }

    private static object Asset(string name, string url, string? digest = null) =>
        new { name, size = Zip.Length, browser_download_url = url, state = "uploaded", digest };

    private static object ManifestAsset() => Asset("release-manifest.json", ManifestUrl);

    private static byte[] CreateZip()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("v2FlashL/data.txt").Open()))
        {
            writer.Write("update");
        }
        return stream.ToArray();
    }

    private sealed class Fixture : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpContent>> _routes = new(StringComparer.Ordinal);
        public string Path { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, $"v2fl обновление %20-{Guid.NewGuid():N}.zip");
        public List<string> Requests { get; } = [];
        public List<string> Messages { get; } = [];

        public static async Task<Fixture> Create()
        {
            await CertPemManager.Instance.Init(new Config { GuiItem = new GUIItem() });
            return new Fixture();
        }

        public void MapRelease(params object[] assets) => MapJson(Api + "/latest", new { tag_name = Tag, html_url = Page, assets });

        public void MapPrereleases(params object[] assets) => MapJson(Api, new[]
        {
            new { tag_name = "v9.0.0", html_url = Page, draft = true, prerelease = false, assets = Array.Empty<object>() },
            new { tag_name = "v8.0.5.4", html_url = Page, draft = false, prerelease = false, assets = Array.Empty<object>() },
            new { tag_name = Tag + "-rc.1", html_url = Page, draft = false, prerelease = true, assets },
        });

        public void MapManifest(string sha256, int size, string rid) => MapJson(ManifestUrl, new
        {
            tag = Tag,
            assets = new[] { new { rid, name = DesktopX64, size, sha256 } },
        });

        public void MapZip(byte[] data) => _routes[ZipUrl] = () => new ByteArrayContent(data);

        public void MapInterruptedZip(byte[] data, CancellationTokenSource cancellation) =>
            _routes[ZipUrl] = () => new StreamContent(new InterruptedStream(data, cancellation));

        private void MapJson(string url, object value) => _routes[url] = () => new StringContent(JsonSerializer.Serialize(value));

        public async Task<string?> Run(bool preRelease = false, CancellationToken cancellationToken = default)
        {
            using var downloadService = new DownloadService { Handler = this };
            var updater = new UpdateService(downloadService, new Config(), (_, message) =>
            {
                Messages.Add(message);
                return Task.CompletedTask;
            });
            return await updater.CheckUpdateGuiN(preRelease, new SemanticVersion("8.0.5.4"), Target, () => Path, cancellationToken);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            return Task.FromResult(_routes.TryGetValue(url, out var factory)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = factory() }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                File.Delete(Path);
            }
            base.Dispose(disposing);
        }
    }

    private sealed class InterruptedStream(byte[] data, CancellationTokenSource cancellation) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position > 0)
            {
                cancellation.Cancel();
            }
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
