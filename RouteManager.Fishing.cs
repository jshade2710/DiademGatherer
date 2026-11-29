using System.Numerics;
using Dalamud.Game.ClientState.Conditions;

namespace DiademGatherer;

// Diadem fishing. Structurally the opposite of the gathering routes: there is
// one spot, we never leave it, and we don't drive the rod at all — AutoHook
// does. So this file is mostly about getting the character to stand in exactly
// the right place, handing over, and noticing when the handover stopped working.
//
// What we keep ownership of:
//   • flying to the hole and landing in it
//   • selecting the AutoHook preset and switching AutoHook on/off
//   • the instance clock, certification, repair and shopping (shared with the
//     gathering routes — all of that already existed)
//   • noticing that no line is in the water and re-kicking the session
//
// What AutoHook owns: every cast, tug read, hookset, Double/Triple Hook, GP
// spend and bait swap. We never send a fishing action ourselves.
public sealed partial class RouteManager
{
    // Cast. Hard-coded rather than resolved by name because "Cast" is a short
    // and not-necessarily-unique string in the Action sheet, and getting the
    // wrong row here would mean silently mis-answering "are we standing in a
    // fishing hole" — the one question this state machine turns on.
    private const uint CastActionId = 289;

    // Standing tolerance. A fishing hole is a disc a few yalms across, so this
    // is deliberately tighter than the route's ArrivalRadius: "close to the
    // hole" and "in the hole" are different things, and only the second casts.
    private const float FishArriveH = 2.5f;
    private const float FishArriveV = 3f;

    // How far we may drift from the hole before we go back and stand in it.
    // Generous relative to FishArriveH: once a line is out we're committed, and
    // the cost of a needless re-approach (AutoHook off, fly, land, restart) is
    // far higher than a yalm of slop.
    private const float FishDriftLimit = 8f;

    private static readonly TimeSpan FishApproachTimeout  = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan FishLandPressSpacing = TimeSpan.FromMilliseconds(500);

    // How far short of the hole the combined path lands before walking in. The
    // same value the node approach uses: big enough that the ground leg is a
    // real walk-in rather than a single waypoint, small enough not to be a hike.
    private const float FishLandingDistance = 6f;

    // Let the landing animation finish before handing the rod over. The game
    // refuses actions "while jumping", and a refused /ahstart is invisible —
    // AutoHook reports nothing back, so we'd sit on a dry rod until the 30s idle
    // watchdog noticed and re-kicked. Costing a second here is much the cheaper
    // of the two.
    private static readonly TimeSpan FishLandingSettle = TimeSpan.FromMilliseconds(600);

    // No horizontal progress for this long means the flight is wedged against
    // geometry rather than flying. vnavmesh still reports itself busy in that
    // state, so without this we hover until the whole approach times out.
    private static readonly TimeSpan FishStallWindow = TimeSpan.FromSeconds(10);

    // Approach attempts before we give up on the run. The first flight in is the
    // longest and least predictable thing fishing does — mesh still settling, a
    // spawn platform a couple of hundred yalms below the hole, a touch-down spot
    // that won't take a dismount — and stopping the run over one bad flight
    // throws away the whole instance behind it.
    private const int MaxFishApproachTries = 3;

    // How long the rod may be out of the water before we assume AutoHook has
    // stopped driving and re-kick it. A full Sweatfish cycle (cast, wait past
    // the 14s window, hook, reel) runs well under this; a stalled session shows
    // up as the flag simply never coming back on.
    private static readonly TimeSpan FishIdleBeforeKick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FishKickSpacing    = TimeSpan.FromSeconds(10);
    private const int MaxFishKicks = 3;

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
    private float    _fishBestH       = float.MaxValue;
    private DateTime _fishStallSince  = DateTime.MinValue;
    private int      _fishApproachTries;
    private bool     _fishWasAirborne;    // for spotting the touch-down
    private DateTime _fishLandedAt    = DateTime.MinValue;
    private DateTime _fishInPosSince  = DateTime.MinValue;    private static readonly TimeSpan FishOnSpotGrace = TimeSpan.FromSeconds(2);

    private bool     _autoHookOn;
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
    private int      _fishRepositions;
    private DateTime _fishSettledAt = DateTime.MinValue;

    // How long to try to move off the old spot before writing the shuffle off.
    private static readonly TimeSpan FishShiftAbandon = TimeSpan.FromSeconds(20);

    // Under this, walk. Mounting and flying to shuffle three yalms along a
    // ledge would be both slower than walking and unmistakably mechanical.
    private const float FishWalkUnder = 30f;

    // Minimum time settled before a drift check may bail out again. Guards
    // against any arrived/moved-out disagreement becoming a frame-rate loop.
    private static readonly TimeSpan FishMinDwell = TimeSpan.FromSeconds(5);

    // How far a wariness shuffle must actually carry us before it counts.
    // The point of the shuffle is the movement, not the arrival, so this is
    // asserted directly rather than inferred from being near the new target.
    private const float FishShiftMinMoved = 2.5f;

    public bool IsFishing  => _state is BotState.FishingApproach or BotState.FishingActive;
    public int  FishCaught => _fishCaught;

