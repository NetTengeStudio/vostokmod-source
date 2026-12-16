using System;
using System.Collections.Generic;
using System.Reflection;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Vostok.Commands;
using Vostok.Core;
using Vostok.Motion;
using Vostok.Ui;

namespace Vostok.Hints {
    public static class ConsoleHints {
        private const string HintFeature = "console hints";
        private const string CompletionFeature = "console completion";
        private const int Rows = 8, HeaderLimit = 120;
        private const double Linger = 0.25;
        private static readonly MotionTextCard card = new MotionTextCard(HintFeature, new SurfaceBudget(2L << 20), new MotionShutter(1d / 240, 4));
        private static readonly string[] noLines = Array.Empty<string>();
        private static string anchor, applied, shownText;
        private static Suggestion[] cycle = Array.Empty<Suggestion>();
        private static int index, shownIndex = -2;
        private static string[] shownLines = noLines;

        public static void Attach(Harmony harmony) {
            Type dc = typeof(DebugConsole);
            if (dc != null) {
                if (AccessTools.Method(dc, "AutoComplete", new[] { typeof(string), typeof(int) }) is { } ac)
                    harmony.Patch(ac, prefix: ModuleHost.Bind(typeof(ConsoleHints), nameof(AutoCompletePrefix)));
                if (AccessTools.Method(dc, "ResetAutoComplete") is { } rac)
                    harmony.Patch(rac, postfix: ModuleHost.Bind(typeof(ConsoleHints), nameof(ResetPostfix)));
            }
            harmony.Patch(AccessTools.Method(typeof(GUI), nameof(GUI.Draw), new[] { typeof(Camera), typeof(SpriteBatch) }),
                postfix: ModuleHost.Bind(typeof(ConsoleHints), nameof(DrawPostfix)));
        }

        public static bool AutoCompletePrefix(string command, int increment, ref string __result) {
            if (Contained.IsDisabled(CompletionFeature)) { return true; }
            try {
                __result = Complete(command ?? string.Empty);
                return false;
            }
            catch (Exception error) {
                Contained.Fail(CompletionFeature, error);
                return true;
            }
        }

        public static void ResetPostfix() {
            applied = null;
            anchor = null;
            cycle = Array.Empty<Suggestion>();
            index = 0;
        }

        public static void DrawPostfix(SpriteBatch spriteBatch) {
            if (Contained.IsDisabled(HintFeature)) { return; }
            try { DrawHints(spriteBatch); }
            catch (Exception error) { Contained.Fail(HintFeature, error); }
        }

        public static void Reset() {
            ResetPostfix();
            shownText = null;
            shownIndex = -2;
            shownLines = noLines;
            card.Reset();
        }

        private static string Complete(string command) {
            IReadOnlyList<CompletionEntry> entries = Entries();
            if (anchor == null || !string.Equals(command, applied, StringComparison.Ordinal)) {
                anchor = command;
                cycle = CommandCompletion.Suggest(anchor, entries);
                index = 0;
            } else if (cycle.Length > 0) {
                int step = PlayerInput.KeyDown(Keys.LeftShift) ? -1 : 1;
                index = MathUtils.PositiveModulo(index + step, cycle.Length);
            }
            if (cycle.Length == 0) {
                applied = command;
                return command;
            }
            string result = CommandCompletion.CompletesArgument(anchor)
                ? CommandCompletion.ApplyArgument(anchor, cycle[index].Value)
                : cycle[index].Value;
            applied = result;
            return result;
        }

