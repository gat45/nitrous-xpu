using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using Nitrous.Diagnostics;

namespace Nitrous.Managers;

/// <summary>
/// "Admin once" option: after one UAC approval, Nitrous starts through a scheduled task with the
/// highest privileges, so Windows does not show the UAC prompt again. The task runs the same exe
/// and passes only the allowed arguments (read from a small file written at launch).
/// </summary>
public static class ElevationManager
{
    private const string TaskName = "NitrousElevated";
    public const string FromTaskArgument = "--from-task";
    public const string SettingKey = "AdminOnce";

    private static readonly string[] AllowedArgs = { "--ui", "--desktop", "--updated" };

    public static bool OnceEnabled
    {
        get
        {
            try { return SettingsManager.Get(SettingKey, 0) == 1; }
            catch { return false; }
        }
        set => SettingsManager.Save(SettingKey, value ? 1 : 0);
    }

    private static string PendingArgsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nitrous", "pending-args.txt");

    public static bool TaskExists() => RunSchtasks($"/query /tn \"{TaskName}\"", false).ExitCode == 0;

    /// <summary>Creates (or re-points) the elevated task at the running executable.</summary>
    public static bool EnsureTask(string exePath)
    {
        try
        {
            if (!File.Exists(exePath)) return false;
            var escaped = SecurityElement.Escape(exePath);
            var xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Nitrous admin once</Description>
  </RegistrationInfo>
  <Principals>
    <Principal id=""Author"">
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{escaped}</Command>
      <Arguments>{FromTaskArgument}</Arguments>
    </Exec>
  </Actions>
</Task>";

            var tempFile = Path.Combine(Path.GetTempPath(), $"nitrous-elevated-{Guid.NewGuid():N}.xml");
            try
            {
                // The task XML declaration says UTF-16; schtasks rejects a mismatched file.
                File.WriteAllText(tempFile, xml, Encoding.Unicode);
                var result = RunSchtasks($"/create /tn \"{TaskName}\" /xml \"{tempFile}\" /f", false);
                if (result.ExitCode != 0)
                    Logger.Warn($"Elevation: task creation failed (exit {result.ExitCode}): {result.Output.Trim()}");
                return result.ExitCode == 0;
            }
            finally
            {
                try { File.Delete(tempFile); } catch { }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Elevation: could not create the admin task.", ex);
            return false;
        }
    }

    public static bool DeleteTask()
    {
        var result = RunSchtasks($"/delete /tn \"{TaskName}\" /f", false);
        return result.ExitCode == 0 || !TaskExists();
    }

    /// <summary>Runs the elevated task with the same arguments. False when the task did not start.</summary>
    public static bool StartThroughTask(string[] args)
    {
        try
        {
            var dir = Path.GetDirectoryName(PendingArgsPath)!;
            Directory.CreateDirectory(dir);
            File.WriteAllLines(PendingArgsPath, FilterArgs(args), Encoding.UTF8);
            var result = RunSchtasks($"/run /tn \"{TaskName}\"", false);
            if (result.ExitCode != 0)
            {
                Logger.Warn($"Elevation: task run failed (exit {result.ExitCode}): {result.Output.Trim()}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn("Elevation: could not start the admin task.", ex);
            return false;
        }
    }

    /// <summary>Arguments of the first launch, read once by the elevated instance.</summary>
    public static string[] ConsumePendingArgs()
    {
        try
        {
            if (!File.Exists(PendingArgsPath)) return Array.Empty<string>();
            var lines = File.ReadAllLines(PendingArgsPath);
            File.Delete(PendingArgsPath);
            return FilterArgs(lines);
        }
        catch (Exception ex)
        {
            Logger.Warn("Elevation: could not read the pending arguments.", ex);
            return Array.Empty<string>();
        }
    }

    /// <summary>Only the launch switches are accepted from the arguments file.</summary>
    private static string[] FilterArgs(IEnumerable<string> args)
    {
        var kept = new List<string>();
        foreach (var arg in args)
        {
            foreach (var allowed in AllowedArgs)
                if (string.Equals(arg, allowed, StringComparison.OrdinalIgnoreCase))
                {
                    kept.Add(arg);
                    break;
                }
        }
        return kept.ToArray();
    }

    /// <summary>Relaunches this exe elevated through the UAC prompt, with the same arguments.</summary>
    public static bool RelaunchElevated(string[] args)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return false;
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = string.Join(" ", Array.ConvertAll(FilterArgs(args), a => $"\"{a}\""))
            };
            Process.Start(psi);
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // The user said No to the UAC prompt.
            Logger.Info("Elevation: the user cancelled the UAC prompt.");
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warn("Elevation: could not relaunch as administrator.", ex);
            return false;
        }
    }

    private static (int ExitCode, string Output) RunSchtasks(string arguments, bool log)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo("schtasks.exe", arguments)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15_000))
            {
                try { process.Kill(); } catch { }
                return (-1, "schtasks timed out");
            }
            var output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
            return (process.ExitCode, output);
        }
        catch (Exception ex)
        {
            if (log) Logger.Warn($"Elevation: could not run schtasks {arguments}.", ex);
            return (-1, ex.Message);
        }
    }
}
