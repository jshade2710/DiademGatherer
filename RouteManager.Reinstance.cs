using System.Numerics;
using Dalamud.Game.ClientState.Conditions;

namespace DiademGatherer;

// Reinstance pipeline: leave duty -> certify (Flotpassant) -> shop (Enie) ->
// re-enter via Aurvael -> restart the route from the top.
public sealed partial class RouteManager
{
    // ── Reinstancing ───────────────────────────────────────────────────────────

    public TimeSpan? InstanceElapsed
        => _instanceEnteredAt == null ? null : DateTime.UtcNow - _instanceEnteredAt;

    private bool IsReinstanceDue
        => _instanceEnteredAt != null
        && Plugin.ClientState.TerritoryType == DiademData.DiademTerritoryId
        && DateTime.UtcNow - _instanceEnteredAt.Value >= TimeSpan.FromMinutes(_config.ReinstanceMinutes);

    // Called by the Force Reinstance button / command.
    public void TriggerReinstance()
    {
        if (!_running)
        {
            Plugin.ChatGui.PrintError("[DiademGatherer] Start the bot first — reinstance runs as part of the loop.");
            return;
        }
        if (InReinstanceFlow)
            return; // already reinstancing (any stage, incl. certify/shop)

        BeginReinstance("manual");
    }

    private void BeginReinstance(string reason)
    {
        Plugin.ChatGui.Print($"[DiademGatherer] Reinstancing ({reason}) — leaving the duty…");
        _nav.Stop();
        StopAutoHook(reason);
        _inDetour       = false;
        _detourTarget   = null;
        _reinstanceStartedAt = DateTime.UtcNow;
        _uiActionAt          = DateTime.MinValue;
        _selectClicks        = 0;
        _selectLockoutUntil  = DateTime.MinValue;
        _certInterrupted     = false;
        _certShopBlocked     = false;
        _leaveQuitTries      = 0;
        _isInitialDiademEntry = false;
        SetState(BotState.ReinstanceLeaving);
    }

    // Enter the Diadem from the Firmament via Aurvael, reusing the reinstance
    // dialogue machinery (talk → Travel to the Diadem → Yes → Commence).
    private void BeginDiademEntry()
    {
        Plugin.ChatGui.Print("[DiademGatherer] Entering the Diadem via Aurvael…");
        _reinstanceStartedAt  = DateTime.UtcNow;
        _uiActionAt           = DateTime.UtcNow + TimeSpan.FromSeconds(1);
        _selectClicks         = 0;
        _selectLockoutUntil   = DateTime.MinValue;
        _isInitialDiademEntry = true;
        SetState(BotState.ReinstanceDialogue);
    }

    private bool ReinstanceTimedOut()
    {
        if (DateTime.UtcNow - _reinstanceStartedAt <= ReinstanceTimeout) return false;
        Plugin.ChatGui.PrintError(
            "[DiademGatherer] Reinstance flow timed out (8 min). Stopping — check where you ended up.");
        Stop();
        return true;
    }

    private bool IsZoning
        => Plugin.Condition[ConditionFlag.BetweenAreas]
        || Plugin.Condition[ConditionFlag.BetweenAreas51]
        || Plugin.ObjectTable.LocalPlayer == null;

    private void PaceUi() => _uiActionAt = DateTime.UtcNow + UiClickSpacing;