        private static void DrawHints(SpriteBatch spriteBatch) {
            GUITextBox box = TextBox();
            if (!DebugConsole.IsOpen || box == null || string.IsNullOrEmpty(box.Text)) {
                card.Hide();
                shownText = null;
                card.Update();
                card.Draw(spriteBatch);
                return;
            }
            string text = box.Text;
            bool cycling = anchor != null && cycle.Length > 0 && string.Equals(text, applied, StringComparison.Ordinal);
            int highlight = cycling ? index : -1;
            if (!string.Equals(text, shownText, StringComparison.Ordinal) || highlight != shownIndex) {
                shownText = text;
                shownIndex = highlight;
                shownLines = BuildLines(text, cycling ? cycle : null, highlight);
            }
            if (shownLines.Length == 0) {
                card.Hide();
            } else {
                card.Show(shownLines, CardPlacement.AboveRect, box.Rect);
                card.Hold(Linger);
            }
            card.Update();
            card.Draw(spriteBatch);
        }

        private static string[] BuildLines(string text, Suggestion[] list, int highlight) {
            IReadOnlyList<CompletionEntry> entries = Entries();
            Suggestion[] values = list ?? CommandCompletion.Suggest(text, entries);
            string header = CommandCompletion.CompletesArgument(text) ? CommandCompletion.Header(text, entries) : null;
            string description = header != null ? CommandCompletion.Description(text, entries) : null;
            string label = CommandCompletion.Label(text, entries);
            int headerRows = (header != null ? 1 : 0) + (description != null ? 1 : 0) + (label != null ? 1 : 0);
            if (values.Length == 0 && headerRows == 0) { return noLines; }
            int count = Math.Min(values.Length, Rows);
            var lines = new string[headerRows + count];
            int at = 0;
            if (header != null) { lines[at++] = "  " + Clip(header, HeaderLimit); }
            if (description != null) { lines[at++] = "  " + Clip(description, HeaderLimit); }
            if (label != null) { lines[at++] = "  > " + label; }
            if (count == 0) { return lines; }
            int first = highlight < 0 ? 0 : Math.Clamp(highlight - count / 2, 0, values.Length - count);
            for (int i = 0; i < count; i++) {
                Suggestion item = values[first + i];
                string marker = first + i == highlight ? "> " : "  ";
                lines[at++] = item.Detail.Length > 0 ? marker + item.Value + "   " + item.Detail : marker + item.Value;
            }
            return lines;
        }

        private static string Clip(string text, int limit) => text.Length > limit ? text.Substring(0, limit) + "..." : text;

        private static IReadOnlyList<CompletionEntry> cachedEntries;
        private static int cachedCommandCount = -1;
        private static double cachedEntriesUntil;

        private static IReadOnlyList<CompletionEntry> Entries() {
            var commands = DebugConsole.Commands;
            if (commands == null) return Array.Empty<CompletionEntry>();
            double now = Timing.TotalTime;
            if (cachedEntries != null && cachedCommandCount == commands.Count && now < cachedEntriesUntil)
                return cachedEntries;
            var entries = new List<CompletionEntry>(commands.Count);
            for (int i = 0; i < commands.Count; i++) {
                DebugConsole.Command command = commands[i];
                var rawNames = command.Names;
                if (rawNames.IsDefaultOrEmpty) continue;
                var names = new string[rawNames.Length];
                for (int j = 0; j < names.Length; j++) { names[j] = rawNames[j].Value; }
                string help = command.Help;
                if (CommandCatalog.TryGet(names[0], out CommandSpec spec)) {
                    entries.Add(new CompletionEntry(names, help, spec.Usage, spec.Root));
                } else {
                    string usage = CommandUsage.Split(help, names, out string description);
                    entries.Add(new CompletionEntry(names, description, usage, CommandUsage.Build(ValidArgs(command), CommandUsage.Labels(usage))));
                }
            }
            cachedEntries = entries;
            cachedCommandCount = commands.Count;
            cachedEntriesUntil = now + 0.5;
            return entries;
        }

        private static string[][] ValidArgs(DebugConsole.Command command) {
            Func<string[][]> fn = command.GetValidArgs;
            if (fn == null) { return null; }
            try { return fn(); }
            catch (Exception) { return null; }
        }

        private static GUITextBox TextBox() => DebugConsole.textBox;
    }
}
