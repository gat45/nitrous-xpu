using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nitrous.Enums;

namespace Nitrous.Managers;

/// <summary>One arm of the bench: a power profile plus a fan setting. CPU limits follow the profile's saved tuning.</summary>
public sealed record BenchArm(PowerProfile Profile, FanProfile Fan)
{
    public string PowerMode => Profile.ToString();
    public string FanName => Fan.ToString();
    public string Key => $"{PowerMode}/{FanName}";
}

/// <summary>One telemetry read taken while a workload arm is running.</summary>
public sealed record BenchTelemetrySample(int CpuTempC, int CpuFanRpm, int GpuTempC, int GpuFanRpm);

/// <summary>One measured run of one arm.</summary>
public sealed record BenchResult(
    int Repeat,
    int Order,
    string Arm,
    string PowerMode,
    string Fan,
    bool Applied,
    double SingleMops,
    double MultiMops,
    double MemoryGBps,
    double CpuTempAvgC,
    int CpuTempMaxC,
    double CpuFanAvgRpm,
    double GpuTempAvgC,
    int Samples)
{
    public double Score => MultiMops;
}

/// <summary>Complete bench output: the settings used and every raw run.</summary>
public sealed record BenchReport(
    DateTime StartedUtc,
    DateTime FinishedUtc,
    string NitrousVersion,
    int Repeats,
    double MeasureSeconds,
    int SettleSeconds,
    int LogicalCores,
    IReadOnlyList<BenchResult> Results);

/// <summary>
/// Bench mode: runs each arm (power mode x fan) in front of the same fixed CPU workload.
/// Order is forward on even repeats and reversed on odd repeats, so both orders appear.
/// It measures CPU throughput and the temperatures/fan speeds read through Acer WMI.
/// It does not measure model tokens/s: run the model separately for that.
/// </summary>
internal static class BenchRunner
{
    private static readonly double[] BufferA = new double[4 * 1024 * 1024];
    private static readonly double[] BufferB = new double[4 * 1024 * 1024];
    private static double _sink;

    /// <summary>Arms offered by the page: every power mode this source allows, fan Auto; with Max too when asked.</summary>
    public static IReadOnlyList<BenchArm> BuildArms(bool isOnline, bool includeFanMax)
    {
        var arms = new List<BenchArm>();
        foreach (var profile in AcerWmiManager.AllowedProfileChoices(isOnline))
        {
            var auto = new BenchArm(profile, FanProfile.Auto);
            arms.Add(auto);
            if (includeFanMax && !AcerWmiManager.FansLockedForMode(profile))
            {
                var max = new BenchArm(profile, FanProfile.Max);
                if (!arms.Contains(max)) arms.Add(max);
            }
        }
        return arms;
    }

    public static async Task<BenchReport> RunAsync(
        IReadOnlyList<BenchArm> arms,
        int repeats,
        TimeSpan measure,
        int settleSeconds,
        Func<BenchArm, Task<bool>> applyArm,
        Action<string, double?> progress,
        string version,
        CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var results = new List<BenchResult>();
        var totalRuns = Math.Max(1, arms.Count * repeats);
        var run = 0;

        for (var repeat = 0; repeat < repeats; repeat++)
        {
            ct.ThrowIfCancellationRequested();
            var order = repeat % 2 == 0 ? arms.ToList() : arms.Reverse().ToList();

            for (var index = 0; index < order.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var arm = order[index];
                progress($"Run {repeat + 1}/{repeats}: {arm.PowerMode} · {arm.FanName} — applying", (double)run / totalRuns);

                var applied = await applyArm(arm).ConfigureAwait(true);
                if (!applied)
                {
                    results.Add(new BenchResult(repeat + 1, index + 1, arm.Key, arm.PowerMode, arm.FanName, false,
                        0, 0, 0, 0, 0, 0, 0, 0));
                    run++;
                    continue;
                }

                // Settle: let the fan ramp and the temperature reach a plateau before measuring.
                for (var s = 0; s < settleSeconds; s++)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(1000, ct).ConfigureAwait(true);
                }

                progress($"Run {repeat + 1}/{repeats}: {arm.PowerMode} · {arm.FanName} — measuring {measure.TotalSeconds:0} s",
                    ((double)run + 0.5) / totalRuns);

                var samples = new List<BenchTelemetrySample>();
                var sampler = Task.Run(async () =>
                {
                    while (!ct.IsCancellationRequested)
                    {
                        try
                        {
                            var t = AcerWmiManager.GetSystemTelemetry();
                            lock (samples)
                                samples.Add(new BenchTelemetrySample(t.CpuTemp, t.CpuRpm, t.GpuTemp, t.GpuRpm));
                        }
                        catch
                        {
                            // A failed sensor read is skipped, not fatal for the arm.
                        }
                        try { await Task.Delay(500, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                    }
                }, ct);

                var (single, multi, mem) = await Task.Run(() => Measure(measure, ct), ct).ConfigureAwait(true);
                ct.ThrowIfCancellationRequested();
                await sampler.ConfigureAwait(true);

                int count;
                double cpuTempAvg, cpuFanAvg, gpuTempAvg;
                var cpuTempMax = 0;
                lock (samples)
                {
                    count = samples.Count;
                    var cpuTemps = samples.Where(s => s.CpuTempC > 0).ToList();
                    cpuTempAvg = cpuTemps.Count > 0 ? cpuTemps.Average(s => s.CpuTempC) : 0;
                    cpuTempMax = cpuTemps.Count > 0 ? cpuTemps.Max(s => s.CpuTempC) : 0;
                    var rpm = samples.Where(s => s.CpuFanRpm > 0).ToList();
                    cpuFanAvg = rpm.Count > 0 ? rpm.Average(s => s.CpuFanRpm) : 0;
                    var gpuTemps = samples.Where(s => s.GpuTempC > 0).ToList();
                    gpuTempAvg = gpuTemps.Count > 0 ? gpuTemps.Average(s => s.GpuTempC) : 0;
                }

                results.Add(new BenchResult(repeat + 1, index + 1, arm.Key, arm.PowerMode, arm.FanName, true,
                    single, multi, mem, cpuTempAvg, cpuTempMax, cpuFanAvg, gpuTempAvg, count));
                run++;
            }
        }

        return new BenchReport(started, DateTime.UtcNow, version, repeats, measure.TotalSeconds, settleSeconds,
            Environment.ProcessorCount, results);
    }

    /// <summary>
    /// Fixed workload: one-third single-thread FMA loop, one-third all-core FMA loop, one-third memory copy.
    /// Every arm runs the same code, so the numbers compare arms and are not absolute benchmarks.
    /// </summary>
    internal static (double SingleMops, double MultiMops, double MemoryGBps) Measure(TimeSpan total, CancellationToken ct)
    {
        var slice = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(500).Ticks, total.Ticks / 3));

