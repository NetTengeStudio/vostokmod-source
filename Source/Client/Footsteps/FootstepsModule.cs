using Vostok.Core;
using HarmonyLib;
using Barotrauma;

namespace Vostok.Footsteps {
    public sealed class FootstepsModule : IModule {
        public void Attach(Harmony harmony) {
            harmony.Patch(
                AccessTools.Method(typeof(Ragdoll), nameof(Ragdoll.PlayImpactSound)),
                prefix: ModuleHost.Bind(typeof(FootstepsModule), nameof(PlayImpactSoundPrefix)));
            Vostok.Weather.Snow.SnowContacts.FootAudioObserver = Footfall.OnSnowFootTick;
        }

        public void RoundStart() {
            Footfall.Reset();
            FootstepGear.Reset();
            FootstepAudio.Warm();
        }

        public void Release() {
            Vostok.Weather.Snow.SnowContacts.FootAudioObserver = null;
            Footfall.Reset();
            FootstepGear.Reset();
            FootstepAudio.Release();
        }

        public static bool PlayImpactSoundPrefix(Limb limb) => !Footfall.Intercept(limb);
    }
}
