using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;

namespace DiademGatherer;

// Schedules a delayed logout after an unattended run finishes (out of bait,
// class score cap reached, or no craft goals remaining). Leaves the Diadem
// first if currently inside a duty, then triggers the game's Log Out command
// and confirms the prompt.
public sealed class AutoLogoutManager
{
    private readonly Configuration _config;

    private bool     _pending;
    private bool     _executing;
    private string   _reason = "";
    private DateTime _logoutAt;
    private DateTime _nextStepAt;
    private int      _attempts;

    private const int MaxAttempts = 30;
    private static readonly string[] BlockingWindows =
    {
        "HWDSupply", "HWDGathereInspect", "ShopExchangeCurrency", "HWDLottery", "Repair",
    };

    public bool      IsPending     => _pending;
    public bool      IsExecuting   => _pending && _executing;
    public string    Reason        => _reason;
    public TimeSpan? TimeRemaining
    {
        get
        {
            if (!_pending) return null;
            var rem = _logoutAt - DateTime.UtcNow;
            return rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
        }
    }

    public AutoLogoutManager(Configuration config) => _config = config;

    public void Schedule(string reason)
    {
        if (!_config.AutoLogoutOnFinish) return;

        var mins = Math.Clamp(_config.AutoLogoutDelayMinutes, 1, 60);
        _pending    = true;
        _executing  = false;
        _reason     = reason;
        _logoutAt   = DateTime.UtcNow + TimeSpan.FromMinutes(mins);
        _nextStepAt = DateTime.MinValue;
        _attempts   = 0;

        Plugin.Log.Information($"Auto-logout scheduled in {mins} min ({reason}).");
        Plugin.ChatGui.Print(
            $"[DiademGatherer] Auto-logout scheduled in {mins} min ({reason}). " +
            "Click Cancel Logout in the window to abort.");
    }

    public void Cancel(string? why = null)
    {
        if (!_pending) return;
        _pending   = false;
        _executing = false;
        _reason    = "";
        if (!string.IsNullOrEmpty(why))
            Plugin.ChatGui.Print($"[DiademGatherer] Auto-logout cancelled ({why}).");
    }

    public void OnFrameworkUpdate(IFramework _)
    {
        if (!_pending) return;

        if (!Plugin.ClientState.IsLoggedIn)
        {
            _pending   = false;
            _executing = false;
            return;
        }

        if (DateTime.UtcNow < _logoutAt) return;

        if (!_executing)
        {
            _executing = true;
            Plugin.Log.Information($"Auto-logout timer elapsed ({_reason}) — logging out.");
            Plugin.ChatGui.Print($"[DiademGatherer] Logging out ({_reason})…");
        }

        if (DateTime.UtcNow < _nextStepAt) return;

        var zoning = Plugin.Condition[ConditionFlag.BetweenAreas]
                  || Plugin.Condition[ConditionFlag.BetweenAreas51]
                  || Plugin.ObjectTable.LocalPlayer == null;
        if (zoning) return;

        if (_attempts >= MaxAttempts)
        {
            Plugin.ChatGui.PrintError("[DiademGatherer] Auto-logout timed out (blocked by combat or UI) — cancelled.");
            Cancel();
            return;
        }

        _attempts++;
        _nextStepAt = DateTime.UtcNow + TimeSpan.FromSeconds(1.0);

        // Cannot log out while inside the Diadem — leave the duty first.
        if (Plugin.ClientState.TerritoryType == DiademData.DiademTerritoryId)
        {
            if (Plugin.Condition[ConditionFlag.Fishing] || Plugin.Condition[ConditionFlag.Gathering])
            {
                if (!SkillCaster.TryQuitFishing() && Plugin.Condition[ConditionFlag.Fishing])
                    SkillCaster.TryHookLine();
                return;
            }
            if (GameUiHelper.GatheringOpen())
            {
                GameUiHelper.CloseAddon("Gathering");
                return;
            }
            if (GameUiHelper.TryGetSelectYesnoText(out var leavePrompt)
                && !leavePrompt.Contains("party", StringComparison.OrdinalIgnoreCase)
                && !leavePrompt.Contains("trade", StringComparison.OrdinalIgnoreCase)
                && !leavePrompt.Contains("teleport", StringComparison.OrdinalIgnoreCase))
            {
                GameUiHelper.ClickYes();
                return;
            }
            if (!GameUiHelper.ClickLeaveDuty())
                GameUiHelper.ShowDutyMenu();
            return;
        }

        // Outside the Diadem: confirm the logout prompt or trigger Log Out.
        if (GameUiHelper.TryGetSelectYesnoText(out var prompt)
            && (prompt.Contains("log out", StringComparison.OrdinalIgnoreCase)
                || prompt.Contains("title screen", StringComparison.OrdinalIgnoreCase)))
        {
            GameUiHelper.ClickYes();
            return;
        }

        // Close any leftover Firmament service windows that could block logout.
        foreach (var win in BlockingWindows)
        {
            if (GameUiHelper.IsVisible(win))
            {
                GameUiHelper.CloseAddon(win);
                return;
            }
        }

        if (!GameUiHelper.IsVisible("SelectYesno"))
            GameUiHelper.TriggerLogout();
    }
}