        // Single thread: float multiply-add loop.
        var sw = Stopwatch.StartNew();
        long iterations = 0;
        const long Block = 200_000;
        while (sw.Elapsed < slice)
        {
            ct.ThrowIfCancellationRequested();
            iterations += Burn(Block);
        }
        var singleMops = iterations * 4.0 / sw.Elapsed.TotalSeconds / 1_000_000.0;

        // All cores: the same loop on every logical core at the same time.
        var threads = Environment.ProcessorCount;
        long multiIterations = 0;
        sw.Restart();
        var workers = new Task[threads];
        for (var i = 0; i < threads; i++)
        {
            workers[i] = Task.Run(() =>
            {
                long local = 0;
                while (sw.Elapsed < slice)
                {
                    if (ct.IsCancellationRequested) break;
                    local += Burn(Block);
                }
                Interlocked.Add(ref multiIterations, local);
            }, ct);
        }
        Task.WaitAll(workers);
        var multiMops = multiIterations * 4.0 / sw.Elapsed.TotalSeconds / 1_000_000.0;

        // One thread, cache-exceeding copy: the memory bandwidth that CPU inference leans on.
        sw.Restart();
        long copies = 0;
        while (sw.Elapsed < slice)
        {
            ct.ThrowIfCancellationRequested();
            Array.Copy(BufferA, BufferB, BufferA.Length);
            copies++;
        }
        var bytes = (double)copies * BufferA.Length * sizeof(double);
        var memGBps = bytes / sw.Elapsed.TotalSeconds / 1_000_000_000.0;

        return (singleMops, multiMops, memGBps);
    }

    private static long Burn(long iterations)
    {
        var a = 1.0000001;
        var b = 0.9999999;
        for (long i = 0; i < iterations; i++)
        {
            a = a * b + 1e-7;
            b = b * 0.99999999 + 1e-9;
        }
        Interlocked.Exchange(ref _sink, a + b);
        return iterations;
    }

    /// <summary>Writes the raw report as JSON and as one CSV row per run. Returns the two paths.</summary>
    public static (string JsonPath, string CsvPath) Export(BenchReport report, string folder)
    {
        Directory.CreateDirectory(folder);
        var stamp = report.StartedUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var jsonPath = Path.Combine(folder, $"bench-{stamp}.json");
        var csvPath = Path.Combine(folder, $"bench-{stamp}.csv");

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        File.WriteAllText(jsonPath, json, new UTF8Encoding(false));

        var csv = new StringBuilder();
        csv.AppendLine("repeat,order,arm,powerMode,fan,applied,singleMops,multiMops,memoryGBps,cpuTempAvgC,cpuTempMaxC,cpuFanAvgRpm,gpuTempAvgC,samples");
        foreach (var r in report.Results)
        {
            csv.AppendLine(string.Join(",",
                r.Repeat.ToString(CultureInfo.InvariantCulture),
                r.Order.ToString(CultureInfo.InvariantCulture),
                r.Arm,
                r.PowerMode,
                r.Fan,
                r.Applied ? "yes" : "no",
                r.SingleMops.ToString("0.000", CultureInfo.InvariantCulture),
                r.MultiMops.ToString("0.000", CultureInfo.InvariantCulture),
                r.MemoryGBps.ToString("0.000", CultureInfo.InvariantCulture),
                r.CpuTempAvgC.ToString("0.0", CultureInfo.InvariantCulture),
                r.CpuTempMaxC.ToString(CultureInfo.InvariantCulture),
                r.CpuFanAvgRpm.ToString("0", CultureInfo.InvariantCulture),
                r.GpuTempAvgC.ToString("0.0", CultureInfo.InvariantCulture),
                r.Samples.ToString(CultureInfo.InvariantCulture)));
        }
        File.WriteAllText(csvPath, csv.ToString(), new UTF8Encoding(false));
        return (jsonPath, csvPath);
    }
}
