using Vostok.Core;

namespace Vostok.Rp {

    public static class EmoteTrace {
        public static bool On { get; private set; }

        public static void Register() =>
            ModCommands.Register("vostok_emote_trace", "toggles the emote pipeline trace", _ => {
                On = !On;
                ModLog.Message("Vostok emote trace " + (On ? "on" : "off"));
            });

        public static void Log(string stage, string detail) {
            if (On) { ModLog.Message("[emote] " + stage + ": " + detail); }
        }
    }
}
