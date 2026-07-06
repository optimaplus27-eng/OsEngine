using OsEngine.Robots.Management;
using Xunit;

namespace OsEngine.Tests;

public class ManagerBotSupportTests
{
    [Fact]
    public void Version_IsSet()
    {
        Assert.Equal("1.0.4", ManagerBotVersion.Version);
        Assert.Equal("ManagerBot", ManagerBotVersion.BotName);
    }

    [Fact]
    public void TelegramMenu_HasFourCommands()
    {
        var menu = ManagerTelegramMenuFactory.Create();

        Assert.Equal(4, menu.Length);
        Assert.Contains(menu, c => c.Command == ManagerBotCommandIds.Stop && c.Description.Contains("СТОП"));
        Assert.Contains(menu, c => c.Command == ManagerBotCommandIds.Restart && c.Description.Contains("РЕ-СТАРТ"));
        Assert.Contains(menu, c => c.Command == ManagerBotCommandIds.ServerReboot && c.Description.Contains("СЕРВЕР"));
        Assert.Contains(menu, c => c.Command == ManagerBotCommandIds.Status && c.Description.Contains("СТАТУС"));
    }

    [Theory]
    [InlineData(ManagerBotCommandIds.Stop, ManagerBotAction.StopOsEngine)]
    [InlineData(ManagerBotCommandIds.Restart, ManagerBotAction.RestartOsEngine)]
    [InlineData(ManagerBotCommandIds.ServerReboot, ManagerBotAction.RebootServer)]
    [InlineData(ManagerBotCommandIds.Status, ManagerBotAction.ShowStatus)]
    public void CommandRouter_ResolvesKnownCommands(string command, ManagerBotAction expected)
    {
        Assert.True(ManagerCommandRouter.TryResolve(command, out ManagerBotAction action));
        Assert.Equal(expected, action);
    }

    [Fact]
    public void CommandRouter_UnknownCommand_ReturnsFalse()
    {
        Assert.False(ManagerCommandRouter.TryResolve("unknown", out ManagerBotAction action));
        Assert.Equal(ManagerBotAction.None, action);
    }

    [Fact]
    public void Paths_NormalizeEmptyToDefaults()
    {
        var paths = new ManagerBotPaths(string.Empty, string.Empty);

        Assert.Equal(ManagerBotPaths.DefaultStopBat, paths.StopBatPath);
        Assert.Equal(ManagerBotPaths.DefaultRestartBat, paths.RestartBatPath);
    }

    [Fact]
    public void Paths_TrimsCustomValues()
    {
        var paths = new ManagerBotPaths("  C:\\stop.bat  ", " C:\\restart.bat");

        Assert.Equal("C:\\stop.bat", paths.StopBatPath);
        Assert.Equal("C:\\restart.bat", paths.RestartBatPath);
    }

    [Fact]
    public void UiHints_AllActionsHaveTooltipAndCaption()
    {
        foreach (ManagerBotAction action in new[]
                 {
                     ManagerBotAction.StopOsEngine,
                     ManagerBotAction.RestartOsEngine,
                     ManagerBotAction.RebootServer,
                     ManagerBotAction.ShowStatus
                 })
        {
            Assert.False(string.IsNullOrWhiteSpace(ManagerBotUiHints.GetButtonCaption(action)));
            Assert.False(string.IsNullOrWhiteSpace(ManagerBotUiHints.GetTooltip(action)));
            Assert.False(string.IsNullOrWhiteSpace(ManagerBotUiHints.GetAckMessage(action)));
        }
    }

    [Fact]
    public void StatusFormatter_IncludesKeySections()
    {
        var snapshot = new ManagerStatusSnapshot
        {
            CollectedAtLocal = new DateTime(2026, 7, 5, 12, 0, 0),
            MachineName = "TEST-HOST",
            OsEngineRunning = true,
            OsEngineProcessCount = 1,
            OsEngineWorkingSetMb = 512,
            OsEnginePrivateMb = 480,
            TotalPhysicalMb = 16384,
            AvailablePhysicalMb = 8192,
            TotalCpuPercent = 12.5m,
            DriveName = "C:\\",
            DriveTotalGb = 256,
            DriveFreeGb = 100,
            CurrentProcessId = 1234,
            CurrentWorkingSetMb = 256,
            SystemUptime = TimeSpan.FromHours(26)
        };

        string text = ManagerStatusFormatter.Format(snapshot);

        Assert.Contains("TEST-HOST", text);
        Assert.Contains("OsEngine:", text);
        Assert.Contains("✅ Запущен", text);
        Assert.Contains("RAM:", text);
        Assert.Contains("Disk C:\\", text);
        Assert.Contains("1d 02:00:00", text);
    }

