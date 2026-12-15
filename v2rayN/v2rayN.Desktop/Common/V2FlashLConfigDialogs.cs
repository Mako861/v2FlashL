using ServiceLib.Manager;
using ServiceLib.V2FlashL;
using v2rayN.Desktop.Views;

namespace v2rayN.Desktop.Common;

/// <summary>
/// Opens the read-only config viewer for previews or for the configurations
/// currently loaded by the managed Mihomo/Xray pair.
/// </summary>
public static class V2FlashLConfigDialogs
{
    public static Task ShowLoadedMihomoAsync(Window owner) => ShowLoadedAsync(owner, mihomo: true);

    public static Task ShowLoadedXrayAsync(Window owner) => ShowLoadedAsync(owner, mihomo: false);

    public static async Task ShowPreviewAsync(
        Window owner,
        string title,
        string content,
        string? subtitle = null,
        IReadOnlyList<string>? notes = null,
        V2FlashLCodeKind kind = V2FlashLCodeKind.Plain)
    {
        var window = new V2FlashLConfigPreviewWindow(title, content, subtitle, notes, kind);
        await window.ShowDialog(owner);
    }

    private static async Task ShowLoadedAsync(Window owner, bool mihomo)
    {
        try
        {
            var config = mihomo
                ? V2FlashLHost.Current.GetLoadedMihomoConfig()
                : V2FlashLHost.Current.GetLoadedXrayConfig();
            if (config is null)
            {
                NoticeManager.Instance.SendMessageEx(mihomo
                    ? "Загруженного конфига Mihomo сейчас нет: managed-профиль не запущен. Запустите VPN и повторите."
                    : "Загруженного конфига Xray сейчас нет: managed-профиль не запущен. Запустите VPN и повторите.");
                return;
            }
            var status = config.HotReloaded ? "hot-reload" : "загружено при старте/переключении";
            var mode = string.IsNullOrWhiteSpace(config.Mode)
                ? string.Empty
                : $" • режим: {config.Mode}";
            var subtitle = $"{config.Source} • {config.CapturedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} • {status}{mode}";
            var notes = config.Notes?.ToList() ?? [];
            if (!string.IsNullOrWhiteSpace(config.FilePath))
            {
                notes.Insert(0, config.HotReloaded
                    ? $"Снимок применённой конфигурации; файл на диске ({config.FilePath}) после hot-reload может быть устаревшим."
                    : $"Файл, переданный ядру при загрузке: {config.FilePath}");
            }
            var kind = mihomo ? V2FlashLCodeKind.Yaml : V2FlashLCodeKind.Json;
            await ShowPreviewAsync(owner, $"Загруженный конфиг {config.Core}", config.Content, subtitle, notes, kind);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("V2FlashLConfigDialogs.ShowLoaded", ex);
            NoticeManager.Instance.SendMessageEx("Не удалось открыть загруженный конфиг.");
        }
    }
}
