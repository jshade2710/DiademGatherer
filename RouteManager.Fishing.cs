using System.Numerics;
using Dalamud.Game.ClientState.Conditions;

namespace DiademGatherer;

// Diadem fishing. Structurally the opposite of the gathering routes: there is
// one hole, we rotate between standing points along its island when fish grow
// wary, and AutoHook drives the rod once we are parked and facing the water.
//
// What we keep ownership of:
//   • reeling in (Quit) before any move so the rod never locks movement/mounting
//   • flying or walking right onto the stand point
//   • figuring out where the cliff/water is and turning to face it
//   • selecting the AutoHook preset, verifying the cast landed, and learning
//     the proven position + heading once a line enters the water
//   • the instance clock, certification, repair and shopping
//   • noticing that no line is in the water and re-facing / re-kicking
//
// What AutoHook owns: every cast, tug read, hookset, Double/Triple Hook, GP
// spend and bait swap.
public sealed partial class RouteManager
{
    // Cast. Hard-coded rather than resolved by name because "Cast" is a short
    // and not-necessarily-unique string in the Action sheet, and getting the
    // wrong row here would mean silently mis-answering "are we standing in a
    // fishing hole".
    private const uint CastActionId = 289;

    // Standing tolerances. While vnavmesh is actively walking onto a spot, wait
    // until FishExactArriveH so we don't cut the walk off 2.5y inland from a
    // cliff rim. Once vnavmesh has finished its path, FishArriveH accepts a
    // sheet point that sits slightly past the mesh edge.
    private const float FishExactArriveH = 0.85f;
    private const float FishArriveH      = 2.5f;
    private const float FishArriveV      = 3f;

    // How far we may drift from the hole before we go back and stand in it.
    private const float FishDriftLimit = 8f;

    private static readonly TimeSpan FishApproachTimeout  = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan FishLandPressSpacing = TimeSpan.FromMilliseconds(500);

    // How far short of the hole the combined path lands before walking in.
    private const float FishLandingDistance = 6f;

    // Let the landing animation finish before handing the rod over.
    private static readonly TimeSpan FishLandingSettle = TimeSpan.FromMilliseconds(600);

    // Brief pause after Quit finishes putting the rod away before issuing a walk
    // or mount, plus a hard cap so an unexpected condition state never blocks.
    private static readonly TimeSpan FishQuitPressSpacing = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan FishQuitSettle       = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan FishQuitMaxWait      = TimeSpan.FromSeconds(25);

    // No horizontal progress for this long means the flight is wedged against
    // geometry rather than flying.
    private static readonly TimeSpan FishStallWindow = TimeSpan.FromSeconds(10);

    // Approach attempts before we give up on the run.
    private const int MaxFishApproachTries = 3;

    // How long the rod may be out of the water before we assume AutoHook has
    // stopped driving and re-kick it (once in place, then via HandleFishStart).
    private static readonly TimeSpan FishIdleBeforeKick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FishKickSpacing    = TimeSpan.FromSeconds(10);

    private DiademData.FishingHole _fishHole = DiademData.Sweatfish;
    private Vector3? _fishSpot;
    private uint     _fishItemId;
    private int      _fishCountAtStart;
    private int      _fishCaught;

    private DateTime _fishApproachSince = DateTime.MinValue;
    private bool     _fishNavIssued;
    private DateTime _fishLandPressAt   = DateTime.MinValue;
    private DateTime _fishLogAt         = DateTime.MinValue;

    private int      _fishGroundLeg;      // waypoints of the issued path that are on foot
    private DateTime _fishNavRetryAt  = DateTime.MinValue;
    private DateTime _fishWpCheckAt   = DateTime.MinValue;
    private float    _fishBestH       = float.MaxValue;
    private DateTime _fishStallSince  = DateTime.MinValue;
    private int      _fishApproachTries;
    private int      _fishLandTries;
    private Vector3? _fishLandSpot;       // flat inland point when the cliff rim refuses dismount
    private DateTime _fishLandSpotSince = DateTime.MinValue;
    private bool     _fishWasAirborne;    // for spotting the touch-down
    private DateTime _fishLandedAt    = DateTime.MinValue;
    private DateTime _fishInPosSince  = DateTime.MinValue;
    private static readonly TimeSpan FishOnSpotGrace = TimeSpan.FromSeconds(1.5);

    // Quit / rod put-away tracking before moving.
    private DateTime _fishQuitSince   = DateTime.MinValue;
    private DateTime _fishQuitPressAt = DateTime.MinValue;
    private DateTime _fishQuitClearedAt = DateTime.MinValue;
    private bool     _fishWasHoldingRod;

    // Ground-walk progress tracking so an obstructed ledge hop escalates to flying.
    private int      _fishWalkFails;
    private Vector3  _fishWalkLastPos  = Vector3.Zero;
    private DateTime _fishWalkMovedAt  = DateTime.MinValue;
    private int      _fishWalkJumps;

    private bool     _autoHookOn;
    private bool     _autoHookTempPreset;
    private DateTime _fishLineLastOut = DateTime.MinValue;
    private DateTime _fishKickAt      = DateTime.MinValue;
    private int      _fishKicks;

    private DateTime _fishCountAt = DateTime.MinValue;
    private static readonly TimeSpan FishCountInterval = TimeSpan.FromSeconds(1);

    // Wariness shuffle. _fishStand is where we actually stand; _fishSpot stays
    // the hole as resolved, so a bad shift can always fall back to it.
    private Vector3? _fishStand;
    private Vector3? _fishShiftFrom;   // set during a shuffle; null otherwise
    private int      _fishStandIndex;
    private int      _fishPrevStandIndex;
    private int      _fishRepositions;
    private DateTime _fishSettledAt = DateTime.MinValue;
    private int      _fishMainSpotRotations;
    private int      _fishConsecutiveFailedStands;

    // How long to try to move off the old spot before writing the shuffle off.
    // Generous enough for mount + take-off + pathfind on a >30y shuffle.
    private static readonly TimeSpan FishShiftAbandon = TimeSpan.FromSeconds(35);

    // Under this, prefer walking on foot; escalate to flight only if obstructed.
    // 45y covers the full ~41y span of Blustery Cloudtop stands on foot.
    private const float FishWalkUnder = 45f;
    private const float FishWalkMaxV  = 10f;

    // Minimum time settled before a drift check may bail out again.
    private static readonly TimeSpan FishMinDwell = TimeSpan.FromSeconds(5);

    // How far a wariness shuffle must actually carry us before it counts.
    private const float FishShiftMinMoved = 2.5f;

    public bool IsFishing  => _state is BotState.FishingApproach or BotState.FishingActive;
    public int  FishCaught => _fishCaught;

    // For the UI: which stand point we're on, how long until the next shuffle,
    // and what the rod / facing state machine is doing right now.
    public int FishStandIndex  => _fishStandIndex;
    public int FishRepositions => _fishRepositions;

    public string FishRodStatus
    {
        get
        {
            if (_state == BotState.FishingApproach)
            {
                if (Plugin.Condition[ConditionFlag.Fishing] || Plugin.Condition[ConditionFlag.Gathering])
                    return "reeling in to move";
                return _fishShiftFrom != null ? "moving to shuffle spot" : "approaching the hole";
            }
            if (_state == BotState.FishingActive)
            {
                if (_fishLineSeen) return "AutoHook is driving";
                if (_fishInching)  return "stepping up to the edge";
                var compass = SavedVector3.CompassLabel(_fishCurrentHeading);
                return _fishStartTries > 0
                    ? $"lining up cast (try {_fishStartTries + 1}, facing {compass})"
                    : $"facing {compass} to cast";
            }
            return "—";
        }
    }

    public TimeSpan? FishUntilShift
        => !_config.FishReposition || _fishSettledAt == DateTime.MinValue
            ? null
            : TimeSpan.FromMinutes(_config.FishRepositionMinutes) - (DateTime.UtcNow - _fishSettledAt);

    public DiademData.FishingHole FishingHole
        => _running && IsFishing ? _fishHole : DiademData.FishingHoleByLabel(_config.FishingHoleLabel);

    // ── Entry ──────────────────────────────────────────────────────────────────

    private void BeginFishing()
    {
        _fishHole = DiademData.FishingHoleByLabel(_config.FishingHoleLabel);
        _fishItemId = ItemHelper.ResolveItemId(_fishHole.TargetFish);

        _fishCountAtStart = _fishItemId == 0 ? 0 : ItemHelper.CountInInventory(_fishHole.TargetFish);
        _fishCaught       = 0;

        _fishKicks             = 0;
        _fishApproachTries     = 1;
        _fishLandedAt          = DateTime.MinValue;
        _fishWasAirborne       = false;
        _fishWater             = null;      // hole may have changed in the dropdown
        _fishMainSpotRotations = 0;
        ResetFishApproach();

        _fishStandIndex     = PickNextStandIndex(excludeIndex: null);
        _fishPrevStandIndex = _fishStandIndex;
        _fishStand          = null;
        _fishShiftFrom      = null;
        _fishSettledAt     = DateTime.MinValue;
        _fishRepositions   = 0;
        _fishKickAt        = DateTime.MinValue;
        _fishLineLastOut   = DateTime.MinValue;
        _jumpAttempts      = 0;
        _jumpRetryAt       = DateTime.MinValue;
        _mountRetryAt      = DateTime.MinValue;
        _retryAt           = DateTime.MinValue;

        _autoHook.Disable();
        _autoHookOn = false;

        SetState(BotState.FishingApproach);
    }

