using NLog;
using NLog.Config;
using NLog.Targets;

namespace ServiceLib.Common;

public class Logging
{
    private static readonly Logger _logger1 = LogManager.GetLogger("Log1");
    private static readonly Logger _logger2 = LogManager.GetLogger("Log2");

    public static void Setup()
    {
        LoggingConfiguration config = new();
        FileTarget fileTarget = new();
        config.AddTarget("file", fileTarget);
        fileTarget.Layout = "${longdate}-${level:uppercase=true} ${message}";
        fileTarget.FileName = Utils.GetLogPath("${shortdate}.txt");
        fileTarget.ArchiveAboveSize = 10L * 1024 * 1024;
        fileTarget.MaxArchiveFiles = 5;
        config.LoggingRules.Add(new LoggingRule("*", LogLevel.Debug, fileTarget));
        LogManager.Configuration = config;
        TrimLogDirectory();
    }

    public static void LoggingEnabled(bool enable)
    {
        if (enable)
        {
            LogManager.ResumeLogging();
        }
        else
        {
            LogManager.SuspendLogging();
        }
    }

    /// <summary>
    /// Keeps guiLogs bounded: NLog rotates the active file, and daily files are
    /// still kept forever otherwise. Delete the oldest files once the folder
    /// exceeds this cap; the current NLog handle is left untouched if locked.
    /// </summary>
    private const long MaxTotalLogBytes = 50L * 1024 * 1024;

    private static void TrimLogDirectory()
    {
        try
        {
            var dir = Utils.GetLogPath();
            if (!Directory.Exists(dir))
            {
                return;
            }
            long total = 0;
            foreach (var file in new DirectoryInfo(dir).GetFiles("*.txt")
                         .OrderByDescending(f => f.LastWriteTimeUtc))
            {
                total += file.Length;
                if (total <= MaxTotalLogBytes)
                {
                    continue;
                }
                try
                {
                    file.Delete();
                }
                catch
                {
                    // The active file may be held open by the platform.
                }
            }
        }
        catch
        {
            // Log retention must never prevent the app from starting.
        }
    }

    public static void SaveLog(string strContent)
    {
        if (!LogManager.IsLoggingEnabled())
        {
            return;
        }

        _logger1.Info(strContent);
    }

    public static void SaveLog(string strTitle, Exception ex)
    {
        if (!LogManager.IsLoggingEnabled())
        {
            return;
        }

        _logger2.Debug($"{strTitle},{ex.Message}");
        _logger2.Debug(ex.StackTrace);
        if (ex?.InnerException != null)
        {
            _logger2.Error(ex.InnerException);
        }
    }
}
