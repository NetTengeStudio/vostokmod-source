using Barotrauma;

namespace Vostok.Core {

    public static class FrameClock {
        public const float MaxStep = 0.25f;

        private static double last = double.NaN;

        public static float Step { get; private set; }

        public static uint Frame { get; private set; }

        public static void Tick(double now, bool paused) {
            if (double.IsNaN(last)) {
                last = now; Step = 0;
            } else {
                double delta = now - last;
                last = now;
                Step = paused || !(delta > 0) ? 0f : (float)System.Math.Min(delta, MaxStep);
            }
            Frame++;
        }
    }
}
