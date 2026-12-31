using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nitrous.Managers;

/// <summary>One local AI tool that the APPS page can start and stop.</summary>
public sealed class AppEntry
{
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public string? Bat { get; init; }
    public string? Exe { get; init; }
    public string Arguments { get; init; } = "";
    public string? WorkingDir { get; init; }
    public string? Folder { get; init; }
    public int? Port { get; init; }
    public bool MatchPort { get; init; } = true;
    public string? ProcessName { get; init; }
    public string? CmdContains { get; init; }
    public string[] RemoveEnv { get; init; } = Array.Empty<string>();

    public bool IsAvailable =>
        (Bat is not null && File.Exists(Bat)) || (Exe is not null && File.Exists(Exe));
}

/// <summary>Starts / stops PolyStrata, FLM, FLM Companion, ArtLite, Lemonade and the other local tools.</summary>
public static class AppLauncher
{
    private static List<AppEntry>? _all;

    public static IReadOnlyList<AppEntry> All => _all ??= Build();

    private static List<AppEntry> Build()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var poly = Path.Combine(desktop, "PolyStrata");
        var art = Path.Combine(desktop, "artlite");
        var flmDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "flm");
        var models = Path.Combine(desktop, "work", "bench-rentable", "models");
        var qwen4Dir = Path.Combine(desktop, "PolyStrata-gguf");
        var qwen4 = Path.Combine(qwen4Dir, "Qwen4-35B-A3B-OBLITERATED-UD-IQ4_XS-Q8PLE-00001-of-00002.gguf");
        // ArtLite runs Qwen4 from the desktop PolyStrata-gguf folder when it is there, else Qwen3.5-4B.
        var artModel = File.Exists(qwen4) ? qwen4 : Path.Combine(models, "Qwen3.5-4B-Q4_K_M.gguf");
        var artModelId = Path.GetFileName(artModel);
        var artDisplay = File.Exists(qwen4) ? "Qwen4 35B (ArtLite NPU)" : "Qwen3.5 4B (ArtLite NPU)";
        var artContext = File.Exists(qwen4) ? 32768 : 4096;
        // Qwen4: the auto expert pool grows with free RAM and can overflow the NPU heap; 64 experts fit (reduced from 128 to limit commit charge).
        var artArgs = $"-m \"{artModel}\" -c {artContext} --port 8081 --no-ui" + (File.Exists(qwen4) ? " --moe-slots 64" : "");

        var list = new List<AppEntry>
        {
            new()
            {
                Name = "PolyStrata (serveur)",
                Description = "Version installee sur le Bureau : START-HERE.bat, serveur local port 8080.",
                Bat = Path.Combine(poly, "START-HERE.bat"),
                WorkingDir = poly,
                Folder = poly,
                Port = 8080
            },
            new()
            {
                Name = "PolyStrata - Choix modele",
                Description = "Interface graphique pour choisir et installer un modele (model_ui.py).",
                Bat = Path.Combine(poly, "START-MODEL-UI.bat"),
                WorkingDir = poly,
                Folder = poly,
                CmdContains = "START-MODEL-UI.bat"
            },
            new()
            {
                Name = "OpenCode PolyStrata",
                Description = "OpenCode avec le modele local PolyStrata (demarre le modele si besoin).",
                Bat = Path.Combine(poly, "START-OPENCODE.bat"),
                WorkingDir = poly,
                Folder = poly,
                CmdContains = "START-OPENCODE.bat"
            },
            new()
            {
                Name = "Strata Desktop",
                Description = "Application Strata installee pour l'utilisateur.",
                Exe = Path.Combine(local, "Programs", "Strata", "strata-desktop.exe"),
                WorkingDir = Path.Combine(local, "Programs", "Strata"),
                Folder = Path.Combine(local, "Programs", "Strata"),
                ProcessName = "strata-desktop"
            },
            new()
            {
                Name = "ArtLite (NPU, port 8081)",
                Description = File.Exists(qwen4)
                    ? $"Serveur ArtLite/Qwen4-35B sur le NPU (PolyStrata-gguf\\{artModelId})."
                    : "Serveur ArtLite/Qwen3.5-4B sur le NPU (models\\Qwen3.5-4B-Q4_K_M.gguf).",
                Exe = Path.Combine(art, ".venv", "Scripts", "artlite-server.exe"),
                Arguments = artArgs,
                WorkingDir = art,
                Folder = art,
                Port = 8081,
                ProcessName = "artlite-server",
                RemoveEnv = new[] { "XILINX_XRT" }
            },
            new()
            {
                Name = "FLM Companion",
                Description = "Application Flm Companion installee pour l'utilisateur.",
                Exe = Path.Combine(local, "Flm Companion", "flm-companion.exe"),
                WorkingDir = Path.Combine(local, "Flm Companion"),
                Folder = Path.Combine(local, "Flm Companion"),
                ProcessName = "flm-companion"
            },
            new()
            {
                Name = "Lemonade (port 13305)",
                Description = "Serveur Lemonade local (LemonadeServer.exe --silent).",
                Exe = Path.Combine(local, "lemonade_server", "bin", "LemonadeServer.exe"),
                Arguments = "--silent",
                WorkingDir = Path.Combine(local, "lemonade_server", "bin"),
                Folder = Path.Combine(local, "lemonade_server", "bin"),
                Port = 13305,
                ProcessName = "LemonadeServer"
            },
            new()
            {
                Name = "Control Code",
                Description = "Application controlcode installee pour l'utilisateur.",
                Exe = Path.Combine(local, "controlcode", "controlcode.exe"),
                WorkingDir = Path.Combine(local, "controlcode"),
                Folder = Path.Combine(local, "controlcode"),
                ProcessName = "controlcode"
            }
        };
        list.AddRange(FlmEntries(flmDir));
        list.AddRange(AgentEntries(poly, art, flmDir, artModel, artModelId, artDisplay, artContext, artArgs));
        return list;
    }

    /// <summary>
    /// One launcher row per local backend and coding agent (OpenCode or pi). Each row opens a
    /// console in the project folder with the agent pointed at the local server. The server is
    /// started first when its port does not answer. OpenCode reads OPENCODE_CONFIG; pi reads
    /// PI_CODING_AGENT_DIR, so each row has its own small config and never changes the global one.
    /// </summary>
    private static IEnumerable<AppEntry> AgentEntries(string poly, string art, string flmDir,
        string artModel, string artModelId, string artDisplay, int artContext, string artArgs)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dir = Path.Combine(local, "Nitrous", "agents");
        try { Directory.CreateDirectory(dir); } catch { }

        var backends = new[]
        {
            new AgentBackend(
                "polystrata", "PolyStrata", 8080, Path.Combine(poly, "workspace"),
                "qwen4-35b-a3b-obliterated-ud-iq4_xs-q8ple", "Qwen4 35B (PolyStrata)", 262144, 65536,
                $"start \"\" /min /D \"{Path.Combine(poly, "terminal")}\" \"{Path.Combine(poly, "terminal", "run-qwen4-qwen4-35b-a3b-obliterated-ud-iq4_xs-q8ple.bat")}\"", "/health"),
            new AgentBackend(
                "artlite", "ArtLite", 8081, art,
                artModelId, artDisplay, artContext, File.Exists(artModel) && artModelId != "Qwen3.5-4B-Q4_K_M.gguf" ? 8192 : 4096,
                $"set \"XILINX_XRT=\" & start \"\" /min /D \"{art}\" \"{Path.Combine(art, ".venv", "Scripts", "artlite-server.exe")}\" {artArgs}", "/health"),
            new AgentBackend(
                "flm", "FLM", 52625, flmDir,
                "qwen4-lowmem:35b-a3b", "Qwen4 35B (FLM NPU)", 131072, 8192,
                $"start \"\" /min /D \"{flmDir}\" \"{Path.Combine(flmDir, "flm.exe")}\" serve qwen4-lowmem:35b-a3b --pmode performance --host 127.0.0.1 --port 52625 --q-len 10 --socket 10 --cors 1 --preemption 0 --ctx-len 131072", "/v1/models")
        };

        var entries = new List<AppEntry>();
        foreach (var b in backends)
        {
            if (!Directory.Exists(b.WorkDir)) continue;
            var baseUrl = $"http://127.0.0.1:{b.Port}/v1";
            var modelRef = $"{b.Id}/{b.ModelId}";

            // OpenCode reads opencode.json from the folder it starts in (no env override found in
            // v2.7), so each backend gets its own small workspace with that file. PolyStrata already
            // has its own OpenCode row (START-OPENCODE.bat) and project config; skip it here.
            var openCodeDir = Path.Combine(dir, $"workspace-{b.Id}");
            try { Directory.CreateDirectory(openCodeDir); } catch { }
            WriteIfChanged(Path.Combine(openCodeDir, "opencode.json"),
                "{\n" +
                "  \"$schema\": \"https://opencode.ai/config.json\",\n" +
                $"  \"model\": \"{Esc(modelRef)}\",\n" +
                $"  \"small_model\": \"{Esc(modelRef)}\",\n" +
                "  \"autoupdate\": false,\n" +
                "  \"share\": \"disabled\",\n" +
                "  \"providers\": {\n" +
                $"    \"{Esc(b.Id)}\": {{\n" +
                "      \"package\": \"@opencode/ai/providers/openai-compatible\",\n" +
                $"      \"name\": \"{Esc(b.Label)} local\",\n" +
                "      \"settings\": {\n" +
                $"        \"baseURL\": \"{Esc(baseUrl)}\",\n" +
                "        \"apiKey\": \"local\"\n" +
                "      },\n" +
                "      \"models\": {\n" +
                $"        \"{Esc(b.ModelId)}\": {{\n" +
                $"          \"name\": \"{Esc(b.Display)}\",\n" +
                "          \"type\": \"chat\",\n" +
                "          \"capabilities\": {\n" +
                "            \"tools\": true,\n" +
                "            \"input\": [\"text\"],\n" +
                "            \"output\": [\"text\"]\n" +
                "          },\n" +
                $"          \"limit\": {{ \"context\": {b.Context}, \"output\": {b.MaxOut} }}\n" +
                "        }\n" +
                "      }\n" +
                "    }\n" +
                "  }\n" +
                "}\n");

            // pi: one agent directory per backend, selected by PI_CODING_AGENT_DIR.
            var piDir = Path.Combine(dir, $"pi-{b.Id}");
            try { Directory.CreateDirectory(piDir); } catch { }
            WriteIfChanged(Path.Combine(piDir, "models.json"),
                "{\n" +
                "  \"$schema\": \"https://pi.dev/schemas/models.schema.json\",\n" +
                "  \"providers\": {\n" +
                $"    \"{Esc(b.Id)}\": {{\n" +
                $"      \"name\": \"{Esc(b.Label)} local\",\n" +
                $"      \"baseUrl\": \"{Esc(baseUrl)}\",\n" +
                "      \"api\": \"openai-completions\",\n" +
                "      \"apiKey\": \"local\",\n" +
                "      \"compat\": { \"supportsDeveloperRole\": false, \"supportsReasoningEffort\": false },\n" +
                "      \"models\": [\n" +
                "        {\n" +
                $"          \"id\": \"{Esc(b.ModelId)}\",\n" +
                $"          \"name\": \"{Esc(b.Display)}\",\n" +
                "          \"reasoning\": false,\n" +
                "          \"input\": [\"text\"],\n" +
                $"          \"contextWindow\": {b.Context},\n" +
                $"          \"maxTokens\": {b.MaxOut}\n" +
                "        }\n" +
                "      ]\n" +
                "    }\n" +
                "  }\n" +
                "}\n");
            WriteIfChanged(Path.Combine(piDir, "settings.json"),
                "{\n" +
                "  \"$schema\": \"https://pi.dev/schemas/settings.schema.json\",\n" +
                $"  \"defaultModel\": \"{Esc(b.ModelId)}\",\n" +
                $"  \"defaultProvider\": \"{Esc(b.Id)}\"\n" +
                "}\n");

            if (!string.Equals(b.Id, "polystrata", StringComparison.Ordinal))
            {
                entries.Add(AgentEntry(
                    dir, b, "opencode", $"OpenCode {b.Label}",
                    $"OpenCode avec le modele local {b.Display} (port {b.Port}).",
                    "", "opencode", openCodeDir));
            }
            entries.Add(AgentEntry(
                dir, b, "pi", $"pi {b.Label}",
                $"pi avec le modele local {b.Display} (port {b.Port}).",
                $"set \"PI_CODING_AGENT_DIR={piDir}\"", "pi", b.WorkDir));
        }

        return entries;
    }

    private sealed record AgentBackend(
        string Id, string Label, int Port, string WorkDir,
        string ModelId, string Display, int Context, int MaxOut, string StartCommand, string HealthPath);

    private static AppEntry AgentEntry(
        string dir, AgentBackend backend, string agent, string name, string description,
        string envLine, string exeName, string startDir)
    {
        var script = Path.Combine(dir, $"{agent}-{backend.Id}.cmd");
        // -f makes HTTP 503 (model still loading) a failure, so the loop waits for the real ready state.
        var health = $"curl -sf -m 2 http://127.0.0.1:{backend.Port}{backend.HealthPath} >nul 2>nul";
        WriteIfChanged(script,
            "@echo off\r\n" +
            "setlocal\r\n" +
            $"title {agent} - {backend.Label}\r\n" +
            $"{health}\r\n" +
            "if not errorlevel 1 goto ready\r\n" +
            $"echo {backend.Label} n'est pas demarre. Demarrage du serveur...\r\n" +
            $"{backend.StartCommand}\r\n" +
            "set \"tries=0\"\r\n" +
            ":wait\r\n" +
            $"{health}\r\n" +
            "if not errorlevel 1 goto ready\r\n" +
            "set /a tries+=1\r\n" +
            "if %tries% GEQ 90 goto ready\r\n" +
            "ping -n 2 127.0.0.1 >nul\r\n" +
            "goto wait\r\n" +
            ":ready\r\n" +
            (envLine.Length > 0 ? $"{envLine}\r\n" : "") +
            $"cd /d \"{startDir}\"\r\n" +
            $"where {exeName} >nul 2>nul\r\n" +
            "if errorlevel 1 (\r\n" +
            $"  echo {exeName} n'est pas installe.\r\n" +
            "  pause\r\n" +
            "  exit /b 1\r\n" +
            ")\r\n" +
            $"{exeName} %*\r\n");

        return new AppEntry
        {
            Name = name,
            Description = description,
            Bat = script,
            WorkingDir = startDir,
            Folder = startDir,
            CmdContains = Path.GetFileName(script)
        };
    }

    private static string Esc(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static void WriteIfChanged(string path, string text)
    {
        try
        {
            if (File.Exists(path) && File.ReadAllText(path) == text) return;
            File.WriteAllText(path, text);
        }
        catch
        {
            // a read-only profile must not stop the page from building
        }
    }

    /// <summary>
    /// One launcher row per installed FLM model (from `flm list --json --filter installed`),
    /// with the FLM Companion server defaults: pmode performance, host 127.0.0.1, port 52625,
    /// socket 10, q-len 10, cors 1, preemption 0, context = the model default.
    /// The RAM check follows FLM Companion: 2 GB kept for Windows, warning above 70 % and
    /// critical above 90 % of what is left. When the list cannot be read, one default row.
    /// </summary>
    private static IEnumerable<AppEntry> FlmEntries(string flmDir)
    {
        var exe = Path.Combine(flmDir, "flm.exe");
        var entries = new List<AppEntry>();
        var totalGb = TotalRamGb();
        var usableGb = totalGb > 2 ? totalGb - 2.0 : 0;

        try
        {
            if (File.Exists(exe))
            {
                var psi = new ProcessStartInfo(exe, "list --json --filter installed")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = flmDir
                };
                using var p = Process.Start(psi);
                if (p is not null)
                {
                    // Drain both pipes while waiting: a synchronous ReadToEnd makes the timeout useless
                    // and an unread stderr pipe blocks flm once it is full.
                    var stdout = p.StandardOutput.ReadToEndAsync();
                    _ = p.StandardError.ReadToEndAsync();
                    var text = "";
                    if (p.WaitForExit(8000) && stdout.Wait(1000))
                        text = stdout.Result;
                    else
                        try { p.Kill(true); } catch { }
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        using var doc = JsonDocument.Parse(text);
                        if (doc.RootElement.TryGetProperty("models", out var models) &&
                            models.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var m in models.EnumerateArray())
                            {
                                var name = m.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                                    ? n.GetString()
                                    : null;
                                if (string.IsNullOrWhiteSpace(name)) continue;
                                var param = m.TryGetProperty("details", out var det) &&
                                            det.TryGetProperty("parameter_size", out var ps) &&
                                            ps.ValueKind == JsonValueKind.String ? ps.GetString() : "";
                                var ctx = m.TryGetProperty("default_context_length", out var cl) && cl.TryGetInt64(out var c)
                                    ? c : 0;
                                var footprint = m.TryGetProperty("footprint", out var fp) && fp.ValueKind == JsonValueKind.Number
                                    ? fp.GetDouble() : 0;
                                var kind = "chat";
                                if (m.TryGetProperty("label", out var lab) && lab.ValueKind == JsonValueKind.Array)
                                {
                                    var labels = new List<string>();
                                    foreach (var l in lab.EnumerateArray())
                                        if (l.ValueKind == JsonValueKind.String) labels.Add(l.GetString() ?? "");
                                    if (labels.Contains("embeddings")) kind = "embeddings";
                                    else if (labels.Contains("transcription") || labels.Contains("audio")) kind = "audio";
                                }
                                // ASR models are loaded with `serve <chat> --asr <model>`; `serve <asr>` alone is invalid
                                // (FLM then starts downloading Llama-3.2-1B). Do not offer a row for them.
                                var isAsr = m.TryGetProperty("asr", out var asrEl) && asrEl.ValueKind == JsonValueKind.True;
                                if (isAsr || kind == "audio") continue;

                                var warn = "";
                                if (footprint > 0 && usableGb > 0)
                                {
                                    var pct = footprint / usableGb * 100.0;
                                    warn = pct > 90 ? " | CRITIQUE (RAM)" : pct > 70 ? " | attention (RAM)" : "";
                                }
                                var desc = $"NPU, {kind}" +
                                           (string.IsNullOrEmpty(param) ? "" : $", {param}") +
                                           (ctx > 0 ? $", ctx {ctx}" : "") +
                                           (footprint > 0 ? $", empreinte {footprint.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} Go" : "") +
                                           ", port 52625" + warn;
                                var args = $"serve {name} --pmode performance --host 127.0.0.1 --port 52625 " +
                                           $"--q-len 10 --socket 10 --cors 1 --preemption 0" +
                                           (ctx > 0 ? $" --ctx-len {ctx}" : "");
                                entries.Add(new AppEntry
                                {
                                    Name = "FLM : " + name,
                                    Description = desc,
                                    Exe = exe,
                                    Arguments = args,
                                    WorkingDir = flmDir,
                                    Folder = flmDir,
                                    Port = 52625,
                                    MatchPort = false,
                                    CmdContains = $"serve {name}"
                                });
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // fall through to the default row
        }

        if (entries.Count == 0)
        {
            entries.Add(new AppEntry
            {
                Name = "FLM (NPU, port 52625)",
                Description = "Serveur FLM : flm serve qwen4-lowmem:35b-a3b.",
                Exe = exe,
                Arguments = "serve qwen4-lowmem:35b-a3b --pmode performance --host 127.0.0.1 --port 52625",
                WorkingDir = flmDir,
                Folder = flmDir,
                Port = 52625,
                MatchPort = false,
                CmdContains = "serve qwen4-lowmem:35b-a3b"
            });
        }
        return entries;
    }

    private static double TotalRamGb()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem");
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["TotalPhysicalMemory"] is not null)
                    return Convert.ToDouble(obj["TotalPhysicalMemory"]) / (1024.0 * 1024.0 * 1024.0);
            }
        }
        catch
        {
            // unknown
        }
        return 0;
    }

    public static bool IsListening(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners().Any(ep => ep.Port == port);
        }
        catch
        {
            return false;
        }
    }

    private static List<int> PortPids(int port)
    {
        var pids = new List<int>();
        try
        {
            var psi = new ProcessStartInfo("netstat", "-ano")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return pids;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(4000);
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("TCP", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = Regex.Split(line, @"\s+");
                if (parts.Length < 5) continue;
                if (!parts[1].EndsWith(":" + port, StringComparison.Ordinal)) continue;
                // The state column is translated by Windows; a listener has a foreign port of 0.
                if (!parts[2].EndsWith(":0", StringComparison.Ordinal)) continue;
                if (int.TryParse(parts[4], out var pid) && pid > 0) pids.Add(pid);
            }
        }
        catch
        {
            // netstat unavailable: no pid by port
        }
        return pids;
    }

    public static List<int> FindPids(AppEntry entry)
    {
        var pids = new HashSet<int>();
        if (!entry.IsAvailable) return pids.ToList();

        if (!string.IsNullOrEmpty(entry.ProcessName))
        {
            var name = entry.ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? entry.ProcessName[..^4]
                : entry.ProcessName;
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    pids.Add(p.Id);
                    p.Dispose();
                }
            }
            catch
            {
                // ignore enumeration failure
            }
        }

        if (!string.IsNullOrEmpty(entry.CmdContains))
        {
            try
            {
                // WQL LIKE wildcards are escaped with brackets ('[' first); backslash and quote are
                // string-literal escapes.
                var like = entry.CmdContains.Replace("\\", "\\\\").Replace("'", "\\'")
                    .Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
                using var searcher = new ManagementObjectSearcher(
                    $"SELECT ProcessId, CommandLine FROM Win32_Process WHERE CommandLine LIKE '%{like}%'");
                foreach (ManagementObject obj in searcher.Get())
                {
                    try
                    {
                        if (obj["ProcessId"] is not null &&
                            ContainsToken(obj["CommandLine"] as string, entry.CmdContains))
                            pids.Add(Convert.ToInt32(obj["ProcessId"]));
                    }
                    catch
                    {
                        // skip
                    }
                }
            }
            catch
            {
                // WMI unavailable
            }
        }

        if (entry.MatchPort && entry.Port is int port)
        {
            // Another program may hold the port: only take a listener that belongs to this tool.
            foreach (var pid in PortPids(port))
                if (BelongsTo(pid, entry)) pids.Add(pid);
        }

        pids.Remove(Environment.ProcessId);
        return pids.Where(p => p > 4).ToList();
    }

    /// <summary>True when <paramref name="token"/> is not merely the start of a longer model name.</summary>
    private static bool ContainsToken(string? commandLine, string token)
    {
        if (commandLine is null) return false;
        return Regex.IsMatch(commandLine, Regex.Escape(token) + @"(?![\w.\-:])", RegexOptions.IgnoreCase);
    }

    /// <summary>True when the process runs from the tool's folder or names it on its command line.</summary>
    private static bool BelongsTo(int pid, AppEntry entry)
    {
        if (string.IsNullOrEmpty(entry.Folder)) return false;
        var folder = entry.Folder.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT ExecutablePath, CommandLine FROM Win32_Process WHERE ProcessId = {pid}");
            foreach (ManagementObject obj in searcher.Get())
            {
                if ((obj["ExecutablePath"] as string)?.StartsWith(folder, StringComparison.OrdinalIgnoreCase) == true) return true;
                if ((obj["CommandLine"] as string)?.Contains(folder, StringComparison.OrdinalIgnoreCase) == true) return true;
            }
        }
        catch
        {
            // ownership unknown: leave the process alone
        }
        return false;
    }

    public static string Status(AppEntry entry)
    {
        if (!entry.IsAvailable) return "introuvable";
        if (entry.MatchPort && entry.Port is int port && IsListening(port)) return $"en ligne (port {port})";
        if (FindPids(entry).Count == 0) return "arrete";
        if (entry.Port is int ownPort && IsListening(ownPort)) return $"en ligne (port {ownPort})";
        return "en cours";
    }

    public static string Launch(AppEntry entry)
    {
        if (!entry.IsAvailable)
            return "introuvable : " + (entry.Bat ?? entry.Exe ?? entry.Name);
        try
        {
            if (entry.Bat is not null)
            {
                var psiBat = new ProcessStartInfo("cmd.exe", $"/c start \"\" \"{entry.Bat}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = entry.WorkingDir ?? Path.GetDirectoryName(entry.Bat) ?? ""
                };
                Process.Start(psiBat);
                return "lance : " + entry.Name;
            }
            if (entry.Exe is null) return "aucune commande pour " + entry.Name;
            var psi = new ProcessStartInfo(entry.Exe)
            {
                Arguments = entry.Arguments,
                WorkingDirectory = entry.WorkingDir ?? Path.GetDirectoryName(entry.Exe) ?? "",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            foreach (var key in entry.RemoveEnv) psi.Environment.Remove(key);
            Process.Start(psi);
            return "lance : " + entry.Name;
        }
        catch (Exception ex)
        {
            return "erreur : " + ex.Message;
        }
    }

    public static string Stop(AppEntry entry)
    {
        var pids = FindPids(entry);
        if (pids.Count == 0) return "aucun processus a arreter";
        var killed = 0;
        foreach (var pid in pids)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill(true);
                killed++;
            }
            catch
            {
                // already gone or protected
            }
        }
        return $"arrete ({killed} processus)";
    }

    public static string? OpenFolder(AppEntry entry)
    {
        var dir = entry.Folder ?? (entry.Exe is not null ? Path.GetDirectoryName(entry.Exe) : null)
                  ?? (entry.Bat is not null ? Path.GetDirectoryName(entry.Bat) : null);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return "dossier introuvable";
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            return "dossier ouvert : " + dir;
        }
        catch (Exception ex)
        {
            return "erreur : " + ex.Message;
        }
    }
}
