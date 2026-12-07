using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Dalamud.Bindings.ImGui;
using System.Numerics;

namespace DiademGatherer.Windows;

public sealed class MainWindow : Window
{
    private readonly Plugin _plugin;

    private enum NavPage { Gathering, Fishing, Crafting, Shop, Settings }
    private NavPage       _page;
    private GatheringMode _lastGatherMode = GatheringMode.Mining;
    private string        _shopFilter     = "";
    private string?       _lastReportPath;
    private bool          _compact;
    private Vector2       _fullSize       = new(760, 540);
    private bool          _pendingResize;

    // Cached per-hour rate readouts — refreshed on each new catch/gather (or
    // every 60s) once 5 minutes have elapsed, so numbers don't visibly tick down.
    private int      _cachedFishCount = -1;
    private DateTime _cachedFishRateAt = DateTime.MinValue;
    private string   _cachedFishRate   = "";
    private int      _cachedGatherCount = -1;
    private DateTime _cachedGatherRateAt = DateTime.MinValue;
    private string   _cachedGatherRate   = "";

    // Palette (dark slate + warm gold accent, inspired by GBR & RSR)
    private static readonly Vector4 Green     = new(0.35f, 0.90f, 0.48f, 1f);
    private static readonly Vector4 Red       = new(0.95f, 0.40f, 0.36f, 1f);
    private static readonly Vector4 Amber     = new(0.98f, 0.78f, 0.32f, 1f);
    private static readonly Vector4 Gray      = new(0.60f, 0.63f, 0.68f, 1f);
    private static readonly Vector4 Accent    = new(0.98f, 0.78f, 0.35f, 1f);
    private static readonly Vector4 Cyan      = new(0.38f, 0.80f, 0.92f, 1f);

    // Surfaces
    private static readonly Vector4 SidebarBg = new(0.09f, 0.10f, 0.12f, 0.95f);
    private static readonly Vector4 HeaderBg  = new(0.11f, 0.12f, 0.15f, 0.95f);
    private static readonly Vector4 CardBg    = new(0.13f, 0.14f, 0.17f, 0.90f);
    private static readonly Vector4 CardHiBg  = new(0.18f, 0.17f, 0.14f, 0.95f);
    private static readonly Vector4 BorderCol = new(0.24f, 0.26f, 0.31f, 0.85f);
    private static readonly Vector4 NavActBg  = new(0.98f, 0.78f, 0.35f, 0.14f);
    private static readonly Vector4 NavHovBg  = new(1.00f, 1.00f, 1.00f, 0.06f);

    // Button fills
    private static readonly Vector4 GoBtn     = new(0.16f, 0.54f, 0.27f, 1f);
    private static readonly Vector4 StopBtn   = new(0.62f, 0.18f, 0.18f, 1f);
    private static readonly Vector4 WarnBtn   = new(0.58f, 0.43f, 0.12f, 1f);
    private static readonly Vector4 ActionBtn = new(0.16f, 0.42f, 0.54f, 1f);

    private static readonly string PluginVersion =
        typeof(Plugin).Assembly.GetName().Version is { } v ? $"v{v.Major}.{v.Minor}.{v.Build}" : "";

    public MainWindow(Plugin plugin)
        : base("Diadem Gatherer##main")
    {
        _plugin = plugin;
        Size          = new Vector2(760, 540);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(640, 440),
            MaximumSize = new Vector2(1100, 1000),
        };

