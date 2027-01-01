using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Nitrous.Managers;

/// <summary>One tile on the XPU page: short label, big value, unit, optional 0..1 bar.</summary>
public sealed record XpuMetric(string Label, string Value, string Unit, double? Fraction = null, string? ValueBrushKey = null);

/// <summary>One card on the XPU page: title, subtitle (device name), tiles and small detail lines.</summary>
public sealed record XpuDevice(
    string Title,
    string Subtitle,
    IReadOnlyList<XpuMetric> Metrics,
    IReadOnlyList<string> Details);

/// <summary>One structured read of xpu-observer, split per hardware block.</summary>
public sealed record XpuSnapshot(
    string? Error,
    XpuDevice Npu,
    XpuDevice Igpu,
    XpuDevice Dgpu,
    XpuDevice Cpu,
    XpuDevice Processes,
    XpuDevice Reference)
{
    public static XpuDevice Empty(string title) =>
        new(title, "", Array.Empty<XpuMetric>(), Array.Empty<string>());

    public IEnumerable<string> AllLines()
    {
        foreach (var device in new[] { Npu, Igpu, Dgpu, Cpu, Processes, Reference })
        {
            if (!string.IsNullOrWhiteSpace(device.Subtitle)) yield return $"{device.Title}: {device.Subtitle}";
            foreach (var metric in device.Metrics)
                yield return $"{metric.Label}: {metric.Value} {metric.Unit}".Trim();
            foreach (var detail in device.Details)
                if (!string.IsNullOrWhiteSpace(detail)) yield return detail;
        }
    }
}

/// <summary>
/// Snapshot of the NPU / CPU / iGPU / dGPU through gat45/xpu-observer (Python one-shot --once).
/// Source checkout path and Python path are configurable via a JSON file in AppData/Nitrous/xpu-observer.json.
/// Falls back to auto-discovery of common locations. Read-only.
/// Shows every value the observer returns; missing values are shown as "n/d".
/// </summary>
internal static class NpuObserver
{
    private const string Child =
        "import json, sys\n" +
        "sys.argv = ['xpu-observer', '--once']\n" +
        "from xpu_observer.main import main\n" +
        "main()\n";

    /// <summary>
    /// Returns the path to the xpu-observer config file.
    /// </summary>
    private static string ConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Nitrous", "xpu-observer.json");

    /// <summary>
    /// Configuration for the xpu-observer paths.
    /// </summary>
    private sealed class ObserverConfig
    {
        public string? ObserverSource { get; set; }
        public string? PythonPath { get; set; }
    }

