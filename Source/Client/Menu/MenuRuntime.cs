using System;
using Barotrauma;
using HarmonyLib;
using Vostok.Core;

namespace Vostok.Menu;

internal static class MenuRuntime
{
    internal const string BloomKey = "menu.bloom";
    private static Harmony harmony;
    private static readonly PluginHandleEscapeKeyDelegate escape = MainMenuView.HandleEscape;
    internal static bool Attached => harmony != null;

    public static void Start()
    {
        if (Attached) return;
        if (string.IsNullOrWhiteSpace(ModAssets.Root))
        {
            ModLog.Error("Main menu hook skipped: content package root unavailable");
            return;
        }
        try
        {
            harmony = new Harmony("vostok.menu");
            MainMenuView.Attach(harmony);
            VostokServices.Hooks?.RegisterHook(escape);
            ModCommands.Register("vostok_menubloom", "client: toggle menu hover bloom [on|off]", SetBloom);
            ModCommands.Register("createlobby", "client: open the native host-server dialog", MainMenuView.Host);
        }
        catch (Exception error)
        {
            Stop();
            ModLog.Error("Main menu hook failed: " + error.Message);
        }
    }

    private static void SetBloom(string[] args)
    {
        if (args.Length > 1 || args.Length == 1 && args[0] is not ("on" or "off"))
        {
            ModLog.Message("vostok_menubloom [on|off]");
            return;
        }
        bool on = args.Length == 0 ? !Prefs.Flag(BloomKey, true) : args[0] == "on";
        Prefs.Set(BloomKey, on ? "1" : "0");
        ModLog.Message(on ? "menu bloom on" : "menu bloom off");
    }

    public static void OnGameLoaded()
    {
        if (!Attached) Start();
        if (Attached && Screen.Selected is MainMenuScreen open) MainMenuView.SelectPostfix(open);
    }

    internal static bool RefreshAssets()
    {
        if (!Attached) return false;
        return GameMain.MainMenuScreen is not { } menu || MainMenuView.Refresh(menu);
    }

    public static void Stop()
    {
        if (!Attached) return;
        try { VostokServices.Hooks?.DeregisterHook(escape); }
        catch (Exception error) { ModLog.Warning("Menu escape hook cleanup: " + error.Message); }
        try { MainMenuView.Release(); }
        catch (Exception error) { ModLog.Warning("Menu cleanup: " + error.Message); }
        try { harmony.UnpatchSelf(); }
        catch (Exception error) { ModLog.Warning("Menu patch cleanup: " + error.Message); }
        harmony = null;
    }
}