    [Fact]
    public void StatusFormatter_NotRunning_ShowsStopped()
    {
        var snapshot = new ManagerStatusSnapshot
        {
            MachineName = "HOST",
            OsEngineRunning = false
        };

        string text = ManagerStatusFormatter.Format(snapshot);

        Assert.Contains("❌ Не запущен", text);
    }

    [Fact]
    public void ScriptExecutor_MissingBat_ReturnsFailure()
    {
        var executor = new ManagerScriptExecutor(new ManagerBotPaths(
            @"C:\nonexistent\stop.bat",
            @"C:\nonexistent\restart.bat"));

        ManagerScriptResult result = executor.RunBatch(@"C:\nonexistent\stop.bat");

        Assert.False(result.Success);
        Assert.Contains("не найден", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StatusCollector_ReturnsSnapshot()
    {
        ManagerStatusSnapshot snapshot = ManagerStatusCollector.Collect();

        Assert.False(string.IsNullOrWhiteSpace(snapshot.MachineName));
        Assert.True(snapshot.OsEngineProcessCount >= 0);
        Assert.True(snapshot.CurrentProcessId > 0);
    }

    [Fact]
    public void ChatWhitelist_Build_IncludesPrimaryAndExtras()
    {
        IReadOnlyList<string> whitelist = ManagerTelegramChatWhitelist.Build(
            "111",
            new[] { "222", " 333 ", string.Empty, "111" });

        Assert.Equal(3, whitelist.Count);
        Assert.Contains("111", whitelist);
        Assert.Contains("222", whitelist);
        Assert.Contains("333", whitelist);
    }

    [Fact]
    public void ChatWhitelist_EmptyList_DeniesAll()
    {
        IReadOnlyList<string> whitelist = ManagerTelegramChatWhitelist.Build(string.Empty, null);

        Assert.Empty(whitelist);
        Assert.False(ManagerTelegramChatWhitelist.IsAuthorized("123", whitelist));
    }

    [Theory]
    [InlineData("111", true)]
    [InlineData("-100999", true)]
    [InlineData("999", false)]
    [InlineData("", false)]
    public void ChatWhitelist_IsAuthorized(string chatId, bool expected)
    {
        IReadOnlyList<string> whitelist = ManagerTelegramChatWhitelist.Build(
            "111",
            new[] { "-100999" });

        Assert.Equal(expected, ManagerTelegramChatWhitelist.IsAuthorized(chatId, whitelist));
    }

    [Fact]
    public void Paths_ResolveStartLightBat_FromRestartDirectory()
    {
        var paths = new ManagerBotPaths(
            @"C:\bots\stop.bat",
            @"C:\bots\restart_osengine_robots_light.bat",
            @"C:\bots\start_osengine_robots_light.bat");

        Assert.Equal(@"C:\bots\start_osengine_robots_light.bat", paths.ResolveStartLightBatPath());
    }

    [Fact]
    public void Paths_ResolveOsEngineExe_FromRestartDirectory()
    {
        var paths = new ManagerBotPaths(
            @"C:\bots\stop.bat",
            @"C:\bots\restart_osengine_robots_light.bat",
            @"C:\bots\start_osengine_robots_light.bat");

        Assert.Equal(@"C:\bots\OsEngine.exe", paths.ResolveOsEngineExePath());
    }

    [Fact]
    public void RestartGraceful_MissingExeAndBat_ReturnsFailure()
    {
        var executor = new ManagerScriptExecutor(new ManagerBotPaths(
            @"C:\nonexistent\stop.bat",
            @"C:\nonexistent\restart.bat",
            @"C:\nonexistent\start.bat"));

        ManagerScriptResult result = executor.RestartOsEngineGraceful(() => { }, 15);

        Assert.False(result.Success);
        Assert.Contains("OsEngine.exe", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RebootServerGraceful_WithoutShutdownCallback_ReturnsFailure()
    {
        var executor = new ManagerScriptExecutor(new ManagerBotPaths(
            @"C:\nonexistent\stop.bat",
            @"C:\nonexistent\restart.bat",
            @"C:\nonexistent\start.bat"));

        ManagerScriptResult result = executor.RebootServerGraceful(null, 60);

        Assert.False(result.Success);
        Assert.Contains("Graceful shutdown", result.Message, StringComparison.OrdinalIgnoreCase);
    }
}