    /// <summary>
    /// Reads the config file if it exists, otherwise returns null.
    /// </summary>
    private static ObserverConfig? ReadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return null;
            var json = File.ReadAllText(ConfigPath);
            return JsonSerializer.Deserialize<ObserverConfig>(json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Writes a default config file if it doesn't exist.
    /// </summary>
    public static void EnsureConfigFile()
    {
        try
        {
            if (File.Exists(ConfigPath)) return;
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            var config = new ObserverConfig
            {
                ObserverSource = "",
                PythonPath = ""
            };
            var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
            // ignore
        }
    }

    public static string ObserverSourcePath => ObserverSource;

    public static string ConfigFilePath => ConfigPath;

    private static string ObserverSource
    {
        get
        {
            // 1. Read from config file
            var config = ReadConfig();
            if (!string.IsNullOrWhiteSpace(config?.ObserverSource) && Directory.Exists(config.ObserverSource))
                return config.ObserverSource;

            // 2. Auto-discover on all fixed drives
            var candidates = new List<string>();
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    candidates.Add(Path.Combine(drive.RootDirectory.FullName, "Documents", "xpu-observer", "src"));
                }
            }
            catch
            {
                // drive list unavailable
            }
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Desktop", "artlite-fork", "npu-rtx-src", "rift", "target", "xo", "xpu-observer-main", "src"));
            foreach (var candidate in candidates)
                if (Directory.Exists(candidate)) return candidate;
            return candidates.Count > 0 ? candidates[0] : "";
        }
    }

    private static string PythonPath
    {
        get
        {
            // 1. Read from config file
            var config = ReadConfig();
            if (!string.IsNullOrWhiteSpace(config?.PythonPath) && File.Exists(config.PythonPath))
                return config.PythonPath;

            // 2. Auto-discover
            var root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var system = Path.Combine(root, "Python314", "python.exe");
            if (File.Exists(system)) return system;
            var venv = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Desktop", "PolyStrata", "terminal", ".venv", "Scripts", "python.exe");
            return File.Exists(venv) ? venv : "python";
        }
    }

    public static bool Available => Directory.Exists(ObserverSource);

    private static string Num(JsonElement value, int decimals)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out var integer)) return integer.ToString(CultureInfo.InvariantCulture);
            var number = value.GetDouble();
            return number.ToString(decimals == 0 ? "0" : "0." + new string('0', decimals), CultureInfo.InvariantCulture);
        }
        if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? "n/d";
        return "n/d";
    }

    private static bool TryNumber(JsonElement obj, string key, out double number)
    {
        number = 0;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var value)) return false;
        if (value.ValueKind != JsonValueKind.Number) return false;
        number = value.GetDouble();
        return true;
    }

    private static bool TryChild(JsonElement obj, string key, out JsonElement child)
    {
        child = default;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out child);
    }

    private static string Val(JsonElement obj, string key, int decimals = 1)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var v)) return "n/d";
        return Num(v, decimals);
    }

    private static double? Fraction(string value, double max)
    {
        if (max <= 0) return null;
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return null;
        return Math.Clamp(parsed / max, 0, 1);
    }

    private static XpuSnapshot Fail(string error) =>
        new(error,
            XpuSnapshot.Empty("NPU"),
            XpuSnapshot.Empty("Radeon 880M (iGPU)"),
            XpuSnapshot.Empty("RTX (dGPU)"),
            XpuSnapshot.Empty("CPU and RAM"),
            XpuSnapshot.Empty("Processes"),
            XpuSnapshot.Empty("Reference speeds"));

    /// <summary>Structured snapshot of all observer values. Error is set when the read failed.</summary>
    public static XpuSnapshot ReadSnapshot()
    {
        if (!Available) return Fail("xpu-observer not found. Create " + ConfigPath + " and set ObserverSource to the xpu-observer/src folder.");
        try
        {
            var psi = new ProcessStartInfo(PythonPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(Child);
            psi.Environment["PYTHONPATH"] = ObserverSource;

            using var process = Process.Start(psi);
            if (process is null) return Fail("XPU Observer: python did not start.");

            // Read both pipes at the same time and keep a 30 s limit, so a stuck helper cannot hang
            // the XPU page or fill the error pipe.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000))
            {
                try { process.Kill(true); } catch { }
                return Fail("XPU Observer failed: timeout (30 s).");
            }
            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                return Fail("XPU Observer failed: " + Short(stderr));

            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("metrics", out var metrics) || metrics.ValueKind != JsonValueKind.Object)
                return Fail("XPU Observer failed: no metrics in the JSON output.");
            TryChild(root, "raw", out var raw);

            string Metric(string key, int decimals = 1)
            {
                if (metrics.ValueKind != JsonValueKind.Object || !metrics.TryGetProperty(key, out var entry))
                    return "n/d";
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("value", out var value))
                    return "n/d";
                return Num(value, decimals);
            }

            XpuMetric Tile(string label, string key, string unit, int decimals = 1, double max = 0)
            {
                var value = Metric(key, decimals);
                return new XpuMetric(label, value, unit, max > 0 ? Fraction(value, max) : null);
            }

            XpuMetric RawTile(string label, string value, string unit, double max = 0) =>
                new(label, value, unit, max > 0 ? Fraction(value, max) : null);

            TryChild(raw, "npu", out var rnpu);
            TryChild(rnpu, "xrt", out var xrt);
            TryChild(rnpu, "adapters", out var adapters);
            TryChild(rnpu, "pdh", out var pdh);
            TryChild(raw, "gpus", out var gpus);
            TryChild(raw, "cpu", out var rcpu);

            // ---- NPU (XDNA2) ----
            var npuName = "NPU";
            var contexts = new List<string>();
            if (xrt.ValueKind == JsonValueKind.Object)
            {
                if (xrt.TryGetProperty("device", out var dev) && dev.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(dev.GetString()))
                    npuName = dev.GetString()!;
                if (xrt.TryGetProperty("contexts", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var context in list.EnumerateArray())
                    {
                        var name = context.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                            ? n.GetString()
                            : "?";
                        var submissions = context.TryGetProperty("submissions", out var s) && s.TryGetInt64(out var sub) ? sub : 0;
                        contexts.Add($"{name} ({submissions})");
                    }
                }
            }
            var npuMetrics = new List<XpuMetric>
            {
                Tile("Load", "npu.load_pct", "%", 1, 100),
                Tile("Temp", "npu.temp_c", "°C", 1),
                Tile("Power", "npu.power_w", "W", 1),
                Tile("Freq", "npu.freq_mhz", "MHz", 0),
                Tile("Dispatch/s", "npu.dispatch_s", "/s", 1),
                Tile("TPS est", "npu.tps_est", "tok/s", 1),
                Tile("Contexts", "npu.ctx_count", "", 0),
                Tile("Mem", "npu.mem_mb", "MB", 0),
                Tile("Kernels", "npu.kernels", "", 0),
                Tile("Submissions", "npu.submissions", "", 0),
                Tile("Errors", "npu.errors", "", 0),
                Tile("Fail rate", "npu.fail_rate_pct", "%", 1, 100)
            };
            var npuDetails = new List<string>();
            var npuState = Metric("npu.display", 0);
            npuDetails.Add("State: " + (npuState == "n/d" ? "unknown" : npuState));
            npuDetails.Add("Columns: " + Metric("npu.cols", 0));
            if (contexts.Count > 0) npuDetails.Add("Contexts: " + string.Join(", ", contexts));
            var npu = new XpuDevice("NPU", npuName, npuMetrics, npuDetails);

            // ---- CPU + RAM ----
            var cpuMetrics = new List<XpuMetric>
            {
                Tile("Load", "cpu.load_pct", "%", 1, 100),
                Tile("Temp", "cpu.temp_c", "°C", 1),
                Tile("Freq", "cpu.freq_mhz", "MHz", 0),
                RawTile("Cores", Val(rcpu, "count", 0), ""),
                RawTile("RAM", Metric("ram.used_gb") + " / " + Metric("ram.total_gb"), "GB",
                    double.TryParse(Metric("ram.pct"), NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? 100 : 0),
                Tile("RAM use", "ram.pct", "%", 1, 100)
            };
            var cpu = new XpuDevice("CPU and RAM", "", cpuMetrics, Array.Empty<string>());

            // ---- dGPU (RTX 5070 via nvidia-smi) ----
            // The dGPU name comes from the nvidia-smi list (raw.gpus), not from the adapter list:
            // the adapter list may start with the iGPU.
            var dgpuName = "?";
            var dgpuMetrics = new List<XpuMetric>();
            var dgpuDetails = new List<string>();
            var gpuSeen = false;
            if (gpus.ValueKind == JsonValueKind.Array)
            {
                foreach (var gpu in gpus.EnumerateArray())
                {
                    gpuSeen = true;
                    var gname = gpu.TryGetProperty("name", out var gn) && gn.ValueKind == JsonValueKind.String
                        ? gn.GetString()
                        : null;
                    if (dgpuName == "?" && !string.IsNullOrWhiteSpace(gname)) dgpuName = gname!;
                    var used = Val(gpu, "mem_used_mb", 0);
                    var total = Val(gpu, "mem_total_mb", 0);
                    dgpuMetrics.Add(RawTile("Load", Val(gpu, "load_pct"), "%", 100));
                    dgpuMetrics.Add(RawTile("Temp", Val(gpu, "temp_c"), "°C"));
                    dgpuMetrics.Add(RawTile("Power", Val(gpu, "power_w"), "W"));
                    var share = double.TryParse(used, NumberStyles.Float, CultureInfo.InvariantCulture, out var u) &&
                                double.TryParse(total, NumberStyles.Float, CultureInfo.InvariantCulture, out var t) && t > 0
                        ? u / t : (double?)null;
                    dgpuMetrics.Add(new XpuMetric("VRAM", used + " / " + total, "MB", share == null ? null : Math.Clamp(share.Value, 0, 1)));
                    if (gpu.TryGetProperty("display_active", out var da) && da.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(da.GetString()))
                        dgpuDetails.Add("Display: " + da.GetString());
                }
            }
            if (!gpuSeen)
                dgpuMetrics.Add(Tile("Load", "dgpu.load_pct", "%", 1, 100));
            var dgpu = new XpuDevice("RTX (dGPU)", dgpuName, dgpuMetrics, dgpuDetails);

            // ---- iGPU Radeon 880M (no temp / power / freq exposed by Windows) ----
            var igpuName = "Radeon 880M";
            if (adapters.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in adapters.EnumerateArray())
                {
                    var nm = a.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() : null;
                    if (string.IsNullOrWhiteSpace(nm)) continue;
                    var compute = a.TryGetProperty("compute_only", out var c) && c.ValueKind == JsonValueKind.True;
                    var soft = a.TryGetProperty("software", out var sf) && sf.ValueKind == JsonValueKind.True;
                    if (compute || soft) continue;
                    if (string.Equals(nm, dgpuName, StringComparison.OrdinalIgnoreCase)) continue;
                    igpuName = nm;
                    break;
                }
            }
            var igpuMem = TryChild(pdh, "mem", out var mem) && TryChild(mem, "igpu", out var im)
                ? Val(im, "shared_mb", 0) : Metric("igpu.mem_mb", 0);
            var igpuDed = TryChild(pdh, "mem", out var mem2) && TryChild(mem2, "igpu", out var im2)
                ? Val(im2, "dedicated_mb", 0) : Metric("igpu.dedicated_mb", 0);
            var igpuMetrics = new List<XpuMetric>
            {
                Tile("Load", "igpu.load_pct", "%", 1, 100),
                RawTile("Shared mem", igpuMem, "MB"),
                RawTile("Dedicated", igpuDed, "MB")
            };
            var igpuDetails = new List<string> { "Temp, power and frequency are not exposed." };
            var igpu = new XpuDevice("Radeon 880M (iGPU)", igpuName, igpuMetrics, igpuDetails);

            // ---- processes ----
            var activeProcs = new List<string>();
            if (TryChild(raw, "processes", out var procs) && procs.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in procs.EnumerateArray())
                {
                    var active = (TryNumber(p, "npu_ctx", out var pc0) && pc0 > 0) ||
                                 (TryNumber(p, "npu_tps", out var pt0) && pt0 > 0) ||
                                 (TryNumber(p, "gpu_mem_mb", out var gm0) && gm0 > 0);
                    if (!active) continue;
                    var pname = p.TryGetProperty("name", out var pn) && pn.ValueKind == JsonValueKind.String ? pn.GetString() : "?";
                    var pid = TryNumber(p, "pid", out var pidx) ? ((long)pidx).ToString(CultureInfo.InvariantCulture) : "?";
                    TryNumber(p, "npu_ctx", out var pc);
                    TryNumber(p, "npu_tps", out var pt);
                    TryNumber(p, "gpu_mem_mb", out var pgm);
                    activeProcs.Add($"{pname} (pid {pid}: ctx {(long)pc}, tps {pt.ToString("0.0", CultureInfo.InvariantCulture)}, gpu {(long)pgm} MB)");
                }
            }
            var processMetrics = new List<XpuMetric>
            {
                Tile("Processes", "processes.count", "", 0),
                Tile("NPU users", "processes.npu_users", "", 0)
            };
            var processDetails = new List<string>();
            if (activeProcs.Count > 0) processDetails.Add("Active NPU/GPU: " + string.Join(", ", activeProcs));
            var processes = new XpuDevice("Processes", "", processMetrics, processDetails);

            // ---- measured reference speeds (from our bench runs, not live) ----
            var referenceMetrics = new List<XpuMetric>
            {
                RawTile("NPU prefill 9B", "1 530", "tok/s"),
                RawTile("NPU gen 9B", "12", "tok/s"),
                RawTile("NPU gen 4B", "19", "tok/s"),
                RawTile("NPU emb 32x384", "9 800", "tok/s"),
                RawTile("880M prefill 9B", "400", "tok/s"),
                RawTile("880M gen 9B", "14", "tok/s"),
                RawTile("880M gen 4B", "22", "tok/s"),
                RawTile("880M emb", "3 000", "tok/s"),
                RawTile("RTX prefill 9B", "235", "tok/s"),
                RawTile("RTX gen 9B", "43", "tok/s"),
                RawTile("RTX emb", "18 400", "tok/s"),
                RawTile("CPU emb", "700", "tok/s")
            };
            var reference = new XpuDevice("Reference speeds", "Measured, not live", referenceMetrics, Array.Empty<string>());

            return new XpuSnapshot(null, npu, igpu, dgpu, cpu, processes, reference);
        }
        catch (Exception ex)
        {
            return Fail("XPU Observer error: " + ex.Message);
        }
    }

    /// <summary>Multi-line summary of all observer values, or null when the observer source is missing.</summary>
    public static string? ReadSummary()
    {
        if (!Available) return null;
        var snapshot = ReadSnapshot();
        return snapshot.Error ?? string.Join("\n", snapshot.AllLines());
    }

    private static string Short(string text)
    {
        var line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length > 140 ? line[..140] : line;
    }
}
