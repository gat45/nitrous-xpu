using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace Nitrous.Managers;

/// <summary>
/// AMD XDNA2 NPU power mode through xrt-smi (AMD's XRT tool, C:\Windows\System32\AMD).
/// The commands and mode names come from the AN16S-61 experiments:
///   xrt-smi examine -r platform      -> "Power Mode : Turbo"
///   xrt-smi configure --pmode turbo  -> default | powersaver | balanced | performance | turbo
/// </summary>
internal static class NpuControl
{
    private static readonly string Exe = FindExe();

    public static bool Available => Exe.Length > 0;

    private static string FindExe()
    {
        var xrt = Path.Combine(Environment.SystemDirectory, "AMD", "xrt-smi.exe");
        if (File.Exists(xrt)) return xrt;
        var folder = Path.Combine(Environment.SystemDirectory, "AMD");
        return Directory.Exists(folder) ? "" : "";
    }

    private static (int Code, string Output) Run(params string[] arguments)
    {
        if (Exe.Length == 0) return (127, "xrt-smi not found");
        try
        {
            var psi = new ProcessStartInfo(Exe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in arguments) psi.ArgumentList.Add(argument);

            using var process = Process.Start(psi);
            if (process is null) return (1, "xrt-smi did not start");
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit(15000);
            return (process.HasExited ? process.ExitCode : -1, output);
        }
        catch (Exception ex)
        {
            return (1, ex.Message);
        }
    }

    /// <summary>Current power mode as reported by xrt-smi ("Turbo", "Performance", ...), or null.</summary>
    public static string? ReadMode()
    {
        var (code, output) = Run("examine", "-r", "platform");
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return null;
        var match = Regex.Match(output, @"Power\s*Mode\s*[:\=]\s*([A-Za-z]+)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>Writes the power mode: default, powersaver, balanced, performance or turbo.</summary>
    public static bool SetMode(string mode, out string message)
    {
        mode = mode.Trim().ToLowerInvariant();
        if (mode is not ("default" or "powersaver" or "balanced" or "performance" or "turbo"))
        {
            message = "Unknown NPU mode (use default, powersaver, balanced, performance or turbo).";
            return false;
        }

        var (code, output) = Run("configure", "--pmode", mode);
        message = code == 0 ? $"NPU power mode set to {mode}." : $"xrt-smi failed: {FirstLine(output)}";
        return code == 0;
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length > 120 ? line[..120] : line;
    }
}