    private void HandleReinstanceLeaving()
    {
        if (ReinstanceTimedOut()) return;

        if (Plugin.ClientState.TerritoryType != DiademData.DiademTerritoryId)
        {
            _leaveAttempts = 0;
            SetState(BotState.ReinstanceWaitFirmament);
            return;
        }

        if (IsZoning || DateTime.UtcNow < _uiActionAt) return;

        // Leaving duty is refused while a fishing line is out or a gathering
        // window is open. Reel in for Fisher, or close the Gathering window for
        // Miner/Botanist — bounded so an unexpected condition flag can't block exit.
        if ((Plugin.Condition[ConditionFlag.Fishing] || Plugin.Condition[ConditionFlag.Gathering])
            && _leaveQuitTries < 10)
        {
            _leaveQuitTries++;
            if (Plugin.Condition[ConditionFlag.Fishing]
                || _runMode == GatheringMode.Fishing
                || Plugin.ObjectTable.LocalPlayer?.ClassJob.RowId == SkillCaster.FisherJobId)
            {
                if (!SkillCaster.TryQuitFishing() && Plugin.Condition[ConditionFlag.Fishing])
                    SkillCaster.TryHookLine();
            }
            else if (GameUiHelper.GatheringOpen())
            {
                GameUiHelper.CloseAddon("Gathering");
            }
            PaceUi();
            return;
        }

        // Leave-duty confirmation may pop a Yes/No — guard against unrelated prompts.
        if (GameUiHelper.TryGetSelectYesnoText(out var leavePrompt)
            && IsSafeReinstanceConfirm(leavePrompt))
        {
            GameUiHelper.ClickYes();
            PaceUi();
            return;
        }

        if (GameUiHelper.ClickLeaveDuty())
        {
            _leaveAttempts = 0;
            PaceUi();
            return;
        }

        // The menu wasn't clickable. Open it and try again next tick — but log
        // WHY, because a silent loop here just re-opens the window forever.
        _leaveAttempts++;
        Plugin.Log.Debug(
            $"Leave-duty attempt {_leaveAttempts}: " +
            $"ContentsFinderMenu visible={GameUiHelper.IsVisible("ContentsFinderMenu")}");

        if (_leaveAttempts == 10)
        {
            Plugin.ChatGui.PrintError(
                "[DiademGatherer] Can't click Leave Duty — leaving the duty manually will let the bot continue.");
        }

        GameUiHelper.ShowDutyMenu(); // opens ContentsFinderMenu; clicked next tick
        PaceUi();
    }

    private int  _leaveAttempts;
    private int  _leaveQuitTries;
    private bool _certInterrupted;      // broke off certifying to spend scrips → resume after
    private bool _isInitialDiademEntry; // true when entering from Firmament via Start(), not a reinstance

    // Accumulated Firmament score per appraisal tab (0 = miner, 1 = botanist),
    // learned while certifying. -1/absent = not read yet.
    private readonly Dictionary<int, int> _gatherScoreByTab = new();

    private static string CertTabName(int tab) => tab switch
    {
        0 => "Miner", 1 => "Botanist", 2 => "Fisher", _ => $"tab {tab}",
    };

    // Score for a gathering job, falling back to the last persisted score so
    // the UI has real progress bars immediately after a restart.
    public int GatherScore(uint job)
    {
        var tab = JobCertTab(job);
        if (tab >= 0 && _gatherScoreByTab.TryGetValue(tab, out var live))
            return live;
        return _config.GetLastKnownScore(job);
    }

    private static uint CertTabJob(int tab) => tab switch
    {
        0 => SkillCaster.MinerJobId,
        1 => SkillCaster.BotanistJobId,
        2 => SkillCaster.FisherJobId,
        _ => 0u,
    };

    // The job this run earns points on. Locked to _runMode at Start() so
    // browsing other UI pages during a run never changes the active job.
    private uint ActiveJob => (_running ? _runMode : _config.Mode) switch
    {
        GatheringMode.Mining  => SkillCaster.MinerJobId,
        GatheringMode.Botany  => SkillCaster.BotanistJobId,
        GatheringMode.Fishing => SkillCaster.FisherJobId,
        _                     => 0u,
    };

    private static int JobCertTab(uint job) => job switch
    {
        SkillCaster.MinerJobId    => 0,
        SkillCaster.BotanistJobId => 1,
        SkillCaster.FisherJobId   => 2,
        _                         => -1,
    };

    // True once this job has hit the per-class cap — more gathering is wasted.
    private bool JobCapped(uint job)
    {
        var s = GatherScore(job);
        return _config.EnableScoreCap && s >= 0 && s >= _config.MaxAccumulatedScore;
    }

