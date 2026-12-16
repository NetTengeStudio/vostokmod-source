using HarmonyLib;
using Vostok.Core;

namespace Vostok.Inv {
    public sealed class InvModule : IModule {
        public void Attach(Harmony harmony) {
            InvUi.Attach(harmony);
        }

        public void RoundStart() {
            InvUi.Reset();
        }

        public void Release() {
            InvUi.Release();
        }
    }
}