    // For the UI: which stand point we're on and how long until the next shuffle.
    public int FishStandIndex  => _fishStandIndex;
    public int FishRepositions => _fishRepositions;

    public TimeSpan? FishUntilShift
        => !_config.FishReposition || _fishSettledAt == DateTime.MinValue
            ? null
            : TimeSpan.FromMinutes(_config.FishRepositionMinutes) - (DateTime.UtcNow - _fishSettledAt);

    // The hole this run is actually working while running, and the configured
    // one otherwise — so changing the dropdown mid-run can't make the status
    // panel claim we're somewhere we aren't.
    public DiademData.FishingHole FishingHole
        => _running && IsFishing ? _fishHole : DiademData.FishingHoleByLabel(_config.FishingHoleLabel);

    // ── Entry ──────────────────────────────────────────────────────────────────

    // Begin (or resume, after a reinstance) the fishing loop. Safe to call with
    // the spot already resolved — the sheet lookup is cached in _fishSpot.
    private void BeginFishing()
    {
        _fishHole = DiademData.FishingHoleByLabel(_config.FishingHoleLabel);

        if (_fishItemId == 0)
            _fishItemId = ItemHelper.ResolveItemId(_fishHole.TargetFish);

        // The catch count is a DELTA against inventory, so it has to be
        // rebaselined every time we re-enter: certification empties the fish
        // out, and counting from a stale baseline would read as a big negative.
        _fishCountAtStart = _fishItemId == 0 ? 0 : ItemHelper.CountInInventory(_fishHole.TargetFish);
        _fishCaught       = 0;

        _fishKicks         = 0;
        _fishApproachTries = 1;
        _fishLandedAt      = DateTime.MinValue;
        _fishWasAirborne   = false;
        _fishWater         = null;      // hole may have changed in the dropdown
        ResetFishApproach();

        // A fresh instance is fresh fish, so the wariness ring resets to the
        // hole itself rather than carrying a shift across the reinstance.
        _fishStandIndex    = 0;
        _fishStand         = null;
        _fishShiftFrom     = null;
        _fishSettledAt     = DateTime.MinValue;
        _fishRepositions   = 0;
        _fishKickAt        = DateTime.MinValue;
        _fishLineLastOut   = DateTime.MinValue;
        _jumpAttempts      = 0;
        _jumpRetryAt       = DateTime.MinValue;
        _mountRetryAt      = DateTime.MinValue;
        _retryAt           = DateTime.MinValue;

        // Force AutoHook off for the approach, unconditionally — not via
        // StopAutoHook, which no-ops when we don't think we switched it on.
        // AutoHook is very often already enabled from the user's own session, and
        // then it would start casting the moment we land, on whatever preset
        // happened to be selected. Off now, on in EnterFishingActive, means the
        // preset is always chosen before the first cast.
        _autoHook.Disable();
        _autoHookOn = false;

        SetState(BotState.FishingApproach);
    }

    // Everything the approach leg owns, cleared so the next attempt reasons from
    // where we actually are rather than from a half-finished path. All three
    // callers mean the same thing — "start the flight over": entering fishing, a
    // wariness shuffle, and a retry after the approach timed out.
    private void ResetFishApproach()
    {
        _nav.Stop();
        _pathBuilder.Reset();         // shared with the node approach; never both at once
        _fishApproachSince = DateTime.UtcNow;
        _fishNavIssued     = false;
        _fishNavRetryAt    = DateTime.MinValue;
        _fishGroundLeg     = 0;
        _fishLandPressAt   = DateTime.MinValue;
        _fishBestH         = float.MaxValue;
        _fishStallSince    = DateTime.UtcNow;
    }

    // ── Spot resolution ────────────────────────────────────────────────────────

    // A fishing hole's world position, from the game's own FishingSpot sheet.
    //
    // This is why no coordinates are hard-coded for fishing: the sheet carries
    // real world X/Z for every hole, which is both exact and robust to the
    // Diadem being re-laid out. The sheet gives no Y — holes sit on cloud
    // shelves anywhere from Y -4 to Y +34 — so the altitude is snapped off the
    // navmesh with a deliberately tall vertical extent, the same trick
    // CombinedPath uses for nodes sunk into terrain.
    private Vector3? ResolveFishingSpot(DiademData.FishingHole hole)
    {
        // A recorded spot is an explicit override and wins: it exists precisely
        // for the cases where the sheet lookup can't work.
        if (_config.TryGetFishingSpot(hole.Label, out var recorded))
        {
            Plugin.Log.Information($"[DiademGatherer] Using the recorded spot for {hole.SpotName}: " +
                                   $"<{recorded.X:F1}, {recorded.Y:F1}, {recorded.Z:F1}>.");
            return recorded;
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
            Plugin.Log.Error(ex, "[DiademGatherer] Reading the FishingSpot sheet failed");
        }

        if (!found)
        {
            Plugin.ChatGui.PrintError(
                $"[DiademGatherer] Couldn't find \"{hole.SpotName}\" in the game's fishing-spot data " +
                "(non-English client?). Fly there yourself, stand in the hole, and press " +
                "\"Record this spot\" in the Fishing panel.");
            return null;
        }

        // Snap onto the mesh. halfExtentY is huge on purpose: we may be issuing
        // this from the spawn platform hundreds of yalms below the hole, and the
        // query is for "the mesh at this X/Z", not "the mesh near my altitude".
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

        Plugin.Log.Information($"[DiademGatherer] {hole.SpotName} resolved from the FishingSpot sheet " +
                               $"to <{snapped.Value.X:F1}, {snapped.Value.Y:F1}, {snapped.Value.Z:F1}> " +
                               $"(sheet X {x:F0}, Z {z:F0}).");
        return snapped;
    }

