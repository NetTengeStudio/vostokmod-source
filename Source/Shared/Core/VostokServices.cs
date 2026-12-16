using Barotrauma;
using Barotrauma.Plugins;

namespace Vostok.Core {
    internal static class VostokServices {
        internal static IContentPackageRetrievalService ContentPackage { get; private set; }
        internal static IDebugConsole Console { get; private set; }
        internal static ISimpleHookService Hooks { get; private set; }
        internal static IGameNetwork Network { get; private set; }
        internal static IHarmonyProvider HarmonyProvider { get; private set; }
        internal static IItemComponentRegistrar ItemComponents { get; private set; }
        internal static ISettingsService Settings { get; private set; }
#if CLIENT
        internal static IGameScreen GameScreen { get; private set; }
#endif

        internal static void Mount() {
            ContentPackage = PluginServiceProvider.GetService<IContentPackageRetrievalService>();
            Console = PluginServiceProvider.GetService<IDebugConsole>();
            Hooks = PluginServiceProvider.GetService<ISimpleHookService>();
            Network = PluginServiceProvider.GetService<IGameNetwork>();
            HarmonyProvider = PluginServiceProvider.GetService<IHarmonyProvider>();
            ItemComponents = PluginServiceProvider.GetService<IItemComponentRegistrar>();
            Settings = PluginServiceProvider.GetService<ISettingsService>();
#if CLIENT
            GameScreen = PluginServiceProvider.GetService<IGameScreen>();
#endif
        }

        internal static void Release() {
#if CLIENT
            GameScreen = null;
#endif
            Settings = null;
            ItemComponents = null;
            HarmonyProvider = null;
            Network = null;
            Hooks = null;
            Console = null;
            ContentPackage = null;
        }
    }
}
