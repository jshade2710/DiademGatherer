using System.Text;

namespace DiademGatherer;

// Builds a single shareable file when someone hits a problem: the plugin's own
// log lines plus the settings that shape its behaviour. Dalamud's log holds
// every plugin's output interleaved, which is far too noisy to send — this pulls
// out just ours and puts it somewhere easy to attach to a bug report.
public static class DiagnosticsReport
{
    // Ours are the only lines worth sending; everything else is other plugins.
    private const string Tag = "DiademGatherer";

    // Enough history to cover several laps and a reinstance without producing a
    // file too large to attach.
    private const int MaxLines = 4000;

    public static string FileName => "diadem-report.txt";

    private static string ResolveXivLauncherDir()
    {
        try
        {
            // Plugin config lives at <XIVLauncher>/pluginConfigs/<Plugin>
            var cfgDir = Plugin.PluginInterface.GetPluginConfigDirectory();
            var root = Directory.GetParent(cfgDir)?.Parent?.FullName;
            if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
                return root;
        }
        catch { /* fall back */ }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncher");
    }

    private static string XivLauncherDir => ResolveXivLauncherDir();

    private static string DalamudLogPath => Path.Combine(XivLauncherDir, "dalamud.log");

    // Dalamud's log level is a global setting, not per-plugin, and it decides
    // whether our Debug lines reach the log at all. Serilog's LogEventLevel:
    // 0 Verbose, 1 Debug, 2 Information, 3 Warning, 4 Error, 5 Fatal.
    // Null when it can't be read.
    private static int?     _logLevelCache;
    private static DateTime _logLevelCheckedAt = DateTime.MinValue;
    private static readonly TimeSpan LogLevelCacheTtl = TimeSpan.FromSeconds(5);