    // Skybuilders' scrips cap at 10k and a single inspection can pay ~1.8k, so
    // dump at the lower of the user's threshold and (cap − headroom). That way
    // certification never overflows into "you cannot carry any more".
    private const int ScripCap          = 10_000;
    private const int CertScripHeadroom = 2_000;
    private bool _certShopBlocked;

    private bool NeedsScripDumpBeforeCert()
    {
        if (_certShopBlocked) return false;                 // already tried shopping and nothing could be bought
        if (!ShopGoals.AnyPending(_config)) return false;   // nothing to spend them on
        var scrips = ItemHelper.ScripCount();
        if (scrips < 0) return false;
        return scrips >= Math.Min(_config.ScripDumpAt, ScripCap - CertScripHeadroom);
    }

    private static bool IsSafeReinstanceConfirm(string prompt)
    {
        // Reject stray social/world prompts that should never be auto-accepted.
        return !prompt.Contains("party", StringComparison.OrdinalIgnoreCase)
            && !prompt.Contains("trade", StringComparison.OrdinalIgnoreCase)
            && !prompt.Contains("teleport", StringComparison.OrdinalIgnoreCase)
            && !prompt.Contains("free company", StringComparison.OrdinalIgnoreCase)
            && !prompt.Contains("friend", StringComparison.OrdinalIgnoreCase)
            && !prompt.Contains("duel", StringComparison.OrdinalIgnoreCase)
            && !prompt.Contains("meld", StringComparison.OrdinalIgnoreCase);
    }

    private void HandleReinstanceWaitFirmament()
    {
        if (ReinstanceTimedOut() || IsZoning) return;

        if (Plugin.ClientState.TerritoryType == DiademData.FirmamentTerritoryId)
        {
            _uiActionAt = DateTime.UtcNow + TimeSpan.FromSeconds(2); // let NPCs load

            if (_config.EnableCertification)
            {
                Plugin.Log.Debug("In the Firmament — certifying at Flotpassant first.");
                _reinstanceStartedAt = DateTime.UtcNow;
                _certShopBlocked     = false;
                _certTab = 0; _certPhase = 0; _certRadioTry = 0; _certCycles = 0;
                SetState(BotState.ReinstanceCertifying);
            }
            else
            {
                ProceedToShoppingOrEntry();
            }
        }
    }

    // Firmament stops share this exit: shop only once scrips have reached the
    // Shop-tab threshold (same rule as the crafting loop — don't walk to Enie
    // after every certification for a handful of scrips), else on to Aurvael.
    private void ProceedToShoppingOrEntry()
    {
        _reinstanceStartedAt = DateTime.UtcNow;
        _uiActionAt          = DateTime.UtcNow + TimeSpan.FromSeconds(1.5);

        var scrips = ItemHelper.ScripCount();
        if (scrips >= _config.ScripDumpAt && ShopGoals.AnyPending(_config))
        {
            Plugin.ChatGui.Print($"[DiademGatherer] {scrips:N0} scrips — spending at Enie before heading back in.");
            _shop.Begin();
            SetState(BotState.ReinstanceShopping);
        }
        else
        {
            ProceedToRepairOrEntry();
        }
    }

