using NLog;
using ServiceLib.Common;

namespace ServiceLib.Tests.Common;

[NotInParallel]
public class LoggingToggleTests
{
    [Test]
    public async Task GuiLogSwitchSuspendsAndResumesFileLogging()
    {
        try
        {
            Logging.Setup();
            Logging.LoggingEnabled(false);
            await Assert.That(LogManager.IsLoggingEnabled()).IsFalse();
            Logging.SaveLog("canary while gui logging is disabled");

            Logging.LoggingEnabled(true);
            await Assert.That(LogManager.IsLoggingEnabled()).IsTrue();
            Logging.SaveLog("canary after gui logging is enabled again");
        }
        finally
        {
            Logging.LoggingEnabled(true);
        }
    }
}
