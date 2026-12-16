using Barotrauma;
using Vostok.Core;

namespace Vostok.Blink {
    public static class BlinkGate {
        public static bool Forced { get; set; }

        public static bool Active(Entity target) => Forced || Watchers.Any(target);
    }
}