    // Last stop before heading back in: repair if anything is worn past the
    // threshold, otherwise straight to Aurvael. Gear loses its stat bonus at 0%,
    // so it's worth the detour rather than gathering with degraded stats.
    private void ProceedToRepairOrEntry()
    {
        _reinstanceStartedAt = DateTime.UtcNow;
        _uiActionAt          = DateTime.UtcNow + TimeSpan.FromSeconds(1.5);

        // This job has hit the 500k cap — everything earned from here on is
        // worth nothing, so don't head back in. Keyed off the MODE rather than
        // the route's category: fishing runs with no route at all, and reading
        // _route?.Category there silently yielded 0 and skipped the check.
        var job = ActiveJob;
        if (job != 0 && JobCapped(job))
        {
            var jobName = CertTabName(JobCertTab(job));
            Plugin.ChatGui.Print(
                $"[DiademGatherer] {jobName} has reached " +
                $"{_config.MaxAccumulatedScore:N0} points — nothing more to earn here. Stopping.");
            Stop();
            _autoLogout.Schedule($"{jobName} reached {_config.MaxAccumulatedScore:N0} score cap");
            return;
        }

        // Don't re-enter the Diadem for fishing if we're completely out of bait.
        if (_runMode == GatheringMode.Fishing)
        {
            var baitCount = ItemHelper.BaitCountForHole(_fishHole, out var baitName);
            if (baitCount == 0)
            {
                Plugin.ChatGui.PrintError(
                    $"[DiademGatherer] Out of {baitName} — not re-entering the Diadem. Stopping.");
                Stop();
                _autoLogout.Schedule($"out of {baitName}");
                return;
            }
        }

        if (_config.EnableRepair)
        {
            var worst = ItemHelper.LowestEquippedCondition(out var wornItem);
            if (worst >= 0 && worst < _config.RepairThreshold)
            {
                // GBR checks for usable dark matter up front and aborts with a
                // message rather than opening a repair window that can't do
                // anything — otherwise we'd just burn the timeout every lap.
                if (!ItemHelper.HasRepairMaterial(wornItem))
                {
                    Plugin.ChatGui.PrintError(
                        $"[DiademGatherer] Gear at {worst}% but no dark matter to repair with — " +
                        "restock it, or turn repair off in Settings.");
                }
                else
                {
                    Plugin.ChatGui.Print($"[DiademGatherer] Gear at {worst}% — repairing before heading back in.");
                    _repairPhase = 0;
                    SetState(BotState.ReinstanceRepairing);
                    return;
                }
            }
        }

        Plugin.Log.Debug("Heading to Aurvael.");
        _selectClicks       = 0;
        _selectLockoutUntil = DateTime.MinValue;
        SetState(BotState.ReinstanceDialogue);
    }

    // Dark-matter self-repair: fire the Repair general action, then Repair All in
    // the window it opens, confirming the dark-matter prompt.
    private int _repairPhase;

    private void HandleReinstanceRepairing()
    {
        if (IsZoning) return;

        // Never let repair hold the whole loop up — head in regardless.
        if (DateTime.UtcNow - _reinstanceStartedAt > RepairTimeout)
        {
            Plugin.ChatGui.PrintError(
                "[DiademGatherer] Repair didn't complete (out of dark matter?) — continuing without it.");
            GameUiHelper.CloseAddon("Repair");
            _selectClicks       = 0;
            _selectLockoutUntil = DateTime.MinValue;
            SetState(BotState.ReinstanceDialogue);
            return;
        }

        // Repair in progress — let it finish before touching anything else.
        if (Plugin.Condition[ConditionFlag.Occupied39]) return;

        if (DateTime.UtcNow < _uiActionAt) return;
        _uiActionAt = DateTime.UtcNow + UiClickSpacing;

        // Repairs are refused while mounted — GBR bails outright on this, and in
        // the Firmament we usually are mounted.
        if (Plugin.Condition[ConditionFlag.Mounted])
        {
            SkillCaster.ForceDismount();
            return;
        }

        // Confirm the "repair with dark matter?" prompt whenever it appears.
        if (GameUiHelper.TryGetSelectYesnoText(out _)) { GameUiHelper.ClickYes(); return; }

        var worst = ItemHelper.LowestEquippedCondition();

        if (!GameUiHelper.IsVisible("Repair"))
        {
            // Repaired enough → tidy up and go.
            if (worst < 0 || worst >= _config.RepairThreshold)
            {
                // The RepairAuto window can linger after repairing and would sit
                // on top of the Aurvael dialogue — GBR force-closes it too.
                if (GameUiHelper.IsVisible("RepairAuto")) { GameUiHelper.CloseAddon("RepairAuto"); return; }

                Plugin.ChatGui.Print($"[DiademGatherer] Gear repaired ({worst}%) — heading back in.");
                _selectClicks       = 0;
                _selectLockoutUntil = DateTime.MinValue;
                SetState(BotState.ReinstanceDialogue);
                return;
            }

            SkillCaster.TryUseGeneralAction(SkillCaster.GeneralActionRepair);
            return;
        }

        // Window is open — Repair All, then let the confirm above handle the rest.
        // Once everything is mended, close it so the check above can finish.
        if (worst >= _config.RepairThreshold) { GameUiHelper.CloseAddon("Repair"); return; }

        GameUiHelper.RepairAll();
        _repairPhase++;
        if (_repairPhase > 6)
        {
            Plugin.ChatGui.PrintError(
                "[DiademGatherer] Repair window didn't mend gear after 6 tries — continuing to Diadem.");
            GameUiHelper.CloseAddon("Repair");
            _selectClicks       = 0;
            _selectLockoutUntil = DateTime.MinValue;
            SetState(BotState.ReinstanceDialogue);
        }
    }

