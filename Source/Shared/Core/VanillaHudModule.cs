using HarmonyLib;
#if CLIENT
using Vostok.Hand;
#endif

namespace Vostok.Core {
    public sealed class VanillaHudModule : IModule, IContentModule {
        public void Attach(Harmony harmony) {
            VanillaHotbarSlots.Attach(harmony);
#if CLIENT
            HudFrame.Attach(harmony);
            CharacterCornerPresentation.Attach(harmony);
            VanillaWorldHighlights.Attach(harmony);
            HandHud.Register();
            VanillaAfflictionHud.Attach(harmony);
            VanillaLobbyScreen.Attach(harmony);
            VanillaRespawnSettings.Attach();
            VanillaChatPalette.Attach();
#endif
        }

        public void OnContentLoaded(Harmony owner) {
#if CLIENT
            VanillaWorldHighlights.OnModsLoaded(owner);
#endif
        }

        public void RoundStart() {}

        public void Release() {
#if CLIENT
            VanillaChatPalette.Release();
            VanillaLobbyScreen.Release();
            VanillaAfflictionHud.Release();
            CharacterCornerPresentation.Release();
            HandHud.Reset();
            HudFrame.Clear();
#endif
        }
    }
}
