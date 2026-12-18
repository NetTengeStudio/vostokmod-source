using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;

namespace Vostok.Core {
    public static class FaultPolicy {
        public const int TripLimit = 8;

        public static bool IsFatal(Exception error) {
            if (error == null) return false;
            if (error is OutOfMemoryException or StackOverflowException or AccessViolationException
                or AppDomainUnloadedException or CannotUnloadAppDomainException or BadImageFormatException)
                return true;
            if (error is AggregateException agg) {
                for (int i = 0; i < agg.InnerExceptions.Count; i++)
                    if (IsFatal(agg.InnerExceptions[i])) return true;
                return false;
            }
            return error.InnerException != null && IsFatal(error.InnerException);
        }

        internal static MethodBase Origin(Exception error) =>
            error == null ? null : new StackTrace(error, false).GetFrame(0)?.GetMethod();

        internal static MethodBase FindOwnedFrame(Exception error, Assembly mine) {
            if (error == null || mine == null) return null;
            var trace = new StackTrace(error, false);
            int count = trace.FrameCount;
            for (int i = 0; i < count; i++) {
                MethodBase method = trace.GetFrame(i)?.GetMethod();
                if (method != null && ReferenceEquals(method.DeclaringType?.Assembly, mine))
                    return method;
            }
            if (error is AggregateException agg) {
                for (int i = 0; i < agg.InnerExceptions.Count; i++) {
                    MethodBase inner = FindOwnedFrame(agg.InnerExceptions[i], mine);
                    if (inner != null) return inner;
                }
            } else if (error.InnerException != null) {
                return FindOwnedFrame(error.InnerException, mine);
            }
            return null;
        }

        /// <summary>
        /// Attributes an exception to the mod if ANY frame in the caught stack chain (or Inner/AggregateException)
        /// belongs to <paramref name="mine"/>, while refusing fatal CLR exceptions.
        /// Catches BCL/MonoGame/Farseer/Barotrauma exceptions thrown inside calls made from mod code.
        /// </summary>
        public static bool Owns(Exception error, Assembly mine) {
            if (error == null || mine == null || IsFatal(error)) return false;
            return FindOwnedFrame(error, mine) != null;
        }

        public static string Describe(Exception error, Assembly mine) {
            if (error == null) return "none";
            MethodBase origin = Origin(error);
            MethodBase owned = mine != null ? FindOwnedFrame(error, mine) : null;
            string where = owned != null ? KeyOf(owned) : KeyOf(origin);
            if (owned != null && origin != null && !ReferenceEquals(origin, owned))
                return $"{error.GetType().Name}: {error.Message} at {KeyOf(origin)} (via {where})";
            return $"{error.GetType().Name}: {error.Message} at {where}";
        }

        public static string KeyOf(MethodBase method) =>
            method == null ? "unknown" : (method.DeclaringType?.FullName ?? "?") + "." + method.Name;
    }

    public sealed class FaultBreaker {
        private struct Entry {
            internal int Count;
            internal int OpenEpisodes;
            internal long RetryAfterTimestamp;
            internal bool Open;
        }

        private readonly int limit;
        private readonly double baseBackoffSeconds;
        private readonly double maxBackoffSeconds;
        private readonly Func<long> clock;
        private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

        public FaultBreaker(int limit, double baseBackoffSeconds = 1.0, double maxBackoffSeconds = 30.0, Func<long> clock = null) {
            if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
            if (!(baseBackoffSeconds > 0) || !double.IsFinite(baseBackoffSeconds)) throw new ArgumentOutOfRangeException(nameof(baseBackoffSeconds));
            if (maxBackoffSeconds < baseBackoffSeconds || !double.IsFinite(maxBackoffSeconds)) throw new ArgumentOutOfRangeException(nameof(maxBackoffSeconds));
            this.limit = limit;
            this.baseBackoffSeconds = baseBackoffSeconds;
            this.maxBackoffSeconds = maxBackoffSeconds;
            this.clock = clock ?? Stopwatch.GetTimestamp;
        }

        public int Count(string key) => entries.TryGetValue(key, out Entry e) ? e.Count : 0;

        public int OpenEpisodes(string key) => entries.TryGetValue(key, out Entry e) ? e.OpenEpisodes : 0;

        public bool Tripped(string key) {
            if (!entries.TryGetValue(key, out Entry e) || !e.Open) return false;
            // After backoff expires, allow a half-open probe instead of staying dead for the whole round.
            return clock() < e.RetryAfterTimestamp;
        }

        public bool Record(string key) {
            entries.TryGetValue(key, out Entry e);
            e.Count++;
            if (e.Count >= limit) {
                e.Open = true;
                e.OpenEpisodes++;
                double delay = Math.Min(maxBackoffSeconds, baseBackoffSeconds * Math.Pow(2.0, Math.Min(e.OpenEpisodes - 1, 8)));
                e.RetryAfterTimestamp = clock() + (long)(delay * Stopwatch.Frequency);
                entries[key] = e;
                return true;
            }
            entries[key] = e;
            return false;
        }

        public bool RecordSuccess(string key) {
            if (!entries.TryGetValue(key, out Entry e)) return false;
            bool recovered = e.Open;
            if (recovered || e.Count > 0) entries.Remove(key);
            return recovered;
        }

        public void Reset() => entries.Clear();
    }
}