    // ── Certification at Flotpassant ───────────────────────────────────────────
    // Per tab (miner, botanist, fisher): Auto-submit (node 8) → Request Inspection
    // (node 10), repeating while Auto-submit stays enabled, then next tab.
    // Tab radios are identified empirically: click a candidate, verify via the
    // window's active-tab value, try the next on mismatch.
    private void HandleReinstanceCertifying()
    {
        if (ReinstanceTimedOut() || IsZoning) return;

        // Pulled out of the Firmament somehow? Re-sync instead of hunting for
        // the NPC in the wrong zone until the timeout.
        if (Plugin.ClientState.TerritoryType != DiademData.FirmamentTerritoryId)
        {
            SetState(BotState.ReinstanceWaitFirmament);
            return;
        }

        if (DateTime.UtcNow < _uiActionAt) return;

        // Submission confirms are fine to accept during certification.
        if (GameUiHelper.TryGetSelectYesnoText(out var certPrompt)
            && IsSafeReinstanceConfirm(certPrompt))
        {
            GameUiHelper.ClickYes();
            PaceUi();
            return;
        }

        if (GameUiHelper.IsVisible("HWDGathereInspect"))
        {
            const string win = "HWDGathereInspect";

            switch (_certPhase)
            {
                case 0: // make sure the desired tab is active
                    if (GameUiHelper.InspectActiveTab() == _certTab)
                    {
                        _certPhase = 1;
                        return;
                    }
                    if (_certRadioTry >= GameUiHelper.InspectTabRadioNodes.Length)
                    {
                        Plugin.Log.Warning($"Couldn't switch to inspect tab {_certTab}; skipping it.");
                        AdvanceCertTab();
                        return;
                    }
                    // Try the expected radio node for this tab first (3=MIN, 4=BTN, 5=FSH),
                    // falling back through the remaining nodes only on mismatch.
                    var radioIdx = (_certTab + _certRadioTry) % GameUiHelper.InspectTabRadioNodes.Length;
                    GameUiHelper.ClickButton(win, GameUiHelper.InspectTabRadioNodes[radioIdx]);
                    _certRadioTry++;
                    _uiActionAt = DateTime.UtcNow + TimeSpan.FromMilliseconds(900);
                    return;

                case 1: // auto-submit, if there is anything to certify
                    // Per-class Firmament cap (500,000). Points past it are wasted,
                    // so stop certifying for that class. A score of -1 means we
                    // couldn't read it — treat that as "no cap" rather than
                    // stopping the run on a bad read.
                    var tabScore = GameUiHelper.InspectAccumulatedScore();

                    // Log it every pass, not just when capped. This is read on
                    // every reinstance and was only ever shown in chat (which
                    // never reaches dalamud.log) or the UI (lost on reload), so
                    // the Diadem's own turn-in history was being thrown away —
                    // while crafting has logged every turn-in since v0.1.6.
                    // Each entry is self-dating, which is what makes a rate
                    // recoverable after the fact.
                    Plugin.Log.Information($"Certify score: {CertTabName(_certTab)} "
                        + (tabScore < 0 ? "unreadable" : $"reads {tabScore:N0}")
                        + $" / cap {_config.MaxAccumulatedScore:N0}");

                    if (tabScore >= 0)
                    {
                        _gatherScoreByTab[_certTab] = tabScore;
                        _config.RecordScore(CertTabJob(_certTab), tabScore);
                        if (_config.EnableScoreCap && tabScore >= _config.MaxAccumulatedScore)
                        {
                            Plugin.ChatGui.Print(
                                $"[DiademGatherer] {CertTabName(_certTab)} is at {tabScore:N0} / " +
                                $"{_config.MaxAccumulatedScore:N0} — capped, skipping its turn-ins.");
                            AdvanceCertTab();
                            return;
                        }
                    }

                    if (!GameUiHelper.IsButtonEnabled(win, GameUiHelper.InspectAutoSubmitNode))
                    {
                        Plugin.Log.Debug($"Nothing to certify on tab {_certTab}.");
                        AdvanceCertTab();
                        return;
                    }

                    // Never cap: one inspection pays ~1.8k scrips, so break off
                    // and spend at Enie before starting a batch that would
                    // overflow, then come back and finish certifying. Checked
                    // AFTER verifying this tab actually has items to submit, so
                    // an empty tab never triggers a pointless round-trip.
                    if (NeedsScripDumpBeforeCert())
                    {
                        Plugin.ChatGui.Print(
                            $"[DiademGatherer] {ItemHelper.ScripCount():N0} scrips — spending at Enie " +
                            "before certifying more.");
                        GameUiHelper.CloseAddon(win);
                        _certInterrupted     = true;
                        _reinstanceStartedAt = DateTime.UtcNow;
                        _shop.Begin();
                        SetState(BotState.ReinstanceShopping);
                        return;
                    }

                    GameUiHelper.ClickButton(win, GameUiHelper.InspectAutoSubmitNode);
                    _certPhase  = 2;
                    _uiActionAt = DateTime.UtcNow + TimeSpan.FromSeconds(1.2);
                    return;

                case 2: // request inspection, then loop for another batch
                    GameUiHelper.ClickButton(win, GameUiHelper.InspectInspectionNode);
                    _certCycles++;
                    _certPhase  = 1;
                    _uiActionAt = DateTime.UtcNow + TimeSpan.FromSeconds(2.5);
                    if (_certCycles > 6) AdvanceCertTab(); // safety cap
                    return;
            }
            return;
        }

        // Window not open yet — work Flotpassant's dialogue.
        if (GameUiHelper.IsVisible("SelectString"))
        {
            if (!GameUiHelper.SelectStringEntry("inspect")
                && !GameUiHelper.SelectStringEntry("resource"))
            {
                Plugin.ChatGui.PrintError(
                    "[DiademGatherer] Couldn't find the inspection entry in Flotpassant's menu — skipping certification.");
                ProceedToShoppingOrEntry();
            }
            PaceUi();
            return;
        }
        if (GameUiHelper.ClickTalk()) { PaceUi(); return; }

        var flotpassant = FindNpc(DiademData.FlotpassantName);
        if (flotpassant == null) return; // NPCs still loading

        var player = Plugin.ObjectTable.LocalPlayer!;
        if (Vector3.Distance(player.Position, flotpassant.Position) > AurvaelInteractRange)
        {
            if (!_nav.IsBusy())
                _nav.MoveCloseTo(flotpassant.Position, fly: false, range: 4f);
            _uiActionAt = DateTime.UtcNow + TimeSpan.FromSeconds(1);
            return;
        }

        _nav.Stop();
        GameUiHelper.InteractWith(flotpassant.Address);
        _uiActionAt = DateTime.UtcNow + TimeSpan.FromSeconds(1.5);
    }

