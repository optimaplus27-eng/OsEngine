using System.IO;
using OsEngine.Robots.Arbitrage;
using OsEngine.Robots.Management;
using Xunit;

namespace OsEngine.Tests;

public class ManagerBotSupportTests
{
    [Fact]
    public void Version_IsSet()
    {
        Assert.Equal("1.0.9", ManagerBotVersion.Version);
        Assert.Equal("ManagerBot", ManagerBotVersion.BotName);
    }

    [Fact]
    public void PlannedRestart_MemorySustain_Triggers()
    {
        DateTime now = new DateTime(2026, 7, 28, 5, 0, 0, DateTimeKind.Utc);
        DateTime breachSince = now.AddMinutes(-10);

        ManagerPlannedRestartReason reason = ManagerPlannedRestartLogic.Evaluate(
            regimeOn: true,
            watchdogOn: true,
            actionInProgress: false,
            processUptime: TimeSpan.FromMinutes(60),
            minUptimeMinutes: 20,
            workingSetMb: 2100,
            memoryThresholdMb: 2000,
            memoryBreachSinceUtc: breachSince,
            nowUtc: now,
            memorySustainMinutes: 10,
            zombieHardCountInWindow: 0,
            zombieHardThreshold: 6);

        Assert.Equal(ManagerPlannedRestartReason.Memory, reason);
    }

    [Fact]
    public void PlannedRestart_MemoryBelowThreshold_NoTrigger()
    {
        DateTime now = DateTime.UtcNow;
        ManagerPlannedRestartReason reason = ManagerPlannedRestartLogic.Evaluate(
            regimeOn: true,
            watchdogOn: true,
            actionInProgress: false,
            processUptime: TimeSpan.FromHours(2),
            minUptimeMinutes: 20,
            workingSetMb: 800,
            memoryThresholdMb: 2000,
            memoryBreachSinceUtc: DateTime.MinValue,
            nowUtc: now,
            memorySustainMinutes: 10,
            zombieHardCountInWindow: 0,
            zombieHardThreshold: 6);

        Assert.Equal(ManagerPlannedRestartReason.None, reason);
    }

    [Fact]
    public void PlannedRestart_ZombieHardCount_Triggers()
    {
        ManagerPlannedRestartReason reason = ManagerPlannedRestartLogic.Evaluate(
            regimeOn: true,
            watchdogOn: true,
            actionInProgress: false,
            processUptime: TimeSpan.FromHours(1),
            minUptimeMinutes: 20,
            workingSetMb: 900,
            memoryThresholdMb: 2000,
            memoryBreachSinceUtc: DateTime.MinValue,
            nowUtc: DateTime.UtcNow,
            memorySustainMinutes: 10,
            zombieHardCountInWindow: 6,
            zombieHardThreshold: 6);

        Assert.Equal(ManagerPlannedRestartReason.ZombieConnect, reason);
    }

    [Fact]
    public void PlannedRestart_BlockedWhenRegimeOffOrYoungUptime()
    {
        Assert.Equal(
            ManagerPlannedRestartReason.None,
            ManagerPlannedRestartLogic.Evaluate(
                regimeOn: false,
                watchdogOn: true,
                actionInProgress: false,
                processUptime: TimeSpan.FromHours(2),
                minUptimeMinutes: 20,
                workingSetMb: 5000,
                memoryThresholdMb: 2000,
                memoryBreachSinceUtc: DateTime.UtcNow.AddMinutes(-30),
                nowUtc: DateTime.UtcNow,
                memorySustainMinutes: 10,
                zombieHardCountInWindow: 20,
                zombieHardThreshold: 6));

        Assert.Equal(
            ManagerPlannedRestartReason.None,
            ManagerPlannedRestartLogic.Evaluate(
                regimeOn: true,
                watchdogOn: true,
                actionInProgress: false,
                processUptime: TimeSpan.FromMinutes(5),
                minUptimeMinutes: 20,
                workingSetMb: 5000,
                memoryThresholdMb: 2000,
                memoryBreachSinceUtc: DateTime.UtcNow.AddMinutes(-30),
                nowUtc: DateTime.UtcNow,
                memorySustainMinutes: 10,
                zombieHardCountInWindow: 20,
                zombieHardThreshold: 6));
    }

