using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Interface.Windowing;
using DiademGatherer.IPC;
using DiademGatherer.Windows;

namespace DiademGatherer;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager        CommandManager  { get; private set; } = null!;
    [PluginService] internal static IClientState           ClientState     { get; private set; } = null!;
    [PluginService] internal static IObjectTable           ObjectTable     { get; private set; } = null!;
    [PluginService] internal static ICondition             Condition       { get; private set; } = null!;
    [PluginService] internal static IDataManager           DataManager     { get; private set; } = null!;
    [PluginService] internal static IGameGui               GameGui         { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle        AddonLifecycle  { get; private set; } = null!;
    [PluginService] internal static IFramework             Framework       { get; private set; } = null!;
    [PluginService] internal static IPluginLog             Log             { get; private set; } = null!;
    [PluginService] internal static IChatGui               ChatGui         { get; private set; } = null!;
    [PluginService] internal static IToastGui              ToastGui        { get; private set; } = null!;

    public Configuration   Configuration   { get; private set; }
    public RouteManager    RouteManager    { get; private set; }
    public CraftingManager CraftingManager { get; private set; }

    private readonly NavmeshIPC    _navmesh;
    private readonly ArtisanIPC    _artisan;
    private readonly AutoHookIPC   _autoHook;

    private readonly WindowSystem _windowSystem = new("DiademGatherer");
    private readonly MainWindow   _mainWindow;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        // v3: the class score is read off the window's own text now instead of a
        // guessed AtkValue index, so the cap is trustworthy. Existing configs had
        // it forced off while that read was wrong — turn it back on for them.
        var migrated = Configuration.Version < 3;
        if (migrated)
        {
            Configuration.Version = 3;
            Configuration.EnableScoreCap = true;
        }
        Configuration.Initialize(PluginInterface);
        // Persist immediately, or the migration re-runs every load and would keep
        // switching the cap back on after someone deliberately switched it off.
        if (migrated) Configuration.Save();

        _navmesh  = new NavmeshIPC(PluginInterface);
        _artisan  = new ArtisanIPC(PluginInterface);
        _autoHook = new AutoHookIPC(PluginInterface);

        RouteManager    = new RouteManager(_navmesh, _autoHook, Configuration, new SkillCaster());
        CraftingManager = new CraftingManager(_artisan, _navmesh, Configuration);
        RouteManager.OtherBotRunning    = () => CraftingManager.IsRunning;
        CraftingManager.OtherBotRunning = () => RouteManager.IsRunning;

        _mainWindow = new MainWindow(this);
        _windowSystem.AddWindow(_mainWindow);

        PluginInterface.UiBuilder.Draw         += _windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += OpenMainWindow;
        PluginInterface.UiBuilder.OpenMainUi   += OpenMainWindow;
        Framework.Update                       += RouteManager.OnFrameworkUpdate;
        Framework.Update                       += CraftingManager.OnFrameworkUpdate;

        CommandManager.AddHandler("/diadem", new CommandInfo(OnCommand)
        {
            HelpMessage = "Toggle the Diadem Gatherer window."
        });
    }

    private void OpenMainWindow() => _mainWindow.IsOpen = true;

    // Everything is driven from the window's own controls; the command toggles it.
    private void OnCommand(string _, string __) => _mainWindow.Toggle();

    public void Dispose()
    {
        RouteManager.Dispose();
        CraftingManager.Dispose();
        Framework.Update -= RouteManager.OnFrameworkUpdate;
        Framework.Update -= CraftingManager.OnFrameworkUpdate;
        CommandManager.RemoveHandler("/diadem");
        PluginInterface.UiBuilder.Draw         -= _windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenMainWindow;
        PluginInterface.UiBuilder.OpenMainUi   -= OpenMainWindow;
        _windowSystem.RemoveAllWindows();
        _navmesh.Dispose();
        _artisan.Dispose();
    }
}