    public static int? DalamudLogLevel()
    {
        var now = DateTime.UtcNow;
        if (now - _logLevelCheckedAt < LogLevelCacheTtl) return _logLevelCache;
        _logLevelCheckedAt = now;

        try
        {
            var cfg = Path.Combine(XivLauncherDir, "dalamudConfig.json");
            if (!File.Exists(cfg)) { _logLevelCache = null; return null; }
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cfg));
            _logLevelCache = doc.RootElement.TryGetProperty("LogLevel", out var v) && v.TryGetInt32(out var i)
                ? i : null;
            return _logLevelCache;
        }
        catch { _logLevelCache = null; return null; }
    }

    public static string LogLevelName(int? level) => level switch
    {
        0 => "Verbose", 1 => "Debug", 2 => "Information",
        3 => "Warning", 4 => "Error",  5 => "Fatal",
        _ => "unknown",
    };

    // True when the log is capturing at least Debug — i.e. a report will contain
    // the detail needed to diagnose an approach or gathering problem.
    public static bool DebugCaptured
    {
        get { var l = DalamudLogLevel(); return l is null or <= 1; }
    }

    // Writes the report next to the plugin's config and returns its full path.
    // Throws only on genuinely unexpected IO — callers report the message.
    public static string Write(Plugin plugin)
    {
        var sb = new StringBuilder();
        var cfg = plugin.Configuration;

        sb.AppendLine("=== DiademGatherer report ===");
        sb.AppendLine($"generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"plugin    : {typeof(Plugin).Assembly.GetName().Version}");
        sb.AppendLine($"territory : {Plugin.ClientState.TerritoryType}");

        var lvl = DalamudLogLevel();
        sb.AppendLine($"log level : {LogLevelName(lvl)}"
                    + (DebugCaptured
                        ? " (full detail)"
                        : " — Debug NOT captured, so the approach/gather detail is MISSING."
                          + " Set Dalamud's log level to Debug or Verbose, reproduce, and re-save."));
        sb.AppendLine($"job       : {Plugin.ObjectTable.LocalPlayer?.ClassJob.RowId.ToString() ?? "—"}");
        sb.AppendLine();

        sb.AppendLine("--- state ---");
        sb.AppendLine($"route     : {cfg.SelectedRouteName} ({cfg.Mode})");
        sb.AppendLine($"bot       : {plugin.RouteManager.CurrentState}"
                    + $"{(plugin.RouteManager.IsRunning ? " (running)" : "")}"
                    + $"{(plugin.RouteManager.IsPaused ? " (paused)" : "")}");
        sb.AppendLine($"playback  : {plugin.RouteManager.PlaybackInfo}");
        sb.AppendLine($"crafting  : {plugin.CraftingManager.CurrentState}");
        sb.AppendLine($"vnavmesh  : available={plugin.RouteManager.NavmeshAvailable} ready={plugin.RouteManager.NavReady}");
        sb.AppendLine($"autohook  : available={plugin.RouteManager.AutoHookAvailable}");
        sb.AppendLine($"artisan   : available={plugin.CraftingManager.ArtisanAvailable}");
        sb.AppendLine();

        sb.AppendLine("--- settings ---");
        sb.AppendLine($"node search radius : {cfg.NodeSearchRadius}");
        sb.AppendLine($"bountiful min GP   : {cfg.BountifulMinGp}");
        sb.AppendLine($"auger              : {cfg.UseAuger}");
        sb.AppendLine($"certification      : {cfg.EnableCertification}");
        sb.AppendLine($"shopping           : {cfg.EnableShopping} (spend at {cfg.ScripDumpAt})");
        sb.AppendLine($"repair             : {cfg.EnableRepair} (below {cfg.RepairThreshold}%)");
        sb.AppendLine($"auto-reinstance    : {cfg.AutoReinstance} ({cfg.ReinstanceMinutes} min)");
        sb.AppendLine($"auto-logout        : {cfg.AutoLogoutOnFinish} ({cfg.AutoLogoutDelayMinutes} min)");
        sb.AppendLine($"free bag slots     : {ItemHelper.FreeInventorySlots()}");
        sb.AppendLine($"loop route         : {cfg.LoopRoute}");
        sb.AppendLine($"score cap          : {(cfg.EnableScoreCap ? cfg.MaxAccumulatedScore.ToString("N0") : $"disabled ({cfg.MaxAccumulatedScore:N0})")}");
        sb.AppendLine($"learned spots      : {cfg.LearnedNodeSpotSets.Count} nodes");
        var fishHole = DiademData.FishingHoleByLabel(cfg.FishingHoleLabel);
        var ahPresetDesc = cfg.UseBuiltInAutoHookPreset && DiademFishingPresets.HasBuiltIn(cfg.FishingHoleLabel)
            ? "built-in temporary"
            : $"\"{cfg.AutoHookPreset}\"";
        sb.AppendLine($"fishing hole       : {cfg.FishingHoleLabel} (preset {ahPresetDesc})");
        if (fishHole.BuiltInStands is { Count: > 0 } builtIn)
        {
            sb.AppendLine($"fishing stands     : built-in ({builtIn.Count} verified spots)");
        }
        else
        {
            var recSpot = cfg.GetRecordedFishingSpot(cfg.FishingHoleLabel);
            if (recSpot != null)
            {
                var h = recSpot.Heading is { } rh
                    ? $"facing {SavedVector3.CompassLabel(rh)}{(recSpot.HeadingVerified ? " (verified)" : "")}"
                    : "auto-face";
                sb.AppendLine($"fishing main spot  : override <{recSpot}> ({h})");
            }
            else if (cfg.LearnedFishingMainSpots.TryGetValue(cfg.FishingHoleLabel, out var learnedMain))
            {
                var h = learnedMain.Heading is { } lh
                    ? $"facing {SavedVector3.CompassLabel(lh)}{(learnedMain.HeadingVerified ? " (verified)" : "")}"
                    : "auto-face";
                sb.AppendLine($"fishing main spot  : learned <{learnedMain}> ({h})");
            }
            else
            {
                sb.AppendLine("fishing main spot  : sheet default");
            }
        }
        if (plugin.RouteManager.IsFishing)
            sb.AppendLine($"fishing state      : stand {plugin.RouteManager.FishStandIndex}, rod={plugin.RouteManager.FishRodStatus}");
        var shuffleCount = fishHole.BuiltInStands is { Count: > 0 } bs
            ? Math.Max(0, bs.Count - 1)
            : cfg.GetShuffleSavedPoints(cfg.FishingHoleLabel).Count;
        sb.AppendLine($"fish reposition    : {cfg.FishReposition} ({cfg.FishRepositionMinutes} min, "
                    + $"{shuffleCount} shuffle spots)");
        sb.AppendLine();

        sb.AppendLine($"--- last {MaxLines} log lines ---");
        try
        {
            foreach (var line in TailPluginLog(MaxLines)) sb.AppendLine(line);
        }
        catch (Exception ex)
        {
            sb.AppendLine($"(couldn't read {DalamudLogPath}: {ex.Message})");
        }

        var cfgDir = Plugin.PluginInterface.GetPluginConfigDirectory();
        Directory.CreateDirectory(cfgDir);
        var path = Path.Combine(cfgDir, FileName);
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    // Dalamud keeps the log open for writing, so it must be opened shared or the
    // read fails outright. Cap the read window to the last 8 MB so huge debug
    // logs don't stall the UI thread.
    private const long MaxLogScanBytes = 8 * 1024 * 1024;

    private static Queue<string> TailPluginLog(int max)
    {
        var kept = new Queue<string>(max);
        using var fs = new FileStream(DalamudLogPath, FileMode.Open,
                                      FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > MaxLogScanBytes)
        {
            fs.Seek(-MaxLogScanBytes, SeekOrigin.End);
            using var skip = new StreamReader(fs, leaveOpen: true);
            skip.ReadLine(); // discard partial first line after seek
            while (skip.ReadLine() is { } line)
            {
                if (!line.Contains(Tag, StringComparison.Ordinal)) continue;
                if (kept.Count == max) kept.Dequeue();
                kept.Enqueue(line);
            }
            return kept;
        }

        using var sr = new StreamReader(fs);
        while (sr.ReadLine() is { } line)
        {
            if (!line.Contains(Tag, StringComparison.Ordinal)) continue;
            if (kept.Count == max) kept.Dequeue();
            kept.Enqueue(line);
        }
        return kept;
    }
}
