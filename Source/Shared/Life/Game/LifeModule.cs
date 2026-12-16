using HarmonyLib;
using Vostok.Core;

namespace Vostok.Life {
    public sealed class LifeModule : IModule, IRoundEnd {
        public const string Channel = "vostok.life";
        public const byte Proto = 1;
        public const byte Die = 1;

        public void Attach(Harmony harmony) {
#if SERVER
            LifeHost.Attach(harmony);
#else
            LifeUi.Attach(harmony);
#endif
        }

        public void RoundStart() {
#if SERVER
            LifeHost.RoundStart();
#endif
        }

        public void RoundEnd() {
            RoundStart();
#if CLIENT
            LifeUi.Release();
#endif
        }

        public void Release() {
#if SERVER
            LifeHost.Release();
#endif
#if CLIENT
            LifeUi.Release();
#endif
        }
    }
}
