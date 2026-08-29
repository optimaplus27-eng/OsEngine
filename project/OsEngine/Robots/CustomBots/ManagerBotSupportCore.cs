using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using OsEngine.Robots.Arbitrage;

namespace OsEngine.Robots.Management
{
    public static class ManagerBotVersion
    {
        public const string Version = "1.0.9";
        public const string BotName = "ManagerBot";
        public const string LogName = "ManagerBot";
    }

    /// <summary>
    /// Идентификаторы команд ManagerBot (Telegram / UI).
    /// </summary>
    public static class ManagerBotCommandIds
    {
        public const string Stop = "mgr_stop";
        public const string Restart = "mgr_restart";
        public const string ServerReboot = "mgr_server";
        public const string Status = "mgr_status";
        public const string Bots = "mgr_bots";
    }

    /// <summary>
    /// Пути к bat-скриптам управления OsEngine (настраиваются в UI бота).
    /// </summary>
    public sealed class ManagerBotPaths
    {
        public const string DefaultStopBat =
            @"C:\OsEngine-master\project\OsEngine\bin\Debug\stop_osengine_robots.bat";

        public const string DefaultRestartBat =
            @"C:\OsEngine-master\project\OsEngine\bin\Debug\restart_osengine_robots_light.bat";

        public const string DefaultStartLightBat =
            @"C:\OsEngine-master\project\OsEngine\bin\Debug\start_osengine_robots_light.bat";

        public const string DefaultStartLightBatFileName = "start_osengine_robots_light.bat";

        public ManagerBotPaths(string stopBatPath, string restartBatPath, string startLightBatPath = null)
        {
            StopBatPath = NormalizePath(stopBatPath, DefaultStopBat);
            RestartBatPath = NormalizePath(restartBatPath, DefaultRestartBat);
            StartLightBatPath = NormalizePath(startLightBatPath, DefaultStartLightBat);
        }

        public string StopBatPath { get; }
        public string RestartBatPath { get; }
        public string StartLightBatPath { get; }

        public string ResolveStartLightBatPath()
        {
            string configured = (StartLightBatPath ?? string.Empty).Trim();
            if (configured.Length > 0 && File.Exists(configured))
            {
                return configured;
            }

            string restartDir = Path.GetDirectoryName(RestartBatPath);
            if (!string.IsNullOrWhiteSpace(restartDir))
            {
                return Path.Combine(restartDir, DefaultStartLightBatFileName);
            }

            return configured.Length > 0 ? configured : DefaultStartLightBat;
        }

        public string ResolveOsEngineExePath()
        {
            string restartDir = Path.GetDirectoryName(RestartBatPath);
            if (!string.IsNullOrWhiteSpace(restartDir))
            {
                return Path.Combine(restartDir, "OsEngine.exe");
            }

            return Path.Combine(
                Path.GetDirectoryName(DefaultStartLightBat) ?? Environment.CurrentDirectory,
                "OsEngine.exe");
        }

        public static string NormalizePath(string path, string fallback)
        {
            string value = (path ?? string.Empty).Trim();
            return value.Length > 0 ? value : fallback;
        }
    }

    /// <summary>
    /// Whitelist chat id для приёма опасных Telegram-команд ManagerBot.
    /// </summary>
    public static class ManagerTelegramChatWhitelist
    {
        public static IReadOnlyList<string> Build(string primaryChatId, IEnumerable<string> extraChatIds)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);

            AddChatId(set, primaryChatId);
            if (extraChatIds != null)
            {
                foreach (string chatId in extraChatIds)
                {
                    AddChatId(set, chatId);
                }
            }

