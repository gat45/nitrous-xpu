using System;
using System.Diagnostics;
using System.IO;
using Nitrous.Diagnostics;
using Nitrous.Enums;

namespace Nitrous.Managers;

/// <summary>
/// GPU runtime power limit (NVIDIA PCF V2 Bank 5) through the external gpupwr helper.
/// The helper is built from PreySense.GpuPower (GPL-3.0-or-later) and stays a separate
/// program: gpupwr\gpupwr.exe next to Nitrous.exe (or the NITROUS_GPUPWR environment variable).
/// </summary>
internal static class GpuPowerLimit
{
    public const int MinWatts = 5;
    public const int StockWatts = 115;
    public const int ExtendedWatts = 130;
    // 130 W needs the romOverride00 driver value (VBIOS Power Budget MAX raised to 130 W);
    // gpupwr still validates against the maximum the driver reports.
    public const int MaxWatts = ExtendedWatts;

    // The PCF override is runtime only and resets on reboot. The preferred value is saved in
    // Nitrous' settings and re-applied when the tray starts (it already runs elevated).
    private const string SavedKey = "GpuPowerWatts";

    public static string? HelperPath()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "gpupwr", "gpupwr.exe");
        if (File.Exists(local)) return local;

        var env = Environment.GetEnvironmentVariable("NITROUS_GPUPWR");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

        return null;
    }

    public static bool Run(string arguments, out string output)
    {
        var path = HelperPath();
        if (path is null)
        {
            output = "gpupwr helper not found: put gpupwr\\gpupwr.exe next to Nitrous.exe.";
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo(path, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                output = "gpupwr could not start.";
                return false;
            }

            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(60000);
            output = (stdout + "\n" + stderr).Trim();
            return process.HasExited && process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            output = "gpupwr failed: " + ex.Message;
            return false;
        }
    }

    public static bool Read(out string output) => Run("read", out output);

    /// <summary>Writes the runtime cap and remembers it for the next tray start.</summary>
    public static bool Set(int watts, out string output)
    {
        var ok = Run($"set {watts}", out output);
        if (ok)
        {
            SettingsManager.Save(SavedKey, watts);
            ApplyFanForWatts(watts, out var fanStatus);
            output += fanStatus;
        }
        return ok;
    }

    /// <summary>130 W raises the GPU ceiling past stock: the fans go to full speed with it.</summary>
    private static void ApplyFanForWatts(int watts, out string fanStatus)
    {
        if (watts <= StockWatts)
        {
            fanStatus = "";
            return;
        }

        // Persist Max so the tray keeps the fans at full speed on its next apply.
        SettingsManager.Save("LastFanMode", nameof(FanProfile.Max));
        SettingsManager.Save("LastAcFanMode", nameof(FanProfile.Max));
        SettingsManager.Save("LastDcFanMode", nameof(FanProfile.Max));
        try
        {
            var ok = AcerWmiManager.SetFansAsync(FanProfile.Max).GetAwaiter().GetResult();
            fanStatus = ok ? "\nFans: Max (130 W cap)." : "\nFans: Max request refused by the Acer WMI.";
            Logger.Info($"GPU power: fans to Max for {watts} W: {(ok ? "OK" : "refused")}.");
        }
        catch (Exception ex)
        {
            fanStatus = "\nFans: Max failed: " + ex.Message;
            Logger.Warn("GPU power: the Max fan request failed.", ex);
        }
    }

    /// <summary>Clears the runtime cap and forgets the saved value.</summary>
    public static bool Clear(out string output)
    {
        var ok = Run("clear", out output);
        if (ok) SettingsManager.Delete(SavedKey);
        return ok;
    }

    public static int SavedWatts() => SettingsManager.Get(SavedKey, 0);

    /// <summary>Re-applies the saved cap (used at tray startup, which is already elevated).</summary>
    public static bool ReapplySaved(out string output)
    {
        var watts = SavedWatts();
        if (watts < MinWatts || watts > MaxWatts)
        {
            output = $"No saved GPU power cap (saved value {watts}).";
            return false;
        }

        var ok = Run($"set {watts}", out var text);
        var fanStatus = "";
        if (ok) ApplyFanForWatts(watts, out fanStatus);
        output = $"Re-apply {watts} W: {(ok ? "OK" : "FAILED")}\n{text}{fanStatus}";
        Logger.Info($"GPU power: startup re-apply of {watts} W {(ok ? "succeeded" : "failed")}: {text}");
        return ok;
    }
}
