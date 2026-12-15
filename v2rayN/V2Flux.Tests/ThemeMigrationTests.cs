using ServiceLib;
using ServiceLib.Common;
using ServiceLib.Enums;
using ServiceLib.Handler.Data;
using ServiceLib.V2Flux;

namespace V2Flux.Tests;

[NotInParallel]
public class ThemeMigrationTests
{
    [Test]
    public async Task NormalizeMapsUnknownNonEmptyThemesToV2Flux()
    {
        await Assert.That(ThemeMigration.Normalize("LegacyCustomTheme")).IsEqualTo(nameof(ETheme.V2Flux));
        await Assert.That(ThemeMigration.Normalize("Unknown")).IsEqualTo(nameof(ETheme.V2Flux));
        await Assert.That(ThemeMigration.Normalize(" ")).IsEqualTo(nameof(ETheme.V2Flux));
    }

    [Test]
    public async Task NormalizeCanonicalizesKnownThemesCaseInsensitively()
    {
        foreach (var name in Enum.GetNames<ETheme>())
        {
            await Assert.That(ThemeMigration.Normalize(name)).IsEqualTo(name);
            await Assert.That(ThemeMigration.Normalize(name.ToLowerInvariant())).IsEqualTo(name);
            await Assert.That(ThemeMigration.Normalize(name.ToUpperInvariant())).IsEqualTo(name);
        }
    }

    [Test]
    public async Task NormalizeLeavesEmptyAndNullUnchanged()
    {
        await Assert.That(ThemeMigration.Normalize(null)).IsNull();
        await Assert.That(ThemeMigration.Normalize(string.Empty)).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task NormalizeIsIdempotent()
    {
        string?[] inputs = [null, string.Empty, " ", "Dark", "dark", nameof(ETheme.V2Flux), "LegacyCustomTheme"];
        foreach (var input in inputs)
        {
            var once = ThemeMigration.Normalize(input);
            await Assert.That(ThemeMigration.Normalize(once)).IsEqualTo(once);
        }
    }

    [Test]
    public async Task ConfigLoadMapsUnknownThemeToV2Flux()
    {
        await WithConfigAsync(
            """
            {
              "V2FluxItem": { "ThemeDefaultApplied": true },
              "UiItem": { "CurrentTheme": "LegacyCustomTheme" }
            }
            """,
            async () =>
            {
                await Assert.That(ConfigTextHandler.Init()).IsTrue();

                var config = ConfigTextHandler.Config;
                await Assert.That(config.UiItem.CurrentTheme).IsEqualTo(nameof(ETheme.V2Flux));
                await Assert.That(config.V2FluxItem).IsNotNull();
            });
    }

    [Test]
    public async Task ConfigLoadCanonicalizesKnownTheme()
    {
        await WithConfigAsync(
            """
            {
              "V2FluxItem": { "ThemeDefaultApplied": true },
              "UiItem": { "CurrentTheme": "dark" }
            }
            """,
            async () =>
            {
                await Assert.That(ConfigTextHandler.Init()).IsTrue();

                await Assert.That(ConfigTextHandler.Config.UiItem.CurrentTheme).IsEqualTo(nameof(ETheme.Dark));
            });
    }

    [Test]
    public async Task ConfigLoadLeavesEmptyThemeUnchanged()
    {
        // ThemeDefaultApplied=true models an existing profile, so the first-run
        // default seeding does not touch the empty value.
        await WithConfigAsync(
            """
            {
              "V2FluxItem": { "ThemeDefaultApplied": true },
              "UiItem": { "CurrentTheme": "" }
            }
            """,
            async () =>
            {
                await Assert.That(ConfigTextHandler.Init()).IsTrue();

                await Assert.That(ConfigTextHandler.Config.UiItem.CurrentTheme).IsEqualTo(string.Empty);
            });
    }

    [Test]
    public async Task ConfigLoadLeavesNullThemeUnchanged()
    {
        await WithConfigAsync(
            """
            {
              "V2FluxItem": { "ThemeDefaultApplied": true },
              "UiItem": { }
            }
            """,
            async () =>
            {
                await Assert.That(ConfigTextHandler.Init()).IsTrue();

                await Assert.That(ConfigTextHandler.Config.UiItem.CurrentTheme).IsNull();
            });
    }

    private static async Task WithConfigAsync(string json, Func<Task> test)
    {
        var configPath = Utils.GetConfigPath(Global.ConfigFileName);
        var hadConfig = File.Exists(configPath);
        var previousContent = hadConfig ? await File.ReadAllBytesAsync(configPath) : null;
        var previousConfig = ConfigState.Instance.Current;
        try
        {
            await File.WriteAllTextAsync(configPath, json);
            await test();
        }
        finally
        {
            ConfigState.Instance.SetCurrent(previousConfig);
            if (previousContent is not null)
            {
                await File.WriteAllBytesAsync(configPath, previousContent);
            }
            else
            {
                File.Delete(configPath);
            }
        }
    }
}