    private void ResetFishApproach()
    {
        _nav.Stop();
        _pathBuilder.Reset();
        _fishApproachSince = DateTime.UtcNow;
        _fishNavIssued     = false;
        _fishNavRetryAt    = DateTime.MinValue;
        _fishGroundLeg     = 0;
        _fishLandPressAt   = DateTime.MinValue;
        _fishLandTries     = 0;
        _fishLandSpot      = null;
        _fishLandSpotSince = DateTime.MinValue;
        _fishBestH         = float.MaxValue;
        _fishStallSince    = DateTime.UtcNow;
        _fishInPosSince    = DateTime.MinValue;

        _fishQuitSince      = DateTime.MinValue;
        _fishQuitPressAt    = DateTime.MinValue;
        _fishQuitClearedAt  = DateTime.MinValue;
        _fishWasHoldingRod  = Plugin.Condition[ConditionFlag.Fishing]
                           || Plugin.Condition[ConditionFlag.Gathering];

        _fishWalkFails   = 0;
        _fishWalkLastPos = Vector3.Zero;
        _fishWalkMovedAt = DateTime.MinValue;
        _fishWalkJumps   = 0;

        _jumpAttempts = 0;
        _jumpRetryAt  = DateTime.MinValue;
    }

    // ── Spot resolution ────────────────────────────────────────────────────────

