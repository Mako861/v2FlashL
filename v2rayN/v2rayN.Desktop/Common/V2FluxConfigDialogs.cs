using ServiceLib.Common;
using ServiceLib.Manager;
using ServiceLib.V2Flux;
using v2rayN.Desktop.Views;

namespace v2rayN.Desktop.Common;

/// <summary>
/// Opens the read-only config viewer for previews or for the configurations
/// currently loaded by the managed Mihomo/Xray pair.
/// </summary>
public static class V2FluxConfigDialogs
{
    public static Task ShowLoadedMihomoAsync(Window owner) => ShowLoadedAsync(owner, mihomo: true);

    public static Task ShowLoadedXrayAsync(Window owner) => ShowLoadedAsync(owner, mihomo: false);

    public static async Task ShowPreviewAsync(
        Window owner,
        string title,
        string content,
        string? subtitle = null,
        IReadOnlyList<string>? notes = null,
        V2FluxCodeKind kind = V2FluxCodeKind.Plain)
    {
        try
        {
            var window = new V2FluxConfigPreviewWindow(title, content, subtitle, notes, kind);
            await window.ShowDialog(owner);
        }
        catch (Exception ex) when (kind != V2FluxCodeKind.Plain)
        {
            // Highlighting/layout must never prevent viewing a loaded config:
            // retry once as plain read-only text and keep the diagnostic.
            Logging.SaveLog("V2FluxConfigDialogs.ShowPreview(plain fallback)", ex);
            var plain = new V2FluxConfigPreviewWindow(title, content, subtitle, notes, V2FluxCodeKind.Plain);
            await plain.ShowDialog(owner);
        }
    }

    private static async Task ShowLoadedAsync(Window owner, bool mihomo)
    {
        try
        {
            var config = mihomo
                ? V2FluxHost.Current.GetLoadedMihomoConfig()
                : V2FluxHost.Current.GetLoadedXrayConfig();
            if (config is null)
            {
                var running = CoreManager.Instance.IsManagedCoreRunning;
                Logging.SaveLog($"V2FluxConfigDialogs: loaded {(mihomo ? "Mihomo" : "Xray")} config is null (managedRunning={running})");
                NoticeManager.Instance.SendMessageEx(mihomo
                    ? (running
                        ? "Загруженный конфиг Mihomo недоступен: нет ни снимка в памяти, ни файла configPre.json. Перезапустите профиль."
                        : "Загруженного конфига Mihomo сейчас нет: managed-профиль не запущен. Запустите VPN и повторите.")
                    : (running
                        ? "Загруженный конфиг Xray недоступен: нет ни снимка в памяти, ни файла config.json. Перезапустите профиль."
                        : "Загруженного конфига Xray сейчас нет: managed-профиль не запущен. Запустите VPN и повторите."));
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
            var kind = mihomo ? V2FluxCodeKind.Yaml : V2FluxCodeKind.Json;
            await ShowPreviewAsync(owner, $"Загруженный конфиг {config.Core}", config.Content, subtitle, notes, kind);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("V2FluxConfigDialogs.ShowLoaded", ex);
            var detail = ex.Message.Length > 160 ? ex.Message[..160] : ex.Message;
            NoticeManager.Instance.SendMessageEx($"Не удалось открыть загруженный конфиг: {ex.GetType().Name}: {detail}");
        }
    }
}
