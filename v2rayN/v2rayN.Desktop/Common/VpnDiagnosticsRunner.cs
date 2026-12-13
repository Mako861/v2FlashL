using System.Diagnostics;

namespace v2rayN.Desktop.Common;

public static class VpnDiagnosticsRunner
{
    public static async Task RunAsync()
    {
        var script = Path.Combine(Utils.StartupPath(), "tools", "vpn-check-v4.ps1");
        if (!File.Exists(script))
        {
            NoticeManager.Instance.SendMessageEx("Не найден tools/vpn-check-v4.ps1 в папке программы.");
            return;
        }

        var report = Utils.GetLogPath($"vpn-diag-{DateTime.Now:yyyyMMdd-HHmmss}.html");
        NoticeManager.Instance.SendMessageEx("Запускается локальная диагностика VPN. Отчёт не отправляется автоматически.");
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = false,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("-NoOpen");
        psi.ArgumentList.Add("-OutFile");
        psi.ArgumentList.Add(report);

        using var process = Process.Start(psi);
        if (process is null)
        {
            NoticeManager.Instance.SendMessageEx("Не удалось запустить PowerShell.");
            return;
        }
        await process.WaitForExitAsync();
        if (File.Exists(report))
        {
            ProcUtils.ProcessStart(report);
        }
        else
        {
            NoticeManager.Instance.SendMessageEx("Отчёт диагностики не создан.");
        }
    }
}
