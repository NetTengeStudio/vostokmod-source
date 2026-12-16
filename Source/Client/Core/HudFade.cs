using Vostok.Motion;

namespace Vostok.Core {

    public struct HudFade {
        public const float InRate = 8.0f;
        public const float OutRate = 3.2f;
        public const float DismissRate = 24.0f;
        public const float Shown = 0.85f;
        public const float Cutoff = 0.004f;

        private MotionScope scope;
        private MotionHandle<float> opacity;

        public float Opacity => opacity.Alive ? opacity.Value : 0.0f;

        public bool Painted => Opacity > Cutoff;

        public void Reset() {
            scope?.Dispose();
            scope = null;
        }

        public void Advance(bool visible, float dt) {
            if (scope?.Alive != true) {
                scope?.Dispose();
                scope = MotionClient.Runtime.Scope();
                opacity = scope.Scalar();
            }
            opacity.To(visible ? Shown : 0.0f,
                MotionTransition.Spring(visible ? InRate : DismissRate, 1.0f));
        }
    }
}
