using HarmonyLib;
using Vostok.Core;
using Vostok.Weather;

namespace Vostok.Meteo {
    public sealed class MeteoModule : IModule, IRoundEnd {
        public void Attach(Harmony harmony) {
#if SERVER
            MeteoHost.Attach();
            WeatherService.Updated += MeteoHost.Step;
#else
            MeteoClient.Attach(harmony);
#endif
        }

        public void RoundStart() {
#if SERVER
            MeteoHost.RoundStart();
#else
            MeteoClient.Reset();
#endif
        }

        public void RoundEnd() {
#if SERVER
            MeteoHost.Clear(); ServerRacks.Clear();
#else
            MeteoClient.Reset();
#endif
        }

        public void Release() {
#if SERVER
            WeatherService.Updated -= MeteoHost.Step;
            MeteoHost.Clear(); ServerRacks.Clear();
#else
            MeteoClient.Release();
#endif
        }
    }
}
