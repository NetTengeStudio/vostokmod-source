using System;
using System.Collections.Generic;
using System.Diagnostics;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace Vostok.Core {
    public static class ModLog {
        internal const int MaxRateLimitedKeys = 256;
        internal const int MaxEmissionsPerWindow = 16;
        internal const double DefaultRateLimitSeconds = 10.0;

        private struct RateEntry {
            internal long LastEmitTimestamp;
            internal int Suppressed;
            internal long LastTouch;
            internal bool OnceOnly;
        }

        private static readonly object gate = new();
        private static readonly Dictionary<string, RateEntry> rateEntries = new(StringComparer.Ordinal);
        private static long touchSeq;
        private static long globalWindowStart;
        private static int globalWindowEmissions;
        private static int globalWindowSuppressed;
        private static IDebugConsole console;
        private static Func<long> clock = Stopwatch.GetTimestamp;

        public static long SuppressedTotal { get; private set; }
        public static long EvictedKeys { get; private set; }
        public static long GlobalSuppressedTotal { get; private set; }
        internal static int TrackedKeys { get { lock (gate) return rateEntries.Count; } }

        // Test seam for deterministic clock control without wall-clock sleeps.
        internal static void UseClockForTest(Func<long> customClock) {
            lock (gate) {
                clock = customClock ?? Stopwatch.GetTimestamp;
                globalWindowStart = 0;
                globalWindowEmissions = 0;
                globalWindowSuppressed = 0;
            }
        }

        public static void Mount(IDebugConsole service) => console = service;

        public static void Release() {
            lock (gate) {
                rateEntries.Clear();
                touchSeq = 0;
                globalWindowStart = 0;
                globalWindowEmissions = 0;
                globalWindowSuppressed = 0;
                SuppressedTotal = 0;
                EvictedKeys = 0;
                GlobalSuppressedTotal = 0;
                clock = Stopwatch.GetTimestamp;
            }
            console = null;
        }

        public static void Message(string text) => console?.NewMessage(text);

        public static void Message(string text, Color color) => console?.NewMessage(text, color);

        public static void Warning(string text) => console?.AddWarning(text);

        public static void Error(string text) => console?.ThrowError(text);

        public static void Once(string text) {
            if (string.IsNullOrEmpty(text)) return;
            string emit;
            lock (gate) {
                emit = FormatLocked(text, DefaultRateLimitSeconds, onceOnly: true);
            }
            if (emit != null) Warning(emit);
        }

        public static void RateLimited(string key, string text, double intervalSeconds = DefaultRateLimitSeconds, bool error = false) {
            if (string.IsNullOrEmpty(key)) key = "default";
            if (intervalSeconds < 0.0 || !double.IsFinite(intervalSeconds)) intervalSeconds = DefaultRateLimitSeconds;
            string emit;
            lock (gate) {
                emit = FormatLocked(key, intervalSeconds, onceOnly: false, message: text);
            }
            if (emit == null) return;
            if (error) Error(emit);
            else Warning(emit);
        }

        private static string FormatLocked(string key, double intervalSeconds, bool onceOnly, string message = null) {
            string text = message ?? key;
            long now = clock();
            long windowTicks = (long)(DefaultRateLimitSeconds * Stopwatch.Frequency);
            if (globalWindowStart == 0 || now - globalWindowStart >= windowTicks) {
                globalWindowStart = now;
                globalWindowEmissions = 0;
                if (globalWindowSuppressed > 0) {
                    text = $"{text} (global suppressed {globalWindowSuppressed}x)";
                    globalWindowSuppressed = 0;
                }
            }

            if (rateEntries.TryGetValue(key, out RateEntry entry)) {
                entry.LastTouch = ++touchSeq;
                if (entry.OnceOnly && onceOnly) {
                    entry.Suppressed++;
                    SuppressedTotal++;
                    rateEntries[key] = entry;
                    return null;
                }
                long intervalTicks = (long)(intervalSeconds * Stopwatch.Frequency);
                if (intervalTicks > 0 && now - entry.LastEmitTimestamp < intervalTicks) {
                    entry.Suppressed++;
                    SuppressedTotal++;
                    rateEntries[key] = entry;
                    return null;
                }
                if (globalWindowEmissions >= MaxEmissionsPerWindow) {
                    entry.Suppressed++;
                    SuppressedTotal++;
                    globalWindowSuppressed++;
                    GlobalSuppressedTotal++;
                    rateEntries[key] = entry;
                    return null;
                }
                int repeat = entry.Suppressed;
                entry.Suppressed = 0;
                entry.LastEmitTimestamp = now;
                entry.OnceOnly = onceOnly;
                rateEntries[key] = entry;
                globalWindowEmissions++;
                return repeat > 0 ? $"{text} (suppressed {repeat}x)" : text;
            }

            // Global per-window emission cap defeats unique-key storm bypass of LRU eviction.
            if (globalWindowEmissions >= MaxEmissionsPerWindow) {
                SuppressedTotal++;
                globalWindowSuppressed++;
                GlobalSuppressedTotal++;
                return null;
            }

            if (rateEntries.Count >= MaxRateLimitedKeys) {
                string oldestKey = null;
                long oldestTouch = long.MaxValue;
                foreach (var pair in rateEntries) {
                    if (pair.Value.LastTouch < oldestTouch) {
                        oldestTouch = pair.Value.LastTouch;
                        oldestKey = pair.Key;
                    }
                }
                if (oldestKey != null) {
                    rateEntries.Remove(oldestKey);
                    EvictedKeys++;
                }
            }

            rateEntries[key] = new RateEntry {
                LastEmitTimestamp = now,
                Suppressed = 0,
                LastTouch = ++touchSeq,
                OnceOnly = onceOnly
            };
            globalWindowEmissions++;
            return text;
        }
    }
}