            return set.ToList();
        }

        public static bool IsAuthorized(string chatId, IReadOnlyCollection<string> whitelist)
        {
            if (whitelist == null || whitelist.Count == 0)
            {
                return false;
            }

            string normalized = NormalizeChatId(chatId);
            if (normalized.Length == 0)
            {
                return false;
            }

            for (int i = 0; i < whitelist.Count; i++)
            {
                if (string.Equals(normalized, NormalizeChatId(whitelist.ElementAt(i)), StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool IsAuthorized(long chatId, IReadOnlyCollection<string> whitelist)
        {
            return IsAuthorized(chatId.ToString(CultureInfo.InvariantCulture), whitelist);
        }

        private static void AddChatId(HashSet<string> set, string chatId)
        {
            string normalized = NormalizeChatId(chatId);
            if (normalized.Length > 0)
            {
                set.Add(normalized);
            }
        }

        public static string NormalizeChatId(string chatId) => (chatId ?? string.Empty).Trim();
    }

    /// <summary>
    /// Меню Telegram для ManagerBot: кнопки СТОП / РЕ-СТАРТ / СЕРВЕР / СТАТУС / БОТЫ.
    /// </summary>
    public static class ManagerTelegramMenuFactory
    {
        public static TelegramMenuCommand[] Create()
        {
            return new[]
            {
                new TelegramMenuCommand(ManagerBotCommandIds.Stop, "⏹ СТОП"),
                new TelegramMenuCommand(ManagerBotCommandIds.Restart, "🔄 РЕ-СТАРТ"),
                new TelegramMenuCommand(ManagerBotCommandIds.ServerReboot, "🖥 СЕРВЕР"),
                new TelegramMenuCommand(ManagerBotCommandIds.Status, "📊 СТАТУС"),
                new TelegramMenuCommand(ManagerBotCommandIds.Bots, "🤖 БОТЫ")
            };
        }
    }

    /// <summary>
    /// Маршрутизация входящих Telegram-команд.
    /// </summary>
    public static class ManagerCommandRouter
    {
        public static bool TryResolve(string command, out ManagerBotAction action)
        {
            action = command switch
            {
                ManagerBotCommandIds.Stop => ManagerBotAction.StopOsEngine,
                ManagerBotCommandIds.Restart => ManagerBotAction.RestartOsEngine,
                ManagerBotCommandIds.ServerReboot => ManagerBotAction.RebootServer,
                ManagerBotCommandIds.Status => ManagerBotAction.ShowStatus,
                ManagerBotCommandIds.Bots => ManagerBotAction.ShowBotsReport,
                _ => ManagerBotAction.None
            };

            return action != ManagerBotAction.None;
        }
    }

    public enum ManagerBotAction
    {
        None = 0,
        StopOsEngine,
        RestartOsEngine,
        RebootServer,
        ShowStatus,
        ShowBotsReport
    }

    /// <summary>
    /// Подсказки для кнопок UI OsEngine.
    /// </summary>
    public static class ManagerBotUiHints
    {
        public static string GetTooltip(ManagerBotAction action) => action switch
        {
            ManagerBotAction.StopOsEngine =>
                "Штатно завершить OsEngine (MainWindow.Close, сохранение данных).",
            ManagerBotAction.RestartOsEngine =>
                "Штатно завершить OsEngine; после выхода процесса — пауза и запуск OsEngine.exe -robotslight.",
            ManagerBotAction.RebootServer =>
                "Штатно завершить OsEngine (с сохранением), затем перезагрузить Windows после выхода процесса.",
            ManagerBotAction.ShowStatus =>
                "Сводка: процесс OsEngine, память, CPU, диск, аптайм сервера.",
            ManagerBotAction.ShowBotsReport =>
                "Краткий отчёт: carry-trade боты, regime, heartbeat, settlement, алерты.",
            _ => string.Empty
        };

        public static string GetButtonCaption(ManagerBotAction action) => action switch
        {
            ManagerBotAction.StopOsEngine => "СТОП",
            ManagerBotAction.RestartOsEngine => "РЕ-СТАРТ",
            ManagerBotAction.RebootServer => "СЕРВЕР",
            ManagerBotAction.ShowStatus => "СТАТУС",
            ManagerBotAction.ShowBotsReport => "БОТЫ",
            _ => string.Empty
        };

        public static string GetAckMessage(ManagerBotAction action) => action switch
        {
            ManagerBotAction.StopOsEngine => "⏳ Останавливаю OsEngine…",
            ManagerBotAction.RestartOsEngine => "⏳ Перезапускаю OsEngine…",
            ManagerBotAction.RebootServer => "⏳ Планирую перезагрузку сервера и штатное завершение OsEngine…",
            ManagerBotAction.ShowStatus => "⏳ Собираю статус OsEngine и сервера…",
            ManagerBotAction.ShowBotsReport => "⏳ Собираю краткий отчёт по ботам…",
            _ => string.Empty
        };
    }

    /// <summary>
    /// Снимок состояния OsEngine и Windows-сервера.
    /// </summary>
    public sealed class ManagerStatusSnapshot
    {
        public DateTime CollectedAtLocal { get; init; } = DateTime.Now;
        public string MachineName { get; init; } = Environment.MachineName;
        public string OsVersion { get; init; } = Environment.OSVersion.VersionString;
        public TimeSpan SystemUptime { get; init; }
        public int ProcessorCount { get; init; } = Environment.ProcessorCount;

        public bool OsEngineRunning { get; init; }
        public int OsEngineProcessCount { get; init; }
        public long OsEngineWorkingSetMb { get; init; }
        public long OsEnginePrivateMb { get; init; }
        public DateTime? OsEngineStartTimeLocal { get; init; }

        public long TotalPhysicalMb { get; init; }
        public long AvailablePhysicalMb { get; init; }
        public decimal TotalCpuPercent { get; init; }
        public decimal OsEngineCpuPercent { get; init; }

        public long DriveTotalGb { get; init; }
        public long DriveFreeGb { get; init; }
        public string DriveName { get; init; } = string.Empty;

        public string CurrentProcessName { get; init; } = "OsEngine";
        public int CurrentProcessId { get; init; }
        public long CurrentWorkingSetMb { get; init; }
    }

    /// <summary>
    /// Сбор метрик Windows / OsEngine для команды «СТАТУС».
    /// </summary>
    public static class ManagerStatusCollector
    {
        private const string OsEngineProcessName = "OsEngine";

        public static ManagerStatusSnapshot Collect()
        {
            Process current = Process.GetCurrentProcess();
            Process[] osEngineProcesses = Process.GetProcessesByName(OsEngineProcessName);

            long totalPhysicalMb = 0;
            long availablePhysicalMb = 0;
            TryReadPhysicalMemory(out totalPhysicalMb, out availablePhysicalMb);

            decimal totalCpu = 0m;
            decimal osEngineCpu = 0m;
            TryReadCpu(out totalCpu, out osEngineCpu);

            DriveInfo drive = ResolveDrive();
            long driveTotalGb = 0;
            long driveFreeGb = 0;
            string driveName = string.Empty;
            if (drive != null && drive.IsReady)
            {
                driveName = drive.Name;
                driveTotalGb = drive.TotalSize / (1024L * 1024L * 1024L);
                driveFreeGb = drive.AvailableFreeSpace / (1024L * 1024L * 1024L);
            }

            Process primaryOsEngine = osEngineProcesses.Length > 0 ? osEngineProcesses[0] : null;
            long osEngineWorkingSetMb = 0;
            long osEnginePrivateMb = 0;
            DateTime? osEngineStart = null;

            if (primaryOsEngine != null)
            {
                try
                {
                    osEngineWorkingSetMb = primaryOsEngine.WorkingSet64 / (1024L * 1024L);
                    osEnginePrivateMb = primaryOsEngine.PrivateMemorySize64 / (1024L * 1024L);
                    osEngineStart = primaryOsEngine.StartTime;
                }
                catch
                {
                    // Процесс мог завершиться между GetProcessesByName и чтением свойств.
                }
            }

            foreach (Process process in osEngineProcesses)
            {
                if (!ReferenceEquals(process, primaryOsEngine))
                {
                    process.Dispose();
                }
            }

            return new ManagerStatusSnapshot
            {
                CollectedAtLocal = DateTime.Now,
                MachineName = Environment.MachineName,
                OsVersion = Environment.OSVersion.VersionString,
                SystemUptime = TimeSpan.FromMilliseconds(Environment.TickCount64),
                ProcessorCount = Environment.ProcessorCount,
                OsEngineRunning = osEngineProcesses.Length > 0,
                OsEngineProcessCount = osEngineProcesses.Length,
                OsEngineWorkingSetMb = osEngineWorkingSetMb,
                OsEnginePrivateMb = osEnginePrivateMb,
                OsEngineStartTimeLocal = osEngineStart,
                TotalPhysicalMb = totalPhysicalMb,
                AvailablePhysicalMb = availablePhysicalMb,
                TotalCpuPercent = totalCpu,
                OsEngineCpuPercent = osEngineCpu,
                DriveName = driveName,
                DriveTotalGb = driveTotalGb,
                DriveFreeGb = driveFreeGb,
                CurrentProcessName = current.ProcessName,
                CurrentProcessId = current.Id,
                CurrentWorkingSetMb = current.WorkingSet64 / (1024L * 1024L)
            };
        }

        private static long ConvertMb(ulong bytes) => (long)(bytes / (1024UL * 1024UL));

        private static void TryReadPhysicalMemory(out long totalMb, out long availableMb)
        {
            totalMb = 0;
            availableMb = 0;

            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                if (GlobalMemoryStatusEx(ref status))
                {
                    totalMb = ConvertMb(status.ullTotalPhys);
                    availableMb = ConvertMb(status.ullAvailPhys);
                }
            }
            catch
            {
                // ignore
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MemoryStatusEx
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

        private static DriveInfo ResolveDrive()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                if (!string.IsNullOrWhiteSpace(baseDir))
                {
                    return new DriveInfo(Path.GetPathRoot(baseDir) ?? "C:\\");
                }
            }
            catch
            {
                // ignore
            }

            return DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady && d.DriveType == DriveType.Fixed);
        }

        private static void TryReadCpu(out decimal totalCpu, out decimal osEngineCpu)
        {
            totalCpu = 0m;
            osEngineCpu = 0m;

            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                Type counterType = Type.GetType(
                    "System.Diagnostics.PerformanceCounter, System.Diagnostics.PerformanceCounter",
                    throwOnError: false);
                if (counterType == null)
                {
                    return;
                }

                IDisposable totalCounter = CreatePerformanceCounter(counterType, "Processor", "% Processor Time", "_Total");
                IDisposable processCounter = CreatePerformanceCounter(counterType, "Process", "% Processor Time", OsEngineProcessName);
                if (totalCounter == null || processCounter == null)
                {
                    totalCounter?.Dispose();
                    processCounter?.Dispose();
                    return;
                }

                InvokePerformanceCounterNextValue(totalCounter);
                InvokePerformanceCounterNextValue(processCounter);
                Thread.Sleep(120);
                totalCpu = Math.Round((decimal)InvokePerformanceCounterNextValue(totalCounter), 1);
                osEngineCpu = Math.Round((decimal)InvokePerformanceCounterNextValue(processCounter) / Environment.ProcessorCount, 1);

                totalCounter.Dispose();
                processCounter.Dispose();
            }
            catch
            {
                // PerformanceCounter может быть недоступен в тестовом окружении.
            }
        }

        private static IDisposable CreatePerformanceCounter(Type counterType, string category, string counter, string instance)
        {
            return Activator.CreateInstance(counterType, category, counter, instance) as IDisposable;
        }

        private static float InvokePerformanceCounterNextValue(IDisposable counter)
        {
            return (float)counter.GetType().GetMethod("NextValue")!.Invoke(counter, null)!;
        }
    }

    /// <summary>
    /// Форматирование сводки статуса для Telegram / лога.
    /// </summary>
    public static class ManagerStatusFormatter
    {
        public static string Format(ManagerStatusSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return "⚠️ Статус недоступен.";
            }

            var sb = new StringBuilder();
            sb.AppendLine("📊 Статус OsEngine и сервера");
            sb.AppendLine($"🕒 {snapshot.CollectedAtLocal:yyyy-MM-dd HH:mm:ss} (local)");
            sb.AppendLine($"🖥 {snapshot.MachineName} | CPU cores: {snapshot.ProcessorCount}");
            sb.AppendLine($"⏱ Uptime: {FormatDuration(snapshot.SystemUptime)}");
            sb.AppendLine();

            sb.AppendLine("OsEngine:");
            if (snapshot.OsEngineRunning)
            {
                sb.AppendLine($"  ✅ Запущен ({snapshot.OsEngineProcessCount} proc.)");
                sb.AppendLine($"  RAM WS/Private: {snapshot.OsEngineWorkingSetMb} / {snapshot.OsEnginePrivateMb} MB");
                if (snapshot.OsEngineStartTimeLocal.HasValue)
                {
                    sb.AppendLine($"  Start: {snapshot.OsEngineStartTimeLocal:yyyy-MM-dd HH:mm:ss}");
                }

                if (snapshot.OsEngineCpuPercent > 0m)
                {
                    sb.AppendLine($"  CPU: {snapshot.OsEngineCpuPercent:0.#}%");
                }
            }
            else
            {
                sb.AppendLine("  ❌ Не запущен");
            }

            sb.AppendLine();
            sb.AppendLine("Сервер:");
            if (snapshot.TotalPhysicalMb > 0)
            {
                long usedMb = Math.Max(0, snapshot.TotalPhysicalMb - snapshot.AvailablePhysicalMb);
                decimal usedPct = Math.Round(usedMb * 100m / snapshot.TotalPhysicalMb, 1);
                sb.AppendLine($"  RAM: {usedMb}/{snapshot.TotalPhysicalMb} MB ({usedPct:0.#}%)");
            }

            if (snapshot.TotalCpuPercent > 0m)
            {
                sb.AppendLine($"  CPU total: {snapshot.TotalCpuPercent:0.#}%");
            }

            if (!string.IsNullOrEmpty(snapshot.DriveName))
            {
                long usedGb = Math.Max(0, snapshot.DriveTotalGb - snapshot.DriveFreeGb);
                sb.AppendLine($"  Disk {snapshot.DriveName}: free {snapshot.DriveFreeGb} GB / {snapshot.DriveTotalGb} GB (used {usedGb} GB)");
            }

            sb.AppendLine();
            sb.AppendLine("ManagerBot (текущий процесс):");
            sb.AppendLine($"  PID {snapshot.CurrentProcessId}, RAM {snapshot.CurrentWorkingSetMb} MB");

            return sb.ToString().TrimEnd();
        }

        public static string FormatDuration(TimeSpan value)
        {
            if (value.TotalDays >= 1)
            {
                return $"{(int)value.TotalDays}d {value.Hours:D2}:{value.Minutes:D2}:{value.Seconds:D2}";
            }

            return $"{value.Hours:D2}:{value.Minutes:D2}:{value.Seconds:D2}";
        }
    }

    /// <summary>
    /// Запуск bat-скриптов и перезагрузка Windows.
    /// </summary>
    public sealed class ManagerScriptExecutor
    {
        public ManagerScriptExecutor(ManagerBotPaths paths)
        {
            Paths = paths ?? throw new ArgumentNullException(nameof(paths));
        }

        public ManagerBotPaths Paths { get; }

        public ManagerScriptResult RunBatch(string batPath)
        {
            string path = (batPath ?? string.Empty).Trim();
            if (path.Length == 0)
            {
                return ManagerScriptResult.Fail("Путь к bat-файлу не задан.");
            }

            if (!File.Exists(path))
            {
                return ManagerScriptResult.Fail($"Файл не найден: {path}");
            }

            try
            {
                string workDir = Path.GetDirectoryName(path) ?? Environment.CurrentDirectory;
                var startInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c \"{path}\"",
                    WorkingDirectory = workDir,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using Process process = Process.Start(startInfo);
                if (process == null)
                {
                    return ManagerScriptResult.Fail($"Не удалось запустить: {path}");
                }

                if (!process.WaitForExit(120_000))
                {
                    try
                    {
                        process.Kill();
                    }
                    catch
                    {
                        // ignore
                    }

                    return ManagerScriptResult.Fail($"Таймаут выполнения: {path}");
                }

                return process.ExitCode == 0
                    ? ManagerScriptResult.Ok($"Выполнено: {Path.GetFileName(path)} (exit 0)")
                    : ManagerScriptResult.Fail($"Завершено с кодом {process.ExitCode}: {Path.GetFileName(path)}");
            }
            catch (Exception ex)
            {
                return ManagerScriptResult.Fail($"Ошибка запуска {path}: {ex.Message}");
            }
        }

        public ManagerScriptResult StopOsEngineGraceful(Action requestGracefulShutdown)
        {
            if (requestGracefulShutdown == null)
            {
                return ManagerScriptResult.Fail("Graceful shutdown недоступен.");
            }

            try
            {
                requestGracefulShutdown();
                return ManagerScriptResult.Ok("Запрос на штатное завершение OsEngine (сохранение данных)…");
            }
            catch (Exception ex)
            {
                return ManagerScriptResult.Fail($"Ошибка штатного завершения: {ex.Message}");
            }
        }

        public ManagerScriptResult RestartOsEngineGraceful(Action requestGracefulShutdown, int startDelaySec)
        {
            string exePath = Paths.ResolveOsEngineExePath();
            string startPath = Paths.ResolveStartLightBatPath();
            if (!File.Exists(exePath) && !File.Exists(startPath))
            {
                return ManagerScriptResult.Fail($"Не найден OsEngine.exe: {exePath}");
            }

            int delay = Math.Clamp(startDelaySec, 3, 120);
            ManagerScriptResult launch = LaunchDetachedStartAfterProcessExit(exePath, startPath, delay);
            if (!launch.Success)
            {
                return launch;
            }

            if (requestGracefulShutdown == null)
            {
                return ManagerScriptResult.Fail("Graceful shutdown недоступен.");
            }

            try
            {
                requestGracefulShutdown();
            }
            catch (Exception ex)
            {
                return ManagerScriptResult.Fail($"Ошибка штатного завершения: {ex.Message}");
            }

            return ManagerScriptResult.Ok(
                $"Штатное завершение OsEngine; повторный запуск после выхода процесса (+{delay} сек).");
        }

        private static ManagerScriptResult LaunchDetachedStartAfterProcessExit(
            string exePath,
            string startBatPath,
            int delayAfterExitSec)
        {
            string exe = (exePath ?? string.Empty).Trim();
            string bat = (startBatPath ?? string.Empty).Trim();
            string workDir = !string.IsNullOrWhiteSpace(exe)
                ? Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory
                : Path.GetDirectoryName(bat) ?? Environment.CurrentDirectory;

            bool useExe = File.Exists(exe);
            if (!useExe && !File.Exists(bat))
            {
                return ManagerScriptResult.Fail($"Не найден OsEngine.exe: {exe}");
            }

            int delay = Math.Clamp(delayAfterExitSec, 3, 120);
            string workDirEsc = EscapePowerShellSingleQuoted(workDir);
            string launchCommand = useExe
                ? $"Start-Process -FilePath '{EscapePowerShellSingleQuoted(exe)}' -ArgumentList '-robotslight' -WorkingDirectory '{workDirEsc}'"
                : $"Start-Process -FilePath 'cmd.exe' -ArgumentList '/c','call','{EscapePowerShellSingleQuoted(bat)}' -WorkingDirectory '{workDirEsc}' -WindowStyle Hidden";

            string command =
                "$deadline = (Get-Date).AddMinutes(3); " +
                "while ((Get-Process -Name OsEngine -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 2 }; " +
                $"Start-Sleep -Seconds {delay.ToString(CultureInfo.InvariantCulture)}; " +
                launchCommand;

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"{command}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            if (Process.Start(startInfo) == null)
            {
                return ManagerScriptResult.Fail("Не удалось запустить watcher повторного старта OsEngine.");
            }

            return ManagerScriptResult.Ok("Watcher повторного старта OsEngine запущен.");
        }

        private static string EscapePowerShellSingleQuoted(string value)
        {
            return (value ?? string.Empty).Replace("'", "''");
        }

        public ManagerScriptResult StopOsEngine() => RunBatch(Paths.StopBatPath);

        public ManagerScriptResult RestartOsEngine() => RunBatch(Paths.RestartBatPath);

        public ManagerScriptResult RebootServerGraceful(Action requestGracefulShutdown, int delaySeconds)
        {
            if (requestGracefulShutdown == null)
            {
                return ManagerScriptResult.Fail("Graceful shutdown недоступен.");
            }

            int delay = Math.Clamp(delaySeconds, 15, 600);
            ManagerScriptResult launch = LaunchDetachedShutdownAfterProcessExit(delay);
            if (!launch.Success)
            {
                return launch;
            }

            try
            {
                requestGracefulShutdown();
            }
            catch (Exception ex)
            {
                return ManagerScriptResult.Fail($"Ошибка штатного завершения: {ex.Message}");
            }

            return ManagerScriptResult.Ok(
                $"OsEngine завершается штатно; перезагрузка сервера через ~{delay} сек после выхода процесса…");
        }

        private static ManagerScriptResult LaunchDetachedShutdownAfterProcessExit(int delayAfterExitSec)
        {
            int delay = Math.Clamp(delayAfterExitSec, 15, 600);
            string logPath = Path.Combine(Path.GetTempPath(), "ManagerBot-reboot.log");
            string logPathEsc = EscapePowerShellSingleQuoted(logPath);

            string command =
                $"$log = '{logPathEsc}'; " +
                "try { " +
                "$deadline = (Get-Date).AddMinutes(3); " +
                "while ((Get-Process -Name OsEngine -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 2 }; " +
                "if (Get-Process -Name OsEngine -ErrorAction SilentlyContinue) { " +
                "Stop-Process -Name OsEngine -Force -ErrorAction SilentlyContinue; Start-Sleep -Seconds 2 }; " +
                $"$p = Start-Process -FilePath 'shutdown.exe' -ArgumentList '/r','/t','{delay.ToString(CultureInfo.InvariantCulture)}','/c','ManagerBot: перезагрузка сервера' -Wait -PassThru -WindowStyle Hidden; " +
                "if ($p.ExitCode -ne 0) { \"shutdown exit $($p.ExitCode)\" | Out-File -FilePath $log -Encoding utf8; exit $p.ExitCode }; " +
                "\"OK\" | Out-File -FilePath $log -Encoding utf8 " +
                "} catch { $_ | Out-File -FilePath $log -Encoding utf8; exit 1 }";

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"{command}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            if (Process.Start(startInfo) == null)
            {
                return ManagerScriptResult.Fail("Не удалось запустить watcher перезагрузки сервера.");
            }

            return ManagerScriptResult.Ok("Watcher перезагрузки сервера запущен.");
        }

        public ManagerScriptResult RebootServer(int delaySeconds) => RebootServerGraceful(null, delaySeconds);
    }

    public sealed class ManagerScriptResult
    {
        private ManagerScriptResult(bool success, string message)
        {
            Success = success;
            Message = message ?? string.Empty;
        }

        public bool Success { get; }
        public string Message { get; }

        public static ManagerScriptResult Ok(string message) => new ManagerScriptResult(true, message);
        public static ManagerScriptResult Fail(string message) => new ManagerScriptResult(false, message);
    }

    /// <summary>
    /// Строка сводки по одному экземпляру бота OsEngine.
    /// </summary>
    public sealed class ManagerBotEntrySnapshot
    {
        public string InstanceName { get; init; } = string.Empty;
        public string BotType { get; init; } = string.Empty;
        public string Regime { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
    }

    /// <summary>
    /// Снимок carry-trade ботов для краткого Telegram-отчёта.
    /// </summary>
    public sealed class ManagerBotsReportSnapshot
    {
        public DateTime CollectedAtLocal { get; init; } = DateTime.Now;
        public List<ManagerBotEntrySnapshot> Bots { get; init; } = new List<ManagerBotEntrySnapshot>();

        public string ScannerInstance { get; init; } = string.Empty;
        public string ScannerLastCycleLine { get; init; } = string.Empty;
        public double? ScannerLastCycleAgeMinutes { get; init; }

        public string PnlInstance { get; init; } = string.Empty;
        public string PnlVersion { get; init; } = string.Empty;
        public string CoreVersion { get; init; } = string.Empty;
        public string PaperTrading { get; init; } = string.Empty;
        public string HeartbeatLine { get; init; } = string.Empty;
        public double? HeartbeatAgeMinutes { get; init; }
        public string WatchdogLine { get; init; } = string.Empty;
        public int OpenPairsCount { get; init; }
        public string OpenPairsLabel { get; init; } = string.Empty;
        public string LastSettlementLine { get; init; } = string.Empty;
        public int LedgerFileCount { get; init; }
        public bool HedgeCriticalRecent { get; init; }
        public bool OrphanCriticalRecent { get; init; }

        public string CsvPath { get; init; } = string.Empty;
        public bool CsvExists { get; init; }
        public double? CsvAgeMinutes { get; init; }
    }

    /// <summary>
    /// Минимальные данные экземпляра бота для отчёта (без OsTrader-типов).
    /// </summary>
    public sealed class ManagerBotInstanceDescriptor
    {
        public string InstanceName { get; init; } = string.Empty;
        public string BotType { get; init; } = string.Empty;
    }

    /// <summary>
    /// Сбор краткого отчёта по carry-trade ботам (логи Engine + param-файлы).
    /// </summary>
    public static class ManagerBotsReportCollectorCore
    {
        private const string ScannerTypeName = "FundingShortListSignalCarryTradeBot";
        private const string PnlTypeName = "FundingSignalCarryTradePNLBot";
        private const string ManagerTypeName = "ManagerBot";
        private const string SmScannerTypeName = "SmartMoneyDivergenceScannerBot";
        private const string SmExecutorTypeName = "SmartMoneyDivergenceExecutorBot";
        private const string CoreLogName = "CarryTradeCore";
        /// <summary>Синхронизировать с <c>ShortListScannerVersion.Version</c>.</summary>
        private const string KnownScannerVersion = "1.8.7";
        private const int LogTailLines = 2500;
        private static readonly Regex WatchdogOpenPairsRegex = new Regex(
            @"с позициями (\d+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static ManagerBotsReportSnapshot BuildSnapshot(
            string engineDir,
            IReadOnlyList<ManagerBotInstanceDescriptor> instances)
        {
            engineDir = (engineDir ?? string.Empty).Trim();
            if (engineDir.Length == 0)
            {
                engineDir = ResolveEngineDir();
            }

            var bots = new List<ManagerBotEntrySnapshot>();
            string scannerInstance = string.Empty;
            string pnlInstance = string.Empty;
            string paperTrading = string.Empty;
            string csvPath = string.Empty;

            if (instances != null)
            {
                for (int i = 0; i < instances.Count; i++)
                {
                    ManagerBotInstanceDescriptor instance = instances[i];
                    if (instance == null)
                    {
                        continue;
                    }

                    string instanceName = instance.InstanceName ?? string.Empty;
                    string botType = instance.BotType ?? string.Empty;
                    if (instanceName.Length == 0)
                    {
                        continue;
                    }

                    string paramFile = Path.Combine(engineDir, instanceName + "Parametrs.txt");
                    string regime = ManagerBotParamFileReader.ReadValue(paramFile, "Regime") ?? "—";

                    bots.Add(new ManagerBotEntrySnapshot
                    {
                        InstanceName = instanceName,
                        BotType = botType,
                        Regime = regime,
                        Version = ResolveVersion(botType, instanceName, engineDir)
                    });

                    if (string.Equals(botType, ScannerTypeName, StringComparison.Ordinal))
                    {
                        scannerInstance = instanceName;
                    }
                    else if (string.Equals(botType, PnlTypeName, StringComparison.Ordinal))
                    {
                        pnlInstance = instanceName;
                        paperTrading = ManagerBotParamFileReader.ReadValue(paramFile, "Paper Trading") ?? "—";
                        csvPath = ManagerBotParamFileReader.ReadValue(paramFile, "Signals Path") ?? string.Empty;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(csvPath) && !string.IsNullOrWhiteSpace(scannerInstance))
            {
                csvPath = ManagerBotParamFileReader.ReadValue(
                    Path.Combine(engineDir, scannerInstance + "Parametrs.txt"),
                    "Signals Output Path") ?? string.Empty;
            }

            string scannerLastCycleLine = string.Empty;
            double? scannerLastCycleAgeMinutes = null;
            if (!string.IsNullOrWhiteSpace(scannerInstance))
            {
                string scannerLog = BuildTodayLogPath(engineDir, scannerInstance);
                ManagerBotLogMatch scannerCycle = ManagerBotLogProbe.FindLastMatch(
                    scannerLog,
                    "Цикл shortlist-сканера завершён",
                    LogTailLines);
                scannerLastCycleLine = scannerCycle?.Message ?? string.Empty;
                scannerLastCycleAgeMinutes = scannerCycle?.AgeMinutes;
            }

            string pnlVersion = string.Empty;
            string coreVersion = string.Empty;
            string heartbeatLine = string.Empty;
            double? heartbeatAgeMinutes = null;
            string watchdogLine = string.Empty;
            int openPairsCount = -1;
            string openPairsLabel = "0";
            string lastSettlementLine = string.Empty;
            bool hedgeCriticalRecent = false;
            bool orphanCriticalRecent = false;

            if (!string.IsNullOrWhiteSpace(pnlInstance))
            {
                string pnlLog = BuildTodayLogPath(engineDir, pnlInstance);
                ManagerBotLogMatch pnlInit = ManagerBotLogProbe.FindLastVersionMatch(pnlLog, PnlTypeName + " v");
                ManagerBotLogMatch coreInit = ManagerBotLogProbe.FindLastVersionMatch(pnlLog, CoreLogName + " v");
                ManagerBotLogMatch heartbeatMatch = ManagerBotLogProbe.FindLastMatch(pnlLog, "Heartbeat:", LogTailLines);
                if (heartbeatMatch == null)
                {
                    heartbeatMatch = ManagerBotLogProbe.FindLastMatch(pnlLog, "watchdog", LogTailLines);
                }

                ManagerBotLogMatch watchdogMatch = ManagerBotLogProbe.FindLastMatch(pnlLog, "watchdog", LogTailLines);
                ManagerBotLogMatch settlementMatch = ManagerBotLogProbe.FindLastMatch(pnlLog, "PNL_funding=", LogTailLines);
                hedgeCriticalRecent = ManagerBotLogProbe.HasRecentMatch(
                    pnlLog,
                    ManagerBotLogProbe.HedgeCriticalRegex,
                    LogTailLines,
                    TimeSpan.FromHours(2));
                orphanCriticalRecent = ManagerBotLogProbe.HasRecentMatch(
                    pnlLog,
                    ManagerBotLogProbe.OrphanCriticalRegex,
                    LogTailLines,
                    TimeSpan.FromHours(2));

                pnlVersion = ExtractVersion(pnlInit?.Message) ?? string.Empty;
                coreVersion = ExtractVersion(coreInit?.Message) ?? string.Empty;
                heartbeatLine = heartbeatMatch?.Message ?? string.Empty;
                heartbeatAgeMinutes = heartbeatMatch?.AgeMinutes;
                watchdogLine = watchdogMatch?.Message ?? string.Empty;
                lastSettlementLine = settlementMatch?.Message ?? string.Empty;
                openPairsCount = ParseOpenPairsCount(watchdogLine);
            }

            string ledgerDir = Path.Combine(engineDir, "Log", "FundingLedger");
            int ledgerCount = 0;
            IReadOnlyList<string> ledgerCoins = Array.Empty<string>();
            if (Directory.Exists(ledgerDir))
            {
                string[] ledgerFiles = Directory.GetFiles(ledgerDir, "*.csv");
                ledgerCount = ledgerFiles.Length;
                ledgerCoins = ledgerFiles
                    .Select(Path.GetFileNameWithoutExtension)
                    .Select(ExtractCoinFromLedgerName)
                    .Where(c => c.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(5)
                    .ToList();
            }

            openPairsLabel = BuildOpenPairsLabel(watchdogLine, ledgerCount, ledgerCoins);

            bool csvExists = false;
            double? csvAgeMinutes = null;
            string normalizedCsvPath = (csvPath ?? string.Empty).Trim();
            if (normalizedCsvPath.Length > 0 && File.Exists(normalizedCsvPath))
            {
                DateTime writeUtc = File.GetLastWriteTimeUtc(normalizedCsvPath);
                csvExists = true;
                csvAgeMinutes = Math.Round((DateTime.UtcNow - writeUtc).TotalMinutes, 1);
            }

            return new ManagerBotsReportSnapshot
            {
                CollectedAtLocal = DateTime.Now,
                Bots = bots,
                ScannerInstance = scannerInstance,
                ScannerLastCycleLine = scannerLastCycleLine,
                ScannerLastCycleAgeMinutes = scannerLastCycleAgeMinutes,
                PnlInstance = pnlInstance,
                PnlVersion = pnlVersion,
                CoreVersion = coreVersion,
                PaperTrading = paperTrading,
                HeartbeatLine = heartbeatLine,
                HeartbeatAgeMinutes = heartbeatAgeMinutes,
                WatchdogLine = watchdogLine,
                OpenPairsCount = openPairsCount,
                OpenPairsLabel = openPairsLabel,
                LastSettlementLine = lastSettlementLine,
                LedgerFileCount = ledgerCount,
                HedgeCriticalRecent = hedgeCriticalRecent,
                OrphanCriticalRecent = orphanCriticalRecent,
                CsvPath = normalizedCsvPath,
                CsvExists = csvExists,
                CsvAgeMinutes = csvAgeMinutes
            };
        }

        public static string ResolveEngineDir()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory ?? Environment.CurrentDirectory;
            return Path.Combine(baseDir, "Engine");
        }

        private static string BuildTodayLogPath(string engineDir, string instanceName)
        {
            DateTime now = DateTime.Now;
            string date = $"{now.Year}_{now.Month}_{now.Day}";
            return Path.Combine(engineDir, "Log", $"{instanceName}Log_{date}.txt");
        }

        private static string ResolveVersion(string botType, string instanceName, string engineDir)
        {
            string logPath = BuildTodayLogPath(engineDir, instanceName);
            string pattern = GetVersionLogPattern(botType);
            string fromLog = null;
            if (!string.IsNullOrEmpty(pattern))
            {
                fromLog = ExtractVersion(ManagerBotLogProbe.FindLastVersionMatch(logPath, pattern)?.Message);
            }

            return fromLog ?? GetCompiledVersion(botType) ?? "—";
        }

        private static string GetVersionLogPattern(string botType)
        {
            if (string.Equals(botType, ScannerTypeName, StringComparison.Ordinal))
            {
                return ScannerTypeName + " v";
            }

            if (string.Equals(botType, PnlTypeName, StringComparison.Ordinal))
            {
                return PnlTypeName + " v";
            }

            if (string.Equals(botType, ManagerTypeName, StringComparison.Ordinal))
            {
                return ManagerBotVersion.LogName + " v";
            }

            if (string.Equals(botType, SmScannerTypeName, StringComparison.Ordinal))
            {
                return SmScannerTypeName + " v";
            }

            if (string.Equals(botType, SmExecutorTypeName, StringComparison.Ordinal))
            {
                return SmExecutorTypeName + " v";
            }

            return null;
        }

        private static string GetCompiledVersion(string botType)
        {
            if (string.Equals(botType, ScannerTypeName, StringComparison.Ordinal))
            {
                return KnownScannerVersion;
            }

            if (string.Equals(botType, PnlTypeName, StringComparison.Ordinal))
            {
                return FundingSignalPnlBotVersion.Version;
            }

            if (string.Equals(botType, ManagerTypeName, StringComparison.Ordinal))
            {
                return ManagerBotVersion.Version;
            }

            if (string.Equals(botType, SmScannerTypeName, StringComparison.Ordinal))
            {
                return SmartMoneyDivergenceVersion.ScannerVersion;
            }

            if (string.Equals(botType, SmExecutorTypeName, StringComparison.Ordinal))
            {
                return SmartMoneyDivergenceVersion.ExecutorVersion;
            }

            return null;
        }

        private static string ExtractVersion(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return null;
            }

            Match match = Regex.Match(line, @"\bv(\d+\.\d+\.\d+)\b");
            return match.Success ? match.Groups[1].Value : null;
        }

        private static int ParseOpenPairsCount(string watchdogLine)
        {
            if (string.IsNullOrWhiteSpace(watchdogLine))
            {
                return -1;
            }

            Match match = WatchdogOpenPairsRegex.Match(watchdogLine);
            if (!match.Success)
            {
                return -1;
            }

            return int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count)
                ? count
                : -1;
        }

        private static string BuildOpenPairsLabel(string watchdogLine, int ledgerCount, IReadOnlyList<string> ledgerCoins = null)
        {
            int openPairs = ParseOpenPairsCount(watchdogLine);
            if (openPairs > 0)
            {
                if (ledgerCoins != null && ledgerCoins.Count > 0)
                {
                    return $"{openPairs} ({string.Join(", ", ledgerCoins)})";
                }

                return openPairs.ToString(CultureInfo.InvariantCulture);
            }

            if (ledgerCount > 0)
            {
                if (ledgerCoins != null && ledgerCoins.Count > 0)
                {
                    return $"{ledgerCount} ledger ({string.Join(", ", ledgerCoins)})";
                }

                return $"{ledgerCount} ledger";
            }

            return "0";
        }

        private static string ExtractCoinFromLedgerName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return string.Empty;
            }

            int idx = fileName.IndexOf('_');
            return idx > 0 ? fileName.Substring(0, idx) : fileName;
        }
    }

    internal static class ManagerBotParamFileReader
    {
        public static string ReadValue(string paramFilePath, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(paramFilePath) || !File.Exists(paramFilePath))
            {
                return null;
            }

            try
            {
                foreach (string line in File.ReadLines(paramFilePath))
                {
                    if (!line.StartsWith(parameterName + "#", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string[] parts = line.Split('#');
                    if (parts.Length < 2)
                    {
                        return null;
                    }

                    if (parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3]))
                    {
                        return parts[3].Trim();
                    }

                    return parts[1].Trim();
                }
            }
            catch
            {
                // ignore
            }

            return null;
        }
    }

    /// <summary>
    /// Совпадение в логе бота: сырая строка (с timestamp), сообщение и возраст.
    /// </summary>
    public sealed class ManagerBotLogMatch
    {
        public string RawLine { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public double? AgeMinutes { get; init; }
    }

    internal static class ManagerBotLogProbe
    {
        private static readonly Regex LogLineTimeRegex = new Regex(
            @"^(\d{1,2})\.(\d{1,2})\.(\d{4}) (\d{1,2}):(\d{1,2}):(\d{1,2})",
            RegexOptions.Compiled);

        internal static readonly Regex HedgeCriticalRegex = new Regex(
            @"🚨\s*HEDGE|⚠️\s*HEDGE",
            RegexOptions.Compiled);

        internal static readonly Regex OrphanCriticalRegex = new Regex(
            @"🛑\s*ORPHAN",
            RegexOptions.Compiled);

        public static ManagerBotLogMatch FindLastMatch(string logPath, string pattern, int tailLines)
        {
            if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath) || string.IsNullOrWhiteSpace(pattern))
            {
                return null;
            }

            try
            {
                string lastRaw = null;
                foreach (string line in File.ReadLines(logPath).TakeLast(tailLines))
                {
                    if (line.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        lastRaw = line;
                    }
                }

                return BuildMatch(lastRaw);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Поиск строки инициализации версии по всему дневному логу (init может быть вне tail).
        /// </summary>
        public static ManagerBotLogMatch FindLastVersionMatch(string logPath, string pattern)
        {
            return FindLastMatch(logPath, pattern, int.MaxValue);
        }

        private static ManagerBotLogMatch BuildMatch(string rawLine)
        {
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                return null;
            }

            return new ManagerBotLogMatch
            {
                RawLine = rawLine,
                Message = ExtractMessage(rawLine),
                AgeMinutes = GetLineAgeMinutes(rawLine)
            };
        }

        public static bool HasRecentMatch(string logPath, Regex pattern, int tailLines, TimeSpan maxAge)
        {
            if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath) || pattern == null)
            {
                return false;
            }

            try
            {
                foreach (string line in File.ReadLines(logPath).TakeLast(tailLines))
                {
                    if (!pattern.IsMatch(line))
                    {
                        continue;
                    }

                    double? ageMinutes = GetLineAgeMinutes(line);
                    if (ageMinutes.HasValue && ageMinutes.Value <= maxAge.TotalMinutes)
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // ignore
            }

            return false;
        }

        public static double? GetLineAgeMinutes(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return null;
            }

            Match match = LogLineTimeRegex.Match(line);
            if (!match.Success)
            {
                return null;
            }

            try
            {
                var timestamp = new DateTime(
                    int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[6].Value, CultureInfo.InvariantCulture));

                return Math.Round((DateTime.Now - timestamp).TotalMinutes, 1);
            }
            catch
            {
                return null;
            }
        }

        private static string ExtractMessage(string line)
        {
            int first = line.IndexOf(';');
            if (first < 0)
            {
                return line.Trim();
            }

            int second = line.IndexOf(';', first + 1);
            if (second < 0 || second + 1 >= line.Length)
            {
                return line.Trim();
            }

            string message = line.Substring(second + 1).TrimEnd(';').Trim();
            return message.Length > 0 ? message : line.Trim();
        }
    }

    /// <summary>
    /// Форматирование краткого отчёта по ботам для Telegram / лога.
    /// </summary>
    public static class ManagerBotsReportFormatter
    {
        public static string Format(ManagerBotsReportSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return "⚠️ Отчёт по ботам недоступен.";
            }

            var sb = new StringBuilder();
            sb.AppendLine("🤖 Краткий отчёт по ботам");
            sb.AppendLine($"🕒 {snapshot.CollectedAtLocal:yyyy-MM-dd HH:mm:ss} (local)");
            sb.AppendLine();

            if (snapshot.Bots.Count == 0)
            {
                sb.AppendLine("Экземпляры ботов не найдены (OsTrader не активен).");
            }
            else
            {
                sb.AppendLine($"Боты ({snapshot.Bots.Count}):");
                for (int i = 0; i < snapshot.Bots.Count; i++)
                {
                    ManagerBotEntrySnapshot bot = snapshot.Bots[i];
                    string regimeMark = bot.Regime.Equals("On", StringComparison.OrdinalIgnoreCase) ? "✅" : "⏸";
                    string shortType = ShortBotTypeLabel(bot.BotType);
                    sb.AppendLine($"  {regimeMark} {bot.InstanceName} — {shortType} {FormatRegime(bot.Regime)} v{bot.Version}");
                }
            }

            sb.AppendLine();
            sb.AppendLine("Операции:");

            if (!string.IsNullOrWhiteSpace(snapshot.ScannerInstance))
            {
                sb.AppendLine($"  Сканер ({snapshot.ScannerInstance}): {FormatAgeStatus(snapshot.ScannerLastCycleAgeMinutes, 65)}");
            }

            if (!string.IsNullOrWhiteSpace(snapshot.CsvPath))
            {
                if (snapshot.CsvExists)
                {
                    sb.AppendLine($"  CSV: {FormatAgeStatus(snapshot.CsvAgeMinutes, 65)} — {Path.GetFileName(snapshot.CsvPath)}");
                }
                else
                {
                    sb.AppendLine($"  CSV: ❌ файл не найден");
                }
            }

            if (!string.IsNullOrWhiteSpace(snapshot.PnlInstance))
            {
                string mode = snapshot.PaperTrading.Equals("True", StringComparison.OrdinalIgnoreCase) ? "paper" : "live";
                string versions = string.IsNullOrWhiteSpace(snapshot.CoreVersion)
                    ? snapshot.PnlVersion
                    : $"{snapshot.PnlVersion} / core {snapshot.CoreVersion}";
                sb.AppendLine($"  PNL ({snapshot.PnlInstance}): {versions} ({mode})");
                sb.AppendLine($"  Heartbeat: {FormatAgeStatus(snapshot.HeartbeatAgeMinutes, 6)}");
                sb.AppendLine($"  Пары открыты: {snapshot.OpenPairsLabel}");
                sb.AppendLine($"  Ledger CSV: {snapshot.LedgerFileCount}");

                if (!string.IsNullOrWhiteSpace(snapshot.LastSettlementLine))
                {
                    sb.AppendLine($"  Settlement: {TrimSettlement(snapshot.LastSettlementLine)}");
                }

                string alerts = FormatAlerts(snapshot.HedgeCriticalRecent, snapshot.OrphanCriticalRecent);
                sb.AppendLine($"  HEDGE/ORPHAN (2ч): {alerts}");
            }

            return sb.ToString().TrimEnd();
        }

        private static string ShortBotTypeLabel(string botType)
        {
            if (string.Equals(botType, "FundingShortListSignalCarryTradeBot", StringComparison.Ordinal))
            {
                return "Scanner";
            }

            if (string.Equals(botType, "FundingSignalCarryTradePNLBot", StringComparison.Ordinal))
            {
                return "PNL";
            }

            if (string.Equals(botType, "ManagerBot", StringComparison.Ordinal))
            {
                return "Manager";
            }

            if (string.Equals(botType, "SmartMoneyDivergenceScannerBot", StringComparison.Ordinal))
            {
                return "SmScanner";
            }

            if (string.Equals(botType, "SmartMoneyDivergenceExecutorBot", StringComparison.Ordinal))
            {
                return "SmExecutor";
            }

            return string.IsNullOrWhiteSpace(botType) ? "Bot" : botType;
        }

        private static string FormatRegime(string regime)
        {
            return regime.Equals("On", StringComparison.OrdinalIgnoreCase) ? "On" : "Off";
        }

        private static string FormatAgeStatus(double? ageMinutes, double okThresholdMinutes)
        {
            if (!ageMinutes.HasValue)
            {
                return "нет данных";
            }

            string mark = ageMinutes.Value <= okThresholdMinutes ? "✅" : "⚠️";
            return $"{mark} {ageMinutes.Value:0.#} мин назад";
        }

        private static string TrimSettlement(string line)
        {
            int idx = line.IndexOf("PNL_funding=", StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return line.Length > 120 ? line.Substring(0, 117) + "…" : line;
            }

            string tail = line.Substring(idx);
            return tail.Length > 120 ? tail.Substring(0, 117) + "…" : tail;
        }

        private static string FormatAlerts(bool hedgeRecent, bool orphanRecent)
        {
            if (!hedgeRecent && !orphanRecent)
            {
                return "нет ✅";
            }

            var parts = new List<string>();
            if (hedgeRecent)
            {
                parts.Add("HEDGE ⚠️");
            }

            if (orphanRecent)
            {
                parts.Add("ORPHAN 🛑");
            }

            return string.Join(", ", parts);
        }
    }

    /// <summary>
    /// Причина планового рестарта OsEngine (память / zombie Connect).
    /// </summary>
    public enum ManagerPlannedRestartReason
    {
        None = 0,
        Memory = 1,
        ZombieConnect = 2
    }

    /// <summary>
    /// Почему watchdog не убивает процесс, хотя Evaluate уже вернул Memory/Zombie.
    /// </summary>
    public enum ManagerWatchdogDeferReason
    {
        None = 0,
        LiveOpen = 1,
        FundingWindow = 2
    }

    /// <summary>
    /// Чистая логика watchdog планового рестарта: порог RAM (sustain) и частота HARD zombie Connect.
    /// </summary>
    public static class ManagerPlannedRestartLogic
    {
        public const int DefaultMemoryThresholdMb = 2800;
        public const int DefaultMemorySustainMin = 20;
        public const int DefaultZombieHardThreshold = 6;
        public const int DefaultZombieWindowMin = 30;
        public const int DefaultMinUptimeMin = 45;
        public const int DefaultProbeIntervalSec = 60;
        public const int DefaultLogTailLines = 4000;
        public const int DefaultFundingBufferMinutes = 10;
        public const int DefaultDeferLogIntervalSec = 300;

        public static bool IsLiveWatchdogState(string state)
        {
            if (string.IsNullOrWhiteSpace(state))
            {
                return false;
            }

            return string.Equals(state, "Open", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(state, "Opening", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(state, "Closing", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(state, "ClosingFail", StringComparison.OrdinalIgnoreCase);
        }

        public static int CountLiveFromStates(IEnumerable<string> states)
        {
            if (states == null)
            {
                return 0;
            }

            int count = 0;
            foreach (string state in states)
            {
                if (IsLiveWatchdogState(state))
                {
                    count++;
                }
            }

            return count;
        }

        public static bool IsInHourlyFundingBuffer(DateTime utcNow, int bufferMinutes)
        {
            if (bufferMinutes <= 0)
            {
                return false;
            }

            DateTime utc = utcNow.Kind == DateTimeKind.Local ? utcNow.ToUniversalTime() : utcNow;
            int minute = utc.Minute;
            return minute < bufferMinutes || minute >= 60 - bufferMinutes;
        }

        public static ManagerWatchdogDeferReason ResolveDefer(
            int liveOpenCount,
            DateTime utcNow,
            int fundingBufferMinutes)
        {
            if (liveOpenCount > 0)
            {
                return ManagerWatchdogDeferReason.LiveOpen;
            }

            if (IsInHourlyFundingBuffer(utcNow, fundingBufferMinutes))
            {
                return ManagerWatchdogDeferReason.FundingWindow;
            }

            return ManagerWatchdogDeferReason.None;
        }

        public static bool ShouldCancelMemoryRestartAfterCompact(long workingSetAfterMb, int thresholdMb) =>
            thresholdMb > 0 && workingSetAfterMb < thresholdMb;

        public static bool ShouldLogDefer(DateTime lastLogUtc, DateTime nowUtc, int intervalSeconds)
        {
            if (intervalSeconds <= 0 || lastLogUtc.Year <= 1970)
            {
                return true;
            }

            return (nowUtc - lastLogUtc).TotalSeconds >= intervalSeconds;
        }

        public static string FormatDeferMessage(
            ManagerWatchdogDeferReason reason,
            int liveOpenCount,
            DateTime utcNow)
        {
            return reason switch
            {
                ManagerWatchdogDeferReason.LiveOpen =>
                    $"🩺 Watchdog defer: live Open/Opening/Closing={liveOpenCount} — рестарт отложен",
                ManagerWatchdogDeferReason.FundingWindow =>
                    $"🩺 Watchdog defer: hourly funding buffer (minute={utcNow.Minute:D2} UTC)",
                _ => string.Empty
            };
        }

        public static bool IsMemoryBreached(long workingSetMb, int thresholdMb) =>
            thresholdMb > 0 && workingSetMb >= thresholdMb;

        public static DateTime UpdateBreachSinceUtc(
            bool currentlyBreached,
            DateTime previousSinceUtc,
            DateTime nowUtc)
        {
            if (!currentlyBreached)
            {
                return DateTime.MinValue;
            }

            return previousSinceUtc.Year > 1970 ? previousSinceUtc : nowUtc;
        }

        public static bool IsMemorySustainExceeded(
            DateTime breachSinceUtc,
            DateTime nowUtc,
            int sustainMinutes)
        {
            if (breachSinceUtc.Year <= 1970 || sustainMinutes <= 0)
            {
                return false;
            }

            return (nowUtc - breachSinceUtc).TotalMinutes >= sustainMinutes;
        }

        public static bool CanConsiderRestart(
            bool regimeOn,
            bool watchdogOn,
            bool actionInProgress,
            TimeSpan processUptime,
            int minUptimeMinutes)
        {
            if (!regimeOn || !watchdogOn || actionInProgress)
            {
                return false;
            }

            if (minUptimeMinutes > 0 && processUptime.TotalMinutes < minUptimeMinutes)
            {
                return false;
            }

            return true;
        }

        public static ManagerPlannedRestartReason Evaluate(
            bool regimeOn,
            bool watchdogOn,
            bool actionInProgress,
            TimeSpan processUptime,
            int minUptimeMinutes,
            long workingSetMb,
            int memoryThresholdMb,
            DateTime memoryBreachSinceUtc,
            DateTime nowUtc,
            int memorySustainMinutes,
            int zombieHardCountInWindow,
            int zombieHardThreshold)
        {
            if (!CanConsiderRestart(
                    regimeOn,
                    watchdogOn,
                    actionInProgress,
                    processUptime,
                    minUptimeMinutes))
            {
                return ManagerPlannedRestartReason.None;
            }

            if (IsMemoryBreached(workingSetMb, memoryThresholdMb)
                && IsMemorySustainExceeded(memoryBreachSinceUtc, nowUtc, memorySustainMinutes))
            {
                return ManagerPlannedRestartReason.Memory;
            }

            if (zombieHardThreshold > 0 && zombieHardCountInWindow >= zombieHardThreshold)
            {
                return ManagerPlannedRestartReason.ZombieConnect;
            }

            return ManagerPlannedRestartReason.None;
        }

        public static bool IsZombieHardReconnectLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            if (line.IndexOf("zombie Connect", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }

            return line.IndexOf("HARD", StringComparison.OrdinalIgnoreCase) >= 0
                   || line.IndexOf("StopServer", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static int CountZombieHardInWindow(
            IEnumerable<string> lines,
            double maxAgeMinutes,
            Func<string, double?> getAgeMinutes)
        {
            if (lines == null || getAgeMinutes == null || maxAgeMinutes < 0)
            {
                return 0;
            }

            int count = 0;
            foreach (string line in lines)
            {
                if (!IsZombieHardReconnectLine(line))
                {
                    continue;
                }

                double? age = getAgeMinutes(line);
                if (age.HasValue && age.Value >= 0 && age.Value <= maxAgeMinutes)
                {
                    count++;
                }
            }

            return count;
        }

        public static int CountZombieHardInLogFile(string logPath, int tailLines, double maxAgeMinutes)
        {
            if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
            {
                return 0;
            }

            try
            {
                int take = Math.Max(100, tailLines);
                IEnumerable<string> lines = File.ReadLines(logPath).TakeLast(take);
                return CountZombieHardInWindow(lines, maxAgeMinutes, ManagerBotLogProbe.GetLineAgeMinutes);
            }
            catch
            {
                return 0;
            }
        }

        public static int CountZombieHardInLogDirectory(
            string logDirectory,
            DateTime nowLocal,
            int tailLinesPerFile,
            double maxAgeMinutes)
        {
            if (string.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory))
            {
                return 0;
            }

            string dayStamp = $"{nowLocal.Year}_{nowLocal.Month}_{nowLocal.Day}";
            string[] patterns =
            {
                $"PricePNLLog_{dayStamp}.txt",
                $"BasisSpreadBotLog_{dayStamp}.txt"
            };

            int total = 0;
            for (int i = 0; i < patterns.Length; i++)
            {
                string path = Path.Combine(logDirectory, patterns[i]);
                total += CountZombieHardInLogFile(path, tailLinesPerFile, maxAgeMinutes);
            }

            return total;
        }

        public static string FormatTriggerMessage(
            ManagerPlannedRestartReason reason,
            long workingSetMb,
            int memoryThresholdMb,
            int memorySustainMinutes,
            int zombieHardCount,
            int zombieHardThreshold,
            int zombieWindowMinutes)
        {
            return reason switch
            {
                ManagerPlannedRestartReason.Memory =>
                    $"🩺 Плановый рестарт: память WorkingSet {workingSetMb} MB ≥ {memoryThresholdMb} MB " +
                    $"уже ≥ {memorySustainMinutes} мин",
                ManagerPlannedRestartReason.ZombieConnect =>
                    $"🩺 Плановый рестарт: zombie Connect HARD ×{zombieHardCount} " +
                    $"(порог {zombieHardThreshold} за {zombieWindowMinutes} мин)",
                _ => "🩺 Плановый рестарт"
            };
        }
    }
}