    private void AdvanceCertTab()
    {
        _certTab++;
        _certPhase    = 0;
        _certRadioTry = 0;
        _certCycles   = 0;

        // Miner, botanist AND fisher. Fish are certified at the same window on
        // their own tab, so fishing needs tab 2 visited — and visiting it on a
        // gathering run costs one tab switch and makes the fisher score
        // readable for the per-class cap, so it isn't gated on the mode.
        if (_certTab > 2)
        {
            Plugin.Log.Debug("Certification complete.");
            GameUiHelper.CloseAddon("HWDGathereInspect");
            ProceedToShoppingOrEntry();
        }
    }

    // ── Shopping at Enie (delegated to the shared ShopRunner) ───────────────────

    private void HandleReinstanceShopping()
    {
        if (ReinstanceTimedOut() || IsZoning) return;

        // Wrong-zone re-sync (something pulled us out of the Firmament).
        if (Plugin.ClientState.TerritoryType != DiademData.FirmamentTerritoryId)
        {
            SetState(BotState.ReinstanceWaitFirmament);
            return;
        }

        if (!_shop.Tick()) return;

        // We broke off certifying to avoid capping — go finish it first.
        if (_certInterrupted)
        {
            _certInterrupted = false;
            if (!_shop.MadeAnyPurchase)
            {
                _certShopBlocked = true;
                Plugin.ChatGui.Print(
                    "[DiademGatherer] Couldn't spend scrips at Enie (unaffordable or bags full) — " +
                    "returning to Flotpassant without retrying shop.");
            }
            else
            {
                _reinstanceStartedAt = DateTime.UtcNow;
                Plugin.ChatGui.Print("[DiademGatherer] Scrips spent — back to Flotpassant to finish certifying.");
            }
            _uiActionAt = DateTime.UtcNow + TimeSpan.FromSeconds(1.5);
            _certPhase = 0; _certRadioTry = 0; _certCycles = 0; // reopen + reselect the tab
            SetState(BotState.ReinstanceCertifying);
            return;
        }

        // Done shopping → repair if needed, then Aurvael.
        ProceedToRepairOrEntry();
    }

