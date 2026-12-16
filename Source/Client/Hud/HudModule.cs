using HarmonyLib;
using Vostok.Core;

namespace Vostok.Hud {
    public sealed class HudModule : IModule, IRoundEnd {
        public void Attach(Harmony harmony) {
            TypeSettings.Attach();
            ChatType.Attach(harmony);
            Speech.Attach(harmony);
            ReportButtons.Attach(harmony);
        }

        public void RoundStart() {
            ChatType.Release();
            Speech.Release();
            TypeSound.Release();
            TypeSound.Warm();
        }

        public void RoundEnd() { ChatType.Release(); Speech.Release(); TypeSound.Release(); }

        public void Release() {
            ChatType.Release();
            Speech.Release();
            TypeSound.Release();
            TypeGlyphRenderer.Release();
        }
    }
}
