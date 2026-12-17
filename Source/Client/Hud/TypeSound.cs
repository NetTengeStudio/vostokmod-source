using Barotrauma.Sounds;
using Vostok.Core;

namespace Vostok.Hud {
    internal static class TypeSound {
        private static Barotrauma.Sounds.SoundManager owner;
        private static TypeClickBudget budget;
        private static Sound sound;
        private static SoundChannel voice;

        public static void Warm() {
            if (!SoundStore.Ready || ReferenceEquals(owner, Barotrauma.GameMain.SoundManager) && sound?.Disposed != true) return;
            owner = Barotrauma.GameMain.SoundManager;
            sound = SoundStore.Optional(Intro.IntroResources.LocalClick);
        }

        public static void Present(ref TypeClickCursor cursor, TypeText text, int limit, float age, float visibility, double now) {
            bool due = cursor.Advance(text, limit, age);
            if (!due || visibility < 0.05f) { return; }
            float gain = TypeSettings.ClickGain;
            if (gain <= 0.0f || !budget.Try(now)) { return; }
            if (sound == null || sound.Disposed) { Warm(); }
            if (sound == null || sound.Disposed || sound.Loading || voice != null && voice.IsPlaying) { return; }
            voice?.Dispose();
            voice = sound.Play(gain * visibility, SoundManager.SoundCategoryUi);
        }

        public static void Release() {
            voice?.Dispose();
            voice = null;
            owner = null;
            sound = null;
            budget = default;
        }
    }
}