    private void HandleReinstanceDialogue()
    {
        if (ReinstanceTimedOut()) return;

        // Commence accepted → we're loading into the Diadem.
        if (Plugin.ClientState.TerritoryType == DiademData.DiademTerritoryId)
        {
            SetState(BotState.ReinstanceWaitDiadem);
            return;
        }

        if (IsZoning) return;

        // Pulled out of the Firmament somehow? Re-sync instead of hunting Aurvael in the wrong zone.
        if (Plugin.ClientState.TerritoryType != DiademData.FirmamentTerritoryId)
        {
            SetState(BotState.ReinstanceWaitFirmament);
            return;
        }

        if (DateTime.UtcNow < _uiActionAt) return;

        // Confirmation windows are safe to answer (excluding stray social prompts).
        if (GameUiHelper.IsVisible("ContentsFinderConfirm")) { GameUiHelper.ClickCommence(); PaceUi(); return; }
        if (GameUiHelper.TryGetSelectYesnoText(out var dlgPrompt) && IsSafeReinstanceConfirm(dlgPrompt))
        {
            GameUiHelper.ClickYes();
            PaceUi();
            return;
        }

        if (GameUiHelper.IsVisible("SelectString"))
        {
            // One click per lockout window — each click queues a duty
            // registration, and stacked registrations bounce the player
            // between instances after entry.
            if (DateTime.UtcNow < _selectLockoutUntil) return;

            if (_selectClicks >= 3)
            {
                Plugin.ChatGui.PrintError(
                    "[DiademGatherer] Selected 'Travel to the Diadem' 3× without zoning in — " +
                    "something is eating the confirmation (YesAlready?). Stopping to avoid " +
                    "queueing duplicate registrations.");
                Stop();
                return;
            }

            if (!GameUiHelper.SelectStringEntry("Diadem"))
            {
                Plugin.ChatGui.PrintError(
                    "[DiademGatherer] Aurvael's menu has no 'Diadem' entry — stopping.");
                Stop();
                return;
            }

            _selectClicks++;
            _selectLockoutUntil = DateTime.UtcNow + SelectLockout;
            PaceUi();
            return;
        }

        if (GameUiHelper.ClickTalk()) { PaceUi(); return; }

        // Nothing open. If a registration was just made, WAIT — the confirm /
        // loading screen is coming. Re-interacting now would queue another.
        if (DateTime.UtcNow < _selectLockoutUntil) return;

        // Find Aurvael and talk to him.
        var aurvael = FindAurvael();
        if (aurvael == null) return; // NPCs may still be streaming in

        var player = Plugin.ObjectTable.LocalPlayer!;
        if (Vector3.Distance(player.Position, aurvael.Position) > AurvaelInteractRange)
        {
            if (!_nav.IsBusy())
                _nav.MoveCloseTo(aurvael.Position, fly: false, range: 4f);
            _uiActionAt = DateTime.UtcNow + TimeSpan.FromSeconds(1);
            return;
        }

        _nav.Stop();
        GameUiHelper.InteractWith(aurvael.Address);
        _uiActionAt = DateTime.UtcNow + TimeSpan.FromSeconds(1.5);
    }

