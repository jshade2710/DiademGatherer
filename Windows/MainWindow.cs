using Dalamud.Interface.Windowing;
using Dalamud.Bindings.ImGui;
using System.Numerics;

namespace DiademGatherer.Windows;

public sealed class MainWindow : Window
{
    private readonly Plugin _plugin;

    // Text colours
    private static readonly Vector4 Green  = new(0.35f, 0.90f, 0.45f, 1f);
    private static readonly Vector4 Red    = new(0.95f, 0.40f, 0.35f, 1f);
    private static readonly Vector4 Amber  = new(0.98f, 0.80f, 0.30f, 1f);
    private static readonly Vector4 Gray   = new(0.60f, 0.62f, 0.66f, 1f);
    private static readonly Vector4 Accent = new(0.98f, 0.78f, 0.35f, 1f); // section headers

    // Button fills
    private static readonly Vector4 GoBtn     = new(0.14f, 0.52f, 0.24f, 1f);
    private static readonly Vector4 StopBtn   = new(0.58f, 0.16f, 0.16f, 1f);
    private static readonly Vector4 WarnBtn   = new(0.55f, 0.42f, 0.10f, 1f);
    private static readonly Vector4 ActionBtn = new(0.12f, 0.42f, 0.52f, 1f);

    public MainWindow(Plugin plugin)
        : base("Diadem Gatherer##main")
    {
        _plugin = plugin;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(460, 380),
            MaximumSize = new Vector2(780, 1000),
        };
    }

    private Configuration Cfg => _plugin.Configuration;
    private RouteManager  Mgr => _plugin.RouteManager;

    // ── Shared UI helpers ────────────────────────────────────────────────────

    private static Vector4 Shift(Vector4 c, float d)
        => new(Math.Clamp(c.X + d, 0, 1), Math.Clamp(c.Y + d, 0, 1), Math.Clamp(c.Z + d, 0, 1), c.W);

    private static bool AccentButton(string label, Vector4 fill, Vector2 size)
    {
        ImGui.PushStyleColor(ImGuiCol.Button,        fill);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Shift(fill, 0.10f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive,  Shift(fill, -0.06f));
        var r = ImGui.Button(label, size);
        ImGui.PopStyleColor(3);
        return r;
    }

    private static void Section(string title)
    {
        ImGui.Spacing();
        ImGui.TextColored(Accent, title);
        ImGui.Separator();
        ImGui.Spacing();
    }

    // A coloured "● STATUS" badge + trailing dim text.
    private static void StatusBadge(string state, Vector4 color, string trailing)
    {
        ImGui.TextColored(color, "●");
        ImGui.SameLine();
        ImGui.TextColored(color, state);
        if (!string.IsNullOrEmpty(trailing))
        {
            ImGui.SameLine();
            ImGui.TextDisabled(trailing);
        }
    }

    // ── Window ───────────────────────────────────────────────────────────────

    public override void Draw()
    {
        if (!ImGui.BeginTabBar("##tabs")) return;
        if (ImGui.BeginTabItem("Routes##tabbot"))     { DrawBotTab();      ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Crafting##tabcraft")) { DrawCraftingTab(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Shop##tabshop"))      { DrawShopTab();     ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Settings##tabset"))   { DrawSettingsTab(); ImGui.EndTabItem(); }
        ImGui.EndTabBar();
    }

    // ═════════════════════════════ Routes tab ══════════════════════════════════

    private void DrawBotTab()
    {
        ImGui.Spacing();

        if (Mgr.IsRunning)
        {
            DrawRunningPanel();
            ImGui.Spacing();
            DrawRunControls();
            return;
        }

        // Idle: status + mode + options + start.
        var inDiadem = Plugin.ClientState.TerritoryType == DiademData.DiademTerritoryId;
        StatusBadge("READY", Gray, inDiadem ? "in the Diadem" : "not in the Diadem");
        ImGui.Spacing();
        DrawModeSelector();

        if (Cfg.Mode == GatheringMode.Fishing)
        {
            Section("Fishing");
            DrawFishingPanel();
        }

        Section("Options");
        if (ImGui.BeginTable("##qopts", 2, ImGuiTableFlags.SizingStretchSame))
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            Toggle("Certify loot", () => Cfg.EnableCertification, v => Cfg.EnableCertification = v,
                "During each reinstance: Auto-submit + Request Inspection at Flotpassant "
                + "before shopping / re-entering.");
            ImGui.TableSetColumnIndex(1);
            Toggle("Auto-reinstance", () => Cfg.AutoReinstance, v => Cfg.AutoReinstance = v,
                "Leave and re-enter the Diadem via Aurvael when the instance timer hits the limit.");

            if (Cfg.Mode != GatheringMode.Fishing)
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                Toggle("Loop route", () => Cfg.LoopRoute, v => Cfg.LoopRoute = v,
                    "Repeat the cycle indefinitely.");
                ImGui.TableSetColumnIndex(1);
                Toggle("Auger monsters", () => Cfg.UseAuger, v => Cfg.UseAuger = v,
                    "Shoot the Aetheromatic Auger at priority monsters (Icetrap first) after gathers and on the R6 detour.");
            }
            ImGui.EndTable();
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        DrawStartButton();
    }

    private void DrawModeSelector()
    {
        if (Cfg.Mode is not (GatheringMode.Mining or GatheringMode.Botany or GatheringMode.Fishing))
        { Cfg.Mode = GatheringMode.Mining; Cfg.Save(); }

        bool changed = false;
        changed |= ModeRadio("Mining##m", GatheringMode.Mining);
        ImGui.SameLine();
        changed |= ModeRadio("Botany##b", GatheringMode.Botany);
        ImGui.SameLine();
        changed |= ModeRadio("Fishing##f", GatheringMode.Fishing);
        if (changed)
        {
            // Fishing has no routes to select between — one hole is the run.
            if (Cfg.Mode != GatheringMode.Fishing)
            {
                var first = DiademData.RoutesFor(Cfg.Mode).FirstOrDefault();
                if (first != null) Cfg.SelectedRouteName = first.Name;
            }
            Cfg.Save();
        }

        ImGui.SameLine();
        ImGui.TextDisabled(Cfg.Mode == GatheringMode.Fishing
            ? $"  →  {DiademData.FishingHoleByLabel(Cfg.FishingHoleLabel).SpotName}"
            : $"  →  {Mgr.SelectedRoute()?.Name ?? "—"}");
    }

    private bool ModeRadio(string label, GatheringMode mode)
    {
        if (ImGui.RadioButton(label, Cfg.Mode == mode)) { Cfg.Mode = mode; return true; }
        return false;
    }

    // Fishing config. Compact: hole picker, wariness timer, preset, and (only
    // for holes without built-in stands) a collapsed spot recorder.
    private void DrawFishingPanel()
    {
        var hole = DiademData.FishingHoleByLabel(Cfg.FishingHoleLabel);

        ImGui.SetNextItemWidth(220);
        if (ImGui.BeginCombo("Hole##fhole", hole.Label))
        {
            foreach (var h in DiademData.FishingHoles)
            {
                if (ImGui.Selectable(h.Label, h.Label == hole.Label))
                {
                    Cfg.FishingHoleLabel = h.Label;
                    Cfg.Save();
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"{h.SpotName}\n{h.TargetFish}\n" +
                                     $"{h.PointsEach} pts / {h.ScripsEach} scrips each\n" +
                                     $"{h.Tug}, bites {h.BiteWindow}\nBait: {h.Bait}\n" +
                                     $"{h.UmbralWeather}: {h.UmbralFish}");
            }
            ImGui.EndCombo();
        }
        ImGui.TextDisabled($"{hole.SpotName} · {hole.PointsEach} pts · {hole.Bait}");

        ImGui.Spacing();
        Toggle("Move when fish grow wary", () => Cfg.FishReposition, v => Cfg.FishReposition = v,
            "Fish stop biting as readily for a fisher who never moves. On a timer, rotate to the next stand point.");
        if (hole.BuiltInStands is { Count: > 0 } builtIn)
        {
            ImGui.SameLine();
            ImGui.TextDisabled($"({builtIn.Count} built-in spots)");
        }
        if (Cfg.FishReposition)
        {
            ImGui.SetNextItemWidth(220);
            int mins = Cfg.FishRepositionMinutes;
            if (ImGui.SliderInt("Move after (min)##fwary", ref mins, 10, 90)) Cfg.FishRepositionMinutes = mins;
            if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Observed at about 45 minutes in the Diadem.");
        }

        ImGui.Spacing();
        var hasBuiltIn = DiademFishingPresets.HasBuiltIn(hole.Label);
        if (hasBuiltIn)
        {
            Toggle("Use built-in AutoHook preset", () => Cfg.UseBuiltInAutoHookPreset, v => Cfg.UseBuiltInAutoHookPreset = v,
                $"Feeds the bundled {hole.Label} preset into AutoHook as a temporary preset while fishing\n"
                + $"and removes it when you stop or leave the Diadem. Requires {DiademFishingPresets.SweatfishMinGathering:N0}+ Gathering.");
        }

        if (hasBuiltIn && Cfg.UseBuiltInAutoHookPreset)
        {
            var isFisher  = (Plugin.ObjectTable.LocalPlayer?.ClassJob.RowId ?? 0) == SkillCaster.FisherJobId;
            var gathering = isFisher ? ItemHelper.CurrentGatheringStat() : -1;
            if (isFisher && gathering >= 0)
            {
                var ok = gathering >= DiademFishingPresets.SweatfishMinGathering;
                ImGui.TextColored(ok ? Green : Red,
                    ok
                        ? $"Gathering {gathering:N0} / {DiademFishingPresets.SweatfishMinGathering:N0} ✓ (temporary preset)"
                        : $"Requires {DiademFishingPresets.SweatfishMinGathering:N0}+ Gathering (currently {gathering:N0})");
            }
            else
            {
                ImGui.TextDisabled($"Requires {DiademFishingPresets.SweatfishMinGathering:N0}+ Gathering on Fisher (temporary preset)");
            }
        }
        else
        {
            ImGui.SetNextItemWidth(220);
            var preset = Cfg.AutoHookPreset;
            if (ImGui.InputText("AutoHook preset##fpreset", ref preset, 128))
                Cfg.AutoHookPreset = preset;
            if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(
                "The AutoHook preset that does the actual fishing.\n\n"
                + "AutoHook matches this EXACTLY: case-sensitive, and it does not trim.\n"
                + "If your preset's name has doubled or trailing spaces, rename it in\n"
                + "AutoHook to something plain rather than trying to reproduce them.");
        }

        // Only show manual spot/shuffle recording for holes that don't ship
        // with built-in verified stands.
        if (!hole.HasBuiltInStands)
        {
            ImGui.Spacing();
            var shuffleCount = Cfg.GetShuffleSavedPoints(hole.Label).Count;
            if (ImGui.CollapsingHeader($"Spots & Shuffle ({shuffleCount} recorded)##fspots"))
            {
                DrawManualFishingSpots(hole);
            }
        }
    }

    private void DrawManualFishingSpots(DiademData.FishingHole hole)
    {
        var recordedSpot = Cfg.GetRecordedFishingSpot(hole.Label);
        if (ImGui.Button("Record main spot##frec"))
        {
            var me = Plugin.ObjectTable.LocalPlayer;
            if (me == null)
            {
                Plugin.ChatGui.PrintError("[DiademGatherer] Can't read your position right now.");
            }
            else
            {
                var lineOut = Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.Fishing];
                Cfg.SetFishingSpot(hole.Label, me.Position, me.Rotation, verified: lineOut);
                Cfg.Save();
                Plugin.ChatGui.Print(
                    $"[DiademGatherer] Recorded {hole.SpotName} at " +
                    $"<{me.Position.X:F1}, {me.Position.Y:F1}, {me.Position.Z:F1}> " +
                    $"(facing {SavedVector3.CompassLabel(me.Rotation)}).");
            }
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(
            "Only needed if the automatic lookup fails.\n"
            + "Stand IN the hole facing the water (or while casting) and press this.");

        if (recordedSpot != null)
        {
            ImGui.SameLine();
            if (ImGui.Button("Clear##frecclr"))
            {
                Cfg.ClearFishingSpot(hole.Label);
                Cfg.Save();
            }
            var facing = recordedSpot.Heading is { } rh
                ? $" · facing {SavedVector3.CompassLabel(rh)}{(recordedSpot.HeadingVerified ? " ✓" : "")}"
                : " · auto-face";
            ImGui.TextDisabled($"override: <{recordedSpot.X:F1}, {recordedSpot.Y:F1}, {recordedSpot.Z:F1}>{facing}");
        }
        else if (Cfg.LearnedFishingMainSpots.TryGetValue(hole.Label, out var learnedMain)
                 && learnedMain.Heading is { } lh)
        {
            ImGui.TextDisabled($"main: game data (learned facing {SavedVector3.CompassLabel(lh)} ✓)");
        }
        else
        {
            ImGui.TextDisabled("main: game data (auto-faces water)");
        }

        ImGui.Spacing();
        DrawShuffleSpots(hole);
    }

    // Recorded places along the island that also fish this hole. The wariness
    // shuffle rotates through them; a short hop around the main spot proved not
    // to reset the fish, so without these the bot stays put rather than fake it.
    private void DrawShuffleSpots(DiademData.FishingHole hole)
    {
        var points = Cfg.GetShuffleSavedPoints(hole.Label);

        if (ImGui.Button("Add shuffle spot##fshadd"))
        {
            var me = Plugin.ObjectTable.LocalPlayer;
            if (me == null)
            {
                Plugin.ChatGui.PrintError("[DiademGatherer] Can't read your position right now.");
            }
            else
            {
                var lineOut = Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.Fishing];
                Cfg.AddShufflePoint(hole.Label, me.Position, me.Rotation, verified: lineOut);
                Cfg.Save();
                points = Cfg.GetShuffleSavedPoints(hole.Label);
                Plugin.ChatGui.Print(
                    $"[DiademGatherer] Shuffle spot {points.Count} for {hole.SpotName} at " +
                    $"<{me.Position.X:F1}, {me.Position.Y:F1}, {me.Position.Z:F1}> " +
                    $"(facing {SavedVector3.CompassLabel(me.Rotation)}).");
            }
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(
            "Stand somewhere further down the island where you can still cast into\n"
            + "this hole (ideally facing the water or mid-cast), and press this.\n"
            + "Existing spots without a saved heading automatically solve and learn\n"
            + "the water direction on arrival.\n"
            + "The bot rotates: main spot → spot 1 → spot 2 → … → main spot.");

        ImGui.SameLine();
        ImGui.TextDisabled(points.Count == 0
            ? "none recorded — won't move"
            : $"{points.Count} recorded");

        var me2 = Plugin.ObjectTable.LocalPlayer?.Position;
        int? remove = null;
        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (ImGui.SmallButton($"x##fshdel{i}")) remove = i;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Remove this spot");
            ImGui.SameLine();
            var facing = p.Heading is { } ph
                ? $" · {SavedVector3.CompassLabel(ph)}{(p.HeadingVerified ? " ✓" : "")}"
                : " · auto-face";
            var dist = me2 is { } m
                ? $" · {System.Numerics.Vector3.Distance(m, p.ToVector3()):F0}y from you"
                : "";
            ImGui.TextDisabled($"spot {i + 1}: <{p.X:F1}, {p.Y:F1}, {p.Z:F1}>{facing}{dist}");
        }

        if (remove is { } r && Cfg.FishingShufflePoints.TryGetValue(hole.Label, out var list))
        {
            list.RemoveAt(r);
            Cfg.Save();
        }
    }

    private void DrawAdvanced()
    {
        ImGui.Spacing();

        int radius = Cfg.NodeSearchRadius;
        if (ImGui.SliderInt("Node search radius (y)##nsr", ref radius, 5, 60)) Cfg.NodeSearchRadius = radius;
        if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(
            "How far from a recorded waypoint to look for the real node "
            + "(a node can spawn at one of a few spots near the recorded position).");

        int gp = Cfg.BountifulMinGp;
        if (ImGui.SliderInt("Bountiful GP##gp", ref gp, 100, 1000)) Cfg.BountifulMinGp = gp;
        if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(
            "Cast Bountiful only above this GP — banks the rest for the burst nodes.");

        if (Cfg.AutoReinstance)
        {
            int mins = Cfg.ReinstanceMinutes;
            if (ImGui.SliderInt("Reinstance After (min)##remins", ref mins, 30, 175)) Cfg.ReinstanceMinutes = mins;
            if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Diadem cap is 3h — 150 min leaves margin.");
        }
    }

    private void DrawRunningPanel()
    {
        var fishing = Mgr.IsFishing;
        StatusBadge(Mgr.IsPaused ? "PAUSED" : "RUNNING",
                    Mgr.IsPaused ? Amber : Green,
                    fishing ? Mgr.FishingHole.SpotName : $"{Mgr.SelectedRoute()?.Name}");

        ImGui.Spacing();
        ImGui.TextColored(Gray, "Now");
        ImGui.SameLine(90);
        ImGui.TextUnformatted(Mgr.PlaybackInfo);

        if (fishing)
        {
            ImGui.TextColored(Gray, "Rod");
            ImGui.SameLine(90);
            var rodStatus = Mgr.FishRodStatus;
            ImGui.TextColored(rodStatus == "AutoHook is driving" ? Green : Amber, rodStatus);

            // The wariness shuffle: which spot we're on, and when we next move.
            ImGui.TextColored(Gray, "Spot");
            ImGui.SameLine(90);
            var until = Mgr.FishUntilShift;
            var where = Mgr.FishStandIndex == 0 ? "main spot" : $"shuffle spot {Mgr.FishStandIndex}";
            if (until is { } u && u > TimeSpan.Zero)
                ImGui.TextUnformatted($"{where} · moving in {(int)u.TotalMinutes}m{u.Seconds:D2}s");
            else
                ImGui.TextUnformatted(where);
        }

        if (Mgr.CurrentState == BotState.FlyingToNode && !Mgr.NavReady)
        {
            var prog = Mgr.NavBuildProgress;
            ImGui.TextColored(Amber, prog >= 0
                ? $"Waiting for navmesh build… {prog * 100f:F0}%"
                : "Waiting for navmesh — is vnavmesh loaded?");
        }

        ImGui.TextColored(Gray, "Instance");
        ImGui.SameLine(90);
        DrawInstanceTimer();
    }

    // Inline timer (no leading label — caller places it).
    private void DrawInstanceTimer()
    {
        var elapsed = Mgr.InstanceElapsed;
        if (elapsed.HasValue)
        {
            var limit = TimeSpan.FromMinutes(Cfg.ReinstanceMinutes);
            var e     = elapsed.Value;
            var color = e >= limit ? Red : (e >= limit - TimeSpan.FromMinutes(15) ? Amber : Green);
            ImGui.TextColored(color,
                $"{(int)e.TotalHours:D1}:{e.Minutes:D2}:{e.Seconds:D2} / {(int)limit.TotalHours:D1}:{limit.Minutes:D2}:00" +
                (Cfg.AutoReinstance ? "  (auto)" : ""));
        }
        else
        {
            ImGui.TextDisabled("— (enter the Diadem to start)");
        }
    }

    private void DrawRunControls()
    {
        ImGui.Separator();
        ImGui.Spacing();
        var half = new Vector2(ImGui.GetContentRegionAvail().X * 0.5f - 4, 0);

        if (Mgr.IsPaused) { if (AccentButton("Resume##res", GoBtn, half))   Mgr.Resume(); }
        else              { if (AccentButton("Pause##pau",  WarnBtn, half)) Mgr.Pause();  }
        ImGui.SameLine();
        // One hole is the whole fishing run, so there is nothing to skip to —
        // the useful action is to go stand in it again.
        if (AccentButton(Mgr.IsFishing ? "Re-approach##skip" : "Skip Node##skip", ActionBtn, half))
            Mgr.SkipCurrentNode();

        if (AccentButton("Force Reinstance##fri", WarnBtn, new Vector2(-1, 0))) Mgr.TriggerReinstance();
        if (AccentButton("Stop##stop", StopBtn, new Vector2(-1, 0)))          Mgr.Stop();
    }

    private void DrawStartButton()
    {
        if (Cfg.Mode == GatheringMode.Fishing)
        {
            var hole       = DiademData.FishingHoleByLabel(Cfg.FishingHoleLabel);
            var useBuiltIn = Cfg.UseBuiltInAutoHookPreset && DiademFishingPresets.HasBuiltIn(hole.Label);
            var hasPreset  = useBuiltIn || !string.IsNullOrWhiteSpace(Cfg.AutoHookPreset);
            var isFisher   = (Plugin.ObjectTable.LocalPlayer?.ClassJob.RowId ?? 0) == SkillCaster.FisherJobId;
            var gathering  = useBuiltIn && isFisher ? ItemHelper.CurrentGatheringStat() : -1;
            var lowGather  = useBuiltIn && isFisher && gathering >= 0 && gathering < DiademFishingPresets.SweatfishMinGathering;
            var canFish    = Mgr.NavmeshAvailable && Mgr.AutoHookAvailable && hasPreset && !lowGather;

            if (!canFish) ImGui.BeginDisabled();
            if (AccentButton("Start Fishing##start", GoBtn, new Vector2(-1, 34))) Mgr.Start();
            if (!canFish) ImGui.EndDisabled();

            if (!Mgr.NavmeshAvailable)       ImGui.TextColored(Red,   "vnavmesh not connected.");
            else if (!Mgr.AutoHookAvailable) ImGui.TextColored(Red,   "AutoHook not loaded — it does the fishing.");
            else if (lowGather)              ImGui.TextColored(Red,   $"Need {DiademFishingPresets.SweatfishMinGathering:N0}+ Gathering for built-in Sweatfish (have {gathering:N0}).");
            else if (!hasPreset)             ImGui.TextColored(Amber, "Set the AutoHook preset name first.");
            return;
        }

        var route = Mgr.SelectedRoute();
        bool canStart = route != null && route.IsReady(Cfg) && Mgr.NavmeshAvailable;

        if (!canStart) ImGui.BeginDisabled();
        if (AccentButton("Start Gathering##start", GoBtn, new Vector2(-1, 34))) Mgr.Start();
        if (!canStart) ImGui.EndDisabled();

        if (!Mgr.NavmeshAvailable) ImGui.TextColored(Red, "vnavmesh not connected.");
        else if (route != null && !route.IsReady(Cfg)) ImGui.TextColored(Amber, "Record all nodes first.");
    }

    // ═══════════════════════════ Crafting tab ══════════════════════════════════

    private void DrawCraftingTab()
    {
        var cm = _plugin.CraftingManager;
        ImGui.Spacing();

        // Status card
        if (cm.IsRunning) StatusBadge("RUNNING", Green, $"{cm.CurrentState}");
        else              StatusBadge("STOPPED", Gray, "");

        ImGui.TextColored(Gray, "Goal");
        ImGui.SameLine(90); ImGui.TextUnformatted(cm.CurrentGoalName);

        ImGui.TextColored(Gray, "Turn-ins");
        ImGui.SameLine(90); ImGui.TextUnformatted($"{cm.TurnInsTotal} total · {cm.TurnInsSinceKupo}/{Cfg.KupoEveryTurnIns} to kupo");

        Section("Collectables");
        DrawCraftGoals(cm);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        DrawCraftControls(cm);
    }

    private void DrawCraftGoals(CraftingManager cm)
    {
        if (ImGui.BeginTable("##craftgoals", 5,
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
        {
            ImGui.TableSetupColumn("On",          ImGuiTableColumnFlags.WidthFixed, 28);
            ImGui.TableSetupColumn("Collectable", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Batch",       ImGuiTableColumnFlags.WidthFixed, 60);
            ImGui.TableSetupColumn("Have",        ImGuiTableColumnFlags.WidthFixed, 46);
            ImGui.TableSetupColumn("",            ImGuiTableColumnFlags.WidthFixed, 26);
            ImGui.TableHeadersRow();

            int removeAt = -1;
            var artisanal = ItemHelper.ArtisanalCollectables();
            for (int i = 0; i < Cfg.CraftGoals.Count; i++)
            {
                var g = Cfg.CraftGoals[i];
                ImGui.TableNextRow();

                ImGui.TableSetColumnIndex(0);
                CenterNext(CheckboxWidth);
                bool on = g.Enabled;
                if (ImGui.Checkbox($"##con{i}", ref on)) { g.Enabled = on; Cfg.Save(); }

                ImGui.TableSetColumnIndex(1);
                ImGui.SetNextItemWidth(-1);
                var preview = string.IsNullOrWhiteSpace(g.ItemName)
                    ? "(pick a collectable)"
                    : $"{ClassName(ItemHelper.ResolveRecipe(g.ItemName).JobId)}: {Short(g.ItemName)}";
                if (ImGui.BeginCombo($"##cname{i}", preview))
                {
                    foreach (var (aName, aJob) in artisanal)
                        if (ImGui.Selectable($"{ClassName(aJob)}: {Short(aName)}", aName == g.ItemName))
                        { g.ItemName = aName; Cfg.Save(); }
                    ImGui.EndCombo();
                }

                ImGui.TableSetColumnIndex(2);
                ImGui.SetNextItemWidth(-1);
                int batch = g.Batch;
                if (ImGui.InputInt($"##cbatch{i}", ref batch, 0)) g.Batch = Math.Max(1, batch);
                if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();

                ImGui.TableSetColumnIndex(3);
                var have = string.IsNullOrWhiteSpace(g.ItemName) ? -1 : ItemHelper.CountInInventory(g.ItemName);
                ImGui.TextColored(have >= g.Batch && g.Batch > 0 ? Green : Gray, have >= 0 ? have.ToString() : "—");
                if (!string.IsNullOrWhiteSpace(g.ItemName) && ImGui.IsItemHovered())
                {
                    var (_, gj) = ItemHelper.ResolveRecipe(g.ItemName);
                    var sc = cm.LastScore(gj);
                    if (sc >= 0) ImGui.SetTooltip($"{ClassName(gj)} score: {sc:N0} / {Cfg.MaxAccumulatedScore:N0}");
                }

                ImGui.TableSetColumnIndex(4);
                CenterNext(SmallButtonWidth("—"));
                if (ImGui.SmallButton($"—##cdel{i}")) removeAt = i;
            }
            ImGui.EndTable();
            if (removeAt >= 0) { Cfg.CraftGoals.RemoveAt(removeAt); Cfg.Save(); }
        }

        ImGui.Spacing();
        if (AccentButton("+ Add##addcraft", ActionBtn, new Vector2(90, 0)))
        { Cfg.CraftGoals.Add(new Configuration.CraftGoal()); Cfg.Save(); }
        ImGui.SameLine();
        if (AccentButton("Add All Classes##addall", ActionBtn, new Vector2(150, 0)))
        {
            foreach (var (aName, _) in ItemHelper.ArtisanalCollectables())
                if (!Cfg.CraftGoals.Any(g => g.ItemName == aName))
                    Cfg.CraftGoals.Add(new Configuration.CraftGoal { ItemName = aName });
            Cfg.Save();
        }
    }

    private void DrawCraftSettings()
    {
        ImGui.Spacing();
        int kEvery = Cfg.KupoEveryTurnIns;
        if (ImGui.SliderInt("Kupo after N turn-ins##kupon", ref kEvery, 5, 50)) Cfg.KupoEveryTurnIns = kEvery;
        if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();

        int kFloor = Cfg.KupoVoucherFloor;
        if (ImGui.SliderInt("Keep N vouchers##kupofloor", ref kFloor, 0, 9)) Cfg.KupoVoucherFloor = kFloor;
        if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Stop playing kupo cards once this many vouchers remain (0 = spend all).");

        Toggle("Stop at a class score cap", () => Cfg.EnableScoreCap, v => Cfg.EnableScoreCap = v,
            "Skip turn-ins for a class once its accumulated score reaches the cap below. "
            + "Turn this off to keep handing in regardless.");

        if (!Cfg.EnableScoreCap) return;

        int max = Cfg.MaxAccumulatedScore;
        if (ImGui.SliderInt("Stop at class score##maxscore", ref max, 100_000, 1_000_000)) Cfg.MaxAccumulatedScore = max;
        if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Retire a class once its accumulated score reaches this (cap 500,000).");
    }

    private void DrawCraftControls(CraftingManager cm)
    {
        if (cm.IsRunning)
        {
            if (cm.CurrentState == CraftState.AwaitKupo &&
                AccentButton("Continue (skip kupo)##kupocont", ActionBtn, new Vector2(-1, 0)))
                cm.ContinueFromKupo();

            if (AccentButton("Stop Crafting##craftstop", StopBtn, new Vector2(-1, 34))) cm.Stop();
        }
        else
        {
            bool can = cm.ArtisanAvailable;
            if (!can) ImGui.BeginDisabled();
            if (AccentButton("Start Crafting##craftstart", GoBtn, new Vector2(-1, 34))) cm.Start();
            if (!can) ImGui.EndDisabled();
            if (!can) ImGui.TextColored(Red, "Artisan not connected.");

            if (AccentButton("Play Kupo Now##kuponow", ActionBtn, new Vector2(-1, 0))) cm.ForceKupo();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Walk to Lizbeth and play kupo cards once, then stop.");
        }
    }

    // ═══════════════════════════ Settings tab ══════════════════════════════════
    // Everything tunable in one place, split by what it affects.

    private void DrawSettingsTab()
    {
        ImGui.Spacing();

        if (ImGui.CollapsingHeader("Routes##setroutes", ImGuiTreeNodeFlags.DefaultOpen))
        {
            DrawAdvanced();
            ImGui.Spacing();
        }

        if (ImGui.CollapsingHeader("Crafting##setcraft", ImGuiTreeNodeFlags.DefaultOpen))
        {
            DrawCraftSettings();
            ImGui.Spacing();
        }

        if (ImGui.CollapsingHeader("Repair##setrepair", ImGuiTreeNodeFlags.DefaultOpen))
        {
            DrawRepairSettings();
            ImGui.Spacing();
        }

        if (ImGui.CollapsingHeader("Troubleshooting##setdiag"))
        {
            ImGui.Spacing();
            DrawDiagnostics();
        }
    }

    // One-click report to attach to a bug report — Dalamud's own log interleaves
    // every plugin, which is too noisy to send.
    private void DrawDiagnostics()
    {
        if (!DiagnosticsReport.DebugCaptured)
        {
            var lvl = DiagnosticsReport.LogLevelName(DiagnosticsReport.DalamudLogLevel());
            ImGui.TextColored(Amber, $"Dalamud log level is {lvl} — set to Debug for full detail.");
            ImGui.Spacing();
        }

        if (AccentButton("Save Log Report##savelog", ActionBtn, new Vector2(165, 0)))
        {
            try
            {
                _lastReportPath = DiagnosticsReport.Write(_plugin);
                ImGui.SetClipboardText(_lastReportPath);
                Plugin.ChatGui.Print($"[DiademGatherer] Report saved to {_lastReportPath} (path copied).");
            }
            catch (Exception ex)
            {
                _lastReportPath = null;
                Plugin.ChatGui.PrintError($"[DiademGatherer] Couldn't write the report: {ex.Message}");
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Saves this plugin's recent log lines and settings (no account details)\n"
                           + "next to the plugin config and copies the path to your clipboard.");

        ImGui.SameLine();
        if (AccentButton("Dump Score Windows##dumpscore", ActionBtn, new Vector2(165, 0)))
        {
            try
            {
                var text = GameUiHelper.DumpAddon("HWDSupply")
                         + "\n" + GameUiHelper.DumpAddon("HWDGathereInspect");
                var path = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "score-dump.txt");
                File.AppendAllText(path, $"--- {DateTime.Now:HH:mm:ss} ---\n{text}\n");
                ImGui.SetClipboardText(path);
                Plugin.ChatGui.Print($"[DiademGatherer] Dumped to {path} (path copied).");
            }
            catch (Exception ex)
            {
                Plugin.ChatGui.PrintError($"[DiademGatherer] Dump failed: {ex.Message}");
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("With Potkin's turn-in or Flotpassant's appraisal window open,\n"
                           + "appends all AtkValues and visible text to score-dump.txt.");

        if (_lastReportPath == null) return;

        ImGui.Spacing();
        if (AccentButton("Open Report Folder##openlog", ActionBtn, new Vector2(165, 0)))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName        = Path.GetDirectoryName(_lastReportPath)!,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                Plugin.ChatGui.PrintError($"[DiademGatherer] Couldn't open the folder: {ex.Message}");
            }
        }

        ImGui.TextColored(Green, "Saved — path copied to clipboard.");
    }

    private string? _lastReportPath;

    private void DrawRepairSettings()
    {
        Toggle("Repair gear between instances", () => Cfg.EnableRepair, v => Cfg.EnableRepair = v,
            "On the way back into the Diadem, repair with dark matter if any equipped piece is worn.");

        if (!Cfg.EnableRepair) return;

        ImGui.SetNextItemWidth(220);
        int pct = Cfg.RepairThreshold;
        if (ImGui.SliderInt("Repair below (%)##repairpct", ref pct, 10, 99)) Cfg.RepairThreshold = pct;
        if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(
            "Repair when the most worn equipped item drops below this. Gear breaks at 0%, "
            + "and loses its stat bonus at 0% — 50% is a safe margin.");

        var worst = ItemHelper.LowestEquippedCondition();
        ImGui.TextColored(Gray, "Condition");
        ImGui.SameLine(110);
        if (worst >= 0) ImGui.TextColored(worst < Cfg.RepairThreshold ? Red : Green, $"{worst}%");
        else            ImGui.TextDisabled("—");
    }

    // ═════════════════════════════ Shop tab ════════════════════════════════════

    private void DrawShopTab()
    {
        ImGui.Spacing();

        // Scrip balance lives here, with the setting that spends it.
        var scrips = ItemHelper.ScripCount();
        ImGui.TextColored(Gray, "Scrips");
        ImGui.SameLine(90);
        if (scrips >= 0) ImGui.TextColored(scrips >= Cfg.ScripDumpAt ? Red : Green, $"{scrips:N0} / 10,000");
        else             ImGui.TextDisabled("—");
        ImGui.Spacing();

        Toggle("Spend scrips on these goals", () => Cfg.EnableShopping, v => Cfg.EnableShopping = v,
            "After gathering turn-ins and crafting turn-ins, buy the goals below at Enie.");

        ImGui.SetNextItemWidth(220);
        int dump = Cfg.ScripDumpAt;
        if (ImGui.SliderInt("Spend scrips at##dumpat", ref dump, 5000, 9800))
            Cfg.ScripDumpAt = (dump / 100) * 100;   // snap to 100s
        if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(
            "Only walk to Enie once scrips reach this. Applies to both the crafting turn-ins and the "
            + "gathering (certification) turn-ins. Scrips cap at 10,000.");

        Section("Purchase Goals");

        if (ImGui.BeginTable("##goals", 5,
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
        {
            ImGui.TableSetupColumn("On",    ImGuiTableColumnFlags.WidthFixed, 28);
            ImGui.TableSetupColumn("Item",  ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("To Buy", ImGuiTableColumnFlags.WidthFixed, 64);
            ImGui.TableSetupColumn("Keep Buying", ImGuiTableColumnFlags.WidthFixed, 80);
            ImGui.TableSetupColumn("Remove",      ImGuiTableColumnFlags.WidthFixed, 58);
            ImGui.TableHeadersRow();

            int removeAt = -1;
            for (int i = 0; i < Cfg.PurchaseGoals.Count; i++)
            {
                var g = Cfg.PurchaseGoals[i];
                ImGui.TableNextRow();

                ImGui.TableSetColumnIndex(0);
                CenterNext(CheckboxWidth);
                bool on = g.Enabled;
                if (ImGui.Checkbox($"##on{i}", ref on)) { g.Enabled = on; Cfg.Save(); }

                // Item: one dropdown of every shop's items, with a dashed shop
                // header between groups — the shop is set from the pick, so
                // there's no separate shop selector.
                ImGui.TableSetColumnIndex(1);
                ImGui.SetNextItemWidth(-1);
                var itemPreview = string.IsNullOrWhiteSpace(g.ItemName) ? "(pick an item)" : g.ItemName;
                if (ImGui.BeginCombo($"##name{i}", itemPreview))
                {
                    for (int shop = 0; shop < Configuration.ShopNames.Length; shop++)
                    {
                        ImGui.TextDisabled($"------ {Configuration.ShopNames[shop]} ------");
                        foreach (var e in ShopCatalog.ForShop(shop))
                            if (ImGui.Selectable(e.Name, e.Name == g.ItemName))
                            { g.ItemName = e.Name; g.Shop = e.Shop; Cfg.Save(); }
                    }
                    ImGui.EndCombo();
                }
                if (!string.IsNullOrWhiteSpace(g.ItemName) && ImGui.IsItemHovered())
                {
                    var price    = ShopCatalog.PriceOf(g.ItemName);
                    var bulk     = ShopCatalog.IsBulk(g.ItemName);
                    var shopName = g.Shop >= 0 && g.Shop < Configuration.ShopNames.Length
                        ? Configuration.ShopNames[g.Shop] : "?";
                    ImGui.SetTooltip($"{shopName}  ·  "
                        + (price > 0 ? $"{price:N0} scrips each" : "price not recorded yet")
                        + (bulk ? "  ·  buy in bulk" : "  ·  one at a time"));
                }

                // To Buy: how many are left to purchase. The runner counts this
                // down to 0 as it buys (inventory-independent), so it's safe to
                // stash bought items in a retainer.
                ImGui.TableSetColumnIndex(2);
                if (g.KeepBuying)
                {
                    ImGui.TextColored(Green, "always");
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Buying forever — the count is ignored.");
                }
                else
                {
                    ImGui.SetNextItemWidth(-1);
                    int tgt = g.Target;
                    if (ImGui.InputInt($"##tgt{i}", ref tgt, 0)) g.Target = Math.Max(0, tgt);
                    if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(g.Target > 0 ? $"{g.Target} left to buy — counts down as it buys."
                                                      : "Done. Set a number to buy more.");
                }

                // Keep: buy this forever as a scrip sink so the balance never caps.
                ImGui.TableSetColumnIndex(3);
                CenterNext(CheckboxWidth);
                bool keep = g.KeepBuying;
                if (ImGui.Checkbox($"##keep{i}", ref keep))
                {
                    g.KeepBuying = keep;
                    // Only ONE item is the scrip sink — turning this on turns it off
                    // everywhere else, so leftover scrips all go to one place instead
                    // of being split unpredictably between several.
                    if (keep)
                        foreach (var other in Cfg.PurchaseGoals)
                            if (!ReferenceEquals(other, g)) other.KeepBuying = false;
                    Cfg.Save();
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Keep buying this forever (ignores the count) so leftover scrips "
                                   + "always have somewhere to go and never cap.\n"
                                   + "Only one item can be the sink — setting it here clears the others.");

                ImGui.TableSetColumnIndex(4);
                CenterNext(SmallButtonWidth("—"));
                if (ImGui.SmallButton($"—##del{i}")) removeAt = i;
            }
            ImGui.EndTable();
            if (removeAt >= 0) { Cfg.PurchaseGoals.RemoveAt(removeAt); Cfg.Save(); }
        }

        ImGui.Spacing();
        if (AccentButton("+ Add Goal##addgoal", ActionBtn, new Vector2(120, 0)))
        { Cfg.PurchaseGoals.Add(new Configuration.PurchaseGoal()); Cfg.Save(); }
        ImGui.SameLine();
        ImGui.TextDisabled("Pick an item — its shop is set automatically. Hover for price.");
    }

    // ── small helpers ────────────────────────────────────────────────────────

    // Centre the next widget of `width` horizontally within the current cell.
    private static void CenterNext(float width)
    {
        var avail = ImGui.GetContentRegionAvail().X;
        if (avail > width) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (avail - width) * 0.5f);
    }

    private static float CheckboxWidth => ImGui.GetFrameHeight();

    private static float SmallButtonWidth(string label)
        => ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2f;

    private void Toggle(string label, Func<bool> get, Action<bool> set, string tip = "")
    {
        bool v = get();
        if (ImGui.Checkbox(label, ref v)) { set(v); Cfg.Save(); }
        if (tip.Length > 0 && ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
    }

    private static string Short(string itemName)
        => itemName.Replace("Grade 4 Artisanal Skybuilders' ", "").Replace("Grade 4 Skybuilders' ", "");

    private static readonly string[] CrafterNames =
        { "CRP", "BSM", "ARM", "GSM", "LTW", "WVR", "ALC", "CUL" };

    private static string ClassName(uint job)
        => job is >= 8 and <= 15 ? CrafterNames[job - 8] : "?";

    private static void IpcRow(string name, bool ok)
    {
        ImGui.TextColored(ok ? Green : Red, ok ? "●" : "○");
        ImGui.SameLine();
        ImGui.TextUnformatted(name);
        if (!ok) { ImGui.SameLine(); ImGui.TextColored(Red, "not connected"); }
    }
}
