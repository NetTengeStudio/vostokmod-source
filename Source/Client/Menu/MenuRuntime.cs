using System;
using Barotrauma;
using HarmonyLib;
using Vostok.Core;
using Vostok.Assets;

namespace Vostok.Menu;

internal sealed class MenuRuntime : IModule, IContentModule
{
    internal const string BloomKey = "menu.bloom";
    private static readonly PluginHandleEscapeKeyDelegate escape = MainMenuView.HandleEscape;
    internal static bool Attached { get; private set; }

    public void Attach(Harmony harmony)
    {
        if (string.IsNullOrWhiteSpace(ModAssets.Root)) throw new InvalidOperationException("menu content package unavailable");
        MainMenuView.Attach(harmony);
        VostokServices.Hooks.RegisterHook(escape);
        ModCommands.Register("vostok_menubloom", "client: toggle menu hover bloom [on|off]", SetBloom);
        ModCommands.Register("createlobby", "client: open the native host-server dialog", MainMenuView.Host);
        Attached = true;
    }

    public void RoundStart() { }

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

    public void OnContentLoaded(Harmony owner)
    {
        if (Attached && Screen.Selected is MainMenuScreen open) MainMenuView.SelectPostfix(open);
    }

    internal static bool RefreshAssets()
    {
        if (!Attached) return false;
        return GameMain.MainMenuScreen is not { } menu || MainMenuView.Refresh(menu);
    }

    public void Release()
    {
        Attached = false;
        ModuleHost.Cleanup("menu escape", () => VostokServices.Hooks.DeregisterHook(escape));
        AssetLifecycle.RunUi(MainMenuView.Release);
    }
}