    private void HandleReinstanceWaitDiadem()
    {
        if (ReinstanceTimedOut() || IsZoning) return;
        if (Plugin.ClientState.TerritoryType != DiademData.DiademTerritoryId) return;

        // Barren-instance guard: if the instance we just left produced nothing,
        // and the one before it didn't either, a fresh instance won't help —
        // the item list is wrong. Stop instead of reinstancing forever.
        // Skip on the initial entry from the Firmament (no instance has run yet).
        if (_isInitialDiademEntry)
        {
            _isInitialDiademEntry = false;
        }
        else
        {
            if (_gathersThisInstance == 0) _barrenInstances++;
            else                           _barrenInstances = 0;
        }
        _gathersThisInstance = 0;

        if (_barrenInstances >= 2)
        {
            Plugin.ChatGui.PrintError(
                _runMode == GatheringMode.Fishing
                    ? "[DiademGatherer] Two instances in a row with zero fish — reinstancing isn't the " +
                      "problem. Check the AutoHook preset name and that you're on Fisher. Stopping."
                    : "[DiademGatherer] Two instances in a row with zero gathers — reinstancing isn't " +
                      "the problem. Check the route's recorded positions and that you're on the right " +
                      "job. Stopping.");
            Stop();
            return;
        }

        _instanceEnteredAt = DateTime.UtcNow;

        if (_runMode == GatheringMode.Fishing)
        {
            Plugin.ChatGui.Print("[DiademGatherer] Reinstanced — heading back to the hole.");
            BeginFishing();
            return;
        }

        // We're in. Restart the route from the very top, as a fresh run.
        ResetRouteToStart();
        Plugin.ChatGui.Print("[DiademGatherer] Reinstanced — restarting route from the top.");
        SetState(BotState.FlyingToNode);
    }

    private void ResetRouteToStart()
    {
        if (_route == null) return;   // fishing: nothing route-shaped to reset
        _inLeadIn         = _route.LeadIn.Count > 0;
        _seqIndex         = 0;
        _moveAttempts     = 0;
        _consecutiveSkips = 0;
        _emptyNodeStreak  = 0;
        _retryAt          = DateTime.MinValue;
        _jumpAttempts     = 0;
        _jumpRetryAt      = DateTime.MinValue;
        _inDetour         = false;
        _detourTarget     = null;
        _detourTargetId   = 0;
        _stuckRepaths     = 0;
        _lastGatherAt     = DateTime.UtcNow; // fresh productivity window
        _castThisNode.Clear();
    }

    private static Dalamud.Game.ClientState.Objects.Types.IGameObject? FindNpc(string name)
        => GameUiHelper.FindNpc(name);

    private static Dalamud.Game.ClientState.Objects.Types.IGameObject? FindAurvael()
        => FindNpc(DiademData.AurvaelName);
}