    [Fact]
    public void PlannedRestart_CountsZombieHardLinesInWindow()
    {
        string[] lines =
        {
            "28.07.2026 4:00:00;System;🩺 Exchange health [bybit]: HARD StopServer→StartServer (zombie Connect, stale=2/2);",
            "28.07.2026 4:05:00;User;🩺 Exchange health [binance]: HARD reconnect (zombie Connect, stale warm 1/1);",
            "28.07.2026 4:06:00;System;⏰ Wake stale tabs (all): ReconnectHard ×4;",
            "28.07.2026 3:00:00;System;🩺 Exchange health [okx]: HARD StopServer→StartServer (zombie Connect, stale=1/1);"
        };

        int count = ManagerPlannedRestartLogic.CountZombieHardInWindow(
            lines,
            maxAgeMinutes: 90,
            getAgeMinutes: line =>
            {
                // Fixed ages for unit test (do not depend on wall clock).
                if (line.Contains("4:00:00")) return 10;
                if (line.Contains("4:05:00")) return 5;
                if (line.Contains("3:00:00")) return 120;
                return 1;
            });

        Assert.Equal(2, count);
        Assert.True(ManagerPlannedRestartLogic.IsZombieHardReconnectLine(lines[0]));
        Assert.False(ManagerPlannedRestartLogic.IsZombieHardReconnectLine(lines[2]));
    }

    [Fact]
    public void PlannedRestart_UpdateBreachSince_ResetsWhenBelow()
    {
        DateTime now = DateTime.UtcNow;
        DateTime since = ManagerPlannedRestartLogic.UpdateBreachSinceUtc(true, DateTime.MinValue, now);
        Assert.Equal(now, since);
        Assert.Equal(DateTime.MinValue, ManagerPlannedRestartLogic.UpdateBreachSinceUtc(false, since, now));
    }

    [Fact]
    public void PlannedRestart_Defaults_AreRaisedForRamWithoutHarmingTrade()
    {
        Assert.Equal(2800, ManagerPlannedRestartLogic.DefaultMemoryThresholdMb);
        Assert.Equal(20, ManagerPlannedRestartLogic.DefaultMemorySustainMin);
        Assert.Equal(45, ManagerPlannedRestartLogic.DefaultMinUptimeMin);
        Assert.Equal(10, ManagerPlannedRestartLogic.DefaultFundingBufferMinutes);
    }

    [Fact]
    public void PlannedRestart_CountLiveFromStates_OpenOpeningClosing()
    {
        Assert.Equal(0, ManagerPlannedRestartLogic.CountLiveFromStates(null));
        Assert.Equal(3, ManagerPlannedRestartLogic.CountLiveFromStates(
            new[] { "Open", "Opening", "Closing", "Done", "OpeningFail" }));
        Assert.True(ManagerPlannedRestartLogic.IsLiveWatchdogState("ClosingFail"));
        Assert.False(ManagerPlannedRestartLogic.IsLiveWatchdogState("Done"));
    }

    [Fact]
    public void PlannedRestart_ResolveDefer_LiveOpenBeatsFundingWindow()
    {
        DateTime fundingMinute = new DateTime(2026, 8, 29, 8, 3, 0, DateTimeKind.Utc);
        Assert.Equal(
            ManagerWatchdogDeferReason.LiveOpen,
            ManagerPlannedRestartLogic.ResolveDefer(2, fundingMinute, 10));
        Assert.Equal(
            ManagerWatchdogDeferReason.FundingWindow,
            ManagerPlannedRestartLogic.ResolveDefer(0, fundingMinute, 10));
        DateTime midHour = new DateTime(2026, 8, 29, 8, 30, 0, DateTimeKind.Utc);
        Assert.Equal(
            ManagerWatchdogDeferReason.None,
            ManagerPlannedRestartLogic.ResolveDefer(0, midHour, 10));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(9, true)]
    [InlineData(10, false)]
    [InlineData(30, false)]
    [InlineData(50, true)]
    [InlineData(59, true)]
    public void PlannedRestart_HourlyFundingBuffer(int minute, bool expected)
    {
        DateTime utc = new DateTime(2026, 8, 29, 12, minute, 0, DateTimeKind.Utc);
        Assert.Equal(expected, ManagerPlannedRestartLogic.IsInHourlyFundingBuffer(utc, 10));
    }

