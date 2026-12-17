using System.Collections.Generic;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace Vostok.Core {
    public static class ModLog {
        private static readonly HashSet<string> spoken = new();
        private static IDebugConsole console;

        public static void Mount(IDebugConsole service) => console = service;

        public static void Release() {
            spoken.Clear();
            console = null;
        }

        public static void Message(string text) => console?.NewMessage(text);

        public static void Message(string text, Color color) => console?.NewMessage(text, color);

        public static void Warning(string text) => console?.AddWarning(text);

        public static void Error(string text) => console?.ThrowError(text);

        public static void Once(string text) {
            if (!spoken.Add(text)) { return; }
            Warning(text);
        }
    }
}
