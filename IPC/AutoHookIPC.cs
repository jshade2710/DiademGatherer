using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace DiademGatherer.IPC;

// AutoHook control surface via its EzIPC gates (verified against AutoHook 6.1.1.2):
//   AutoHook.GetPluginState()                       → bool
//   AutoHook.SetPluginState(bool)                   (action)
//   AutoHook.StartFishing()                         (action)
//   AutoHook.SetPreset(string)                      (action)
//   AutoHook.CreateAndSelectAnonymousPreset(string) (action — temporary preset)
//   AutoHook.DeleteAllAnonymousPresets()            (action — cleans up temp presets)
//
// Slash commands (/ahon, /ahoff, /ahstart, /ahpreset) are kept as a fallback
// when IPC isn't answering (e.g. an older AutoHook build).
public sealed class AutoHookIPC
{
    private readonly ICallGateSubscriber<bool>?           _getPluginState;
    private readonly ICallGateSubscriber<bool, object>?   _setPluginState;
    private readonly ICallGateSubscriber<object>?         _startFishing;
    private readonly ICallGateSubscriber<string, object>? _setPreset;
    private readonly ICallGateSubscriber<string, object>? _createAndSelectAnonymousPreset;
    private readonly ICallGateSubscriber<object>?         _deleteAllAnonymousPresets;

    private bool     _ipcAvailableCache;
    private DateTime _ipcCheckedAt = DateTime.MinValue;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(1);

    public AutoHookIPC(IDalamudPluginInterface pi)
    {
        _getPluginState                = pi.GetIpcSubscriber<bool>("AutoHook.GetPluginState");
        _setPluginState                = pi.GetIpcSubscriber<bool, object>("AutoHook.SetPluginState");
        _startFishing                  = pi.GetIpcSubscriber<object>("AutoHook.StartFishing");
        _setPreset                     = pi.GetIpcSubscriber<string, object>("AutoHook.SetPreset");
        _createAndSelectAnonymousPreset = pi.GetIpcSubscriber<string, object>("AutoHook.CreateAndSelectAnonymousPreset");
        _deleteAllAnonymousPresets     = pi.GetIpcSubscriber<object>("AutoHook.DeleteAllAnonymousPresets");
    }

    // True when AutoHook's EzIPC gates are answering (cached briefly for UI Draw).
    public bool IsIpcAvailable
    {
        get
        {
            var now = DateTime.UtcNow;
            if (now - _ipcCheckedAt < CacheTtl) return _ipcAvailableCache;

            _ipcCheckedAt = now;
            try { _getPluginState!.InvokeFunc(); _ipcAvailableCache = true; }
            catch { _ipcAvailableCache = false; }
            return _ipcAvailableCache;
        }
    }

    // True if AutoHook is loaded (either via EzIPC or legacy slash commands).
    public bool IsAvailable
        => IsIpcAvailable || Plugin.CommandManager.Commands.ContainsKey("/ahon");

    public bool Enable()
    {
        if (TryIpc(() => _setPluginState!.InvokeAction(true), "SetPluginState(true)"))
            return true;
        return Send("/ahon");
    }

    public bool Disable()
    {
        if (TryIpc(() => _setPluginState!.InvokeAction(false), "SetPluginState(false)"))
            return true;
        return Send("/ahoff");
    }

    public bool StartFishing()
    {
        if (TryIpc(() => _startFishing!.InvokeAction(), "StartFishing"))
            return true;
        return Send("/ahstart");
    }

    // Select a saved preset by exact, case-sensitive name (untrimmed).
    public bool SelectPreset(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (TryIpc(() => _setPreset!.InvokeAction(name), $"SetPreset({name})"))
            return true;
        return Send($"/ahpreset {name}");
    }

    // Load a temporary preset from an AutoHook export string (AH6_...) and
    // select it without saving it into the user's preset list.
    public bool CreateAndSelectAnonymousPreset(string encodedPreset)
    {
        if (string.IsNullOrWhiteSpace(encodedPreset)) return false;
        return TryIpc(
            () => _createAndSelectAnonymousPreset!.InvokeAction(encodedPreset),
            "CreateAndSelectAnonymousPreset");
    }

    // Remove all temporary presets we fed to AutoHook.
    public bool DeleteAllAnonymousPresets()
        => TryIpc(() => _deleteAllAnonymousPresets!.InvokeAction(), "DeleteAllAnonymousPresets");

    // Does AutoHook actually have a saved preset by this name? Used only when
    // the user opts out of the built-in temporary presets.
    public static bool? PresetExists(string name)
    {
        try
        {
            var ours = Plugin.PluginInterface.GetPluginConfigDirectory();
            var dir  = Path.GetDirectoryName(ours);
            if (dir == null) return null;
            var path = Path.Combine(dir, "AutoHook.json");
            if (!File.Exists(path)) return null;

            var json = File.ReadAllText(path);
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(json, "\"PresetName\"\\s*:\\s*\"(.*?)\""))
            {
                var found = System.Text.RegularExpressions.Regex.Unescape(m.Groups[1].Value);
                if (found == name) return true;   // ordinal: AutoHook is case-sensitive
            }
            return false;
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug($"[DiademGatherer] Couldn't check AutoHook's presets: {ex.Message}");
            return null;
        }
    }

    private static bool TryIpc(Action call, string label)
    {
        try
        {
            call();
            Plugin.Log.Debug($"[DiademGatherer] → AutoHook IPC: {label}");
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug($"[DiademGatherer] AutoHook IPC {label} failed: {ex.Message}");
            return false;
        }
    }

    private static bool Send(string command)
    {
        try
        {
            var ok = Plugin.CommandManager.ProcessCommand(command);
            if (!ok)
                Plugin.Log.Warning($"[DiademGatherer] AutoHook did not accept \"{command}\" " +
                                   "(is AutoHook installed and enabled?).");
            else
                Plugin.Log.Debug($"[DiademGatherer] → AutoHook: {command}");
            return ok;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"[DiademGatherer] Sending \"{command}\" to AutoHook failed");
            return false;
        }
    }
}