    private Vector3? ResolveFishingSpot(DiademData.FishingHole hole)
    {
        if (hole.BuiltInStands is { Count: > 0 } builtIn)
        {
            var pos = builtIn[0].ToVector3();
            Plugin.Log.Information($"Using the built-in main spot for {hole.SpotName}: " +
                                   $"<{pos.X:F1}, {pos.Y:F1}, {pos.Z:F1}> ({builtIn.Count} stands).");
            return pos;
        }

        if (_config.TryGetFishingSpot(hole.Label, out var recorded))
        {
            Plugin.Log.Information($"Using the recorded spot for {hole.SpotName}: " +
                                   $"<{recorded.X:F1}, {recorded.Y:F1}, {recorded.Z:F1}>.");
            return recorded;
        }

        if (_config.LearnedFishingMainSpots.TryGetValue(hole.Label, out var learned))
        {
            var pos = learned.ToVector3();
            Plugin.Log.Information($"Using the learned main spot for {hole.SpotName}: " +
                                   $"<{pos.X:F1}, {pos.Y:F1}, {pos.Z:F1}>.");
            return pos;
        }

        float x = 0, z = 0;
        var found = false;
        try
        {
            foreach (var row in Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.FishingSpot>())
            {
                if (row.TerritoryType.RowId != DiademData.DiademTerritoryId) continue;
                var name = row.PlaceName.ValueNullable?.Name.ExtractText();
                if (!string.Equals(name, hole.SpotName, StringComparison.OrdinalIgnoreCase)) continue;
                x = row.X; z = row.Z; found = true;
                break;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Reading the FishingSpot sheet failed");
        }

        if (!found)
        {
            Plugin.ChatGui.PrintError(
                $"[DiademGatherer] Couldn't find \"{hole.SpotName}\" in the game's fishing-spot data " +
                "(non-English client?). Fly there yourself, stand in the hole, and press " +
                "\"Record main spot\" in the Fishing panel.");
            return null;
        }

        var here    = Plugin.ObjectTable.LocalPlayer?.Position ?? Vector3.Zero;
        var flat    = new Vector3(x, here.Y, z);
        var snapped = _nav.NearestPoint(flat, 15f, 200f) ?? _nav.PointOnFloor(flat, 15f);

        if (snapped == null)
        {
            Plugin.ChatGui.PrintError(
                $"[DiademGatherer] {hole.SpotName} is at X {x:F0}, Z {z:F0} per the game's data, but " +
                "vnavmesh has no mesh there. Wait for the mesh to finish building, or record the " +
                "spot manually in the Fishing panel.");
            return null;
        }

        Plugin.Log.Information($"{hole.SpotName} resolved from the FishingSpot sheet " +
                               $"to <{snapped.Value.X:F1}, {snapped.Value.Y:F1}, {snapped.Value.Z:F1}> " +
                               $"(sheet X {x:F0}, Z {z:F0}).");
        return snapped;
    }

    // ── Standing positions ─────────────────────────────────────────────────────

    private int BuiltInStandCount => _fishHole.BuiltInStands?.Count ?? 0;

    private bool IsBuiltInStand(int index)
        => BuiltInStandCount > 0 && index >= 0 && index < BuiltInStandCount;

    // Maps a unified stand index into Configuration's 0=main, 1..N=shuffle space.
    private int ConfigStandIndex(int index)
        => BuiltInStandCount > 0 ? 1 + (index - BuiltInStandCount) : index;

    private int StandCount
        => BuiltInStandCount > 0
            ? BuiltInStandCount
            : 1 + _config.GetShufflePoints(_fishHole.Label).Count;

    private SavedVector3? GetStandMetadata(int index)
    {
        if (BuiltInStandCount > 0)
            return _fishHole.BuiltInStands![Math.Max(0, index) % BuiltInStandCount];
        return _config.GetStandMetadata(_fishHole.Label, index);
    }

    private Vector3 StandPoint(int index)
    {
        if (BuiltInStandCount > 0)
            return _fishHole.BuiltInStands![Math.Max(0, index) % BuiltInStandCount].ToVector3();

        if (index <= 0)
        {
            // Prefer a manual override or a learned working edge point over the
            // raw sheet snap, falling back to _fishSpot.
            if (_config.GetStandMetadata(_fishHole.Label, 0) is { } mainMeta)
                return mainMeta.ToVector3();
            return _fishSpot!.Value;
        }

        var points = _config.GetShufflePoints(_fishHole.Label);
        if (points.Count == 0) return _fishSpot!.Value;

        return points[(index - 1) % points.Count];
    }

    // Pick a random stand (excluding `excludeIndex` when alternatives exist),
    // preferring stands at least `minSep` yalms from `minDistFrom` so wariness
    // shuffles actually move well down the ledge.
    private int PickNextStandIndex(int? excludeIndex, Vector3? minDistFrom = null, float minSep = 0f)
    {
        var count = StandCount;
        if (count <= 1) return 0;

        var candidates = new List<(int Index, float FromDist)>(count);
        for (var i = 0; i < count; i++)
        {
            if (excludeIndex.HasValue && i == excludeIndex.Value) continue;
            var hasPos = BuiltInStandCount > 0 || _fishSpot != null;
            var fDist  = (hasPos && minDistFrom.HasValue)
                ? Vector2.Distance(
                    new Vector2(StandPoint(i).X, StandPoint(i).Z),
                    new Vector2(minDistFrom.Value.X, minDistFrom.Value.Z))
                : float.MaxValue;
            candidates.Add((i, fDist));
        }
        if (candidates.Count == 0) return 0;

        if (minSep > 0f)
        {
            var farEnough = candidates.Where(c => c.FromDist >= minSep).ToList();
            if (farEnough.Count > 0) candidates = farEnough;
        }

        return candidates[Random.Shared.Next(candidates.Count)].Index;
    }

    private bool _warnedNoShufflePoints;

    private void ShiftStandPoint(string why)
    {
        if (StandCount < 2)
        {
            _fishSettledAt = DateTime.UtcNow;
            if (!_warnedNoShufflePoints)
            {
                _warnedNoShufflePoints = true;
                Plugin.ChatGui.Print(
                    $"[DiademGatherer] {why}, but no shuffle spots are recorded for " +
                    $"{_fishHole.SpotName}, so staying put. Stand further down the island " +
                    "where you can still fish and press \"Add shuffle spot\" (two or three is plenty).");
            }
            return;
        }

        var currentPos = Plugin.ObjectTable.LocalPlayer?.Position ?? StandPoint(_fishStandIndex);
        _fishPrevStandIndex = _fishStandIndex;
        _fishStandIndex     = PickNextStandIndex(excludeIndex: _fishStandIndex, minDistFrom: currentPos, minSep: 10f);
        _fishStand          = StandPoint(_fishStandIndex);
        _fishRepositions++;

        _fishShiftFrom = Plugin.ObjectTable.LocalPlayer?.Position;

        StopAutoHook(why);
        _fishApproachTries = 1;
        ResetFishApproach();

        Plugin.Log.Information(
            $"{why} — moving to stand point {_fishStandIndex}/{StandCount - 1} " +
            $"<{_fishStand.Value.X:F1}, {_fishStand.Value.Y:F1}, {_fishStand.Value.Z:F1}>.");
        SetState(BotState.FishingApproach);
    }

    // ── Approach ───────────────────────────────────────────────────────────────

    private void HandleFishingApproach()
    {
        if (_config.AutoReinstance && IsReinstanceDue) { BeginReinstance("instance timer"); return; }
        if (DateTime.UtcNow < _retryAt) return;

        if (!_nav.IsReady())
        {
            _fishApproachSince = DateTime.UtcNow;
            _fishStallSince    = DateTime.UtcNow;

            if (TimeSinceEntered > NavReadyTimeout)
            {
                Plugin.ChatGui.PrintError(
                    "[DiademGatherer] vnavmesh mesh never became ready. Check /vnav and start again.");
                Stop();
            }
            return;
        }

        _fishSpot ??= ResolveFishingSpot(_fishHole);
        if (_fishSpot == null) { Stop(); return; }

        _fishStand ??= StandPoint(_fishStandIndex);

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return;

        var spot = _fishStand.Value;
        var hSep = Vector2.Distance(new Vector2(spot.X, spot.Z),
                                    new Vector2(player.Position.X, player.Position.Z));
        var vSep = MathF.Abs(spot.Y - player.Position.Y);

        var mounted  = Plugin.Condition[ConditionFlag.Mounted];
        var inFlight = Plugin.Condition[ConditionFlag.InFlight];
        var airborne = mounted || inFlight;
        if (_fishWasAirborne && !airborne) _fishLandedAt = DateTime.UtcNow;
        _fishWasAirborne = airborne;

        if (DateTime.UtcNow >= _fishLogAt)
        {
            Plugin.Log.Debug($"{_fishHole.SpotName} approach: " +
                             $"h={hSep:F1} v={vSep:F1} mounted={mounted} inFlight={inFlight} " +
                             $"fishing={Plugin.Condition[ConditionFlag.Fishing]} " +
                             $"castable={CanCastLine()}");
            _fishLogAt = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        }

        // Walk all the way onto the spot while vnavmesh is actively moving us;
        // cutting off at 2.5y leaves us 2.5y inland from the cliff rim. Once
        // vnavmesh has stopped, allow FishArriveH for mesh-edge tolerance.
        var navBusy    = _nav.IsBusy();
        var hTol       = navBusy ? FishExactArriveH : FishArriveH;
        var inPosition = hSep <= hTol && vSep <= FishArriveV;

        var movedEnough = _fishShiftFrom is not { } from
                       || Vector2.Distance(new Vector2(from.X, from.Z),
                                           new Vector2(player.Position.X, player.Position.Z))
                          >= FishShiftMinMoved;

        // If we need to move (shuffling off the old spot, or not on the target
        // spot yet) and the character still has a line out or is kneeling in
        // fishing stance, FFXIV blocks BOTH ground walking (while Fishing) and
        // mounting (while Gathering/Fishing). Reel in with Quit (299) first so
        // vnavmesh and MountRoulette work on the very first attempt.
        var holdingRod = Plugin.Condition[ConditionFlag.Fishing]
                      || Plugin.Condition[ConditionFlag.Gathering];
        if (!holdingRod && _fishWasHoldingRod)
        {
            _fishWasHoldingRod = false;
            _fishQuitClearedAt = DateTime.UtcNow;
        }

        var needMove = !inPosition || !movedEnough;
        if (needMove && holdingRod)
        {
            if (_fishQuitSince == DateTime.MinValue) _fishQuitSince = DateTime.UtcNow;

            if (DateTime.UtcNow - _fishQuitSince < FishQuitMaxWait)
            {
                // Reeling-in time is not approach/shuffle stall time.
                _fishApproachSince = DateTime.UtcNow;
                _fishStallSince    = DateTime.UtcNow;

                if (_nav.IsBusy()) { _nav.Stop(); _fishNavIssued = false; }

                if (DateTime.UtcNow >= _fishQuitPressAt)
                {
                    // Quit (299) is disabled while a line is in the water — pull
                    // the line in with Hook (296) first, then Quit once idle.
                    var quitSent = SkillCaster.TryQuitFishing();
                    var hookSent = !quitSent && Plugin.Condition[ConditionFlag.Fishing]
                                && SkillCaster.TryHookLine();
                    Plugin.Log.Debug($"Putting rod away before moving (Quit={quitSent}, Hook={hookSent}).");
                    _fishQuitPressAt = DateTime.UtcNow + FishQuitPressSpacing;
                }
                return;
            }
        }
        else
        {
            _fishQuitSince = DateTime.MinValue;
        }

        // Let the put-rod-away animation finish before firing a walk or mount.
        if (needMove && _fishQuitClearedAt != DateTime.MinValue
            && DateTime.UtcNow - _fishQuitClearedAt < FishQuitSettle)
        {
            return;
        }

        var landed = DateTime.UtcNow - _fishLandedAt >= FishLandingSettle;

        if (!mounted && !inFlight && (hSep <= FishExactArriveH || (!navBusy && hSep <= FishArriveH)) && vSep <= FishArriveV)
        {
            if (_fishInPosSince == DateTime.MinValue) _fishInPosSince = DateTime.UtcNow;
        }
        else
        {
            _fishInPosSince = DateTime.MinValue;
        }
        var waitedOnSpot = _fishInPosSince != DateTime.MinValue
                        && DateTime.UtcNow - _fishInPosSince >= FishOnSpotGrace;

        if (!mounted && !inFlight && inPosition && movedEnough && landed
            && (CanCastLine() || Plugin.Condition[ConditionFlag.Fishing] || waitedOnSpot))
        {
            _fishShiftFrom  = null;
            _fishInPosSince = DateTime.MinValue;
            EnterFishingActive();
            return;
        }

        if (_fishShiftFrom != null && !movedEnough
            && DateTime.UtcNow - _fishApproachSince > FishShiftAbandon)
        {
            if (mounted || inFlight)
            {
                if (navBusy) { _nav.Stop(); _fishNavIssued = false; }
                if (DateTime.UtcNow >= _fishLandPressAt)
                {
                    SkillCaster.ForceDismount();
                    _fishLandPressAt = DateTime.UtcNow + FishLandPressSpacing;
                }
                return;
            }
            Plugin.Log.Warning($"Couldn't move off the old spot in " +
                               $"{FishShiftAbandon.TotalSeconds:F0}s — abandoning this shuffle and " +
                               "carrying on fishing where we are.");
            _fishShiftFrom  = null;
            _fishStandIndex = _fishPrevStandIndex;
            _fishStand      = StandPoint(_fishStandIndex);
            EnterFishingActive();
            return;
        }

        if (DateTime.UtcNow - _fishApproachSince > FishApproachTimeout)
        {
            if (_fishApproachTries < MaxFishApproachTries)
            {
                _fishApproachTries++;
                Plugin.Log.Warning(
                    $"Approach to {_fishHole.SpotName} timed out at h={hSep:F1} " +
                    $"v={vSep:F1} — starting it over (attempt {_fishApproachTries}/{MaxFishApproachTries}).");

                if (airborne) SkillCaster.ForceDismount();
                ResetFishApproach();
                return;
            }

            _nav.Stop();
            Plugin.ChatGui.PrintError(
                $"[DiademGatherer] Couldn't get into {_fishHole.SpotName} after " +
                $"{MaxFishApproachTries} attempts (h={hSep:F1} v={vSep:F1}). Stopping — if the " +
                "position looks wrong, stand in the hole and press \"Record main spot\".");
            Stop();
            return;
        }

        // Recovering from an unlandable cliff rim: fly to the flat inland point,
        // dismount there, then walk the last few yalms onto the rim.
        if (_fishLandSpot.HasValue)
        {
            if (!mounted && !inFlight)
            {
                _fishLandSpot  = null;
                _fishNavIssued = false;
            }
            else if (DateTime.UtcNow - _fishLandSpotSince > TimeSpan.FromSeconds(10))
            {
                _fishLandSpot  = null;
                _fishNavIssued = false;
            }
            else
            {
                if (!navBusy && DateTime.UtcNow >= _fishLandPressAt)
                {
                    SkillCaster.ForceDismount();
                    _fishLandPressAt = DateTime.UtcNow + FishLandPressSpacing;
                }
                return;
            }
        }

        // Still further than arrival (or out of vertical range): walk or fly in.
        // Note: when airborne and vnavmesh has finished its flight within
        // FishArriveH (2.5y), fall through to land first rather than re-issuing
        // a direct flight with range 1.5y that immediately no-ops.
        var needApproach = (!mounted && !inFlight)
            ? (hSep > FishExactArriveH || vSep > FishArriveV)
            : (navBusy ? (hSep > FishExactArriveH || vSep > FishArriveV)
                       : (hSep > FishArriveH || vSep > FishArriveV));

        if (needApproach)
        {
            // Already parked within FishArriveH on foot and waiting out
            // FishLandingSettle or FishOnSpotGrace — don't re-issue a walk
            // that would flip navBusy back to true and reset _fishInPosSince.
            if (!mounted && !inFlight && !navBusy && inPosition && movedEnough)
            {
                _fishNavIssued = false;
                return;
            }

            // Ground walk for sub-30y shuffles / final walk-in, unless walking
            // already failed/stalled twice (gap or rock shelf → mount & fly).
            if (!mounted && hSep <= FishWalkUnder && vSep <= FishWalkMaxV && _fishWalkFails < 2)
            {
                if (!_fishNavIssued)
                {
                    var ok = _nav.MoveCloseTo(spot, fly: false, range: 0.4f);
                    Plugin.Log.Information(
                        $"Walking to <{spot.X:F1}, {spot.Y:F1}, {spot.Z:F1}> " +
                        $"({hSep:F1}y away) — vnavmesh {(ok ? "accepted" : "REFUSED")}.");
                    if (ok)
                    {
                        _fishNavIssued   = true;
                        _fishWalkLastPos = player.Position;
                        _fishWalkMovedAt = DateTime.UtcNow;
                        _fishWalkJumps   = 0;
                    }
                    else
                    {
                        _fishWalkFails++;
                        _retryAt = DateTime.UtcNow + TimeSpan.FromMilliseconds(500);
                    }
                    return;
                }

                // Stuck check while walking along an uneven Diadem ledge.
                if (Vector3.Distance(player.Position, _fishWalkLastPos) > 0.4f)
                {
                    _fishWalkLastPos = player.Position;
                    _fishWalkMovedAt = DateTime.UtcNow;
                    _fishWalkJumps   = 0;
                }
                else if (navBusy && DateTime.UtcNow - _fishWalkMovedAt > TimeSpan.FromSeconds(2.5))
                {
                    _fishWalkMovedAt = DateTime.UtcNow;
                    if (_fishWalkJumps < 2)
                    {
                        _fishWalkJumps++;
                        SkillCaster.TryUseGeneralAction(SkillCaster.GeneralActionJump);
                    }
                    else
                    {
                        Plugin.Log.Information("Ground walk stalled — escalating to flight.");
                        _nav.Stop();
                        _fishNavIssued = false;
                        _fishWalkFails = 2;
                    }
                    return;
                }

                if (!navBusy)
                {
                    _fishNavIssued = false;
                    // If the walk finished right near the spot (<= FishArriveH),
                    // let the arrival gate above accept it next tick; otherwise
                    // count a failed ground leg so a gap escalates to flying.
                    if (hSep > FishArriveH)
                    {
                        _fishWalkFails++;
                        _retryAt = DateTime.UtcNow + TimeSpan.FromMilliseconds(600);
                    }
                }
                return;
            }

            if (mounted && !inFlight && hSep <= FishWalkUnder && vSep <= FishWalkMaxV && _fishWalkFails < 2)
            {
                if (navBusy) { _nav.Stop(); _fishNavIssued = false; }
                if (DateTime.UtcNow >= _fishLandPressAt)
                {
                    SkillCaster.ForceDismount();
                    _fishLandPressAt = DateTime.UtcNow + FishLandPressSpacing;
                }
                return;
            }

            if (!EnsureAirborne()) return;

            if (hSep < _fishBestH - 0.5f)
            {
                _fishBestH      = hSep;
                _fishStallSince = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - _fishStallSince > FishStallWindow)
            {
                Plugin.Log.Information($"Flight to {_fishHole.SpotName} stalled at " +
                                       $"h={hSep:F1} for {FishStallWindow.TotalSeconds:F0}s — re-pathing.");
                _nav.Stop();
                _pathBuilder.Reset();
                _fishNavIssued  = false;
                _fishGroundLeg  = 0;
                _fishBestH      = float.MaxValue;
                _fishStallSince = DateTime.UtcNow;
            }

            if (!_fishNavIssued || (!navBusy && DateTime.UtcNow >= _fishNavRetryAt))
            {
                if (IssueFishingMove(player.Position, spot))
                {
                    _fishNavIssued  = true;
                    _fishNavRetryAt = DateTime.UtcNow + TimeSpan.FromSeconds(1);
                }
                return;
            }

            if (_fishGroundLeg > 0 && inFlight
                && hSep <= FishLandingDistance + 20f
                && DateTime.UtcNow >= _fishLandPressAt
                && DateTime.UtcNow >= _fishWpCheckAt)
            {
                _fishWpCheckAt = DateTime.UtcNow + TimeSpan.FromMilliseconds(150);
                if (_nav.Waypoints().Count <= _fishGroundLeg)
                {
                    SkillCaster.ForceDismount();
                    _fishLandPressAt = DateTime.UtcNow + TimeSpan.FromSeconds(2);
                }
            }
            return;
        }

        // In position but airborne: land.
        if (mounted || inFlight)
        {
            if (navBusy) { _nav.Stop(); _fishNavIssued = false; }
            if (DateTime.UtcNow >= _fishLandPressAt)
            {
                // Hovering right over a cliff rim can make FFXIV refuse dismount.
                // After a few failed presses while still InFlight, step ~4.5y
                // inland onto flat ground, dismount there, and walk onto the rim.
                if (inFlight && _fishLandTries >= 5)
                {
                    _fishLandTries = 0;
                    var meta    = GetStandMetadata(_fishStandIndex);
                    var inland  = meta?.Heading is { } h
                        ? -HeadingForward(h)
                        : Vector2.Normalize(new Vector2(player.Position.X - spot.X, player.Position.Z - spot.Z));
                    if (float.IsNaN(inland.X) || inland.LengthSquared() < 0.01f)
                        inland = new Vector2(1f, 0f);

                    var backProbe = new Vector3(spot.X + inland.X * 4.5f, spot.Y, spot.Z + inland.Y * 4.5f);
                    var flatSpot  = _nav.NearestPoint(backProbe, 2.5f, 4f) ?? _nav.PointOnFloor(backProbe, 4f);
                    if (flatSpot.HasValue)
                    {
                        Plugin.Log.Information(
                            $"Cliff rim refused landing — stepping inland to <{flatSpot.Value.X:F1}, {flatSpot.Value.Y:F1}, {flatSpot.Value.Z:F1}> to dismount.");
                        _fishLandSpot      = flatSpot.Value;
                        _fishLandSpotSince = DateTime.UtcNow;
                        _nav.MoveCloseTo(flatSpot.Value, fly: true, range: 1.0f);
                        _fishNavIssued   = true;
                        _fishLandPressAt = DateTime.UtcNow + TimeSpan.FromMilliseconds(800);
                        return;
                    }
                }

                SkillCaster.ForceDismount();
                if (inFlight) _fishLandTries++;
                _fishLandPressAt = DateTime.UtcNow + FishLandPressSpacing;
            }
            return;
        }
        _fishLandTries = 0;

        // Within FishExactArriveH on foot — stop any residual path so we can
        // square up to the water cleanly.
        if (navBusy)
        {
            _nav.Stop();
            _fishNavIssued = false;
        }
    }

    private bool IssueFishingMove(Vector3 from, Vector3 to)
    {
        if (_pathBuilder.IsIdle)
            _pathBuilder.Start(_nav, from, to, FishLandingDistance,
                               Plugin.Condition[ConditionFlag.InFlight],
                               TierGroundAnchor(from, to, _fishHole.SpotName));

        _pathBuilder.Step(_nav, from);
        if (_pathBuilder.IsWorking) return false;

        if (_pathBuilder.IsDone)
        {
            _nav.MoveAlong(_pathBuilder.Path, fly: true);
            _fishGroundLeg = _pathBuilder.GroundLegCount;
            Plugin.Log.Information(
                $"Heading to {_fishHole.SpotName}: combined path, " +
                $"{_pathBuilder.Path.Count} waypoints ({_fishGroundLeg} on the ground).");
            _pathBuilder.Reset();
            return true;
        }

        _pathBuilder.Reset();
        _fishGroundLeg = 0;

        if (_nav.MoveCloseTo(to, fly: true, range: 1.5f))
        {
            Plugin.Log.Information(
                $"No combined path to {_fishHole.SpotName} — flying direct.");
            return true;
        }

        _retryAt = DateTime.UtcNow + MoveRetryDelay;
        return false;
    }

    private bool EnsureAirborne()
    {
        if (!Plugin.Condition[ConditionFlag.Mounted])
        {
            if (Plugin.Condition[ConditionFlag.InCombat])
            {
                _fishApproachSince = DateTime.UtcNow;
                _fishStallSince    = DateTime.UtcNow;
                return false;
            }
            if (DateTime.UtcNow >= _mountRetryAt)
            {
                SkillCaster.TryUseGeneralAction(SkillCaster.GeneralActionMountRoulette);
                _mountRetryAt = DateTime.UtcNow + MountRetryDelay;
            }
            return false;
        }

        if (!Plugin.Condition[ConditionFlag.InFlight])
        {
            if (_jumpAttempts >= MaxJumpAttempts)
            {
                Plugin.ChatGui.PrintError(
                    "[DiademGatherer] Couldn't get airborne (obstructed take-off?). Stopping.");
                Stop();
                return false;
            }
            if (DateTime.UtcNow >= _jumpRetryAt)
            {
                SkillCaster.TryUseGeneralAction(SkillCaster.GeneralActionJump);
                _jumpAttempts++;
                _jumpRetryAt = DateTime.UtcNow + JumpRetryDelay;
            }
            return false;
        }

        _jumpAttempts = 0;
        return true;
    }

    private static unsafe bool CanCastLine()
    {
        var am = FFXIVClientStructs.FFXIV.Client.Game.ActionManager.Instance();
        if (am == null) return false;
        return am->GetActionStatus(
            FFXIVClientStructs.FFXIV.Client.Game.ActionType.Action, CastActionId) == 0;
    }

    // ── Water / cliff facing geometry ──────────────────────────────────────────
    //
    // Walking along a ledge to a shuffle spot leaves the character facing
    // sideways along the rocks, where GetActionStatus(Cast) still returns 0
    // (we're inside the hole's cylinder) yet Cast itself fails because the
    // forward cast arc hits ground instead of the cloud sea. And facing raw
    // SheetHolePosition fails 40y down the island because that vector points
    // nearly parallel to the cliff back toward the main spot.
    //
    // Instead, combine BOTH signals:
    //   1. Probe 24 rays around the player on vnavmesh to find contiguous
    //      off-mesh drop-off sectors (checking 6y + 9.5y out so boulders on the
    //      island aren't mistaken for the sky). That gives the local outward
    //      cliff normal right where we stand.
    //   2. Score sectors against SheetHolePosition so on a narrow peninsula or
    //      ledge with a back wall we always face the side that holds the fish.

    private readonly record struct WaterGeometry(
        float  PrimaryHeading,
        float  CliffBisector,
        float  SectorHalfWidth,
        bool   FoundCliff,
        bool   AwayFromRim,     // > 2.5y of walkable ground ahead of us along the cliff normal
        float? HoleHeading);

    private static float WrapAngle(float a)
    {
        a %= MathF.Tau;
        if (a <= -MathF.PI) a += MathF.Tau;
        else if (a > MathF.PI) a -= MathF.Tau;
        return a;
    }

    private static float AngleDelta(float from, float to) => WrapAngle(to - from);

    private static float ClampAngleAround(float angle, float center, float maxHalfSpan)
        => WrapAngle(center + Math.Clamp(AngleDelta(center, angle), -maxHalfSpan, maxHalfSpan));

    private static Vector2 HeadingForward(float heading)
        => new(MathF.Sin(heading), MathF.Cos(heading));

    // True when `origin + dir * dist` sits on walkable ground on the same shelf
    // as `origin` (rather than empty sky, water, or a cliff drop-off).
    private bool HasGroundAtSameShelf(Vector3 origin, Vector2 dir, float dist)
    {
        var probe = new Vector3(origin.X + dir.X * dist, origin.Y, origin.Z + dir.Y * dist);
        var snap  = _nav.NearestPoint(probe, 1.1f, 3.5f);
        if (snap == null) return false;
        var hErr = Vector2.Distance(new Vector2(probe.X, probe.Z), new Vector2(snap.Value.X, snap.Value.Z));
        var vErr = MathF.Abs(snap.Value.Y - origin.Y);
        return hErr <= 0.85f && vErr <= 3.0f;
    }

    // Sanity-check an unverified recorded heading: did the player click Record
    // while facing out over the drop-off, or while facing sideways/inland?
    private bool IsHeadingTowardWater(Vector3 here, float heading)
    {
        var fwd = HeadingForward(heading);
        if (HasGroundAtSameShelf(here, fwd, 5.5f) || HasGroundAtSameShelf(here, fwd, 9.0f))
            return false;

        _fishWater ??= SheetHolePosition(_fishHole);
        if (_fishWater is { } w)
        {
            var delta = w - new Vector2(here.X, here.Z);
            if (delta.LengthSquared() > 1f)
            {
                var toHole = Vector2.Normalize(delta);
                if (Vector2.Dot(fwd, toHole) < -0.35f) return false;
            }
        }
        return true;
    }

    private WaterGeometry SolveWaterGeometry(Vector3 here)
    {
        const int Rays = 24;
        const float Step = MathF.Tau / Rays;

        _fishWater ??= SheetHolePosition(_fishHole);
        Vector2? toHoleDir = null;
        float? holeHeading = null;
        if (_fishWater is { } w)
        {
            var delta = w - new Vector2(here.X, here.Z);
            if (delta.LengthSquared() > 0.25f)
            {
                toHoleDir   = Vector2.Normalize(delta);
                holeHeading = MathF.Atan2(toHoleDir.Value.X, toHoleDir.Value.Y);
            }
        }

        Span<bool> g3   = stackalloc bool[Rays];
        Span<bool> open = stackalloc bool[Rays];

        var openCount = 0;
        for (var i = 0; i < Rays; i++)
        {
            var dir = HeadingForward(-MathF.PI + i * Step);
            var isOpen = !HasGroundAtSameShelf(here, dir, 6.0f)
                      && !HasGroundAtSameShelf(here, dir, 9.5f);
            open[i] = isOpen;
            if (isOpen) openCount++;
        }

        // Far inland from the rim? Probe further out to locate the cliff.
        if (openCount == 0)
        {
            for (var i = 0; i < Rays; i++)
            {
                var dir = HeadingForward(-MathF.PI + i * Step);
                open[i] = !HasGroundAtSameShelf(here, dir, 14.0f);
                if (open[i]) openCount++;
            }
        }

        // Only probe the 3y ring on open rays (used for tiny-rock narrowing and
        // near-drop sector scoring).
        for (var i = 0; i < Rays; i++)
        {
            if (open[i])
                g3[i] = HasGroundAtSameShelf(here, HeadingForward(-MathF.PI + i * Step), 3.0f);
        }

        // Tiny floating rock (<6y across) where every outer ray is sky: narrow
        // down using the 3y ring so we still step away from the rock's centre.
        if (openCount == Rays)
        {
            openCount = 0;
            for (var i = 0; i < Rays; i++)
            {
                open[i] = !g3[i];
                if (open[i]) openCount++;
            }
        }

        // All sky or all land even after fallbacks: defer to the sheet hole centre.
        if (openCount == 0 || openCount == Rays)
        {
            var fallback = holeHeading ?? Plugin.ObjectTable.LocalPlayer?.Rotation ?? 0f;
            var sky      = openCount == Rays;
            return new WaterGeometry(
                PrimaryHeading:  fallback,
                CliffBisector:   fallback,
                SectorHalfWidth: sky ? MathF.PI : MathF.PI / 3f,
                FoundCliff:      sky,
                AwayFromRim:     !sky && HasGroundAtSameShelf(here, HeadingForward(fallback), 2.5f),
                HoleHeading:     holeHeading);
        }

        // Walk circularly from a closed (land) ray to collect every contiguous
        // open-water sector.
        var firstClosed = 0;
        for (var i = 0; i < Rays; i++)
        {
            if (!open[i]) { firstClosed = i; break; }
        }

        var hasMultiRay = false;
        var curLen = 0;
        for (var k = 1; k <= Rays; k++)
        {
            if (open[(firstClosed + k) % Rays])
            {
                curLen++;
                if (curLen >= 2) { hasMultiRay = true; break; }
            }
            else curLen = 0;
        }

        var bestScore    = float.MinValue;
        var bestBisector = holeHeading ?? 0f;
        var bestHalfSpan = MathF.PI / 4f;

        var runStart = -1;
        var len = 0;
        for (var k = 1; k <= Rays + 1; k++)
        {
            var idx = (firstClosed + k) % Rays;
            var isOpen = k <= Rays && open[idx];
            if (isOpen)
            {
                if (len == 0) runStart = k;
                len++;
            }
            else if (len > 0)
            {
                if (!hasMultiRay || len >= 2)
                {
                    var midUnwrapped = firstClosed + runStart + (len - 1) * 0.5f;
                    var bisector     = WrapAngle(-MathF.PI + midUnwrapped * Step);
                    var halfSpan     = len * Step * 0.5f;

                    var nearDrop = 0;
                    var maxHoleDot = -1f;
                    for (var j = 0; j < len; j++)
                    {
                        var rIdx = (firstClosed + runStart + j) % Rays;
                        if (!g3[rIdx]) nearDrop++;
                        if (toHoleDir is { } th)
                        {
                            var rDot = Vector2.Dot(HeadingForward(-MathF.PI + rIdx * Step), th);
                            if (rDot > maxHoleDot) maxHoleDot = rDot;
                        }
                    }

                    var nearFrac = (float)nearDrop / len;
                    float score;
                    if (toHoleDir is { } holeDir)
                    {
                        var bisDot = Vector2.Dot(HeadingForward(bisector), holeDir);
                        score = maxHoleDot * 2.0f + bisDot * 0.6f + nearFrac * 0.9f + MathF.Min(len, 12) * 0.04f;
                    }
                    else
                    {
                        score = nearFrac * 1.5f + len * 0.1f;
                    }

                    if (score > bestScore)
                    {
                        bestScore    = score;
                        bestBisector = bisector;
                        bestHalfSpan = halfSpan;
                    }
                }
                len = 0;
            }
        }

        float primary;
        if (holeHeading is not { } hh)
        {
            primary = bestBisector;
        }
        else if (bestHalfSpan <= 100f * MathF.PI / 180f)
        {
            // Normal cliff or bay: stay close to the perpendicular cliff normal
            // so the cast crosses the rim in minimal distance, gently angled
            // toward the hole's centre (at most 25°).
            var maxTilt = MathF.Min(bestHalfSpan * 0.5f, 25f * MathF.PI / 180f);
            primary = ClampAngleAround(hh, bestBisector, maxTilt);
        }
        else
        {
            // Wide promontory jutting into open sky: aim at the hole while
            // keeping at least 45° of clearance from the land neck behind us.
            var safeSpan = MathF.Max(0f, bestHalfSpan - 45f * MathF.PI / 180f);
            primary = ClampAngleAround(hh, bestBisector, safeSpan);
        }

        var awayFromRim = HasGroundAtSameShelf(here, HeadingForward(bestBisector), 2.5f);
        return new WaterGeometry(
            PrimaryHeading:  primary,
            CliffBisector:   bestBisector,
            SectorHalfWidth: bestHalfSpan,
            FoundCliff:      true,
            AwayFromRim:     awayFromRim,
            HoleHeading:     holeHeading);
    }

    // ── Fishing ────────────────────────────────────────────────────────────────

    private void EnterFishingActive()
    {
        _nav.Stop();
        _fishNavIssued   = false;
        _fishLineLastOut = DateTime.UtcNow;
        _fishKicks       = 0;
        _fishSettledAt   = DateTime.UtcNow;

        if (!_autoHook.IsAvailable)
        {
            Plugin.ChatGui.PrintError(
                "[DiademGatherer] AutoHook isn't installed or isn't loaded, so nothing would " +
                "actually fish. Stopping.");
            Stop();
            return;
        }

        var presetLabel = _config.UseBuiltInAutoHookPreset && DiademFishingPresets.HasBuiltIn(_fishHole.Label)
            ? "built-in temporary preset"
            : $"preset \"{_config.AutoHookPreset}\"";
        Plugin.ChatGui.Print(
            $"[DiademGatherer] In {_fishHole.SpotName} — handing the rod to AutoHook ({presetLabel}).");

        if (!ApplyFishingPreset())
        {
            Stop();
            return;
        }
        _autoHook.Enable();
        _autoHookOn = true;

        // If a line is ALREADY in the water (e.g. resumed in place), nothing to kick.
        if (Plugin.Condition[ConditionFlag.Fishing])
        {
            _fishLineSeen = true;
            SetState(BotState.FishingActive);
            return;
        }

        ResetFishStartState(FishStartSettle);

        // If already stationary, compute the water heading and turn immediately
        // so the character visibly squares up to the hole during the settle beat.
        if (!_nav.IsBusy() && Plugin.ObjectTable.LocalPlayer is { } me)
            PrepareStartPlanAndFace(me.Position);

        SetState(BotState.FishingActive);
    }

    private void ResetFishStartState(TimeSpan settle)
    {
        _fishLineSeen         = false;
        _fishStartSent        = false;
        _fishStartTries       = 0;
        _fishHeadingCursor    = 0;
        _fishInching          = false;
        _fishInchedThisStay   = false;
        _fishInchSteps        = 0;
        _fishMoveToastRetries = 0;
        _fishToastRejected    = false;
        _fishToastMoving      = false;
        _fishToastNoBait      = false;
        _fishPlanReady        = false;
        _fishHeadings.Clear();
        _fishStartAt          = DateTime.UtcNow + settle;
    }

    // ── Getting the first line in ──────────────────────────────────────────────

    private static readonly TimeSpan FishStartSettle     = TimeSpan.FromMilliseconds(850);
    private static readonly TimeSpan FishStartVerify     = TimeSpan.FromSeconds(3.2);
    private static readonly TimeSpan FishToastFastFail   = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan FishInchTimeout     = TimeSpan.FromSeconds(4);
    private const int MaxFishStartTries = 8;

    private bool     _fishLineSeen;
    private bool     _fishStartSent;
    private DateTime _fishStartAt     = DateTime.MinValue;
    private DateTime _fishStartSentAt = DateTime.MinValue;
    private int      _fishStartTries;
    private int      _fishHeadingCursor;
    private bool     _fishInching;
    private bool     _fishInchedThisStay;
    private int      _fishInchSteps;
    private int      _fishMoveToastRetries;
    private DateTime _fishInchIssuedAt = DateTime.MinValue;
    private Vector2? _fishWater;          // the hole's centre, from the sheet

    private bool        _fishPlanReady;
    private WaterGeometry _fishWaterGeom;
    private readonly List<float> _fishHeadings = new();
    private float       _fishCurrentHeading;
    private bool        _fishToastRejected;
    private bool        _fishToastMoving;
    private bool        _fishToastNoBait;

    // Called from OnErrorToast while in FishingActive so we react immediately to
    // "You cannot cast your line here" vs "while moving/jumping" instead of
    // staring at the cliff for the full verify window.
    private void OnFishingErrorToast(string text)
    {
        if (_fishLineSeen || !_fishStartSent) return;

        if (text.Contains("bait", StringComparison.OrdinalIgnoreCase))
        {
            Plugin.Log.Warning($"Cast refused ('{text}') — out of bait.");
            _fishToastNoBait = true;
        }
        else if (text.Contains("moving", StringComparison.OrdinalIgnoreCase)
                 || text.Contains("jumping", StringComparison.OrdinalIgnoreCase))
        {
            Plugin.Log.Debug($"Cast toast '{text}' — still settling, will retry same heading.");
            _fishToastMoving = true;
        }
        else if (text.Contains("cast", StringComparison.OrdinalIgnoreCase)
                 || text.Contains("sense nothing", StringComparison.OrdinalIgnoreCase)
                 || text.Contains("fish", StringComparison.OrdinalIgnoreCase))
        {
            Plugin.Log.Information($"Cast refused ('{text}') facing " +
                                   $"{SavedVector3.CompassLabel(_fishCurrentHeading)} — adjusting.");
            _fishToastRejected = true;
        }
    }

    private void AddCandidateHeading(float heading)
    {
        var wrapped = WrapAngle(heading);
        const float MinSeparation = 12f * MathF.PI / 180f;
        foreach (var existing in _fishHeadings)
            if (SavedVector3.AngleDistance(existing, wrapped) < MinSeparation)
                return;
        _fishHeadings.Add(wrapped);
    }

    private void PrepareStartPlanAndFace(Vector3 here)
    {
        _fishHeadings.Clear();
        _fishHeadingCursor = 0;
        _fishWaterGeom     = SolveWaterGeometry(here);

        var meta = GetStandMetadata(_fishStandIndex);

        // 1. A heading where a cast has previously succeeded at this spot wins.
        if (meta is { Heading: { } hVer, HeadingVerified: true })
            AddCandidateHeading(hVer);
        // 2. An unverified recorded heading is used up front only if it actually
        //    faces off-mesh water rather than sideways along the trail.
        else if (meta is { Heading: { } hRec } && IsHeadingTowardWater(here, hRec))
            AddCandidateHeading(hRec);

        // 3. Navmesh cliff normal + sheet hole solver.
        AddCandidateHeading(_fishWaterGeom.PrimaryHeading);

        if (_fishWaterGeom.FoundCliff)
        {
            AddCandidateHeading(_fishWaterGeom.CliffBisector);
            var sweep = Math.Clamp(_fishWaterGeom.SectorHalfWidth * 0.55f,
                                   20f * MathF.PI / 180f, 34f * MathF.PI / 180f);
            AddCandidateHeading(_fishWaterGeom.CliffBisector - sweep);
            AddCandidateHeading(_fishWaterGeom.CliffBisector + sweep);
        }

        if (_fishWaterGeom.HoleHeading is { } hh)
            AddCandidateHeading(hh);

        if (meta is { Heading: { } hFallback })
            AddCandidateHeading(hFallback);

        // Last-resort compass spread if no cliff edge was near us at all.
        if (_fishHeadings.Count < 4)
        {
            var baseH = _fishHeadings.Count > 0 ? _fishHeadings[0] : 0f;
            AddCandidateHeading(baseH - MathF.PI / 2f);
            AddCandidateHeading(baseH + MathF.PI / 2f);
            AddCandidateHeading(baseH + MathF.PI);
        }

        _fishCurrentHeading = _fishHeadings[0];
        _fishPlanReady      = true;
        GameUiHelper.SetPlayerRotation(_fishCurrentHeading);

        Plugin.Log.Information(
            $"Stand {_fishStandIndex}: facing {SavedVector3.CompassLabel(_fishCurrentHeading)} " +
            $"(cliffFound={_fishWaterGeom.FoundCliff}, awayFromRim={_fishWaterGeom.AwayFromRim}, " +
            $"{_fishHeadings.Count} candidate headings).");
    }

    private void HandleFishStart()
    {
        var now    = DateTime.UtcNow;
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return;

        if (_fishInching)
        {
            if (_nav.IsBusy() && now - _fishInchIssuedAt < FishInchTimeout) return;
            if (_nav.IsBusy()) _nav.Stop();
            _fishInching        = false;
            _fishInchedThisStay = true;

            // Walking up to the rim often slides diagonally along the polygon
            // edge — rebuild the water plan here and square up to the drop-off!
            PrepareStartPlanAndFace(player.Position);
            _fishStartAt = now + FishStartSettle;
            return;
        }

        // Never turn or cast while vnavmesh is still sliding to a halt.
        if (_nav.IsBusy())
        {
            _nav.Stop();
            _fishStartAt = now + TimeSpan.FromMilliseconds(400);
            return;
        }

        if (!_fishPlanReady)
        {
            PrepareStartPlanAndFace(player.Position);
            _fishStartAt = now + FishStartSettle;
            return;
        }

        if (now < _fishStartAt) return;

        if (_fishStartSent)
        {
            // Out of bait / no bait equipped: stop immediately without wiping a
            // verified heading for this spot.
            if (_fishToastNoBait)
            {
                _fishStartSent   = false;
                _fishToastNoBait = false;
                Plugin.ChatGui.PrintError(
                    "[DiademGatherer] Out of bait (or no bait equipped) — restock/equip bait and start again. Stopping.");
                Stop();
                _autoLogout.Schedule("out of bait");
                return;
            }

            // Transient "while moving / jumping" toast: retry the same heading
            // without burning our angle/inch budget.
            if (_fishToastMoving && now - _fishStartSentAt >= TimeSpan.FromMilliseconds(600)
                && _fishMoveToastRetries < 3)
            {
                _fishStartSent   = false;
                _fishToastMoving = false;
                _fishMoveToastRetries++;
                GameUiHelper.SetPlayerRotation(_fishCurrentHeading);
                _fishStartAt = now + TimeSpan.FromMilliseconds(650);
                return;
            }

            var fastRejected = _fishToastRejected && now - _fishStartSentAt >= FishToastFastFail;
            if (!fastRejected && now - _fishStartSentAt < FishStartVerify) return;

            _fishStartSent     = false;
            _fishToastRejected = false;
            _fishToastMoving   = false;
            _fishStartTries++;

            if (_fishStartTries >= MaxFishStartTries)
            {
                // Whatever heading was cached for this spot didn't work; clear
                // its verified flag so next visit re-solves fresh (built-in
                // stands are immutable truth and aren't overwritten).
                if (!IsBuiltInStand(_fishStandIndex))
                    _config.InvalidateFishingHeading(_fishHole.Label, ConfigStandIndex(_fishStandIndex));

                _fishConsecutiveFailedStands++;
                var maxFailedStands = Math.Max(2, Math.Min(StandCount, 6));
                if (_fishStandIndex != 0 && _fishConsecutiveFailedStands < maxFailedStands)
                {
                    Plugin.ChatGui.PrintError(
                        $"[DiademGatherer] Couldn't start fishing at shuffle spot {_fishStandIndex} — " +
                        "moving on to the next one. Re-record that spot if this keeps happening.");
                    ShiftStandPoint($"couldn't start at shuffle spot {_fishStandIndex}");
                    return;
                }

                // Even at the main spot, if shuffle spots exist and we haven't
                // rotated away yet, try moving to one rather than ending the run.
                if (_fishStandIndex == 0 && StandCount >= 2 && _fishMainSpotRotations < 1
                    && _fishConsecutiveFailedStands < maxFailedStands)
                {
                    _fishMainSpotRotations++;
                    Plugin.ChatGui.PrintError(
                        "[DiademGatherer] Couldn't cast from the main spot — rotating to a shuffle spot.");
                    ShiftStandPoint("couldn't start at main spot");
                    return;
                }

                Plugin.ChatGui.PrintError(
                    $"[DiademGatherer] AutoHook wouldn't start fishing after {MaxFishStartTries} tries, " +
                    "including turning toward the water and stepping up to the rim. Stand where you " +
                    "can cast and press \"Record main spot\", or check the preset. Stopping.");
                Stop();
                return;
            }

            // Decide the next recovery action:
            //   • If we know there is > 2.5y of ground between us and the cliff
            //     rim, step straight toward the cliff edge right away rather than
            //     trying three angles from inland.
            //   • Otherwise try up to 3 headings at the current spot (e.g.
            //     primary, pure perpendicular, ±sweep), then step closer to the
            //     rim if we can, then try the remaining headings.
            var shouldTryStep = _fishInchSteps < 2
                             && ((_fishWaterGeom.AwayFromRim && _fishInchSteps == 0)
                                 || _fishHeadingCursor >= Math.Min(2, _fishHeadings.Count - 1));

            if (shouldTryStep && TryStepTowardRim(player.Position))
                return;

            if (_fishHeadingCursor + 1 < _fishHeadings.Count)
            {
                _fishHeadingCursor++;
                _fishCurrentHeading = _fishHeadings[_fishHeadingCursor];
                GameUiHelper.SetPlayerRotation(_fishCurrentHeading);
                Plugin.Log.Information(
                    $"Turning to {SavedVector3.CompassLabel(_fishCurrentHeading)} " +
                    $"(candidate {_fishHeadingCursor + 1}/{_fishHeadings.Count}).");
                _fishStartAt = now + TimeSpan.FromMilliseconds(550);
                return;
            }

            // Exhausted headings at this position — try one more step to the rim
            // if available, otherwise wrap back to the primary heading once.
            if (_fishInchSteps < 2 && TryStepTowardRim(player.Position))
                return;

            _fishCurrentHeading = _fishHeadings[0];
            GameUiHelper.SetPlayerRotation(_fishCurrentHeading);
            _fishStartAt = now + FishStartSettle;
            return;
        }

        // Re-assert our water heading immediately before /ahstart so nothing
        // nudged the character's rotation during the settle beat.
        GameUiHelper.SetPlayerRotation(_fishCurrentHeading);
        Plugin.Log.Information(
            $"Starting AutoHook (try {_fishStartTries + 1}, " +
            $"facing {SavedVector3.CompassLabel(_fishCurrentHeading)}).");
        _autoHook.Enable();
        _autoHook.StartFishing();
        _fishStartSent   = true;
        _fishStartSentAt = now;
    }

    // Step perpendicular toward the local cliff rim (NOT toward SheetHolePosition
    // 40y down the island!). Returns false without wasting a tick if we are
    // already right on the navmesh boundary and can't step any closer.
    private bool TryStepTowardRim(Vector3 here)
    {
        var edgeHeading = _fishWaterGeom.FoundCliff
            ? _fishWaterGeom.CliffBisector
            : _fishCurrentHeading;
        var dir = HeadingForward(edgeHeading);

        // Probe progressively shorter steps along `dir` to find the furthest
        // walkable mesh point closer to the rim on our shelf.
        ReadOnlySpan<float> distances = [2.0f, 1.5f, 1.0f, 0.65f];
        Vector3? bestTarget = null;
        foreach (var d in distances)
        {
            var want = new Vector3(here.X + dir.X * d, here.Y, here.Z + dir.Y * d);
            var snap = _nav.NearestPoint(want, 1.2f, 2.5f);
            if (snap == null) continue;
            if (MathF.Abs(snap.Value.Y - here.Y) > 2.5f) continue;

            var deltaXZ = new Vector2(snap.Value.X - here.X, snap.Value.Z - here.Z);
            var forwardGain = Vector2.Dot(deltaXZ, dir);
            if (forwardGain >= 0.35f)
            {
                bestTarget = snap.Value;
                break;
            }
        }

        if (bestTarget == null)
        {
            Plugin.Log.Debug("Already at the navmesh rim — no further forward step available.");
            _fishInchSteps = 2;
            return false;
        }

        var target = bestTarget.Value;
        Plugin.Log.Information(
            $"Stepping {Vector3.Distance(here, target):F1}y toward the cliff rim " +
            $"({SavedVector3.CompassLabel(edgeHeading)}) to <{target.X:F1}, {target.Y:F1}, {target.Z:F1}>.");

        if (_nav.MoveCloseTo(target, fly: false, range: 0.25f))
        {
            _fishInchSteps++;
            _fishInching      = true;
            _fishInchIssuedAt = DateTime.UtcNow;
            return true;
        }

        _fishInchSteps++;
        return false;
    }

    private static Vector2? SheetHolePosition(DiademData.FishingHole hole)
    {
        try
        {
            foreach (var row in Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.FishingSpot>())
            {
                if (row.TerritoryType.RowId != DiademData.DiademTerritoryId) continue;
                var name = row.PlaceName.ValueNullable?.Name.ExtractText();
                if (string.Equals(name, hole.SpotName, StringComparison.OrdinalIgnoreCase))
                    return new Vector2(row.X, row.Z);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug($"FishingSpot sheet read failed: {ex.Message}");
        }
        return null;
    }

    private void HandleFishingActive()
    {
        if (DateTime.UtcNow >= _fishCountAt)
        {
            _fishCountAt = DateTime.UtcNow + FishCountInterval;
            if (_fishItemId != 0)
            {
                var net = ItemHelper.CountInInventory(_fishHole.TargetFish) - _fishCountAtStart;
                if (net > _fishCaught)
                {
                    var gained = net - _fishCaught;
                    _fishCaught           = net;
                    _lastGatherAt         = DateTime.UtcNow;
                    _gathersThisInstance += gained;

                    _fishLineLastOut = DateTime.UtcNow;
                    _fishKicks       = 0;
                    Plugin.Log.Information(
                        $"+{gained} {_fishHole.TargetFish} " +
                        $"({_fishCaught} this instance, ~{_fishCaught * _fishHole.PointsEach:N0} pts).");
                }
            }

            // If our line is out of the water and we have 0 bait left, stop cleanly
            // instead of sitting idle or reinstancing with no bait.
            if (!Plugin.Condition[ConditionFlag.Fishing]
                && ItemHelper.BaitCountForHole(_fishHole, out var baitName) == 0)
            {
                Plugin.ChatGui.PrintError($"[DiademGatherer] Out of {baitName} — stopping.");
                Stop();
                _autoLogout.Schedule($"out of {baitName}");
                return;
            }
        }

        if (_config.AutoReinstance && IsReinstanceDue)
        {
            StopAutoHook("reinstancing");
            BeginReinstance("instance timer");
            return;
        }

        // Can't cast while mounted — re-approach immediately instead of burning
        // all 8 cast attempts and invalidating the stand heading.
        if (Plugin.Condition[ConditionFlag.Mounted])
        {
            Plugin.Log.Warning($"Mounted in FishingActive at {_fishHole.SpotName} — re-approaching.");
            StopAutoHook("mounted");
            ResetFishApproach();
            SetState(BotState.FishingApproach);
            return;
        }

        // Drive and verify the first cast of this stay.
        if (!_fishLineSeen)
        {
            if (Plugin.Condition[ConditionFlag.Fishing])
            {
                _fishLineSeen                = true;
                _fishLineLastOut             = DateTime.UtcNow;
                _fishSettledAt               = DateTime.UtcNow;
                _fishMainSpotRotations       = 0;
                _fishConsecutiveFailedStands = 0;
                if (_fishInching && _nav.IsBusy()) _nav.Stop();
                _fishInching = false;

                if (Plugin.ObjectTable.LocalPlayer is { } lp)
                {
                    _fishCurrentHeading = lp.Rotation;
                    var isCustom = !IsBuiltInStand(_fishStandIndex);
                    var learned  = isCustom
                                && _config.RememberWorkingFishingStand(
                                       _fishHole.Label, ConfigStandIndex(_fishStandIndex), lp.Position, lp.Rotation,
                                       updatePos: _fishInchedThisStay);
                    if (_fishInchedThisStay && isCustom)
                    {
                        _fishStand = lp.Position;
                        if (_fishStandIndex == 0) _fishSpot = lp.Position;
                    }
                    Plugin.Log.Information(
                        $"Line in the water facing {SavedVector3.CompassLabel(lp.Rotation)}" +
                        (_fishStartTries > 0 ? $" after {_fishStartTries + 1} tries" : "") +
                        (learned ? " (saved verified spot/heading)." : "."));
                }
            }
            else
            {
                HandleFishStart();
                return;
            }
        }

        if (_config.FishReposition
            && _fishSettledAt != DateTime.MinValue
            && DateTime.UtcNow - _fishSettledAt >= TimeSpan.FromMinutes(_config.FishRepositionMinutes))
        {
            ShiftStandPoint($"fished here {_config.FishRepositionMinutes} min, fish are wary");
            return;
        }

        var settled = _fishSettledAt != DateTime.MinValue
                   && DateTime.UtcNow - _fishSettledAt > FishMinDwell;

        var player = Plugin.ObjectTable.LocalPlayer;
        if (settled && player != null && _fishStand != null)
        {
            var spot = _fishStand.Value;
            var drift = Vector2.Distance(new Vector2(spot.X, spot.Z),
                                         new Vector2(player.Position.X, player.Position.Z));

            var cannotFish = !Plugin.Condition[ConditionFlag.Fishing] && !CanCastLine();
            if (Plugin.Condition[ConditionFlag.Mounted] || (cannotFish && drift > FishDriftLimit))
            {
                Plugin.Log.Warning($"Moved out of {_fishHole.SpotName} " +
                                   $"(drift {drift:F1}y, mounted={Plugin.Condition[ConditionFlag.Mounted]}, " +
                                   $"castable={CanCastLine()}) — re-approaching.");
                StopAutoHook("out of the hole");
                ResetFishApproach();
                SetState(BotState.FishingApproach);
                return;
            }
        }

        if (Plugin.Condition[ConditionFlag.Fishing])
        {
            _fishLineLastOut = DateTime.UtcNow;
            _fishKicks       = 0;
            return;
        }

        if (DateTime.UtcNow - _fishLineLastOut < FishIdleBeforeKick) return;
        if (DateTime.UtcNow < _fishKickAt) return;

        // If the first idle re-kick didn't resume casting (e.g. character was
        // bumped or turned away from the water mid-stay), hand back to
        // HandleFishStart so it re-solves facing, steps to the rim if needed,
        // or shifts/stops cleanly after MaxFishStartTries.
        if (_fishKicks >= 1)
        {
            _fishKicks++;
            Plugin.Log.Warning("Still no line after idle kick — re-running water-facing start.");
            ResetFishStartState(TimeSpan.FromMilliseconds(300));
            return;
        }

        _fishKicks++;
        _fishKickAt = DateTime.UtcNow + FishKickSpacing;
        Plugin.Log.Warning($"No line out for {FishIdleBeforeKick.TotalSeconds:F0}s — " +
                           $"re-facing {SavedVector3.CompassLabel(_fishCurrentHeading)} and re-kicking AutoHook.");
        GameUiHelper.SetPlayerRotation(_fishCurrentHeading);
        if (!ApplyFishingPreset())
        {
            Stop();
            return;
        }
        _autoHook.Enable();
        _autoHook.StartFishing();
    }

    private bool ApplyFishingPreset()
    {
        if (_config.UseBuiltInAutoHookPreset && DiademFishingPresets.TryGet(_fishHole.Label, out var encoded))
        {
            if (_autoHookTempPreset)
                _autoHook.DeleteAllAnonymousPresets();

            _autoHookTempPreset = _autoHook.CreateAndSelectAnonymousPreset(encoded);
            if (_autoHookTempPreset) return true;

            Plugin.ChatGui.PrintError(
                $"[DiademGatherer] Failed to load the built-in AutoHook preset for {_fishHole.Label} " +
                "(is AutoHook up to date?). Stopping rather than fishing with an unknown preset.");
            return false;
        }

        _autoHook.SelectPreset(_config.AutoHookPreset);
        return true;
    }

    private void StopAutoHook(string why)
    {
        if (!_autoHookOn && !_autoHookTempPreset) return;
        if (_autoHookOn)
        {
            _autoHookOn = false;
            Plugin.Log.Information($"Switching AutoHook off ({why}).");
            _autoHook.Disable();
        }
        if (_autoHookTempPreset)
        {
            _autoHookTempPreset = false;
            Plugin.Log.Information($"Removing temporary AutoHook preset ({why}).");
            _autoHook.DeleteAllAnonymousPresets();
        }
    }
}
