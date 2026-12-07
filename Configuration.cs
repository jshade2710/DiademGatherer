using System.Numerics;
using Dalamud.Configuration;
using Dalamud.Plugin;

namespace DiademGatherer;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 3;

    // Category currently selected in the UI (filters which routes are shown).
    public GatheringMode Mode { get; set; } = GatheringMode.Mining;

    // Name of the route the user has selected to run / record.
    public string SelectedRouteName { get; set; } = "Mining Route 1";

    // Recorded world-space positions:  routeName  →  ( label → position ).
    public Dictionary<string, Dictionary<string, SavedVector3>> RecordedNodes { get; set; } = new();

    // Native gathering: a recorded waypoint is only one of the spots a node can
    // spawn, so at each waypoint we look for a real gathering node within this
    // many yalms of the recorded position. None found → the node isn't up here
    // this cycle, skip it.
    public int NodeSearchRadius { get; set; } = 30;

    // Learned approach spots, keyed by the node's own (rounded) world position:
    // wherever we were standing when a node actually opened is, by definition, a
    // spot that works. Reusing them beats pathing at the node itself, whose raw
    // position is often not a walkable point (nodes sunk in pits or terrain).
    // This is our equivalent of GBR's node-offset table, built from real runs.
    //
    // We keep SEVERAL spots per node and pick one at random each visit — the same
    // thing GBR's AutoOffsets.TryGetRandomOffset does. Standing on the identical
    // pixel every lap is what makes a route look automated.
    public Dictionary<string, List<SavedVector3>> LearnedNodeSpotSets { get; set; } = new();

    public static string NodeSpotKey(System.Numerics.Vector3 nodePos)
        => $"{nodePos.X:F0}:{nodePos.Y:F0}:{nodePos.Z:F0}";

    // Anti-cap: on normal nodes, cast Bountiful Yield II / Bountiful Harvest II
    // only when current GP is at or above this, banking the rest for burst nodes.
    public int BountifulMinGp { get; set; } = 550;

    // After each gather, fire the Aetheromatic Auger at priority monsters
    // (botany drops, Icetraps first — see DiademData.AugerPriority).
    public bool UseAuger { get; set; } = true;

    // ── Fishing (Diadem skyfishing, driven by AutoHook) ───────────────────────
    // Which grade-4 hole to park on; see DiademData.FishingHoles.
    public string FishingHoleLabel { get; set; } = "Sweatfish";

    // Feed the plugin's bundled preset for the selected Diadem hole into
    // AutoHook as a temporary (anonymous) preset via IPC, and delete it on
    // stop/exit. When off, uses the manual AutoHookPreset name below.
    public bool UseBuiltInAutoHookPreset { get; set; } = true;

    // The AutoHook preset that actually fishes (used when UseBuiltInAutoHookPreset
    // is off). AutoHook matches this EXACTLY and case-sensitively, and does not
    // trim it, so a preset whose name carries doubled or trailing spaces has to
    // be reproduced character for character.
    public string AutoHookPreset { get; set; } = "Diadem Sweatfish";

    // Fish grow wary of a fisher who never moves, and the bite rate falls off.
    // Shifting a few yalms resets it. Measured at roughly 45 minutes in the
    // Diadem, which is three shuffles inside one 150-minute instance.
    public int  FishRepositionMinutes { get; set; } = 45;
    public bool FishReposition        { get; set; } = true;

    // Normally the hole's world position comes from the game's own FishingSpot
    // sheet. This is the override for when that lookup can't find it (a renamed
    // place name on a non-English client, or a sheet shape we didn't expect):
    // stand in the hole, press Record, and we'll fly to that instead.
    public Dictionary<string, SavedVector3> RecordedFishingSpots { get; set; } = new();

    // When the main spot comes from the FishingSpot sheet (no manual override),
    // remember the exact edge position + verified heading once a cast actually
    // succeeds there, so returning from a shuffle or reinstance goes straight to
    // the proven spot and angle without re-inching.
    public Dictionary<string, SavedVector3> LearnedFishingMainSpots { get; set; } = new();

    public bool TryGetFishingSpot(string label, out Vector3 pos)
    {
        pos = Vector3.Zero;
        if (!RecordedFishingSpots.TryGetValue(label, out var saved)) return false;
        pos = saved.ToVector3();
        return true;
    }

    public SavedVector3? GetRecordedFishingSpot(string label)
        => RecordedFishingSpots.TryGetValue(label, out var saved) ? saved : null;

    public void SetFishingSpot(string label, Vector3 pos, float? heading = null, bool verified = false)
    {
        RecordedFishingSpots[label] = new SavedVector3(pos, heading, verified);
        LearnedFishingMainSpots.Remove(label);
    }

    public void ClearFishingSpot(string label)
    {
        RecordedFishingSpots.Remove(label);
        LearnedFishingMainSpots.Remove(label);
    }

    // Extra places along the island that also fish the hole, recorded by hand.
    // The wariness shuffle rotates through these. A few yalms either side of the
    // main spot turned out NOT to reset the fish — you have to move well down
    // the island — and where the island's other fishable ground is can't be
    // read off any sheet, so it comes from standing there and pressing a button.
    public Dictionary<string, List<SavedVector3>> FishingShufflePoints { get; set; } = new();

    public List<Vector3> GetShufflePoints(string label)
        => FishingShufflePoints.TryGetValue(label, out var list)
            ? list.Select(p => p.ToVector3()).ToList()
            : new List<Vector3>();

    public IReadOnlyList<SavedVector3> GetShuffleSavedPoints(string label)
        => FishingShufflePoints.TryGetValue(label, out var list)
            ? list
            : Array.Empty<SavedVector3>();

    public void AddShufflePoint(string label, Vector3 pos, float? heading = null, bool verified = false)
    {
        if (!FishingShufflePoints.TryGetValue(label, out var list))
            FishingShufflePoints[label] = list = new List<SavedVector3>();
        list.Add(new SavedVector3(pos, heading, verified));
    }

    public SavedVector3? GetStandMetadata(string label, int standIndex)
    {
        if (standIndex <= 0)
        {
            if (RecordedFishingSpots.TryGetValue(label, out var rec)) return rec;
            if (LearnedFishingMainSpots.TryGetValue(label, out var learned)) return learned;
            return null;
        }

        if (FishingShufflePoints.TryGetValue(label, out var list) && list.Count > 0)
            return list[(standIndex - 1) % list.Count];

        return null;
    }

    // Persist the heading (and, when we had to step closer to the cliff edge to
    // cast, the working position) the instant a line actually enters the water.
    public bool RememberWorkingFishingStand(string label, int standIndex, Vector3 pos, float heading, bool updatePos)
    {
        if (standIndex <= 0)
        {
            if (RecordedFishingSpots.TryGetValue(label, out var rec))
            {
                var dist = Vector3.Distance(rec.ToVector3(), pos);
                var posChanged = updatePos && dist > 0.05f && dist <= 8f;
                var changed = !rec.HeadingVerified
                           || rec.Heading == null
                           || SavedVector3.AngleDistance(rec.Heading.Value, heading) > 0.05f
                           || posChanged;
                if (!changed) return false;

                if (posChanged)
                {
                    rec.X = pos.X; rec.Y = pos.Y; rec.Z = pos.Z;
                }
                rec.Heading         = heading;
                rec.HeadingVerified = true;
                Save();
                return true;
            }

            if (LearnedFishingMainSpots.TryGetValue(label, out var prev)
                && prev.HeadingVerified
                && prev.Heading != null
                && SavedVector3.AngleDistance(prev.Heading.Value, heading) <= 0.05f
                && (!updatePos || Vector3.Distance(prev.ToVector3(), pos) <= 0.05f))
                return false;

            var savePos = !updatePos && LearnedFishingMainSpots.TryGetValue(label, out var existing)
                ? existing.ToVector3()
                : pos;
            LearnedFishingMainSpots[label] = new SavedVector3(savePos, heading, verified: true);
            Save();
            return true;
        }

        if (!FishingShufflePoints.TryGetValue(label, out var list) || list.Count == 0)
            return false;

        var entry = list[(standIndex - 1) % list.Count];
        var entryDist = Vector3.Distance(entry.ToVector3(), pos);
        var entryPosChanged = updatePos && entryDist > 0.05f && entryDist <= 8f;
        var needsSave = !entry.HeadingVerified
                     || entry.Heading == null
                     || SavedVector3.AngleDistance(entry.Heading.Value, heading) > 0.05f
                     || entryPosChanged;
        if (!needsSave) return false;

        if (entryPosChanged)
        {
            entry.X = pos.X; entry.Y = pos.Y; entry.Z = pos.Z;
        }
        entry.Heading         = heading;
        entry.HeadingVerified = true;
        Save();
        return true;
    }

    public void InvalidateFishingHeading(string label, int standIndex)
    {
        if (standIndex <= 0)
        {
            var dirty = false;
            if (RecordedFishingSpots.TryGetValue(label, out var rec) && rec.HeadingVerified)
            {
                rec.HeadingVerified = false;
                dirty = true;
            }
            if (LearnedFishingMainSpots.Remove(label))
                dirty = true;
            if (dirty) Save();
            return;
        }

        if (FishingShufflePoints.TryGetValue(label, out var list) && list.Count > 0)
        {
            var entry = list[(standIndex - 1) % list.Count];
            if (entry.HeadingVerified)
            {
                entry.HeadingVerified = false;
                Save();
            }
        }
    }

    // ── Scrip shopping at Enie during reinstance ──────────────────────────────
    // Target is a remaining-to-buy counter: set how many to buy, and the shop
    // runner decrements it toward 0 as it purchases (persisted each buy). This
    // is inventory-independent, so stashing what you bought in a retainer never
    // makes it re-buy.
    [Serializable]
    public class PurchaseGoal
    {
        public string ItemName { get; set; } = "";
        public int    Target   { get; set; } = 0; // how many left to buy (counts down)
        public bool   Enabled  { get; set; } = true;

        // Buy this forever instead of counting down — a scrip sink so the
        // balance always has somewhere to go and never caps. Target is ignored.
        public bool KeepBuying { get; set; } = false;

        // Which of Enie's shops carries this item (set automatically from the
        // item dropdown): 0 = Scrips, 1 = Gear and Furniture, 2 = Materials.
        public int Shop { get; set; } = 2;
    }

    public static readonly string[] ShopNames = { "Scrips", "Gear and Furniture", "Materials" };

    public bool EnableShopping { get; set; } = false;
    public List<PurchaseGoal> PurchaseGoals { get; set; } = new();

    // During each reinstance, certify Diadem loot at Flotpassant first
    // (Auto-submit + Request Inspection on the miner and botany tabs).
    public bool EnableCertification { get; set; } = true;

    // Repair with dark matter on the way back in, once the most worn equipped
    // piece falls below RepairThreshold percent. Gear loses its stat bonus at 0%,
    // so this is about never gathering with degraded stats.
    public bool EnableRepair    { get; set; } = true;
    public int  RepairThreshold { get; set; } = 50;

    // ── Crafting loop (Artisan → Potkin turn-ins → Lizbeth kupo) ──────────────
    [Serializable]
    public class CraftGoal
    {
        public string ItemName { get; set; } = ""; // e.g. "Grade 4 Artisanal Skybuilders' Icebox"
        public int    Batch    { get; set; } = 10; // craft this many, then turn in
        public bool   Enabled  { get; set; } = true;
    }

    public List<CraftGoal> CraftGoals { get; set; } = new();

    // Visit Lizbeth (Kupo of Fortune) after this many turn-ins.
    public int KupoEveryTurnIns { get; set; } = 10;

    // Keep playing kupo cards until this many vouchers remain (0 = spend all).
    public int KupoVoucherFloor { get; set; } = 0;

    // When scrips reach this, run the Shop-tab purchase goals at Enie before
    // continuing to craft (cap is 10,000 — don't waste overflow).
    public int ScripDumpAt { get; set; } = 9000;

    // Stop crafting/turning in for a class once its accumulated score reaches
    // this (the per-class Firmament cap is 500,000).
    public int MaxAccumulatedScore { get; set; } = 500_000;

    // Whether the score cap applies at all. A class can finish ABOVE the cap
    // (scores aren't clamped to it), and when that happens a cap you can't raise
    // or switch off silently blocks every turn-in for that class — hence the
    // toggle. The score itself is now read off the window's own "Accumulated
    // Score" text, which follows the class tab, so it can be trusted.
    public bool EnableScoreCap { get; set; } = true;

    // Automatically leave and re-enter the Diadem (via Aurvael) after
    // ReinstanceMinutes, then restart the route from the top.
    public bool AutoReinstance { get; set; } = true;
    public int  ReinstanceMinutes { get; set; } = 150; // 2.5 h (instance cap is 3 h)

    // Repeat the Cycle indefinitely. If false, the route runs LeadIn + one Cycle.
    public bool LoopRoute { get; set; } = true;

    // Last-read Firmament accumulated score per ClassJob.RowId (8..15 crafters,
    // 16 MIN, 17 BTN, 18 FSH) — persisted so progress bars and cap badges
    // survive reloads/restarts without waiting for the next turn-in.
    public Dictionary<uint, int> LastKnownScores { get; set; } = new();

    public int GetLastKnownScore(uint jobId)
        => LastKnownScores.TryGetValue(jobId, out var s) ? s : -1;

    public void RecordScore(uint jobId, int score)
    {
        if (jobId == 0 || score < 0) return;
        if (LastKnownScores.TryGetValue(jobId, out var prev) && prev == score) return;
        LastKnownScores[jobId] = score;
        Save();
    }

    // Auto-logout after an unattended run finishes due to running out of bait,
    // hitting the 500k (or configured) score cap, or running out of crafts.
    public bool AutoLogoutOnFinish     { get; set; } = false;
    public int  AutoLogoutDelayMinutes { get; set; } = 5;

    // ── Recorded-node helpers ───────────────────────────────────────────────────

    public bool TryGetNode(string routeName, string label, out Vector3 pos)
    {
        pos = Vector3.Zero;
        if (RecordedNodes.TryGetValue(routeName, out var nodes)
            && nodes.TryGetValue(label, out var saved))
        {
            pos = saved.ToVector3();
            return true;
        }
        return false;
    }

    public void SetNode(string routeName, string label, Vector3 pos)
    {
        if (!RecordedNodes.TryGetValue(routeName, out var nodes))
        {
            nodes = new Dictionary<string, SavedVector3>();
            RecordedNodes[routeName] = nodes;
        }
        nodes[label] = new SavedVector3(pos);
    }

    public bool IsRecorded(string routeName, string label)
        => RecordedNodes.TryGetValue(routeName, out var nodes) && nodes.ContainsKey(label);

    // ── Persistence ─────────────────────────────────────────────────────────────

    [NonSerialized]
    private IDalamudPluginInterface? _pi;

    public void Initialize(IDalamudPluginInterface pi) => _pi = pi;
    public void Save() => _pi!.SavePluginConfig(this);
}