    [Fact]
    public void PlannedRestart_CompactCancelsWhenWsDropsBelowThreshold()
    {
        Assert.True(ManagerPlannedRestartLogic.ShouldCancelMemoryRestartAfterCompact(2100, 2800));
        Assert.False(ManagerPlannedRestartLogic.ShouldCancelMemoryRestartAfterCompact(2800, 2800));
        Assert.False(ManagerPlannedRestartLogic.ShouldCancelMemoryRestartAfterCompact(3000, 2800));
    }

    [Fact]
    public void PlannedRestart_DeferLog_ThrottledFiveMinutes()
    {
        DateTime now = new DateTime(2026, 8, 29, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(ManagerPlannedRestartLogic.ShouldLogDefer(DateTime.MinValue, now, 300));
        Assert.False(ManagerPlannedRestartLogic.ShouldLogDefer(now, now.AddMinutes(4), 300));
        Assert.True(ManagerPlannedRestartLogic.ShouldLogDefer(now, now.AddMinutes(5), 300));
        Assert.Contains("live Open", ManagerPlannedRestartLogic.FormatDeferMessage(
            ManagerWatchdogDeferReason.LiveOpen, 2, now));
    }

    [Fact]
    public void TelegramMenu_HasFiveCommands()
    {
        var menu = ManagerTelegramMenuFactory.Create();

        Assert.Equal(5, menu.Length);
        Assert.Contains(menu, c => c.Command == ManagerBotCommandIds.Stop && c.Description.Contains("СТОП"));
        Assert.Contains(menu, c => c.Command == ManagerBotCommandIds.Restart && c.Description.Contains("РЕ-СТАРТ"));
        Assert.Contains(menu, c => c.Command == ManagerBotCommandIds.ServerReboot && c.Description.Contains("СЕРВЕР"));
        Assert.Contains(menu, c => c.Command == ManagerBotCommandIds.Status && c.Description.Contains("СТАТУС"));
        Assert.Contains(menu, c => c.Command == ManagerBotCommandIds.Bots && c.Description.Contains("БОТЫ"));
    }

    [Theory]
    [InlineData(ManagerBotCommandIds.Stop, ManagerBotAction.StopOsEngine)]
    [InlineData(ManagerBotCommandIds.Restart, ManagerBotAction.RestartOsEngine)]
    [InlineData(ManagerBotCommandIds.ServerReboot, ManagerBotAction.RebootServer)]
    [InlineData(ManagerBotCommandIds.Status, ManagerBotAction.ShowStatus)]
    [InlineData(ManagerBotCommandIds.Bots, ManagerBotAction.ShowBotsReport)]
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
                     ManagerBotAction.ShowStatus,
                     ManagerBotAction.ShowBotsReport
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
    public void BotsReportFormatter_IncludesKeySections()
    {
        var snapshot = new ManagerBotsReportSnapshot
        {
            CollectedAtLocal = new DateTime(2026, 7, 11, 6, 16, 30),
            Bots =
            {
                new ManagerBotEntrySnapshot
                {
                    InstanceName = "v140",
                    BotType = "FundingShortListSignalCarryTradeBot",
                    Regime = "On",
                    Version = "1.8.5"
                },
                new ManagerBotEntrySnapshot
                {
                    InstanceName = "PricePNL",
                    BotType = "FundingSignalCarryTradePNLBot",
                    Regime = "On",
                    Version = "1.3.66"
                }
            },
            ScannerInstance = "v140",
            ScannerLastCycleAgeMinutes = 12,
            PnlInstance = "PricePNL",
            PnlVersion = "1.3.66",
            CoreVersion = "1.6.78",
            PaperTrading = "False",
            HeartbeatAgeMinutes = 2,
            OpenPairsLabel = "1 (SKL)",
            LedgerFileCount = 1,
            LastSettlementLine = "PNL_funding=+0.1558 USDT ≥ 0",
            CsvExists = true,
            CsvAgeMinutes = 8,
            CsvPath = @"C:\FundingArbitrageSignalsBot\data\signals\current.csv"
        };

        string text = ManagerBotsReportFormatter.Format(snapshot);

        Assert.Contains("Краткий отчёт по ботам", text);
        Assert.Contains("v140", text);
        Assert.Contains("PricePNL", text);
        Assert.Contains("1.3.66 / core 1.6.78", text);
        Assert.Contains("PNL_funding=", text);
        Assert.Contains("HEDGE/ORPHAN", text);
    }

    [Fact]
    public void BotsReportCollector_BuildSnapshot_ReturnsSnapshot()
    {
        ManagerBotsReportSnapshot snapshot = ManagerBotsReportCollectorCore.BuildSnapshot(
            Path.GetTempPath(),
            Array.Empty<ManagerBotInstanceDescriptor>());

        Assert.NotNull(snapshot);
        Assert.NotEqual(default, snapshot.CollectedAtLocal);
        Assert.Empty(snapshot.Bots);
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
    public void BotsReportCollector_HeartbeatAndScannerAge_UseLogTimestamp()
    {
        string engineDir = Path.Combine(Path.GetTempPath(), "mgr_report_" + Guid.NewGuid().ToString("N"));
        string logDir = Path.Combine(engineDir, "Log");
        Directory.CreateDirectory(logDir);

        DateTime stamp = DateTime.Now.AddMinutes(-3);
        string dateSuffix = $"{stamp.Year}_{stamp.Month}_{stamp.Day}";
        string scannerLog = Path.Combine(logDir, $"v140Log_{dateSuffix}.txt");
        string pnlLog = Path.Combine(logDir, $"PricePNLLog_{dateSuffix}.txt");

        File.WriteAllText(
            scannerLog,
            $"{stamp:dd.MM.yyyy H:mm:ss};System;✅ Цикл shortlist-сканера завершён. Следующий скан в :35 UTC;");
        File.WriteAllText(
            pnlLog,
            $"{stamp:dd.MM.yyyy H:mm:ss};System;💓 watchdog {stamp:HH:mm:ss} UTC — жив, state=Closing, пар активно 36 (с позициями 0);");

        try
        {
            var instances = new[]
            {
                new ManagerBotInstanceDescriptor { InstanceName = "v140", BotType = "FundingShortListSignalCarryTradeBot" },
                new ManagerBotInstanceDescriptor { InstanceName = "PricePNL", BotType = "FundingSignalCarryTradePNLBot" },
                new ManagerBotInstanceDescriptor { InstanceName = "SmScanner", BotType = "SmartMoneyDivergenceScannerBot" },
            };

            ManagerBotsReportSnapshot snapshot = ManagerBotsReportCollectorCore.BuildSnapshot(engineDir, instances);

            Assert.NotNull(snapshot.ScannerLastCycleAgeMinutes);
            Assert.InRange(snapshot.ScannerLastCycleAgeMinutes.Value, 2.5, 4.5);
            Assert.NotNull(snapshot.HeartbeatAgeMinutes);
            Assert.InRange(snapshot.HeartbeatAgeMinutes.Value, 2.5, 4.5);
            Assert.Equal(SmartMoneyDivergenceVersion.ScannerVersion, snapshot.Bots.Find(b => b.InstanceName == "SmScanner")?.Version);
        }
        finally
        {
            try
            {
                Directory.Delete(engineDir, true);
            }
            catch
            {
                // ignore
            }
        }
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