        if (plugin.Configuration.Mode == GatheringMode.Fishing)
        {
            _page = NavPage.Fishing;
        }
        else
        {
            _page = NavPage.Gathering;
            _lastGatherMode = plugin.Configuration.Mode == GatheringMode.Botany
                ? GatheringMode.Botany
                : GatheringMode.Mining;
        }
    }

    private Configuration     Cfg    => _plugin.Configuration;
    private RouteManager      Mgr    => _plugin.RouteManager;
    private CraftingManager   Cft    => _plugin.CraftingManager;
    private AutoLogoutManager Logout => _plugin.AutoLogout;

    // ── Styling & shared helpers ─────────────────────────────────────────────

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

    private readonly Dictionary<string, float> _cardHeights = new();
    private string? _activeCardId;
    private bool    _activeCardVisible;

    private bool BeginCard(string id, Vector4? bg = null, Vector4? border = null)
    {
        _activeCardId = id;
        ImGui.PushStyleColor(ImGuiCol.ChildBg, bg ?? CardBg);
        ImGui.PushStyleColor(ImGuiCol.Border,  border ?? BorderCol);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12, 10));
        var h = _cardHeights.TryGetValue(id, out var saved) ? saved : 80f;
        _activeCardVisible = ImGui.BeginChild(id, new Vector2(-1, h), true,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        return _activeCardVisible;
    }

    private void EndCard()
    {
        if (_activeCardId != null)
        {
            if (_activeCardVisible)
            {
                var measured = ImGui.GetCursorPosY() + 10f; // bottom WindowPadding
                _cardHeights[_activeCardId] = MathF.Max(40f, measured);
            }
            _activeCardId = null;
            _activeCardVisible = false;
        }
        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(2);
    }

    private static void CardHeader(string title, string? rightText = null, Vector4? rightColor = null)
    {
        ImGui.TextColored(Accent, title);
        if (!string.IsNullOrEmpty(rightText))
        {
            var w = ImGui.CalcTextSize(rightText).X;
            ImGui.SameLine();
            var target = ImGui.GetContentRegionMax().X - w;
            if (target > ImGui.GetCursorPosX()) ImGui.SetCursorPosX(target);
            if (rightColor.HasValue) ImGui.TextColored(rightColor.Value, rightText);
            else                     ImGui.TextDisabled(rightText);
        }
        ImGui.Separator();
        ImGui.Spacing();
    }

    private static void DrawBar(float fraction, Vector4 fill, string overlay, float height = 16f)
    {
        ImGui.PushStyleColor(ImGuiCol.PlotHistogram, fill);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, new Vector4(0.08f, 0.09f, 0.11f, 1f));
        ImGui.ProgressBar(Math.Clamp(fraction, 0f, 1f), new Vector2(-1, height), overlay);
        ImGui.PopStyleColor(2);
    }

    private static void DrawStatusPill(string text, Vector4 color)
    {
        var draw   = ImGui.GetWindowDrawList();
        var pos    = ImGui.GetCursorScreenPos();
        var pad    = new Vector2(9, 4);
        var label  = $"● {text}";
        var tSize  = ImGui.CalcTextSize(label);
        var bSize  = new Vector2(tSize.X + pad.X * 2, tSize.Y + pad.Y * 2);

        var bgCol  = ImGui.ColorConvertFloat4ToU32(new Vector4(color.X, color.Y, color.Z, 0.16f));
        var brdCol = ImGui.ColorConvertFloat4ToU32(new Vector4(color.X, color.Y, color.Z, 0.45f));
        var txtCol = ImGui.ColorConvertFloat4ToU32(color);

        draw.AddRectFilled(pos, pos + bSize, bgCol, 10f);
        draw.AddRect(pos, pos + bSize, brdCol, 10f);
        draw.AddText(pos + pad, txtCol, label);
        ImGui.Dummy(bSize);
    }

    private void DrawIconText(FontAwesomeIcon icon, Vector4? color = null)
    {
        using (Plugin.PluginInterface.UiBuilder.IconFontHandle.Push())
        {
            if (color.HasValue) ImGui.TextColored(color.Value, icon.ToIconString());
            else                ImGui.TextUnformatted(icon.ToIconString());
        }
    }

    // ── Window root ──────────────────────────────────────────────────────────

    private bool _constraintsInitialized;
    private bool _lastCompact;
    private bool _lastLogoutPending;

    // Lightweight TTL cache for expensive native inventory/gear scans in Draw().
    private static readonly TimeSpan UiScanTtl = TimeSpan.FromMilliseconds(350);
    private DateTime _uiScanAt = DateTime.MinValue;
    private int      _cachedScrips = -1;
    private int      _cachedFreeBags = -1;
    private int      _cachedWorstGear = -1;
    private string   _cachedBaitHole = "";
    private int      _cachedBaitCount = -1;
    private string   _cachedBaitLabel = "";
    private readonly Dictionary<string, int> _cachedItemCounts = new(StringComparer.OrdinalIgnoreCase);

    private void RefreshUiInventoryCacheIfNeeded()
    {
        var now = DateTime.UtcNow;
        if (now - _uiScanAt < UiScanTtl) return;
        _uiScanAt        = now;
        _cachedScrips    = ItemHelper.ScripCount();
        _cachedFreeBags  = ItemHelper.FreeInventorySlots();
        _cachedWorstGear = -2; // lazy-populated on Settings page
        _cachedBaitHole  = "";
        _cachedItemCounts.Clear();
    }

    private int CachedWorstGear()
    {
        if (_cachedWorstGear == -2)
            _cachedWorstGear = ItemHelper.LowestEquippedCondition();
        return _cachedWorstGear;
    }

    private int CachedBaitCount(DiademData.FishingHole hole, out string baitLabel)
    {
        if (_cachedBaitHole != hole.Label)
        {
            _cachedBaitHole  = hole.Label;
            _cachedBaitCount = ItemHelper.BaitCountForHole(hole, out _cachedBaitLabel);
        }
        baitLabel = _cachedBaitLabel;
        return _cachedBaitCount;
    }

    private int CachedItemCount(string itemName)
    {
        if (!_cachedItemCounts.TryGetValue(itemName, out var count))
        {
            count = ItemHelper.CountInInventory(itemName);
            _cachedItemCounts[itemName] = count;
        }
        return count;
    }

    public override void PreDraw()
    {
        var logoutPending = Logout.IsPending;
        if (_constraintsInitialized && _compact == _lastCompact && logoutPending == _lastLogoutPending)
            return;

        _constraintsInitialized = true;
        _lastCompact            = _compact;
        _lastLogoutPending      = logoutPending;
        SizeConstraints = _compact
            ? new WindowSizeConstraints
            {
                MinimumSize = new Vector2(560, logoutPending ? 136 : 96),
                MaximumSize = new Vector2(1100, logoutPending ? 156 : 116),
            }
            : new WindowSizeConstraints
            {
                MinimumSize = new Vector2(640, 440),
                MaximumSize = new Vector2(1100, 1000),
            };
    }

    public override void Draw()
    {
        RefreshUiInventoryCacheIfNeeded();
        if (_pendingResize)
        {
            _pendingResize = false;
            ImGui.SetWindowSize(_compact
                ? new Vector2(MathF.Max(_fullSize.X, 640f), Logout.IsPending ? 142f : 102f)
                : _fullSize);
        }
        else if (!_compact)
        {
            var cur = ImGui.GetWindowSize();
            if (cur.Y >= 400f) _fullSize = cur;
        }

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 5f);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 6f);
        ImGui.PushStyleVar(ImGuiStyleVar.GrabRounding,  4f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding,  new Vector2(8, 5));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing,   new Vector2(8, 6));
        ImGui.PushStyleColor(ImGuiCol.Border, BorderCol);

        try
        {
            DrawTopHeader();

            if (Logout.IsPending)
            {
                ImGui.Spacing();
                DrawAutoLogoutBanner();
            }

            if (_compact) return;

            ImGui.Spacing();

            var avail = ImGui.GetContentRegionAvail();
            const float sidebarW = 152f;

            // Left sidebar rail
            ImGui.PushStyleColor(ImGuiCol.ChildBg, SidebarBg);
            if (ImGui.BeginChild("##sidebar", new Vector2(sidebarW, avail.Y), true,
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
            {
                DrawSidebar();
            }
            ImGui.EndChild();
            ImGui.PopStyleColor();

            ImGui.SameLine();

            // Right content pane
            if (ImGui.BeginChild("##content", new Vector2(0, avail.Y), false))
            {
                switch (_page)
                {
                    case NavPage.Gathering: DrawGatheringPage(); break;
                    case NavPage.Fishing:   DrawFishingPage();   break;
                    case NavPage.Crafting:  DrawCraftingPage();  break;
                    case NavPage.Shop:      DrawShopPage();      break;
                    case NavPage.Settings:  DrawSettingsPage();  break;
                }
            }
            ImGui.EndChild();
        }
        finally
        {
            ImGui.PopStyleColor();
            ImGui.PopStyleVar(5);
        }
    }

    private void DrawAutoLogoutBanner()
    {
        if (BeginCard("##logout_banner", CardHiBg, Amber))
        {
            var rem = Logout.TimeRemaining ?? TimeSpan.Zero;
            var msg = Logout.IsExecuting
                ? $"Logging out ({Logout.Reason})…"
                : $"Auto-logout in {(int)rem.TotalMinutes}m {rem.Seconds:D2}s  ·  {Logout.Reason}";
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Amber, msg);

            const float cancelW = 115f;
            ImGui.SameLine();
            var target = ImGui.GetContentRegionMax().X - cancelW;
            if (target > ImGui.GetCursorPosX()) ImGui.SetCursorPosX(target);
            if (AccentButton("Cancel Logout##clout", StopBtn, new Vector2(cancelW, 0)))
                Logout.Cancel("cancelled by user");
        }
        EndCard();
    }

    // ── Persistent Top Status & Action Bar ───────────────────────────────────

    private void DrawTopHeader()
    {
        ImGui.PushStyleColor(ImGuiCol.ChildBg, HeaderBg);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12, 8));
        if (ImGui.BeginChild("##topbar", new Vector2(-1, 56), true,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            // Determine status pill & summary lines
            string  pillText;
            Vector4 pillColor;
            string  line1;
            string  line2;

            var terr = Plugin.ClientState.TerritoryType;
            var zoneName = terr == DiademData.DiademTerritoryId    ? "The Diadem"
                         : terr == DiademData.FirmamentTerritoryId ? "The Firmament"
                         : "Outside Diadem";

            var scrips   = _cachedScrips;
            var scripStr = scrips >= 0 ? $"Scrips: {scrips:N0}/10k" : "Scrips: —";
            var freeBags = _cachedFreeBags;

            if (Mgr.IsRunning)
            {
                if (Mgr.IsPaused) { pillText = "PAUSED"; pillColor = Amber; }
                else if (Mgr.CurrentState is BotState.ReinstanceLeaving or BotState.ReinstanceWaitFirmament
                         or BotState.ReinstanceCertifying or BotState.ReinstanceShopping
                         or BotState.ReinstanceRepairing or BotState.ReinstanceDialogue
                         or BotState.ReinstanceWaitDiadem)
                {
                    pillText = "REINSTANCING"; pillColor = Amber;
                }
                else { pillText = "RUNNING"; pillColor = Green; }

                line1 = Mgr.PlaybackInfo;
                line2 = $"{zoneName}  ·  {scripStr}";
            }
            else if (Cft.IsRunning)
            {
                pillText  = "CRAFTING";
                pillColor = Green;
                line1     = Cft.CurrentGoalName == "—"
                    ? Cft.StatusLabel
                    : $"{Cft.StatusLabel}  ({Cft.CurrentGoalName})";
                line2     = $"{zoneName}  ·  {scripStr}";
            }
            else
            {
                pillText  = "READY";
                pillColor = Gray;
                line1 = _page switch
                {
                    NavPage.Fishing   => $"{DiademData.FishingHoleByLabel(Cfg.FishingHoleLabel).SpotName}  ·  {Cfg.FishingHoleLabel}",
                    NavPage.Crafting  => $"Crafting Loop  ·  {Cfg.CraftGoals.Count(g => g.Enabled)} enabled goals",
                    NavPage.Shop      => $"Scrip Shop  ·  {Cfg.PurchaseGoals.Count(g => g.Enabled)} enabled goals",
                    _                 => $"{Mgr.SelectedRoute()?.Name ?? "Mining Route 1"}  ·  {Mgr.SelectedRoute()?.RequiredNodes.Count ?? 16} built-in nodes",
                };
                line2 = $"{zoneName}  ·  {scripStr}";
            }

            // Left: Pill + two-line status
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 6f);
            DrawStatusPill(pillText, pillColor);
            ImGui.SameLine(0, 12);

            var textY = ImGui.GetCursorPosY() - 6f;
            ImGui.SetCursorPosY(textY);
            ImGui.BeginGroup();
            ImGui.TextUnformatted(line1);
            ImGui.TextDisabled(line2);
            if (freeBags >= 0)
            {
                ImGui.SameLine(0, 6);
                var bagCol = freeBags < 5 ? Red : (freeBags < 15 ? Amber : Gray);
                ImGui.TextColored(bagCol, $"·  Bags: {freeBags} free");
            }
            ImGui.EndGroup();

            // Right: Compact Instance Timer + Quick Action button(s) + Mini toggle
            var rightBlockW = Mgr.IsRunning ? 305f : 260f;
            var rightX = ImGui.GetWindowWidth() - rightBlockW - 12f;
            if (rightX > ImGui.GetCursorPosX() + 140f)
            {
                ImGui.SameLine();
                ImGui.SetCursorPos(new Vector2(rightX, 10f));

                // Instance timer mini readout
                ImGui.BeginGroup();
                var elapsed = Mgr.InstanceElapsed;
                var limit   = TimeSpan.FromMinutes(Cfg.ReinstanceMinutes);
                if (elapsed.HasValue)
                {
                    var e   = elapsed.Value;
                    var col = e >= limit ? Red : (e >= limit - TimeSpan.FromMinutes(15) ? Amber : Green);
                    ImGui.TextColored(col, $"{(int)e.TotalHours}:{e.Minutes:D2}:{e.Seconds:D2} / {(int)limit.TotalHours}:{limit.Minutes:D2}");
                    var frac = limit.TotalSeconds > 0 ? (float)(e.TotalSeconds / limit.TotalSeconds) : 0f;
                    ImGui.PushStyleColor(ImGuiCol.PlotHistogram, col);
                    ImGui.PushStyleColor(ImGuiCol.FrameBg, new Vector4(0.07f, 0.08f, 0.10f, 1f));
                    ImGui.ProgressBar(Math.Clamp(frac, 0f, 1f), new Vector2(105, 6), "");
                    ImGui.PopStyleColor(2);
                }
                else
                {
                    ImGui.TextDisabled("Instance: —");
                    ImGui.PushStyleColor(ImGuiCol.FrameBg, new Vector4(0.07f, 0.08f, 0.10f, 1f));
                    ImGui.ProgressBar(0f, new Vector2(105, 6), "");
                    ImGui.PopStyleColor();
                }
                ImGui.EndGroup();

                // Quick Pause / Stop / Start + Mini buttons in their own centered row
                ImGui.SetCursorPos(new Vector2(rightX + 113f, 13f));
                if (Mgr.IsRunning)
                {
                    if (Mgr.IsPaused) { if (AccentButton("Resume##hdrres", GoBtn, new Vector2(68, 30)))   Mgr.Resume(); }
                    else              { if (AccentButton("Pause##hdrpau",  WarnBtn, new Vector2(68, 30))) Mgr.Pause();  }
                    ImGui.SameLine(0, 5);
                    if (AccentButton("Stop##hdrstop", StopBtn, new Vector2(68, 30))) Mgr.Stop();
                }
                else if (Cft.IsRunning)
                {
                    if (AccentButton("Stop##hdrcstop", StopBtn, new Vector2(96, 30))) Cft.Stop();
                }
                else
                {
                    DrawHeaderStartButton(new Vector2(96, 30));
                }

                ImGui.SameLine(0, 5);
                if (ImGui.Button(_compact ? "Full##mini" : "Mini##mini", new Vector2(46, 30)))
                {
                    _compact       = !_compact;
                    _pendingResize = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(_compact ? "Expand full window" : "Collapse to compact status bar");
            }
        }
        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
    }

    private void DrawHeaderStartButton(Vector2 size)
    {
        if (_page == NavPage.Crafting)
        {
            var can = Cft.ArtisanAvailable && Cft.NavmeshAvailable;
            if (!can) ImGui.BeginDisabled();
            if (AccentButton("Start Craft##hdrst", GoBtn, size)) Cft.Start();
            if (!can) ImGui.EndDisabled();
            return;
        }
        if (_page == NavPage.Shop)
        {
            var can = Plugin.ClientState.TerritoryType == DiademData.FirmamentTerritoryId
                   && Cft.NavmeshAvailable && ShopGoals.AnyPending(Cfg);
            if (!can) ImGui.BeginDisabled();
            if (AccentButton("Shop Now##hdrsh", GoBtn, size)) Cft.ForceShop();
            if (!can) ImGui.EndDisabled();
            return;
        }

        // Gathering or Fishing
        var canStart = CanStartCurrentRoute(out _);
        var label = Cfg.Mode == GatheringMode.Fishing ? "Start Fish##hdrf" : "Start Route##hdrr";
        if (!canStart) ImGui.BeginDisabled();
        if (AccentButton(label, GoBtn, size)) Mgr.Start();
        if (!canStart) ImGui.EndDisabled();
    }

    // ── Left Sidebar Rail ────────────────────────────────────────────────────

    private void DrawSidebar()
    {
        ImGui.Spacing();

        SidebarItem(NavPage.Gathering, FontAwesomeIcon.Mountain,    "Gathering");
        SidebarItem(NavPage.Fishing,   FontAwesomeIcon.Fish,        "Fishing");
        SidebarItem(NavPage.Crafting,  FontAwesomeIcon.Hammer,      "Crafting");
        SidebarItem(NavPage.Shop,      FontAwesomeIcon.ShoppingBag, "Scrip Shop");
        SidebarItem(NavPage.Settings,  FontAwesomeIcon.Cog,         "Settings");

        // Pin dependency health + version to bottom of sidebar
        const float footerHeight = 110f;
        var spaceLeft = ImGui.GetContentRegionAvail().Y - footerHeight;
        if (spaceLeft > 4f) ImGui.Dummy(new Vector2(0, spaceLeft));

        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextDisabled("DEPENDENCIES");
        SidebarDepRow("vnavmesh", Mgr.NavmeshAvailable,  "Ready");
        SidebarDepRow("AutoHook", Mgr.AutoHookAvailable, "IPC");
        SidebarDepRow("Artisan",  Cft.ArtisanAvailable,  "Ready");

        if (!string.IsNullOrEmpty(PluginVersion))
        {
            ImGui.Spacing();
            ImGui.TextDisabled($"DiademGatherer {PluginVersion}");
        }
    }

    private void SidebarItem(NavPage page, FontAwesomeIcon icon, string label)
    {
        var active = _page == page;
        var pos    = ImGui.GetCursorScreenPos();
        var size   = new Vector2(ImGui.GetContentRegionAvail().X, 32f);
        var draw   = ImGui.GetWindowDrawList();

        var clicked = ImGui.InvisibleButton($"##nav_{page}", size);
        var hovered = ImGui.IsItemHovered();

        if (active)
        {
            draw.AddRectFilled(pos, pos + size, ImGui.ColorConvertFloat4ToU32(NavActBg), 5f);
            draw.AddRectFilled(pos, pos + new Vector2(3f, size.Y), ImGui.ColorConvertFloat4ToU32(Accent), 2f);
        }
        else if (hovered)
        {
            draw.AddRectFilled(pos, pos + size, ImGui.ColorConvertFloat4ToU32(NavHovBg), 5f);
        }

        // Icon + label
        var textCol = active ? Accent : (hovered ? new Vector4(0.95f, 0.96f, 0.98f, 1f) : Gray);
        ImGui.SetCursorScreenPos(pos + new Vector2(12f, 8f));
        DrawIconText(icon, textCol);
        ImGui.SetCursorScreenPos(pos + new Vector2(34f, 8f));
        ImGui.TextColored(textCol, label);

        ImGui.SetCursorScreenPos(pos + new Vector2(0, size.Y + 3f));

        if (!clicked) return;
        _page = page;

        // Switching between Gathering and Fishing while idle syncs Cfg.Mode
        // automatically so clicking the sidebar page selects the activity.
        if (!Mgr.IsRunning)
        {
            if (page == NavPage.Fishing && Cfg.Mode != GatheringMode.Fishing)
            {
                Cfg.Mode = GatheringMode.Fishing;
                Cfg.Save();
            }
            else if (page == NavPage.Gathering && Cfg.Mode == GatheringMode.Fishing)
            {
                Cfg.Mode = _lastGatherMode;
                var first = DiademData.RoutesFor(Cfg.Mode).FirstOrDefault();
                if (first != null) Cfg.SelectedRouteName = first.Name;
                Cfg.Save();
            }
        }
    }

    private static void SidebarDepRow(string name, bool ok, string okLabel)
    {
        ImGui.TextColored(ok ? Green : Red, ok ? "●" : "○");
        ImGui.SameLine(0, 6);
        ImGui.TextDisabled(name);
        var status = ok ? okLabel : "Off";
        var w = ImGui.CalcTextSize(status).X;
        ImGui.SameLine();
        var target = ImGui.GetContentRegionMax().X - w;
        if (target > ImGui.GetCursorPosX()) ImGui.SetCursorPosX(target);
        ImGui.TextColored(ok ? Green : Red, status);
    }

    // ═══════════════════════════ Gathering Page ══════════════════════════════

    private void DrawGatheringPage()
    {
        if (Mgr.IsRunning && !Mgr.IsFishing)
        {
            DrawGatheringLiveCard();
            ImGui.Spacing();
        }

        // Route selection cards (Mining vs Botany)
        if (BeginCard("##gather_routes"))
        {
            CardHeader("Route Selection", "16 built-in nodes each");

            if (Mgr.IsRunning) ImGui.BeginDisabled();
            if (ImGui.BeginTable("##modecards", 2, ImGuiTableFlags.SizingStretchSame))
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                DrawModeCard(GatheringMode.Mining, "Mining Route 1",
                    "Burst: R8, B8  ·  R6 Icetrap detour", SkillCaster.MinerJobId);

                ImGui.TableSetColumnIndex(1);
                DrawModeCard(GatheringMode.Botany, "Botany Route 1",
                    "Burst: P8, G8  ·  Near-node Auger", SkillCaster.BotanistJobId);

                ImGui.EndTable();
            }
            if (Mgr.IsRunning) ImGui.EndDisabled();
        }
        EndCard();

        ImGui.Spacing();

        // Firmament Score Card
        DrawScoreCard(ExpectedJobForMode(Cfg.Mode));

        ImGui.Spacing();

        // Options Card
        if (BeginCard("##gather_opts"))
        {
            CardHeader("Run Options");
            if (ImGui.BeginTable("##gopts", 2, ImGuiTableFlags.SizingStretchSame))
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                Toggle("Certify loot at Flotpassant", () => Cfg.EnableCertification, v => Cfg.EnableCertification = v,
                    "During each reinstance: Auto-submit + Request Inspection before shopping / re-entering.");
                ImGui.TableSetColumnIndex(1);
                Toggle("Auto-reinstance", () => Cfg.AutoReinstance, v => Cfg.AutoReinstance = v,
                    "Leave and re-enter the Diadem via Aurvael when the instance timer hits the limit.");

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                Toggle("Loop route indefinitely", () => Cfg.LoopRoute, v => Cfg.LoopRoute = v,
                    "Repeat the cycle indefinitely.");
                ImGui.TableSetColumnIndex(1);
                Toggle("Aetheromatic Auger", () => Cfg.UseAuger, v => Cfg.UseAuger = v,
                    "Shoot the Aetheromatic Auger at priority monsters (Icetrap first) after gathers and on the R6 detour.");
                ImGui.EndTable();
            }
        }
        EndCard();

        if (!Mgr.IsRunning)
        {
            ImGui.Spacing();
            DrawRouteStartFooter("Start Gathering##startg");
        }
    }

    private void DrawModeCard(GatheringMode mode, string title, string desc, uint jobId)
    {
        var selected = Cfg.Mode == mode;
        var score    = Mgr.GatherScore(jobId);

        ImGui.PushStyleColor(ImGuiCol.ChildBg, selected ? CardHiBg : HeaderBg);
        ImGui.PushStyleColor(ImGuiCol.Border,  selected ? Accent   : BorderCol);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 8));

        if (ImGui.BeginChild($"##mc_{mode}", new Vector2(-1, 64), true,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (ImGui.RadioButton(title, selected))
            {
                Cfg.Mode        = mode;
                _lastGatherMode = mode;
                var first = DiademData.RoutesFor(mode).FirstOrDefault();
                if (first != null) Cfg.SelectedRouteName = first.Name;
                Cfg.Save();
            }
            if (score >= 0)
            {
                var capped = Cfg.EnableScoreCap && score >= Cfg.MaxAccumulatedScore;
                var badge  = $"{score / 1000}k{(capped ? " ✓" : "")}";
                var w      = ImGui.CalcTextSize(badge).X;
                ImGui.SameLine();
                var target = ImGui.GetContentRegionMax().X - w;
                if (target > ImGui.GetCursorPosX()) ImGui.SetCursorPosX(target);
                ImGui.TextColored(capped ? Amber : Green, badge);
            }
            ImGui.TextDisabled(desc);
        }
        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(2);
    }

    private void DrawGatheringLiveCard()
    {
        if (BeginCard("##gather_live", HeaderBg, new Vector4(Green.X, Green.Y, Green.Z, 0.45f)))
        {
            CardHeader("Live Telemetry", Mgr.SelectedRoute()?.Name ?? "", Green);

            if (ImGui.BeginTable("##gkpis", 3, ImGuiTableFlags.SizingStretchSame))
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGui.TextDisabled("Current Step");
                ImGui.TextUnformatted(Mgr.PlaybackInfo);

                ImGui.TableSetColumnIndex(1);
                ImGui.TextDisabled("Gathers This Instance");
                var gText = $"{Mgr.GathersThisInstance:N0}";
                if (Mgr.InstanceElapsed is { TotalMinutes: >= 5 } ge && Mgr.GathersThisInstance > 0)
                {
                    if (Mgr.GathersThisInstance != _cachedGatherCount
                        || DateTime.UtcNow - _cachedGatherRateAt >= TimeSpan.FromMinutes(1))
                    {
                        _cachedGatherCount  = Mgr.GathersThisInstance;
                        _cachedGatherRateAt = DateTime.UtcNow;
                        _cachedGatherRate   = $"  (~{Mgr.GathersThisInstance / ge.TotalHours:N0}/hr)";
                    }
                    gText += _cachedGatherRate;
                }
                else
                {
                    _cachedGatherCount = -1;
                    _cachedGatherRate  = "";
                }
                ImGui.TextUnformatted(gText);

                ImGui.TableSetColumnIndex(2);
                ImGui.TextDisabled("Auger Gauge");
                var gauge = GameUiHelper.AugerGaugeValue();
                if (gauge >= 0)
                    ImGui.TextColored(gauge >= DiademData.AugerGaugeReady ? Green : Gray,
                        $"{gauge} / {DiademData.AugerGaugeReady}{(gauge >= DiademData.AugerGaugeReady ? " ✓" : "")}");
                else
                    ImGui.TextDisabled("—");

                ImGui.EndTable();
            }

            if (Mgr.CurrentState == BotState.FlyingToNode && !Mgr.NavReady)
            {
                ImGui.Spacing();
                var prog = Mgr.NavBuildProgress;
                ImGui.TextColored(Amber, prog >= 0
                    ? $"Waiting for navmesh build… {prog * 100f:F0}%"
                    : "Waiting for navmesh — is vnavmesh loaded?");
            }

            ImGui.Spacing();
            DrawRunningActionRow(isFishing: false);
        }
        EndCard();
    }

    // ════════════════════════════ Fishing Page ═══════════════════════════════

    private void DrawFishingPage()
    {
        if (Mgr.IsRunning && Mgr.IsFishing)
        {
            DrawFishingLiveCard();
            ImGui.Spacing();
        }

        var hole = DiademData.FishingHoleByLabel(Cfg.FishingHoleLabel);

        // Hole Selector Card
        if (BeginCard("##fish_hole"))
        {
            CardHeader("Fishing Hole", hole.HasBuiltInStands ? $"{hole.BuiltInStands!.Count} built-in stands" : "Sheet / manual stands",
                       hole.HasBuiltInStands ? Green : Gray);

            if (Mgr.IsRunning) ImGui.BeginDisabled();
            ImGui.SetNextItemWidth(220);
            if (ImGui.BeginCombo("##fhole", hole.Label))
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
            if (Mgr.IsRunning) ImGui.EndDisabled();

            ImGui.SameLine(0, 12);
            ImGui.TextUnformatted($"{hole.SpotName}  ·  {hole.PointsEach} pts / {hole.ScripsEach} scrips");

            ImGui.TextDisabled($"Target: {hole.TargetFish}");
            var baitCount = CachedBaitCount(hole, out var baitLabel);
            if (baitCount >= 0)
            {
                var baitCol = baitCount == 0 ? Red : (baitCount < 20 ? Amber : Green);
                ImGui.TextColored(baitCol,
                    baitCount == 0
                        ? $"{baitLabel}: 0 — restock bait!"
                        : $"{baitLabel}: {baitCount:N0} in bags");
            }
            else
            {
                ImGui.TextDisabled($"Bait: {hole.Bait}");
            }
            ImGui.TextDisabled($"Tug: {hole.Tug} ({hole.BiteWindow})  ·  {hole.UmbralWeather}: {hole.UmbralFish}");
        }
        EndCard();

        ImGui.Spacing();

        // Fisher Score Card
        DrawScoreCard(SkillCaster.FisherJobId);

        ImGui.Spacing();

        // Two-column: AutoHook Preset + Wariness Shuffle
        if (ImGui.BeginTable("##fish_cols", 2, ImGuiTableFlags.SizingStretchSame))
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            if (BeginCard("##fish_preset"))
            {
                var hasBuiltIn = DiademFishingPresets.HasBuiltIn(hole.Label);
                var isFisher   = (Plugin.ObjectTable.LocalPlayer?.ClassJob.RowId ?? 0) == SkillCaster.FisherJobId;
                var gathering  = isFisher ? ItemHelper.CurrentGatheringStat() : -1;
                string? statBadge = null;
                Vector4? statCol  = null;
                if (hasBuiltIn && Cfg.UseBuiltInAutoHookPreset && isFisher && gathering >= 0)
                {
                    var ok = gathering >= DiademFishingPresets.SweatfishMinGathering;
                    statBadge = $"{gathering:N0} / {DiademFishingPresets.SweatfishMinGathering:N0} {(ok ? "✓" : "!")}";
                    statCol   = ok ? Green : Red;
                }

                CardHeader("AutoHook Preset", statBadge, statCol);

                if (hasBuiltIn)
                {
                    Toggle("Use built-in temporary preset", () => Cfg.UseBuiltInAutoHookPreset, v => Cfg.UseBuiltInAutoHookPreset = v,
                        $"Feeds the bundled {hole.Label} preset into AutoHook as a temporary preset while fishing\n"
                        + $"and removes it on stop/exit. Requires {DiademFishingPresets.SweatfishMinGathering:N0}+ Gathering.");
                }

                if (hasBuiltIn && Cfg.UseBuiltInAutoHookPreset)
                {
                    if (!isFisher || gathering < 0)
                        ImGui.TextDisabled($"Requires {DiademFishingPresets.SweatfishMinGathering:N0}+ Gathering on Fisher.");
                    else if (gathering < DiademFishingPresets.SweatfishMinGathering)
                        ImGui.TextColored(Red, $"Need {DiademFishingPresets.SweatfishMinGathering:N0}+ Gathering (have {gathering:N0}).");
                    else
                        ImGui.TextDisabled("Temporary preset auto-removed on stop/exit.");
                }
                else
                {
                    ImGui.SetNextItemWidth(-1);
                    var preset = Cfg.AutoHookPreset;
                    if (ImGui.InputTextWithHint("##fpreset", "Exact AutoHook preset name", ref preset, 128))
                        Cfg.AutoHookPreset = preset;
                    if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(
                        "Exact, case-sensitive AutoHook preset name (trailing spaces count).");
                }
            }
            EndCard();

            ImGui.TableSetColumnIndex(1);
            if (BeginCard("##fish_wary"))
            {
                var spotCount = hole.HasBuiltInStands
                    ? $"{hole.BuiltInStands!.Count} built-in"
                    : $"{Cfg.GetShuffleSavedPoints(hole.Label).Count} recorded";
                CardHeader("Wariness Shuffle", spotCount);

                Toggle("Move when fish grow wary", () => Cfg.FishReposition, v => Cfg.FishReposition = v,
                    "Rotate to the next stand point on a timer to reset fish wariness.");
                if (Cfg.FishReposition)
                {
                    ImGui.SetNextItemWidth(-1);
                    int mins = Cfg.FishRepositionMinutes;
                    if (ImGui.SliderInt("##fwary", ref mins, 10, 90, "Move after %d min")) Cfg.FishRepositionMinutes = mins;
                    if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Observed at about 45 minutes in the Diadem.");
                }
            }
            EndCard();

            ImGui.EndTable();
        }

        ImGui.Spacing();

        // Reinstance / Certify options
        if (BeginCard("##fish_opts"))
        {
            CardHeader("Run Options");
            if (ImGui.BeginTable("##fopts", 2, ImGuiTableFlags.SizingStretchSame))
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                Toggle("Certify loot at Flotpassant", () => Cfg.EnableCertification, v => Cfg.EnableCertification = v,
                    "During each reinstance: Auto-submit + Request Inspection before shopping / re-entering.");
                ImGui.TableSetColumnIndex(1);
                Toggle("Auto-reinstance", () => Cfg.AutoReinstance, v => Cfg.AutoReinstance = v,
                    "Leave and re-enter the Diadem via Aurvael when the instance timer hits the limit.");
                ImGui.EndTable();
            }
        }
        EndCard();

        // Manual spots only for holes without built-in stands
        if (!hole.HasBuiltInStands)
        {
            ImGui.Spacing();
            var shuffleCount = Cfg.GetShuffleSavedPoints(hole.Label).Count;
            if (ImGui.CollapsingHeader($"Spots & Shuffle ({shuffleCount} recorded)##fspots"))
            {
                if (BeginCard("##fish_manual"))
                    DrawManualFishingSpots(hole);
                EndCard();
            }
        }

        if (!Mgr.IsRunning)
        {
            ImGui.Spacing();
            DrawRouteStartFooter("Start Fishing##startf");
        }
    }

    private void DrawFishingLiveCard()
    {
        if (BeginCard("##fish_live", HeaderBg, new Vector4(Green.X, Green.Y, Green.Z, 0.45f)))
        {
            var rodStatus = Mgr.FishRodStatus;
            CardHeader("Fishing Session", rodStatus, rodStatus == "AutoHook is driving" ? Green : Amber);

            if (ImGui.BeginTable("##fkpis", 3, ImGuiTableFlags.SizingStretchSame))
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGui.TextDisabled("Caught This Instance");
                ImGui.TextUnformatted($"{Mgr.FishCaught:N0}  (~{Mgr.FishCaught * Mgr.FishingHole.PointsEach:N0} pts)");

                ImGui.TableSetColumnIndex(1);
                ImGui.TextDisabled("Rate");
                if (Mgr.InstanceElapsed is { TotalMinutes: >= 5 } fe && Mgr.FishCaught > 0)
                {
                    if (Mgr.FishCaught != _cachedFishCount
                        || DateTime.UtcNow - _cachedFishRateAt >= TimeSpan.FromMinutes(1))
                    {
                        _cachedFishCount  = Mgr.FishCaught;
                        _cachedFishRateAt = DateTime.UtcNow;
                        var perHr = Mgr.FishCaught / fe.TotalHours;
                        _cachedFishRate = $"~{perHr:N0}/hr  (~{perHr * Mgr.FishingHole.PointsEach:N0} pts/hr)";
                    }
                    ImGui.TextUnformatted(_cachedFishRate);
                }
                else
                {
                    _cachedFishCount = -1;
                    _cachedFishRate  = "";
                    ImGui.TextDisabled("warming up…");
                }

                ImGui.TableSetColumnIndex(2);
                ImGui.TextDisabled("Stand Point");
                var where = Mgr.FishStandIndex == 0 ? "Main spot" : $"Shuffle spot {Mgr.FishStandIndex}";
                ImGui.TextUnformatted(where);

                ImGui.EndTable();
            }

            if (Cfg.FishReposition && Mgr.FishUntilShift is { } until && until > TimeSpan.Zero)
            {
                ImGui.Spacing();
                var total = TimeSpan.FromMinutes(Cfg.FishRepositionMinutes);
                var frac  = total.TotalSeconds > 0 ? 1f - (float)(until.TotalSeconds / total.TotalSeconds) : 0f;
                DrawBar(frac, Cyan, $"Next wariness shuffle in {(int)until.TotalMinutes}m {until.Seconds:D2}s", 16f);
            }

            ImGui.Spacing();
            DrawRunningActionRow(isFishing: true);
        }
        EndCard();
    }

    private void DrawRunningActionRow(bool isFishing)
    {
        if (ImGui.BeginTable("##runbtns", 4, ImGuiTableFlags.SizingStretchSame))
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            if (Mgr.IsPaused) { if (AccentButton("Resume##res", GoBtn, new Vector2(-1, 0)))   Mgr.Resume(); }
            else              { if (AccentButton("Pause##pau",  WarnBtn, new Vector2(-1, 0))) Mgr.Pause();  }

            ImGui.TableSetColumnIndex(1);
            if (AccentButton(isFishing ? "Re-approach##skip" : "Skip Node##skip", ActionBtn, new Vector2(-1, 0)))
                Mgr.SkipCurrentNode();

            ImGui.TableSetColumnIndex(2);
            if (AccentButton("Reinstance##fri", WarnBtn, new Vector2(-1, 0)))
                Mgr.TriggerReinstance();

            ImGui.TableSetColumnIndex(3);
            if (AccentButton("Stop##stop", StopBtn, new Vector2(-1, 0)))
                Mgr.Stop();

            ImGui.EndTable();
        }
    }

    private void DrawScoreCard(uint jobId)
    {
        var score = Mgr.GatherScore(jobId);
        if (BeginCard($"##score_{jobId}"))
        {
            var jobName = GatherJobName(jobId);
            if (score >= 0)
            {
                var capped = Cfg.EnableScoreCap && score >= Cfg.MaxAccumulatedScore;
                var frac   = Cfg.MaxAccumulatedScore > 0 ? (float)score / Cfg.MaxAccumulatedScore : 0f;
                CardHeader($"{jobName} Firmament Score",
                    $"{score:N0} / {Cfg.MaxAccumulatedScore:N0}{(capped ? " (Capped)" : $" ({Math.Min(100, (int)(frac * 100))}%)")}",
                    capped ? Amber : Green);
                DrawBar(frac, capped ? Amber : Accent, "", 8f);
            }
            else
            {
                CardHeader($"{jobName} Firmament Score", "Not read yet", Gray);
                ImGui.TextDisabled("Score updates automatically after your next Flotpassant certification.");
            }
        }
        EndCard();
    }

    private bool CanStartCurrentRoute(out string? blockReason)
    {
        blockReason = null;
        if (Cft.IsRunning)
        {
            blockReason = "Stop the Crafting/Shop loop before starting.";
            return false;
        }
        if (!Mgr.NavmeshAvailable)
        {
            blockReason = "vnavmesh not connected.";
            return false;
        }

        if (Cfg.Mode == GatheringMode.Fishing)
        {
            var hole       = DiademData.FishingHoleByLabel(Cfg.FishingHoleLabel);
            var useBuiltIn = Cfg.UseBuiltInAutoHookPreset && DiademFishingPresets.HasBuiltIn(hole.Label);
            var hasPreset  = useBuiltIn || !string.IsNullOrWhiteSpace(Cfg.AutoHookPreset);
            var curJob     = Plugin.ObjectTable.LocalPlayer?.ClassJob.RowId ?? 0;
            var isFisher   = curJob == SkillCaster.FisherJobId;
            var gathering  = useBuiltIn && isFisher ? ItemHelper.CurrentGatheringStat() : -1;
            var lowGather  = useBuiltIn && isFisher && gathering >= 0 && gathering < DiademFishingPresets.SweatfishMinGathering;

            if (!Mgr.AutoHookAvailable) { blockReason = "AutoHook not loaded — it does the fishing."; return false; }
            if (lowGather)              { blockReason = $"Need {DiademFishingPresets.SweatfishMinGathering:N0}+ Gathering for built-in Sweatfish (have {gathering:N0})."; return false; }
            if (!hasPreset)             { blockReason = "Set the AutoHook preset name first."; return false; }
            return true;
        }

        var route = Mgr.SelectedRoute();
        if (route == null || !route.IsReady(Cfg))
        {
            blockReason = "Selected route is not ready.";
            return false;
        }
        return true;
    }

    private void DrawRouteStartFooter(string buttonLabel)
    {
        var canStart = CanStartCurrentRoute(out var reason);
        if (!canStart) ImGui.BeginDisabled();
        if (AccentButton(buttonLabel, GoBtn, new Vector2(-1, 34))) Mgr.Start();
        if (!canStart) ImGui.EndDisabled();

        if (reason != null)
        {
            ImGui.TextColored(Red, reason);
            return;
        }

        var curJob  = Plugin.ObjectTable.LocalPlayer?.ClassJob.RowId ?? 0;
        var wantJob = ExpectedJobForMode(Cfg.Mode);
        if (curJob != 0 && wantJob != 0 && curJob != wantJob)
            ImGui.TextColored(Amber, $"Heads up: switch to {GatherJobName(wantJob)} before starting.");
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
            if (ImGui.Button("Clear##frecclr")) { Cfg.ClearFishingSpot(hole.Label); Cfg.Save(); }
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
            "Stand further down the island where you can still cast into this hole and press this.\n"
            + "Spots are picked randomly on start and wariness shuffles.");

        ImGui.SameLine();
        ImGui.TextDisabled(points.Count == 0 ? "none recorded — won't move" : $"{points.Count} recorded");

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
            var dist = me2 is { } m ? $" · {Vector3.Distance(m, p.ToVector3()):F0}y from you" : "";
            ImGui.TextDisabled($"spot {i + 1}: <{p.X:F1}, {p.Y:F1}, {p.Z:F1}>{facing}{dist}");
        }

        if (remove is { } r && Cfg.FishingShufflePoints.TryGetValue(hole.Label, out var list))
        {
            list.RemoveAt(r);
            Cfg.Save();
        }
    }

    // ═══════════════════════════ Crafting Page ═══════════════════════════════

    private void DrawCraftingPage()
    {
        if (BeginCard("##craft_status"))
        {
            CardHeader("Kupo of Fortune Progress",
                $"{Cft.TurnInsTotal} total turn-ins", Gray);

            var frac = Cfg.KupoEveryTurnIns > 0
                ? (float)Cft.TurnInsSinceKupo / Cfg.KupoEveryTurnIns
                : 0f;
            DrawBar(frac, Accent, $"{Cft.TurnInsSinceKupo} / {Cfg.KupoEveryTurnIns} turn-ins to Lizbeth", 18f);

            if (Cft.IsRunning)
            {
                ImGui.Spacing();
                ImGui.TextColored(Green, $"Active: {Cft.StatusLabel}");
                ImGui.SameLine();
                ImGui.TextDisabled($"· {Cft.CurrentGoalName}");
            }
        }
        EndCard();

        ImGui.Spacing();

        if (BeginCard("##craft_queue"))
        {
            CardHeader("Collectable Queue", "Top-to-bottom priority");
            DrawCraftGoals(Cft);
        }
        EndCard();

        ImGui.Spacing();
        DrawCraftControls(Cft);
    }

    private void DrawCraftGoals(CraftingManager cm)
    {
        var onColW     = MathF.Max(32f, CheckboxWidth + 8f);
        var actionColW = SmallButtonWidth("↑") + SmallButtonWidth("↓") + SmallButtonWidth("×") + 10f;
        var locked     = Cft.IsRunning;
        if (locked) ImGui.BeginDisabled();

        if (ImGui.BeginTable("##craftgoals", 5,
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
        {
            ImGui.TableSetupColumn("On",          ImGuiTableColumnFlags.WidthFixed, onColW);
            ImGui.TableSetupColumn("Collectable", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Batch",       ImGuiTableColumnFlags.WidthFixed, 60);
            ImGui.TableSetupColumn("Have",        ImGuiTableColumnFlags.WidthFixed, 48);
            ImGui.TableSetupColumn("",            ImGuiTableColumnFlags.WidthFixed, actionColW);
            ImGui.TableHeadersRow();

            int removeAt = -1;
            int moveUp   = -1;
            int moveDown = -1;
            var artisanal = ItemHelper.ArtisanalCollectables();
            for (int i = 0; i < Cfg.CraftGoals.Count; i++)
            {
                var g = Cfg.CraftGoals[i];
                ImGui.PushID(i);
                ImGui.TableNextRow();

                ImGui.TableSetColumnIndex(0);
                CenterNext(CheckboxWidth);
                bool on = g.Enabled;
                if (ImGui.Checkbox("##con", ref on)) { g.Enabled = on; Cfg.Save(); }

                ImGui.TableSetColumnIndex(1);
                ImGui.SetNextItemWidth(-1);
                var preview = string.IsNullOrWhiteSpace(g.ItemName)
                    ? "(pick a collectable)"
                    : $"{ClassName(ItemHelper.ResolveRecipe(g.ItemName).JobId)}: {Short(g.ItemName)}";
                if (ImGui.BeginCombo("##cname", preview))
                {
                    foreach (var (aName, aJob) in artisanal)
                        if (ImGui.Selectable($"{ClassName(aJob)}: {Short(aName)}", aName == g.ItemName))
                        { g.ItemName = aName; Cfg.Save(); }
                    ImGui.EndCombo();
                }

                ImGui.TableSetColumnIndex(2);
                ImGui.SetNextItemWidth(-1);
                int batch = g.Batch;
                if (ImGui.InputInt("##cbatch", ref batch, 0)) g.Batch = Math.Max(1, batch);
                if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();

                ImGui.TableSetColumnIndex(3);
                var have = string.IsNullOrWhiteSpace(g.ItemName) ? -1 : CachedItemCount(g.ItemName);
                ImGui.TextColored(have >= g.Batch && g.Batch > 0 ? Green : Gray, have >= 0 ? have.ToString() : "—");
                if (!string.IsNullOrWhiteSpace(g.ItemName) && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                {
                    var (_, gj) = ItemHelper.ResolveRecipe(g.ItemName);
                    var sc = cm.LastScore(gj);
                    if (sc >= 0) ImGui.SetTooltip($"{ClassName(gj)} score: {sc:N0} / {Cfg.MaxAccumulatedScore:N0}");
                }

                ImGui.TableSetColumnIndex(4);
                if (i == 0) ImGui.BeginDisabled();
                if (ImGui.SmallButton("↑##cup")) moveUp = i;
                if (i == 0) ImGui.EndDisabled();
                ImGui.SameLine(0, 3);
                if (i == Cfg.CraftGoals.Count - 1) ImGui.BeginDisabled();
                if (ImGui.SmallButton("↓##cdn")) moveDown = i;
                if (i == Cfg.CraftGoals.Count - 1) ImGui.EndDisabled();
                ImGui.SameLine(0, 3);
                if (ImGui.SmallButton("×##cdel")) removeAt = i;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Remove");

                ImGui.PopID();
            }
            ImGui.EndTable();
            if (!locked)
            {
                if (removeAt >= 0) { Cfg.CraftGoals.RemoveAt(removeAt); Cfg.Save(); }
                else if (moveUp > 0) { Swap(Cfg.CraftGoals, moveUp, moveUp - 1); Cfg.Save(); }
                else if (moveDown >= 0 && moveDown + 1 < Cfg.CraftGoals.Count) { Swap(Cfg.CraftGoals, moveDown, moveDown + 1); Cfg.Save(); }
            }
        }

        ImGui.Spacing();
        if (AccentButton("+ Add##addcraft", ActionBtn, new Vector2(90, 0)))
        { Cfg.CraftGoals.Add(new Configuration.CraftGoal()); Cfg.Save(); }
        ImGui.SameLine();
        if (AccentButton("Add All Classes##addall", ActionBtn, new Vector2(140, 0)))
        {
            foreach (var (aName, _) in ItemHelper.ArtisanalCollectables())
                if (!Cfg.CraftGoals.Any(g => g.ItemName == aName))
                    Cfg.CraftGoals.Add(new Configuration.CraftGoal { ItemName = aName });
            Cfg.Save();
        }
        if (locked) ImGui.EndDisabled();
    }

    private void DrawCraftControls(CraftingManager cm)
    {
        if (cm.IsRunning)
        {
            if (cm.CurrentState == CraftState.AwaitKupo &&
                AccentButton("Continue (skip kupo)##kupocont", ActionBtn, new Vector2(-1, 0)))
                cm.ContinueFromKupo();

            if (AccentButton("Stop Crafting##craftstop", StopBtn, new Vector2(-1, 34))) cm.Stop();
            return;
        }

        var routeBusy = Mgr.IsRunning;
        var canCraft  = !routeBusy && cm.ArtisanAvailable && cm.NavmeshAvailable;
        var canKupo   = !routeBusy && cm.NavmeshAvailable;

        var avail = ImGui.GetContentRegionAvail().X;
        var kupoW = 150f;
        var mainW = MathF.Max(120f, avail - kupoW - 8f);

        if (!canCraft) ImGui.BeginDisabled();
        if (AccentButton("Start Crafting##craftstart", GoBtn, new Vector2(mainW, 34))) cm.Start();
        if (!canCraft) ImGui.EndDisabled();

        ImGui.SameLine();

        if (!canKupo) ImGui.BeginDisabled();
        if (AccentButton("Play Kupo Now##kuponow", ActionBtn, new Vector2(kupoW, 34))) cm.ForceKupo();
        if (!canKupo) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Walk to Lizbeth and play kupo cards once, then stop.");

        if (routeBusy)                 ImGui.TextColored(Amber, "Stop the Route/Fishing loop first.");
        else if (!cm.NavmeshAvailable) ImGui.TextColored(Red,   "vnavmesh not connected.");
        else if (!cm.ArtisanAvailable) ImGui.TextColored(Red,   "Artisan not connected.");
    }

    // ═════════════════════════════ Shop Page ═════════════════════════════════

    private void DrawShopPage()
    {
        if (BeginCard("##shop_scrip"))
        {
            var scrips = _cachedScrips;
            long finiteCost = 0;
            foreach (var g in Cfg.PurchaseGoals)
            {
                if (g.Enabled && !g.KeepBuying && g.Target > 0 && !string.IsNullOrWhiteSpace(g.ItemName))
                    finiteCost += (long)g.Target * ShopCatalog.PriceOf(g.ItemName);
            }

            CardHeader("Skybuilders' Scrips",
                finiteCost > 0 ? $"{finiteCost:N0} needed for finite goals" : "No finite goals remaining",
                Gray);

            var frac    = scrips >= 0 ? scrips / 10_000f : 0f;
            var barCol  = scrips >= Cfg.ScripDumpAt ? Red : Green;
            var overlay = scrips >= 0 ? $"{scrips:N0} / 10,000" : "—";
            var barPos  = ImGui.GetCursorScreenPos();
            var barW    = ImGui.GetContentRegionAvail().X;
            DrawBar(frac, barCol, overlay, 18f);

            // Draw threshold marker tick on the scrip bar
            if (Cfg.EnableShopping)
            {
                var tickX = barPos.X + barW * Math.Clamp(Cfg.ScripDumpAt / 10_000f, 0f, 1f);
                ImGui.GetWindowDrawList().AddLine(
                    new Vector2(tickX, barPos.Y),
                    new Vector2(tickX, barPos.Y + 18f),
                    ImGui.ColorConvertFloat4ToU32(Amber), 2f);
            }

            ImGui.Spacing();
            Toggle("Auto-spend scrips at Enie", () => Cfg.EnableShopping, v => Cfg.EnableShopping = v,
                "After gathering turn-ins and crafting turn-ins, buy the goals below at Enie.");

            if (Cfg.EnableShopping)
            {
                ImGui.SameLine(0, 16);
                ImGui.SetNextItemWidth(-1);
                int dump = Cfg.ScripDumpAt;
                if (ImGui.SliderInt("##dumpat", ref dump, 5000, 9800, "Spend at %d"))
                    Cfg.ScripDumpAt = (dump / 100) * 100;
                if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(
                    "Only walk to Enie once scrips reach this. Applies to both crafting and certification turn-ins.");
            }
        }
        EndCard();

        ImGui.Spacing();

        if (BeginCard("##shop_goals"))
        {
            CardHeader("Purchase Goals", "Top-to-bottom priority · sink runs last");

            var shopLocked = Cft.IsRunning || (Mgr.IsRunning && Mgr.CurrentState == BotState.ReinstanceShopping);
            if (shopLocked) ImGui.BeginDisabled();

            var onColW     = MathF.Max(32f, CheckboxWidth + 8f);
            var keepColW   = MathF.Max(84f, ImGui.CalcTextSize("Keep Buying").X + 12f);
            var actionColW = SmallButtonWidth("↑") + SmallButtonWidth("↓") + SmallButtonWidth("×") + 10f;

            if (ImGui.BeginTable("##goals", 5,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
            {
                ImGui.TableSetupColumn("On",          ImGuiTableColumnFlags.WidthFixed, onColW);
                ImGui.TableSetupColumn("Item",        ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("To Buy",      ImGuiTableColumnFlags.WidthFixed, 64);
                ImGui.TableSetupColumn("Keep Buying", ImGuiTableColumnFlags.WidthFixed, keepColW);
                ImGui.TableSetupColumn("",            ImGuiTableColumnFlags.WidthFixed, actionColW);
                ImGui.TableHeadersRow();

                int removeAt = -1;
                int moveUp   = -1;
                int moveDown = -1;
                for (int i = 0; i < Cfg.PurchaseGoals.Count; i++)
                {
                    var g = Cfg.PurchaseGoals[i];
                    ImGui.PushID(i);
                    ImGui.TableNextRow();

                    ImGui.TableSetColumnIndex(0);
                    CenterNext(CheckboxWidth);
                    bool on = g.Enabled;
                    if (ImGui.Checkbox("##on", ref on)) { g.Enabled = on; Cfg.Save(); }

                    ImGui.TableSetColumnIndex(1);
                    ImGui.SetNextItemWidth(-1);
                    var itemPreview = string.IsNullOrWhiteSpace(g.ItemName) ? "(pick an item)" : g.ItemName;
                    if (ImGui.BeginCombo("##name", itemPreview))
                    {
                        if (ImGui.IsWindowAppearing())
                        {
                            _shopFilter = "";
                            ImGui.SetKeyboardFocusHere();
                        }
                        ImGui.SetNextItemWidth(-1);
                        ImGui.InputTextWithHint("##sfilt", "Filter items…", ref _shopFilter, 64);
                        ImGui.Separator();

                        var hasFilter = !string.IsNullOrWhiteSpace(_shopFilter);
                        for (int shop = 0; shop < Configuration.ShopNames.Length; shop++)
                        {
                            var items = ShopCatalog.ForShop(shop);
                            var printedHeader = false;
                            foreach (var e in items)
                            {
                                if (hasFilter && !e.Name.Contains(_shopFilter, StringComparison.OrdinalIgnoreCase))
                                    continue;
                                if (!printedHeader)
                                {
                                    printedHeader = true;
                                    ImGui.TextDisabled($"------ {Configuration.ShopNames[shop]} ------");
                                }
                                if (ImGui.Selectable($"{e.Name}  ({e.Price:N0})##{e.Shop}_{e.Name}", e.Name == g.ItemName))
                                { g.ItemName = e.Name; g.Shop = e.Shop; Cfg.Save(); }
                            }
                        }
                        ImGui.EndCombo();
                    }
                    if (!string.IsNullOrWhiteSpace(g.ItemName) && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    {
                        var price    = ShopCatalog.PriceOf(g.ItemName);
                        var bulk     = ShopCatalog.IsBulk(g.ItemName);
                        var shopName = g.Shop >= 0 && g.Shop < Configuration.ShopNames.Length
                            ? Configuration.ShopNames[g.Shop] : "?";
                        ImGui.SetTooltip($"{shopName}  ·  "
                            + (price > 0 ? $"{price:N0} scrips each" : "price not recorded yet")
                            + (bulk ? "  ·  buy in bulk" : "  ·  one at a time"));
                    }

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
                        if (ImGui.InputInt("##tgt", ref tgt, 0)) g.Target = Math.Max(0, tgt);
                        if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(g.Target > 0 ? $"{g.Target} left to buy — counts down as it buys."
                                                          : "Done. Set a number to buy more.");
                    }

                    ImGui.TableSetColumnIndex(3);
                    CenterNext(CheckboxWidth);
                    bool keep = g.KeepBuying;
                    if (ImGui.Checkbox("##keep", ref keep))
                    {
                        g.KeepBuying = keep;
                        if (keep)
                            foreach (var other in Cfg.PurchaseGoals)
                                if (!ReferenceEquals(other, g)) other.KeepBuying = false;
                        Cfg.Save();
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Keep buying this forever (ignores the count) so leftover scrips never cap.\n"
                                       + "Only one item can be the sink — setting it here clears the others.");

                    ImGui.TableSetColumnIndex(4);
                    if (i == 0) ImGui.BeginDisabled();
                    if (ImGui.SmallButton("↑##sup")) moveUp = i;
                    if (i == 0) ImGui.EndDisabled();
                    ImGui.SameLine(0, 3);
                    if (i == Cfg.PurchaseGoals.Count - 1) ImGui.BeginDisabled();
                    if (ImGui.SmallButton("↓##sdn")) moveDown = i;
                    if (i == Cfg.PurchaseGoals.Count - 1) ImGui.EndDisabled();
                    ImGui.SameLine(0, 3);
                    if (ImGui.SmallButton("×##del")) removeAt = i;
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Remove");

                    ImGui.PopID();
                }
                ImGui.EndTable();
                if (!shopLocked)
                {
                    if (removeAt >= 0) { Cfg.PurchaseGoals.RemoveAt(removeAt); Cfg.Save(); }
                    else if (moveUp > 0) { Swap(Cfg.PurchaseGoals, moveUp, moveUp - 1); Cfg.Save(); }
                    else if (moveDown >= 0 && moveDown + 1 < Cfg.PurchaseGoals.Count) { Swap(Cfg.PurchaseGoals, moveDown, moveDown + 1); Cfg.Save(); }
                }
            }

            ImGui.Spacing();
            if (AccentButton("+ Add Goal##addgoal", ActionBtn, new Vector2(120, 0)))
            { Cfg.PurchaseGoals.Add(new Configuration.PurchaseGoal()); Cfg.Save(); }
            if (shopLocked) ImGui.EndDisabled();
        }
        EndCard();

        ImGui.Spacing();
        if (Cft.IsRunning && Cft.CurrentState == CraftState.Shopping)
        {
            if (AccentButton("Stop Shopping##shopstop", StopBtn, new Vector2(-1, 34))) Cft.Stop();
        }
        else
        {
            var inFirmament = Plugin.ClientState.TerritoryType == DiademData.FirmamentTerritoryId;
            var canShop     = inFirmament && !Mgr.IsRunning && !Cft.IsRunning
                           && Cft.NavmeshAvailable && ShopGoals.AnyPending(Cfg);
            if (!canShop) ImGui.BeginDisabled();
            if (AccentButton("Spend Scrips Now (Enie)##shopnow", GoBtn, new Vector2(-1, 34))) Cft.ForceShop();
            if (!canShop) ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(inFirmament
                    ? "Walk to Enie and spend scrips on your enabled goals right now, then stop."
                    : "Go to the Firmament to spend scrips at Enie.");
        }
    }

    // ═══════════════════════════ Settings Page ═══════════════════════════════

    private void DrawSettingsPage()
    {
        if (ImGui.BeginTable("##set_grid", 2, ImGuiTableFlags.SizingStretchSame))
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            if (BeginCard("##set_routes"))
            {
                CardHeader("Routes & Timing");

                ImGui.SetNextItemWidth(-1);
                int radius = Cfg.NodeSearchRadius;
                if (ImGui.SliderInt("##nsr", ref radius, 5, 60, "Node search radius: %d y")) Cfg.NodeSearchRadius = radius;
                if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("How far from a waypoint to look for the spawned node.");

                ImGui.SetNextItemWidth(-1);
                int gp = Cfg.BountifulMinGp;
                if (ImGui.SliderInt("##gp", ref gp, 100, 1000, "Bountiful min GP: %d")) Cfg.BountifulMinGp = gp;
                if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Cast Bountiful only above this GP — banks the rest for burst nodes.");

                if (Cfg.AutoReinstance)
                {
                    ImGui.SetNextItemWidth(-1);
                    int mins = Cfg.ReinstanceMinutes;
                    if (ImGui.SliderInt("##remins", ref mins, 30, 175, "Reinstance after: %d min")) Cfg.ReinstanceMinutes = mins;
                    if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Diadem cap is 3h — 150 min leaves margin.");
                }
            }
            EndCard();

            ImGui.TableSetColumnIndex(1);
            if (BeginCard("##set_repair"))
            {
                var worst = CachedWorstGear();
                CardHeader("Gear Repair", worst >= 0 ? $"Lowest: {worst}%" : "—",
                           worst >= 0 ? (worst < Cfg.RepairThreshold ? Red : Green) : Gray);

                if (worst >= 0)
                    DrawBar(worst / 100f, worst < Cfg.RepairThreshold ? Red : Green, "", 8f);

                ImGui.Spacing();
                Toggle("Repair gear between instances", () => Cfg.EnableRepair, v => Cfg.EnableRepair = v,
                    "On the way back into the Diadem, repair with dark matter if any equipped piece is worn.");

                if (Cfg.EnableRepair)
                {
                    ImGui.SetNextItemWidth(-1);
                    int pct = Cfg.RepairThreshold;
                    if (ImGui.SliderInt("##repairpct", ref pct, 10, 99, "Repair below: %d%%")) Cfg.RepairThreshold = pct;
                    if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
                }
            }
            EndCard();

            ImGui.EndTable();
        }

        ImGui.Spacing();

        if (BeginCard("##set_craft"))
        {
            CardHeader("Crafting & Score Cap");

            if (ImGui.BeginTable("##scraft_grid", 2, ImGuiTableFlags.SizingStretchSame))
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGui.SetNextItemWidth(-1);
                int kEvery = Cfg.KupoEveryTurnIns;
                if (ImGui.SliderInt("##kupon", ref kEvery, 5, 50, "Kupo every %d turn-ins")) Cfg.KupoEveryTurnIns = kEvery;
                if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();

                ImGui.TableSetColumnIndex(1);
                ImGui.SetNextItemWidth(-1);
                int kFloor = Cfg.KupoVoucherFloor;
                if (ImGui.SliderInt("##kupofloor", ref kFloor, 0, 9, "Keep %d vouchers")) Cfg.KupoVoucherFloor = kFloor;
                if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Stop playing kupo cards once this many vouchers remain (0 = spend all).");

                ImGui.EndTable();
            }

            ImGui.Spacing();
            Toggle("Stop at class score cap", () => Cfg.EnableScoreCap, v => Cfg.EnableScoreCap = v,
                "Skip turn-ins and stop gathering for a class once its accumulated score reaches the cap below.");

            if (Cfg.EnableScoreCap)
            {
                ImGui.SameLine(0, 16);
                ImGui.SetNextItemWidth(-1);
                int max = Cfg.MaxAccumulatedScore;
                if (ImGui.SliderInt("##maxscore", ref max, 100_000, 1_000_000, "Cap: %d")) Cfg.MaxAccumulatedScore = max;
                if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
            }
        }
        EndCard();

        ImGui.Spacing();

        if (BeginCard("##set_logout"))
        {
            CardHeader("Auto-Logout", Cfg.AutoLogoutOnFinish ? $"After {Cfg.AutoLogoutDelayMinutes} min" : "Disabled",
                       Cfg.AutoLogoutOnFinish ? Amber : Gray);

            Toggle("Log out when finished (out of bait, 500k cap, or out of crafts)",
                () => Cfg.AutoLogoutOnFinish, v => Cfg.AutoLogoutOnFinish = v,
                "When a run stops because bait ran out, the class hit its score cap, or no crafts remain,\n"
                + "wait the delay below, leave the Diadem if inside, and log out to the title screen.");

            if (Cfg.AutoLogoutOnFinish)
            {
                ImGui.SetNextItemWidth(240);
                int delay = Cfg.AutoLogoutDelayMinutes;
                if (ImGui.SliderInt("##logoutdelay", ref delay, 1, 30, "Wait %d min before logout"))
                    Cfg.AutoLogoutDelayMinutes = delay;
                if (ImGui.IsItemDeactivatedAfterEdit()) Cfg.Save();
            }
        }
        EndCard();

        ImGui.Spacing();

        if (BeginCard("##set_diag"))
        {
            var lvl = DiagnosticsReport.LogLevelName(DiagnosticsReport.DalamudLogLevel());
            CardHeader("Troubleshooting & Diagnostics", $"Log level: {lvl}",
                       DiagnosticsReport.DebugCaptured ? Green : Amber);

            if (!DiagnosticsReport.DebugCaptured)
                ImGui.TextColored(Amber, $"Dalamud log level is {lvl} — set to Debug for full detail.");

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
                ImGui.SetTooltip("Saves this plugin's recent log lines and settings next to the plugin config and copies the path.");

            if (_lastReportPath != null)
            {
                ImGui.SameLine();
                if (AccentButton("Open Folder##openlog", ActionBtn, new Vector2(110, 0)))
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
                ImGui.TextColored(Green, "Report saved — path copied to clipboard.");
            }
        }
        EndCard();
    }

    // ── Small helpers ────────────────────────────────────────────────────────

    private static uint ExpectedJobForMode(GatheringMode mode) => mode switch
    {
        GatheringMode.Mining  => SkillCaster.MinerJobId,
        GatheringMode.Botany  => SkillCaster.BotanistJobId,
        GatheringMode.Fishing => SkillCaster.FisherJobId,
        _                     => 0u,
    };

    private static string GatherJobName(uint jobId) => jobId switch
    {
        SkillCaster.MinerJobId    => "Miner",
        SkillCaster.BotanistJobId => "Botanist",
        SkillCaster.FisherJobId   => "Fisher",
        _                         => "?",
    };

    private static void Swap<T>(List<T> list, int a, int b) => (list[a], list[b]) = (list[b], list[a]);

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
}
