using HarmonyLib;
using Vostok.Core;

namespace Vostok.Med {
    public sealed class MedModule : IModule, IRoundEnd {
        public void Attach(Harmony harmony) {
            MedWorld.Load();
#if SERVER
            MedHost.Attach(harmony);
#else
            MedUi.Attach(harmony);
#endif
        }

        public void RoundStart() {
#if CLIENT
            MedUi.Reset();
#endif
        }

        public void RoundEnd() => RoundStart();

        public void Release() {
#if CLIENT
            MedUi.Reset();
#endif
        }
    }
}
