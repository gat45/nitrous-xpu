using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Media;
using Nitrous.Diagnostics;
using Nitrous.Enums;
using Nitrous.Helpers;
using Nitrous.Localization;
using Nitrous.Managers;
using Nitrous.Ui;

namespace Nitrous;

static class Program
{
    private static Mutex? mutex;
    private static Mutex? dashboardMutex;

    private const string MutexName = "Nitrous_SingleInstance_Mutex_Lock";
    private const string DashboardMutexName = "Nitrous_Dashboard_SingleInstance_Mutex_Lock";
    private const string DesktopMutexName = "Nitrous_DesktopDashboard_SingleInstance_Mutex_Lock";

    [STAThread]
    static void Main(string[] args)
    {
        // The tray OSD and context menu are WinForms, so opt into per-monitor DPI before
        // any window exists. The manifest declares the same mode; this is a safety net for
        // hosts that ignore the manifest setting.
        try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); }
        catch (InvalidOperationException) { }

        // Started by the "admin once" task: take back the arguments of the first launch.
        if (args.Any(arg => string.Equals(arg, ElevationManager.FromTaskArgument, StringComparison.OrdinalIgnoreCase)))
        {
            var pendingArgs = ElevationManager.ConsumePendingArgs();
            if (pendingArgs.Length > 0) args = pendingArgs;
        }

        var isUi = args.Any(arg => string.Equals(arg, "--ui", StringComparison.OrdinalIgnoreCase));
        var desktopUi = args.Any(arg => string.Equals(arg, "--desktop", StringComparison.OrdinalIgnoreCase));
        var isDtsHelper = args.Any(arg => string.Equals(arg, DtsHost.Argument, StringComparison.OrdinalIgnoreCase));
        var isNvmlHelper = args.Any(arg => string.Equals(arg, NvmlHost.Argument, StringComparison.OrdinalIgnoreCase));
        Logger.Initialize(isUi ? "dashboard" : isDtsHelper ? "dts" : isNvmlHelper ? "nvml" : "tray");
        Nitrous.Localization.Loc.Initialize();

        // TrueHarmony runs in a short-lived child: every DTS controller instantiation commits ~22 MB
        // that the controller never returns, and the tray switches presets for app rules all day.
        if (isDtsHelper)
        {
            Environment.ExitCode = DtsHost.Run(args);
            return;
        }

        // One-shot NVML clock-limit operations also run in a child so nvmlInit_v2's ~20 MB native
        // commit never stays resident in the tray process.
        if (isNvmlHelper)
        {
            Environment.ExitCode = NvmlHost.Run(args);
            return;
        }

        // Offscreen capture runs before the elevation gate on purpose: rendering the visual tree
        // reads no hardware, so a screenshot should not need an administrator prompt.
        if (TryParseCapture(args) is { } capture)
        {
            Nitrous.Managers.SettingsManager.SuppressWrites = true;
            Environment.ExitCode = Nitrous.Ui.UiCapture.Run(
                capture.Page, capture.Output, capture.Scale, capture.SettleMs);
            return;
        }

        if (args.Any(arg => string.Equals(arg, "--probe-smu", StringComparison.OrdinalIgnoreCase)))
        {
            var stdout = GetStdHandle(StdOutputHandle);
            var hasStdout = stdout != IntPtr.Zero && stdout != new IntPtr(-1);
            var attached = !hasStdout && AttachConsole(AttachParentProcess);
            if (attached)
                Console.SetOut(new System.IO.StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
            try
            {
                if (attached) Console.WriteLine();
                foreach (var line in AmdSmuPowerLimit.Probe())
                {
                    Console.WriteLine(line);
                    Logger.Info($"SMU probe: {line}");
                }
            }
            finally
            {
                if (attached) FreeConsole();
            }

            Environment.ExitCode = 0;
            return;
        }

        if (args.Any(arg => string.Equals(arg, "--ec-dump", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--ec-read", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--actp-read", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--actp-set", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--ec-pl", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--ec-pl-set", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--ec-profile", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--npu-status", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--npu-pmode", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--npu-observer", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--power-mode", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--smu-set", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--gpu-power", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--gpu-power-clear", StringComparison.OrdinalIgnoreCase)) ||
            args.Any(arg => string.Equals(arg, "--gpu-power-reapply", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = RunEcCommand(args);
            return;
        }

        if (args.Any(arg => string.Equals(arg, "--probe-gpu-clock", StringComparison.OrdinalIgnoreCase)))
        {
            var wakeForClock = args.Any(arg => string.Equals(arg, "--wake", StringComparison.OrdinalIgnoreCase));
            Environment.ExitCode = GpuClockProbe.Read(wakeForClock);
            return;
        }

        if (args.Any(arg => string.Equals(arg, "--probe-gpu-thermal", StringComparison.OrdinalIgnoreCase)))
        {
            var allowWake = args.Any(arg => string.Equals(arg, "--wake", StringComparison.OrdinalIgnoreCase));

            var tempIndex = Array.FindIndex(args, arg => string.Equals(arg, "--temperature", StringComparison.OrdinalIgnoreCase));
            if (tempIndex >= 0 && tempIndex + 1 < args.Length && int.TryParse(args[tempIndex + 1], out var celsius))
            {
                var hold = 15;
                var holdIndex = Array.FindIndex(args, arg => string.Equals(arg, "--hold", StringComparison.OrdinalIgnoreCase));
                if (holdIndex >= 0 && holdIndex + 1 < args.Length && int.TryParse(args[holdIndex + 1], out var holdSeconds))
                    hold = holdSeconds;

                var keep = args.Any(arg => string.Equals(arg, "--keep", StringComparison.OrdinalIgnoreCase));
                Environment.ExitCode = GpuThermalProbe.Write(celsius, hold, allowWake, keep);
                return;
            }

            if (args.Any(arg => string.Equals(arg, "--restore", StringComparison.OrdinalIgnoreCase)))
            {
                Environment.ExitCode = GpuThermalProbe.Restore(allowWake);
                return;
            }

            Environment.ExitCode = GpuThermalProbe.Read(allowWake);
            return;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Logger.Error("Unhandled exception.", e.ExceptionObject as Exception);

        Application.ThreadException += (_, e) =>
            Logger.Error("WinForms thread exception.", e.Exception);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        if (!IsAdministrator())
        {
            // "Admin once": when the option is checked and the task exists, start elevated through
            // the scheduled task (no UAC prompt). Otherwise ask for the UAC approval now.
            if (ElevationManager.OnceEnabled && ElevationManager.TaskExists() && ElevationManager.StartThroughTask(args))
            {
                Logger.Info("Elevation: starting through the admin task.");
                return;
            }
            if (ElevationManager.RelaunchElevated(args))
            {
                Logger.Info("Elevation: relaunched as administrator.");
                return;
            }
            Logger.Warn("Elevation: administrator=false; exiting.");
            return;
        }

        Logger.Info("Elevation: administrator=true.");

        // Runs before either role reads a binding, so the tray registers the seeded hotkey and the
        // dashboard displays it without a race.
        Nitrous.Helpers.HotkeyDefaults.EnsureSeeded();

        // TRANSIENT UI MODE: run the dashboard in its own process.
        if (isUi)
        {
            RunDashboard(desktopUi);
            return;
        }

        // BACKGROUND ENGINE MODE: runs purely in the system tray.
        var isUpdateRestart = args.Any(arg => string.Equals(arg, "--updated", StringComparison.OrdinalIgnoreCase));
        if (!AcquireSingleInstance(isUpdateRestart))
            return;

        // Do this only after the previous instance has exited: the old .exe is still mapped
        // while the updater's predecessor is shutting down and cannot be deleted before then.
        UpdateManager.CleanupOldFiles();

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (!AcerWmiManager.IsHardwareSupported())
        {
            MessageBox.Show(
                Loc.T("This Acer model does not expose the AcerGamingFunction WMI interface, so Nitrous cannot control its fans or power modes."),
                "Nitrous", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // The GPU PCF override resets on reboot: re-apply the saved cap in the background.
        _ = Task.Run(() => GpuPowerLimit.ReapplySaved(out _));

        Application.Run(new TrayApplication());
        GC.KeepAlive(mutex);
    }

    /// <summary>
    /// Takes the single-instance mutex. A normal launch gives up immediately; an update launch
    /// (<c>--updated</c>) waits for the instance it is replacing, and takes over if that instance
    /// never finishes exiting.
    /// </summary>
    private static bool AcquireSingleInstance(bool waitForPrevious)
    {
        mutex = new Mutex(false, MutexName);

        var attempts = waitForPrevious ? 30 : 1;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (TryTakeMutex(waitForPrevious ? 1000 : 0))
                return true;
        }

        // Only reachable for an update launch: the instance being replaced still holds the mutex
        // after half a minute, so it is stuck in its own shutdown rather than busy. It has already
        // done its hardware teardown by then - 0.13.0 and earlier hung later than that, disposing
        // the GPU manager after the updater had replaced the bundle - so ending it is better than
        // leaving the user with no Nitrous at all.
        if (waitForPrevious)
        {
            Logger.Warn($"The previous instance still holds the mutex after {attempts} s; taking over.");
            TrayApplication.KillOtherInstances();

            if (TryTakeMutex(5000))
            {
                Logger.Info("Took over from the stalled previous instance.");
                return true;
            }
        }

        // Ask the running instance to show its dashboard before giving up. Starting Nitrous while it
        // runs used to look like nothing happened at all.
        ShowDashboardSignal.Notify();
        Logger.Info("Another Nitrous instance is already running; asked it to show its window; exiting.");
        mutex.Dispose();
        mutex = null;
        return false;
    }

    private static bool TryTakeMutex(int millisecondsTimeout)
    {
        try
        {
            return mutex!.WaitOne(millisecondsTimeout);
        }
        catch (AbandonedMutexException)
        {
            // A previous instance died or was terminated; this process now owns the mutex.
            return true;
        }
    }

    /// <summary>
    /// Headless EC commands through PawnIO's LpcACPIEC module, from the AN16S-61 reverse notes:
    /// <c>--ec-dump</c> (profile, PL1/PL2, temperatures, fans, ACTP), <c>--ec-read &lt;offset&gt;</c>,
    /// <c>--actp-read</c>, and <c>--actp-set &lt;0x07|0x08&gt; --yes</c>.
    /// </summary>
    private static int RunEcCommand(string[] args)
    {
        var stdout = GetStdHandle(StdOutputHandle);
        var hasStdout = stdout != IntPtr.Zero && stdout != new IntPtr(-1);
        var attached = !hasStdout && AttachConsole(AttachParentProcess);
        if (attached)
            Console.SetOut(new System.IO.StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });

        try
        {
            if (attached) Console.WriteLine();

            if (args.Any(a => string.Equals(a, "--npu-observer", StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine(NpuObserver.ReadSummary() ??
                    "xpu-observer source folder not found (E:/Documents/xpu-observer/src).");
                return 0;
            }

            if (args.Any(a => string.Equals(a, "--power-mode", StringComparison.OrdinalIgnoreCase)))
            {
                var index = Array.FindIndex(args, a => string.Equals(a, "--power-mode", StringComparison.OrdinalIgnoreCase));
                var key = index + 1 < args.Length ? args[index + 1].ToLowerInvariant() : "";
                if (key.Length == 0)
                {
                    Console.WriteLine($"EC power mode: {AcerWmiManager.GetEcPowerMode()?.ToString() ?? "unavailable"}");
                    return 0;
                }
                PowerProfile? mode = key switch
                {
                    "eco" => PowerProfile.Eco,
                    "quiet" => PowerProfile.Quiet,
                    "balanced" => PowerProfile.Balanced,
                    "performance" => PowerProfile.Performance,
                    "turbo" => PowerProfile.Turbo,
                    _ => null
                };
                if (mode is null)
                {
                    Console.WriteLine("Usage: Nitrous.exe --power-mode eco|quiet|balanced|performance|turbo");
                    return 3;
                }
                var switched = AcerWmiManager.SetPowerModeAsync(mode.Value).GetAwaiter().GetResult();
                var actual = AcerWmiManager.GetEcPowerMode();
                Console.WriteLine($"Power mode {mode.Value}: {(switched ? "OK" : "FAILED")} (EC reads {actual?.ToString() ?? "?"})");
                return switched ? 0 : 5;
            }

            if (args.Any(a => string.Equals(a, "--smu-set", StringComparison.OrdinalIgnoreCase)))
            {
                var index = Array.FindIndex(args, a => string.Equals(a, "--smu-set", StringComparison.OrdinalIgnoreCase));
                if (index + 1 >= args.Length || !int.TryParse(args[index + 1], out var fastWatts) || fastWatts < 10 || fastWatts > 200)
                {
                    Console.WriteLine("Usage: Nitrous.exe --smu-set <fast> [slow] [stapm]  (watts 10-200; defaults: slow = stapm = fast)");
                    return 3;
                }
                var slowWatts = fastWatts;
                var stapmWatts = fastWatts;
                if (index + 2 < args.Length && int.TryParse(args[index + 2], out var parsedSlow) && parsedSlow is >= 10 and <= 200)
                    slowWatts = parsedSlow;
                if (index + 3 < args.Length && int.TryParse(args[index + 3], out var parsedStapm) && parsedStapm is >= 10 and <= 200)
                    stapmWatts = parsedStapm;
                if (!AmdSmuPowerLimit.TryReadTable(out var before, out var readReason))
                {
                    Console.WriteLine("SMU read failed: " + readReason);
                    return 4;
                }
                Console.WriteLine($"Before: PPT fast {before.FastWatts} W, slow {before.SlowWatts} W, STAPM {before.StapmWatts} W, " +
                                  $"EDC {(before.EdcAmps is { } e0 ? $"{e0} A" : "?")}, TDC {(before.TdcAmps is { } t0 ? $"{t0} A" : "?")}");
                var wrote = AmdSmuPowerLimit.TryWriteLimits(fastWatts, slowWatts, stapmWatts, before.EdcAmps, before.TdcAmps, out var after, out var message);
                Console.WriteLine(message);
                if (after.FastWatts > 0)
                    Console.WriteLine($"After:  PPT fast {after.FastWatts} W, slow {after.SlowWatts} W, STAPM {after.StapmWatts} W");
                return wrote ? 0 : 5;
            }

            if (args.Any(a => string.Equals(a, "--gpu-power-reapply", StringComparison.OrdinalIgnoreCase)))
            {
                var reapplied = GpuPowerLimit.ReapplySaved(out var reapplyText);
                Console.WriteLine(reapplyText);
                return reapplied ? 0 : 5;
            }

            if (args.Any(a => string.Equals(a, "--gpu-power", StringComparison.OrdinalIgnoreCase)) ||
                args.Any(a => string.Equals(a, "--gpu-power-clear", StringComparison.OrdinalIgnoreCase)))
            {
                if (args.Any(a => string.Equals(a, "--gpu-power-clear", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!args.Any(a => string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase)))
                    {
                        Console.WriteLine("Dry run: add --yes to clear the GPU power override (PCF Bank 5).");
                        return 3;
                    }
                    var cleared = GpuPowerLimit.Clear(out var clearOut);
                    Console.WriteLine(clearOut);
                    return cleared ? 0 : 5;
                }

                var index = Array.FindIndex(args, a => string.Equals(a, "--gpu-power", StringComparison.OrdinalIgnoreCase));
                if (index + 1 >= args.Length)
                {
                    var readOut = GpuPowerLimit.Run("read", out var readText);
                    Console.WriteLine(readText);
                    return readOut ? 0 : 5;
                }
                if (!int.TryParse(args[index + 1], out var gpuWatts) || gpuWatts < GpuPowerLimit.MinWatts || gpuWatts > GpuPowerLimit.MaxWatts)
                {
                    Console.WriteLine($"Usage: Nitrous.exe --gpu-power                  (read)\r\n" +
                                      $"       Nitrous.exe --gpu-power <watts {GpuPowerLimit.MinWatts}-{GpuPowerLimit.MaxWatts}> --yes  (set runtime PCF Bank 5 override)\r\n" +
                                      $"       Nitrous.exe --gpu-power-clear --yes");
                    return 3;
                }
                if (!args.Any(a => string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase)))
                {
                    Console.WriteLine("Dry run: add --yes to write the GPU power limit (PCF Bank 5).");
                    return 3;
                }
                var setOut = GpuPowerLimit.Set(gpuWatts, out var setText);
                Console.WriteLine(setText);
                if (setOut) Console.WriteLine($"Saved: {gpuWatts} W will be re-applied at Nitrous startup.");
                return setOut ? 0 : 5;
            }

            if (args.Any(a => string.Equals(a, "--npu-status", StringComparison.OrdinalIgnoreCase)))
            {
                if (!NpuControl.Available)
                {
                    Console.WriteLine("xrt-smi not found.");
                    return 2;
                }
                Console.WriteLine($"NPU power mode: {NpuControl.ReadMode() ?? "unavailable"}");
                return 0;
            }

            if (args.Any(a => string.Equals(a, "--npu-pmode", StringComparison.OrdinalIgnoreCase)))
            {
                var index = Array.FindIndex(args, a => string.Equals(a, "--npu-pmode", StringComparison.OrdinalIgnoreCase));
                var mode = index + 1 < args.Length ? args[index + 1] : "";
                var ok = NpuControl.SetMode(mode, out var message);
                Console.WriteLine(message);
                return ok ? 0 : 3;
            }

            Console.WriteLine($"PawnIO detected: {PawnIo.IsInstalled}");

            if (!PawnIo.IsInstalled)
            {
                Console.WriteLine("PawnIO is not installed; install it from https://pawnio.eu and retry.");
                return 2;
            }

            if (args.Any(a => string.Equals(a, "--actp-set", StringComparison.OrdinalIgnoreCase)))
            {
                var index = Array.FindIndex(args, a => string.Equals(a, "--actp-set", StringComparison.OrdinalIgnoreCase));
                var targetText = index + 1 < args.Length ? args[index + 1] : "";
                if (!TryParseByte(targetText, out var target))
                {
                    Console.WriteLine("Usage: Nitrous.exe --actp-set 0x07 --yes   (0x02 = 135 W stock, 0x07 = 180 W, 0x08 = 230 W; never 0x06)");
                    return 3;
                }
                if (target is not (AcerEcRam.Actp135W or AcerEcRam.Actp180W or AcerEcRam.Actp230W))
                {
                    Console.WriteLine("Refused: only 0x02 (135 W), 0x07 (180 W) or 0x08 (230 W) may be written; 0x06 must never be used.");
                    return 3;
                }
                if (!args.Any(a => string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase)))
                {
                    Console.WriteLine("Dry run: add --yes to actually write EC RAM 0x6D.");
                    return 3;
                }

                var before = AcerEcRam.Read(AcerEcRam.ActpRegister);
                Console.WriteLine($"Before: EC RAM 0x6D (ACTP) = 0x{before:X2} ({AcerEcRam.ActpName(before)})");
                if (before is null)
                {
                    Console.WriteLine("Read failed; nothing written.");
                    return 4;
                }
                if (before is not (AcerEcRam.Actp135W or AcerEcRam.Actp180W or AcerEcRam.Actp230W))
                {
                    Console.WriteLine("Refused: expected 0x02 (135 W), 0x07 (180 W) or 0x08 (230 W); nothing written.");
                    return 4;
                }
                // Like ACTPFix: a non-stock target is only written from stock 0x02 (or when already there).
                // Returning to stock 0x02 is always allowed from a known state.
                if (target != AcerEcRam.Actp135W && before != AcerEcRam.Actp135W && before != target)
                {
                    Console.WriteLine("Refused: first set stock 0x02 (135 W), or use the current value; nothing written.");
                    return 4;
                }
                if (before == target)
                {
                    Console.WriteLine("ACTP already at target; no change.");
                    return 0;
                }

                var ok = AcerEcRam.SetActp(target, out var after, out var attempts);
                Console.WriteLine($"After:  EC RAM 0x6D (ACTP) = 0x{after:X2} ({AcerEcRam.ActpName(after)}) after {attempts} attempt(s)");
                return ok ? 0 : 5;
            }

            if (args.Any(a => string.Equals(a, "--actp-read", StringComparison.OrdinalIgnoreCase)))
            {
                var actpRead = AcerEcRam.Actp();
                Console.WriteLine($"EC RAM 0x6D (ACTP) = 0x{actpRead:X2} ({AcerEcRam.ActpName(actpRead)})");
                return actpRead is null ? 4 : 0;
            }

            if (args.Any(a => string.Equals(a, "--ec-pl", StringComparison.OrdinalIgnoreCase)))
            {
                var profileByte = AcerEcRam.Profile();
                Console.WriteLine($"PL1 0x14-0x15 : raw {AcerEcRam.Pl1Raw() ?? "?"} -> {FormatPl(AcerEcRam.Pl1Watts())}");
                Console.WriteLine($"PL2 0x16-0x17 : raw {AcerEcRam.Pl2Raw() ?? "?"} -> {FormatPl(AcerEcRam.Pl2Watts())}");
                Console.WriteLine($"Profile 0x86  : 0x{profileByte:X2} ({AcerEcRam.ProfileName(profileByte)})");
                return 0;
            }

            if (args.Any(a => string.Equals(a, "--ec-pl-set", StringComparison.OrdinalIgnoreCase)))
            {
                var index = Array.FindIndex(args, a => string.Equals(a, "--ec-pl-set", StringComparison.OrdinalIgnoreCase));
                var key = index + 1 < args.Length ? args[index + 1] : "";
                var preset = AcerEcRam.PowerPresets.FirstOrDefault(p =>
                    p.Name.StartsWith(key, StringComparison.OrdinalIgnoreCase));
                if (preset.Name is null)
                {
                    Console.WriteLine("Usage: Nitrous.exe --ec-pl-set stock|boost|perf|max");
                    return 3;
                }
                var ok = AcerEcRam.SetPowerLimits(preset.Pl1H, preset.Pl1L, preset.Pl2H, preset.Pl2L, out var message);
                Console.WriteLine(message);
                return ok ? 0 : 5;
            }

            if (args.Any(a => string.Equals(a, "--ec-profile", StringComparison.OrdinalIgnoreCase)))
            {
                var index = Array.FindIndex(args, a => string.Equals(a, "--ec-profile", StringComparison.OrdinalIgnoreCase));
                var key = (index + 1 < args.Length ? args[index + 1] : "").ToLowerInvariant();
                byte? value = key switch
                {
                    "eco" => 0x0A,
                    "balanced" => 0x0B,
                    "performance" => 0x0E,
                    "turbo" => 0x05,
                    _ => null
                };
                if (value is null)
                {
                    Console.WriteLine("Usage: Nitrous.exe --ec-profile eco|balanced|performance|turbo");
                    return 3;
                }
                var ok = AcerEcRam.SetProfile(value.Value, out var message);
                Console.WriteLine(message);
                return ok ? 0 : 5;
            }

            if (args.Any(a => string.Equals(a, "--ec-read", StringComparison.OrdinalIgnoreCase)))
            {
                var index = Array.FindIndex(args, a => string.Equals(a, "--ec-read", StringComparison.OrdinalIgnoreCase));
                if (index + 1 >= args.Length || !TryParseByte(args[index + 1], out var address))
                {
                    Console.WriteLine("Usage: Nitrous.exe --ec-read 0x6D");
                    return 3;
                }
                var value = AcerEcRam.Read(address);
                Console.WriteLine($"EC RAM 0x{address:X2} = 0x{value:X2} ({(value is null ? "no answer" : value.Value.ToString())})");
                return value is null ? 4 : 0;
            }

            // --ec-dump
            var profile = AcerEcRam.Profile();
            var actp = AcerEcRam.Actp();
            Console.WriteLine($"Profile 0x86          : 0x{profile:X2} ({AcerEcRam.ProfileName(profile)})");
            Console.WriteLine($"PL1 0x14-0x15         : raw {AcerEcRam.Pl1Raw() ?? "?"} -> {FormatPl(AcerEcRam.Pl1Watts())}");
            Console.WriteLine($"PL2 0x16-0x17         : raw {AcerEcRam.Pl2Raw() ?? "?"} -> {FormatPl(AcerEcRam.Pl2Watts())}");
            Console.WriteLine($"CPU temp 0x58         : {Format(AcerEcRam.CpuTemp(), "C")}");
            Console.WriteLine($"GPU temp 0x59         : {Format(AcerEcRam.GpuTemp(), "C")}");
            Console.WriteLine($"Ambient 0x52          : {Format(AcerEcRam.AmbientTemp(), "C")}");
            Console.WriteLine($"CPU fan 0xC0-0xC1     : {Format(AcerEcRam.CpuFanRpm(), "RPM")}");
            Console.WriteLine($"GPU fan 0xC2-0xC3     : {Format(AcerEcRam.GpuFanRpm(), "RPM")}");
            Console.WriteLine($"ACTP 0x6D             : 0x{actp:X2} ({AcerEcRam.ActpName(actp)})");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"EC access failed: {ex.Message}");
            Logger.Error("EC command failed.", ex);
            return 1;
        }
        finally
        {
            if (attached) FreeConsole();
        }
    }

    private static bool TryParseByte(string text, out byte value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        try
        {
            value = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? Convert.ToByte(text[2..], 16)
                : byte.Parse(text);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string Format(IFormattable? value, string unit) =>
        value is null ? "?" : $"{value} {unit}";

    private static string FormatPl(double? watts) =>
        watts is null ? "?" : AcerEcRam.IsPlausiblePl(watts) ? $"{watts:0.0} W" : $"{watts:0.0} W (non plausible)";

    /// <summary>
    /// Parses the offscreen capture switches: <c>--screenshot &lt;page&gt; [--out &lt;path&gt;]
    /// [--scale &lt;n&gt;] [--settle &lt;ms&gt;]</c>. Returns null when <c>--screenshot</c> is absent, so
    /// every other launch path behaves exactly as before.
    /// </summary>
    private static (string Page, string Output, double Scale, int SettleMs)? TryParseCapture(string[] args)
    {
        string? page = null, output = null;
        var scale = 1.0;
        var settle = 0;

        for (var i = 0; i < args.Length - 1; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--screenshot":
                    page = args[++i];
                    break;
                case "--out":
                    output = args[++i];
                    break;
                case "--scale":
                    if (double.TryParse(args[++i], out var parsedScale)) scale = parsedScale;
                    break;
                case "--settle":
                    if (int.TryParse(args[++i], out var parsedSettle)) settle = parsedSettle;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(page)) return null;

        output ??= System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"nitrous-{page.ToLowerInvariant()}.png");

        return (page, output, scale, settle);
    }

    private static void RunDashboard(bool desktop = false)
    {
        // Hard backstop for every launch path (hotkey, tray menu, a manual --ui start): only one
        // dashboard window may exist. The tray also debounces launches before they get here.
        if (!AcquireDashboardSingleInstance(desktop))
            return;

        try
        {
            // Hardware rendering on purpose: the dashboard is a large scrolling surface, and the
            // software rasteriser cannot keep up with it (testers saw the cards crawl). WPF picks
            // the integrated adapter, so the dGPU is not woken by the composition device.
            var app = new System.Windows.Application();
            Nitrous.Ui.SmoothWheel.Install();
            Nitrous.Ui.IconMotion.Install();

            // Each dashboard carries its own appearance; the compact card keeps the unprefixed keys.
            Nitrous.Managers.SettingsProfile.Use(desktop ? "Desktop" : string.Empty);
            app.DispatcherUnhandledException += (_, e) =>
            {
                Logger.Error("Dashboard thread exception.", e.Exception);
                e.Handled = true;
            };

            // Appearance is installed before the window is parsed so no control ever renders
            // with an unresolved brush.
            var startup = System.Diagnostics.Stopwatch.StartNew();
            Nitrous.Ui.Theme.ThemeManager.Initialise(app);

            System.Windows.Window window = desktop
                ? new Nitrous.Ui.Desktop.DesktopDashboard()
                : new NitrousDashboard();
            window.ContentRendered += (_, _) =>
                Logger.Info($"Startup: first frame at {startup.ElapsedMilliseconds} ms.");

            app.Run(window);
        }
        finally
        {
            try { dashboardMutex?.ReleaseMutex(); } catch { }
            dashboardMutex?.Dispose();
            dashboardMutex = null;
        }
    }

    private static bool AcquireDashboardSingleInstance(bool desktop)
    {
        // One window per mode: the compact card and the desktop layout are separate processes and
        // may be open at the same time.
        var name = desktop ? DesktopMutexName : DashboardMutexName;
        dashboardMutex = new Mutex(false, name);

        try
        {
            // A dashboard that was just closed may still be tearing down. Wait briefly so a
            // quick reopen does not lose the race and exit without showing a window.
            if (dashboardMutex.WaitOne(TimeSpan.FromSeconds(2)))
                return true;
        }
        catch (AbandonedMutexException)
        {
            // A previous dashboard crashed; this process now owns the mutex.
            return true;
        }

        Logger.Info("Another Nitrous dashboard is already running; exiting.");
        dashboardMutex.Dispose();
        dashboardMutex = null;
        return false;
    }

    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    private const int StdOutputHandle = -11;

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex)
        {
            Logger.Warn("Could not determine whether the process is elevated.", ex);
            return false;
        }
    }
}