    // ── Standing positions ─────────────────────────────────────────────────────

    // Fish grow wary of a fisher who parks in one place, and the bite rate drops
    // off after roughly three quarters of an hour. Moving resets it — but NOT a
    // few yalms. v0.2.0–0.2.5 shuffled round a 5-yalm ring and came back, and
    // the fish stayed wary: you have to move well down the island. Where the
    // island's other fishable ground is can't be read off any sheet, so those
    // spots are recorded by hand ("Add shuffle spot" in the Fishing panel).
    //
    // Position 0 is the hole itself (recorded override or sheet); 1..N are the
    // recorded shuffle spots, visited in the order they were recorded. A fixed
    // rotation rather than random picks, so a bad spot shows up in the log as
    // the same index every time.
    private int StandCount => 1 + _config.GetShufflePoints(_fishHole.Label).Count;

    private Vector3 StandPoint(int index)
    {
        if (index <= 0) return _fishSpot!.Value;

        var points = _config.GetShufflePoints(_fishHole.Label);
        if (points.Count == 0) return _fishSpot!.Value;

        // Exact, not snapped: the player stood here and could cast, which is a
        // better answer than anything the mesh can give us.
        return points[(index - 1) % points.Count];
    }

    private bool _warnedNoShufflePoints;

    // Step to the next position in the rotation. Called on the wariness clock,
    // and also as the recovery when a position turns out not to be castable.
    private void ShiftStandPoint(string why)
    {
        if (StandCount < 2)
        {
            // Nowhere worth moving to. A short hop doesn't reset the fish, so
            // pretending to shuffle would cost a recast and buy nothing. Restart
            // the clock so we don't re-ask every frame, and say why once.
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

        _fishStandIndex = (_fishStandIndex + 1) % StandCount;
        _fishStand      = StandPoint(_fishStandIndex);
        _fishRepositions++;

        // Remember where we're moving FROM, so arrival can insist we actually
        // went somewhere. Without this the shuffle silently no-ops: /ahoff
        // doesn't reel in, so the line is still out, ConditionFlag.Fishing is
        // still true, and arrival fired 14ms later at h=3.5 having moved zero
        // yalms — resetting the clock without resetting the fish.
        _fishShiftFrom = Plugin.ObjectTable.LocalPlayer?.Position;

        StopAutoHook(why);
        _fishApproachTries = 1;
        ResetFishApproach();

        Plugin.Log.Information(
            $"[DiademGatherer] {why} — moving to stand point {_fishStandIndex}/{StandCount - 1} " +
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
            // Mesh-build time is NOT approach time. On a fresh zone-in the mesh
            // can take a minute or more to finish, and that used to be charged
            // against the two-minute approach budget: we'd arrive with twenty
            // seconds left to fly a couple of hundred yalms and then stop the run
            // for "couldn't get into the hole". NavReadyTimeout already bounds
            // this wait on its own.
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

        // Where we're actually aiming: the hole, shifted by however many times
        // we've had to shuffle off the fish's radar. Index 0 is the hole itself.
        _fishStand ??= StandPoint(_fishStandIndex);

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return;

        var spot = _fishStand.Value;
        var hSep = Vector2.Distance(new Vector2(spot.X, spot.Z),
                                    new Vector2(player.Position.X, player.Position.Z));
        var vSep = MathF.Abs(spot.Y - player.Position.Y);

        var mounted  = Plugin.Condition[ConditionFlag.Mounted];
        var inFlight = Plugin.Condition[ConditionFlag.InFlight];

        // Note the instant we come off the mount or out of the air. The handover
        // below waits a moment on this: casting during the landing animation is
        // refused, and a refused cast from AutoHook is silent.
        var airborne = mounted || inFlight;
        if (_fishWasAirborne && !airborne) _fishLandedAt = DateTime.UtcNow;
        _fishWasAirborne = airborne;

        if (DateTime.UtcNow >= _fishLogAt)
        {
            Plugin.Log.Information($"[DiademGatherer] {_fishHole.SpotName} approach: " +
                                   $"h={hSep:F1} v={vSep:F1} mounted={mounted} inFlight={inFlight} " +
                                   $"castable={CanCastLine()}");
            _fishLogAt = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        }

        // Arrived = standing in position AND able to fish from it.
        //
        // "...or a line is already out" covers AutoHook being enabled globally
        // and starting by itself the instant we touch down; Cast is then refused
        // for the obvious reason, and testing castability alone would strand us
        // here until the timeout while the character fished happily.
        //
        // BOTH halves are gated on position, and that gate is load-bearing.
        // Without it this clause fires wherever a line happens to be out — and
        // the drift check in FishingActive then immediately says "you're 17
        // yalms from the spot, go back". The two guards flip-flopped at frame
        // rate, spraying /ahoff + /ahon + /ahstart at AutoHook ~33 times a
        // second until the run was stopped by hand.
        var inPosition = hSep <= FishArriveH && vSep <= FishArriveV;

        // Mid-shuffle, "in position" is not enough — we must have genuinely
        // left where we started, or the shuffle achieved nothing.
        var movedEnough = _fishShiftFrom is not { } from
                       || Vector2.Distance(new Vector2(from.X, from.Z),
                                           new Vector2(player.Position.X, player.Position.Z))
                          >= FishShiftMinMoved;

        // And give the touch-down a moment to finish. Without it we hand over
        // mid-animation, AutoHook's first cast is refused, and because AutoHook
        // tells us nothing we only find out 30 seconds later when the idle
        // watchdog re-kicks it. _fishLandedAt stays MinValue when we walked here
        // on foot, so a shuffle isn't delayed by a landing that never happened.
        var landed = DateTime.UtcNow - _fishLandedAt >= FishLandingSettle;

        // Standing on the spot but the game won't offer Cast yet: hand over
        // anyway after a moment. Every stand point is a place the player has
        // fished from (recorded, or the hole itself), so "can't cast here" means
        // "a step short of the edge", and HandleFishStart's retry-and-inch-toward-
        // the-water deals with exactly that. The old answer — give up on the
        // spot and walk back to the main one — turned every shuffle into a
        // round trip.
        if (!mounted && !inFlight && inPosition)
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

        // A shuffle that can't get us moving is a shuffle we give up on. Losing
        // one reposition is a far smaller cost than letting the approach time
        // out and stop a run that was otherwise fishing perfectly well.
        if (_fishShiftFrom != null && !movedEnough
            && DateTime.UtcNow - _fishApproachSince > FishShiftAbandon)
        {
            Plugin.Log.Warning($"[DiademGatherer] Couldn't move off the old spot in " +
                               $"{FishShiftAbandon.TotalSeconds:F0}s — abandoning this shuffle and " +
                               "carrying on fishing where we are.");
            _fishShiftFrom  = null;
            _fishStandIndex = (_fishStandIndex - 1 + StandCount) % StandCount;
            _fishStand      = StandPoint(_fishStandIndex);
            return;
        }

        if (DateTime.UtcNow - _fishApproachSince > FishApproachTimeout)
        {
            // One bad flight in is not a reason to throw the instance away. Most
            // of what goes wrong here is transient — a path that routed under the
            // shelf, a hover the mount wouldn't come down from — and starting the
            // flight over from where we actually ended up fixes it. So retry a
            // couple of times, and only then give up.
            if (_fishApproachTries < MaxFishApproachTries)
            {
                _fishApproachTries++;
                Plugin.Log.Warning(
                    $"[DiademGatherer] Approach to {_fishHole.SpotName} timed out at h={hSep:F1} " +
                    $"v={vSep:F1} — starting it over (attempt {_fishApproachTries}/{MaxFishApproachTries}).");

                // Come down first if we're still up there. A retry that begins in
                // the air just repeats the flight that didn't work; one that
                // begins on the ground gets a fresh ground leg out of the
                // combined path, and that is the part that actually lands us.
                if (airborne) SkillCaster.ForceDismount();
                ResetFishApproach();
                return;
            }

            _nav.Stop();
            Plugin.ChatGui.PrintError(
                $"[DiademGatherer] Couldn't get into {_fishHole.SpotName} after " +
                $"{MaxFishApproachTries} attempts (h={hSep:F1} v={vSep:F1}). Stopping — if the " +
                "position looks wrong, stand in the hole and press \"Record this spot\".");
            Stop();
            return;
        }

        if (hSep > FishArriveH || vSep > FishArriveV)
        {
            // A few yalms on foot — the wariness shuffle, or a small correction.
            // Flying this would mean mount, jump, fly three yalms, dismount.
            //
            // Issued ONCE, exactly as the gathering approach does. Re-deciding
            // every tick re-issues the pathfind each frame, which cancels and
            // restarts it before the character takes a step: a 45-minute
            // shuffle sat at h=4.6 for a full twenty seconds without moving a
            // single yalm, because every frame threw away the previous frame's
            // path. RouteManager.NativeGather.cs warns about this in so many
            // words and I walked straight into it.
            if (!mounted && hSep <= FishWalkUnder && vSep <= FishArriveV + 2f)
            {
                if (!_fishNavIssued)
                {
                    var ok = _nav.MoveCloseTo(spot, fly: false, range: 1f);
                    Plugin.Log.Information(
                        $"[DiademGatherer] Walking to <{spot.X:F1}, {spot.Y:F1}, {spot.Z:F1}> " +
                        $"({hSep:F1}y away) — vnavmesh {(ok ? "accepted" : "REFUSED")}.");
                    if (ok) _fishNavIssued = true;
                    else    _retryAt = DateTime.UtcNow + MoveRetryDelay;
                    return;
                }

                // Path finished and we're still short — re-arm, but on a delay,
                // so a route that completes without moving us can't become the
                // same every-frame thrash by another name.
                if (!_nav.IsBusy())
                {
                    _fishNavIssued = false;
                    _retryAt       = DateTime.UtcNow + MoveRetryDelay;
                }
                return;
            }

            // Mounted but standing on the ground, and close enough to walk: come
            // off the mount instead of taking off for a twenty-yalm hop. Faster,
            // and a take-off-and-land over that distance is the most mechanical
            // thing we could do in front of anyone watching.
            if (mounted && !inFlight && hSep <= FishWalkUnder)
            {
                if (_nav.IsBusy()) { _nav.Stop(); _fishNavIssued = false; }
                if (DateTime.UtcNow >= _fishLandPressAt)
                {
                    SkillCaster.ForceDismount();
                    _fishLandPressAt = DateTime.UtcNow + FishLandPressSpacing;
                }
                return;
            }

            // Anything further → fly, exactly as the route legs do, so we never
            // ground-run across the Diadem.
            if (!EnsureAirborne()) return;

            // Progress check. vnavmesh reports itself busy the whole time it is
            // shoving us into the underside of a cloud shelf, so "busy" is not
            // evidence of progress — closing distance is. Without this a wedged
            // flight hovers out the entire approach budget in silence.
            if (hSep < _fishBestH - 0.5f)
            {
                _fishBestH      = hSep;
                _fishStallSince = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - _fishStallSince > FishStallWindow)
            {
                Plugin.Log.Information($"[DiademGatherer] Flight to {_fishHole.SpotName} stalled at " +
                                       $"h={hSep:F1} for {FishStallWindow.TotalSeconds:F0}s — re-pathing.");
                _nav.Stop();
                _pathBuilder.Reset();
                _fishNavIssued  = false;
                _fishGroundLeg  = 0;
                _fishBestH      = float.MaxValue;
                _fishStallSince = DateTime.UtcNow;
            }

            if (!_fishNavIssued || (!_nav.IsBusy() && DateTime.UtcNow >= _fishNavRetryAt))
            {
                if (IssueFishingMove(player.Position, spot))
                {
                    _fishNavIssued  = true;
                    _fishNavRetryAt = DateTime.UtcNow + TimeSpan.FromSeconds(1);
                }
                return;   // either just issued, or the path is still being built
            }

            // Once the ground leg of the combined path begins, press dismount:
            // those remaining waypoints are meant to be walked.
            //
            // This is the entire point of using a combined path here. We come
            // down under navigation, onto a spot the ground route itself picked,
            // and walk in from there — instead of flying to a hover directly over
            // the hole and trying to dismount out of it. A hover over the target
            // is precisely what refuses to land: the node approach learned that
            // the expensive way (24 of its 29 dismount-in-place force-lands timed
            // out), and the fishing approach was still doing it.
            if (_fishGroundLeg > 0 && inFlight
                && _nav.Waypoints().Count <= _fishGroundLeg
                && DateTime.UtcNow >= _fishLandPressAt)
            {
                SkillCaster.ForceDismount();
                _fishLandPressAt = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            }
            return;
        }

        // In position but airborne: land. Unlike a gathering node there is
        // nothing here to interact with, so nothing dismounts us automatically —
        // we have to press it ourselves.
        if (mounted || inFlight)
        {
            if (_nav.IsBusy()) { _nav.Stop(); _fishNavIssued = false; }
            if (DateTime.UtcNow >= _fishLandPressAt)
            {
                SkillCaster.ForceDismount();
                _fishLandPressAt = DateTime.UtcNow + FishLandPressSpacing;
            }
            return;
        }

        // Standing in the right place, but the game still won't let us cast —
        // we're on the rim rather than in the disc. Walk the last stretch,
        // issuing once for the same reason as above.
        if (!_fishNavIssued)
        {
            if (_nav.MoveCloseTo(spot, fly: false, range: 0.5f)) _fishNavIssued = true;
            else _retryAt = DateTime.UtcNow + MoveRetryDelay;
        }
        else if (!_nav.IsBusy())
        {
            _fishNavIssued = false;
            _retryAt       = DateTime.UtcNow + MoveRetryDelay;
        }
    }

    // Issue the approach move the way the node approach does: prefer a COMBINED
    // path — fly to a landing point FishLandingDistance short of the hole, then
    // walk the last stretch on the ground — and fall back to a plain flight only
    // when one can't be built.
    //
    // The tier anchor matters more here than anywhere on the gathering routes.
    // The Diadem drops us in on a platform that can sit a couple of HUNDRED
    // yalms below a cloudtop hole, and CombinedPathBuilder reasons its ground leg
    // from the floor beneath US unless told otherwise. Unanchored it therefore
    // looks for a walking route from the entrance tier up to the hole, finds
    // none, and we degrade to flying straight at the hole — which is the hover
    // that wouldn't land.
    //
    // Returns true once a move has actually been issued. Pathfinding is async,
    // so this reports false for a few frames while the path is being built.
    private bool IssueFishingMove(Vector3 from, Vector3 to)
    {
        if (_pathBuilder.IsIdle)
            _pathBuilder.Start(_nav, from, to, FishLandingDistance,
                               Plugin.Condition[ConditionFlag.InFlight],
                               TierGroundAnchor(from, to, _fishHole.SpotName));

        _pathBuilder.Step(_nav, from);
        if (_pathBuilder.IsWorking) return false;   // still computing

        if (_pathBuilder.IsDone)
        {
            // No Stop() first — MoveAlong replaces the running path, and stopping
            // beforehand puts a visible hitch in the middle of the approach.
            _nav.MoveAlong(_pathBuilder.Path, fly: true);
            _fishGroundLeg = _pathBuilder.GroundLegCount;
            Plugin.Log.Information(
                $"[DiademGatherer] Heading to {_fishHole.SpotName}: combined path, " +
                $"{_pathBuilder.Path.Count} waypoints ({_fishGroundLeg} on the ground).");
            _pathBuilder.Reset();
            return true;
        }

        _pathBuilder.Reset();
        _fishGroundLeg = 0;

        // No ground route to walk in on. Fly at the hole and land on arrival —
        // worse, but it's how this worked for four versions, so it's a fallback
        // rather than a failure.
        if (_nav.MoveCloseTo(to, fly: true, range: 1.5f))
        {
            Plugin.Log.Information(
                $"[DiademGatherer] No combined path to {_fishHole.SpotName} — flying direct.");
            return true;
        }

        _retryAt = DateTime.UtcNow + MoveRetryDelay;
        return false;
    }

    // Mount + take off, the same shape HandleFlyingToNode uses. Returns true
    // once we're airborne and the caller may issue a move.
    private bool EnsureAirborne()
    {
        if (!Plugin.Condition[ConditionFlag.Mounted])
        {
            if (Plugin.Condition[ConditionFlag.InCombat]) { _stateEntered = DateTime.UtcNow; return false; }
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

        return true;
    }

    private static unsafe bool CanCastLine()
    {
        var am = FFXIVClientStructs.FFXIV.Client.Game.ActionManager.Instance();
        if (am == null) return false;
        return am->GetActionStatus(
            FFXIVClientStructs.FFXIV.Client.Game.ActionType.Action, CastActionId) == 0;
    }

    // ── Fishing ────────────────────────────────────────────────────────────────

    private void EnterFishingActive()
    {
        _nav.Stop();
        _fishNavIssued   = false;
        _fishLineLastOut = DateTime.UtcNow;   // grace period before the first kick
        _fishKicks       = 0;
        _fishSettledAt   = DateTime.UtcNow;   // the wariness clock starts here

        if (!_autoHook.IsAvailable)
        {
            Plugin.ChatGui.PrintError(
                "[DiademGatherer] AutoHook isn't installed or isn't loaded, so nothing would " +
                "actually fish. Stopping.");
            Stop();
            return;
        }

        Plugin.ChatGui.Print(
            $"[DiademGatherer] In {_fishHole.SpotName} — handing the rod to AutoHook " +
            $"(preset \"{_config.AutoHookPreset}\").");

        // Preset first, then enable: switching preset under a running session is
        // the one ordering that can leave AutoHook fishing the previous preset.
        _autoHook.SelectPreset(_config.AutoHookPreset);
        _autoHook.Enable();
        _autoHookOn = true;

        // But NOT /ahstart yet. Castable flips true while vnavmesh is still
        // sliding us the last yalm into place, and a cast while moving is
        // refused — "[AutoHook] You can't cast right now", then nothing, because
        // AutoHook doesn't retry and our only retry was 30s away. Give the
        // character a beat to stand still; HandleFishStart takes it from there.
        _fishLineSeen   = false;
        _fishStartSent  = false;
        _fishStartTries = 0;
        _fishInching    = false;
        _fishStartAt    = DateTime.UtcNow + FishStartSettle;

        SetState(BotState.FishingActive);
    }

    // ── Getting the first line in ──────────────────────────────────────────────

    // A start that hasn't put a line in the water within this long didn't take.
    // A cast shows ConditionFlag.Fishing within a fraction of a second, so this
    // is generous; it just has to be much shorter than the 30s idle watchdog.
    private static readonly TimeSpan FishStartSettle  = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FishStartVerify  = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan FishInchTimeout  = TimeSpan.FromSeconds(4);
    private const float FishInchStep    = 1.5f;
    private const int   MaxFishStartTries = 6;

    private bool     _fishLineSeen;
    private bool     _fishStartSent;
    private DateTime _fishStartAt     = DateTime.MinValue;
    private DateTime _fishStartSentAt = DateTime.MinValue;
    private int      _fishStartTries;
    private bool     _fishInching;
    private DateTime _fishInchIssuedAt = DateTime.MinValue;
    private Vector2? _fishWater;          // the hole's centre, from the sheet

    // Until the first line of a stay is in the water, start it ourselves and
    // check it took. If it didn't, step a little toward the water and try again:
    // the recorded spot (or where the walk-in stopped) can sit just short of the
    // edge, which is the "inch up a bit to start" you'd otherwise do by hand.
    private void HandleFishStart()
    {
        var now = DateTime.UtcNow;

        if (_fishInching)
        {
            if (_nav.IsBusy() && now - _fishInchIssuedAt < FishInchTimeout) return;
            if (_nav.IsBusy()) _nav.Stop();
            _fishInching = false;
            _fishStartAt = now + FishStartSettle;   // stand still before casting
            return;
        }

        if (now < _fishStartAt) return;

        if (_fishStartSent)
        {
            if (now - _fishStartSentAt < FishStartVerify) return;   // still waiting

            _fishStartSent = false;
            _fishStartTries++;
            if (_fishStartTries >= MaxFishStartTries)
            {
                // At a shuffle spot, one that won't start is a reason to move on
                // to the next spot, not to end the run. The rotation always comes
                // back round to the main spot, so the stop below still bounds it.
                if (_fishStandIndex != 0)
                {
                    Plugin.ChatGui.PrintError(
                        $"[DiademGatherer] Couldn't start fishing at shuffle spot {_fishStandIndex} — " +
                        "moving on to the next one. Re-record that spot if this keeps happening.");
                    ShiftStandPoint($"couldn't start at shuffle spot {_fishStandIndex}");
                    return;
                }

                Plugin.ChatGui.PrintError(
                    $"[DiademGatherer] AutoHook wouldn't start fishing after {MaxFishStartTries} tries, " +
                    "including stepping toward the water. Stand where you can cast and record that " +
                    "spot, or check the preset. Stopping.");
                Stop();
                return;
            }

            // First retry: just try again — the usual cause is that we were
            // still moving. After that, move.
            if (_fishStartTries == 1)
            {
                Plugin.Log.Information("[DiademGatherer] No line after /ahstart — retrying once in place.");
                _fishStartAt = now + FishStartSettle;
                return;
            }

            InchTowardWater();
            return;
        }

        Plugin.Log.Information($"[DiademGatherer] Starting AutoHook (try {_fishStartTries + 1}).");
        _autoHook.Enable();          // cheap, and covers the user toggling it off
        _autoHook.StartFishing();
        _fishStartSent   = true;
        _fishStartSentAt = now;
    }

    private void InchTowardWater()
    {
        var me = Plugin.ObjectTable.LocalPlayer?.Position;
        if (me == null) { _fishStartAt = DateTime.UtcNow + FishStartSettle; return; }
        var here = me.Value;

        _fishWater ??= SheetHolePosition(_fishHole);

        Vector2 dir;
        if (_fishWater is { } w && Vector2.Distance(w, new Vector2(here.X, here.Z)) > 0.5f)
        {
            dir = Vector2.Normalize(w - new Vector2(here.X, here.Z));
        }
        else
        {
            // No idea where the water is — try a different heading each time
            // rather than walking the same wrong way twice.
            var a = _fishStartTries * MathF.PI / 2f;
            dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
        }

        var want   = new Vector3(here.X + dir.X * FishInchStep, here.Y, here.Z + dir.Y * FishInchStep);
        var target = _nav.NearestPoint(want, FishInchStep, 3f) ?? want;

        Plugin.Log.Information(
            $"[DiademGatherer] Still no line (try {_fishStartTries}) — stepping " +
            $"{Vector3.Distance(here, target):F1}y toward the water to <{target.X:F1}, {target.Y:F1}, {target.Z:F1}>.");

        if (_nav.MoveCloseTo(target, fly: false, range: 0.3f))
        {
            _fishInching      = true;
            _fishInchIssuedAt = DateTime.UtcNow;
        }
        else
        {
            _fishStartAt = DateTime.UtcNow + FishStartSettle;
        }
    }

    // The hole's own position from the FishingSpot sheet, independent of any
    // recorded override — the recorded spot is where to STAND, this is roughly
    // where the water is, which is the direction to inch in.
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
            Plugin.Log.Debug($"[DiademGatherer] FishingSpot sheet read failed: {ex.Message}");
        }
        return null;
    }

    private void HandleFishingActive()
    {
        // Count catches first, so the watchdogs below see current numbers.
        // Throttled: CountInInventory walks every slot of every player bag, and
        // doing that 60 times a second for a two-and-a-half-hour instance is a
        // lot of work to notice a fish a second late.
        if (_fishItemId != 0 && DateTime.UtcNow >= _fishCountAt)
        {
            _fishCountAt = DateTime.UtcNow + FishCountInterval;
            var net = ItemHelper.CountInInventory(_fishHole.TargetFish) - _fishCountAtStart;
            if (net > _fishCaught)
            {
                var gained = net - _fishCaught;
                _fishCaught           = net;
                _lastGatherAt         = DateTime.UtcNow; // feeds the productivity watchdog
                _gathersThisInstance += gained;          // and the barren-instance guard

                // A fish in the bag is unambiguous proof the rotation is alive,
                // so it clears the idle watchdog outright. That matters because
                // the watchdog's other input is a condition flag: if that flag
                // ever means something narrower than "a line is out", this is
                // what stops us killing a run that was working fine.
                _fishLineLastOut = DateTime.UtcNow;
                _fishKicks       = 0;
                Plugin.Log.Information(
                    $"[DiademGatherer] +{gained} {_fishHole.TargetFish} " +
                    $"({_fishCaught} this instance, ~{_fishCaught * _fishHole.PointsEach:N0} pts).");
            }
        }

        if (_config.AutoReinstance && IsReinstanceDue)
        {
            StopAutoHook("reinstancing");
            BeginReinstance("instance timer");
            return;
        }

        // Until a line has actually gone in this stay, the start is ours to
        // drive and verify. The drift / idle / shuffle checks below all assume
        // fishing is underway, and the idle one's 30s is far too slow for this.
        if (!_fishLineSeen)
        {
            if (Plugin.Condition[ConditionFlag.Fishing])
            {
                _fishLineSeen    = true;
                _fishLineLastOut = DateTime.UtcNow;
                _fishSettledAt   = DateTime.UtcNow;   // wariness clock from the first cast
                if (_fishInching && _nav.IsBusy()) _nav.Stop();
                _fishInching = false;
                Plugin.Log.Information($"[DiademGatherer] Line in the water" +
                    (_fishStartTries > 0 ? $" after {_fishStartTries + 1} tries." : "."));
            }
            else
            {
                HandleFishStart();
                return;
            }
        }

        // Fish grow wary of a fisher who never moves and the bite rate falls
        // away; a few yalms resets it. Timed rather than detected — the tell is
        // a slow decline in bites, which is indistinguishable from a GP drought
        // until long after it has cost us.
        //
        // The clock is set in EnterFishingActive, so it measures time settled in
        // THIS spot: a reinstance, a drift recovery or a manual re-approach all
        // restart it, which is what we want, since each of those involved
        // actually moving.
        if (_config.FishReposition
            && _fishSettledAt != DateTime.MinValue
            && DateTime.UtcNow - _fishSettledAt >= TimeSpan.FromMinutes(_config.FishRepositionMinutes))
        {
            ShiftStandPoint($"fished here {_config.FishRepositionMinutes} min, fish are wary");
            return;
        }

        // Did something move us out of the hole? Judge that by POSITION, not by
        // whether Cast is currently usable: the game refuses Cast while a line
        // is out, during the reel, and through the catch animation, so a
        // castability test here would bounce us out mid-cycle every single cast.
        // Distance from the spot can't false-positive that way.
        // Minimum dwell before we'll consider bailing out again. This is a
        // structural backstop, not a tuning knob: any future disagreement
        // between "arrived" and "moved out" degrades into a slow retry instead
        // of a frame-rate loop that hammers another plugin with commands.
        var settled = _fishSettledAt != DateTime.MinValue
                   && DateTime.UtcNow - _fishSettledAt > FishMinDwell;

        var player = Plugin.ObjectTable.LocalPlayer;
        if (settled && player != null && _fishStand != null)
        {
            var spot = _fishStand.Value;
            var drift = Vector2.Distance(new Vector2(spot.X, spot.Z),
                                         new Vector2(player.Position.X, player.Position.Z));

            // Every one of these has to hold. Being mounted is on its own
            // conclusive, but distance alone is not: the resolved spot can sit
            // several yalms off the part of the hole we actually fish from, and
            // if we can still cast — or already have a line out — then we have
            // not been moved anywhere that matters.
            var cannotFish = !Plugin.Condition[ConditionFlag.Fishing] && !CanCastLine();
            if (Plugin.Condition[ConditionFlag.Mounted] || (cannotFish && drift > FishDriftLimit))
            {
                Plugin.Log.Warning($"[DiademGatherer] Moved out of {_fishHole.SpotName} " +
                                   $"(drift {drift:F1}y, mounted={Plugin.Condition[ConditionFlag.Mounted]}, " +
                                   $"castable={CanCastLine()}) — re-approaching.");
                StopAutoHook("out of the hole");
                _fishApproachSince = DateTime.UtcNow;
                _fishNavIssued     = false;
                SetState(BotState.FishingApproach);
                return;
            }
        }

        // Rod in the water? That's our only progress signal — AutoHook reports
        // no state by any route, so a stalled session is invisible except as
        // this flag never coming back on.
        if (Plugin.Condition[ConditionFlag.Fishing])
        {
            _fishLineLastOut = DateTime.UtcNow;
            _fishKicks       = 0;
            return;
        }

        if (DateTime.UtcNow - _fishLineLastOut < FishIdleBeforeKick) return;
        if (DateTime.UtcNow < _fishKickAt) return;

        if (_fishKicks >= MaxFishKicks)
        {
            Plugin.ChatGui.PrintError(
                $"[DiademGatherer] AutoHook hasn't put a line in the water after {MaxFishKicks} " +
                "attempts. Check that the preset name matches AutoHook's exactly (it is " +
                "case-sensitive and untrimmed) and that AutoHook is enabled. Stopping.");
            Stop();
            return;
        }

        _fishKicks++;
        _fishKickAt = DateTime.UtcNow + FishKickSpacing;
        Plugin.Log.Warning($"[DiademGatherer] No line out for {FishIdleBeforeKick.TotalSeconds:F0}s — " +
                           $"re-kicking AutoHook (attempt {_fishKicks}/{MaxFishKicks}).");
        _autoHook.SelectPreset(_config.AutoHookPreset);
        _autoHook.Enable();
        _autoHook.StartFishing();
    }

    // Hand the rod back. Always paired with leaving FishingActive: leaving
    // AutoHook enabled while we fly to Flotpassant would have it casting at
    // whatever it finds on the way.
    private void StopAutoHook(string why)
    {
        if (!_autoHookOn) return;
        _autoHookOn = false;
        Plugin.Log.Information($"[DiademGatherer] Switching AutoHook off ({why}).");
        _autoHook.Disable();
    }
}
