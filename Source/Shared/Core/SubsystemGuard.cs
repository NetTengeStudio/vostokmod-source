using System;
using System.Collections.Generic;
using System.Reflection;

namespace Vostok.Core {
    public enum FaultRecoveryMode : byte {
        /// <summary>Safe for pure read/render/stateless observers: allows exponential backoff probe without reset.</summary>
        StatelessRetry = 0,
        /// <summary>Mandatory for stateful mutators: refuses to probe until reset succeeds; otherwise latches faulted.</summary>
        ResetOnTrip = 1
    }

    public sealed class SubsystemGuard {
        private readonly FaultBreaker breaker;
        private readonly Assembly mine;
        private readonly Action<string> report;
        private readonly FaultRecoveryMode recoveryMode;
        private readonly HashSet<string> latchedDomains = new(StringComparer.Ordinal);

        public SubsystemGuard(
            int limit,
            Assembly mine,
            Action<string> report,
            FaultRecoveryMode recoveryMode = FaultRecoveryMode.ResetOnTrip) {
            breaker = new FaultBreaker(limit);
            this.mine = mine ?? throw new ArgumentNullException(nameof(mine));
            this.report = report ?? throw new ArgumentNullException(nameof(report));
            this.recoveryMode = recoveryMode;
        }

        public bool Latched => latchedDomains.Count > 0;
        public bool IsLatched(string name) => name != null && latchedDomains.Contains(name);
        public bool Tripped(string name) => IsLatched(name) || breaker.Tripped(name);
        public int Faults(string name) => breaker.Count(name);

        public bool Run(string name, Action body, Action onTrip = null) {
            if (body == null) throw new ArgumentNullException(nameof(body));
            if (IsLatched(name) || breaker.Tripped(name)) return false;
            bool wasOpen = breaker.OpenEpisodes(name) > 0;
            if (wasOpen && recoveryMode == FaultRecoveryMode.ResetOnTrip) {
                if (onTrip == null) {
                    latchedDomains.Add(name);
                    report($"{name} latched FAULTED: stateful recovery requires an explicit reset/resync handler");
                    return false;
                }
                if (!TryRunReset(name, onTrip)) {
                    latchedDomains.Add(name);
                    report($"{name} latched FAULTED: state reset failed before probe");
                    return false;
                }
            }
            try {
                body();
                if (breaker.RecordSuccess(name))
                    report(name + (recoveryMode == FaultRecoveryMode.ResetOnTrip ? " recovered after state reset" : " recovered after backoff probe"));
                return true;
            } catch (Exception error) when (FaultPolicy.Owns(error, mine)) {
                bool tripped = breaker.Record(name);
                if (breaker.Count(name) == 1)
                    report("contained " + FaultPolicy.Describe(error, mine) + " in " + name);
                else if (tripped)
                    Trip(name, error, onTrip);
                return false;
            }
        }

        private bool TryRunReset(string name, Action reset) {
            try {
                reset();
                return true;
            } catch (Exception error) when (FaultPolicy.Owns(error, mine)) {
                report(name + " reset failed: " + FaultPolicy.Describe(error, mine));
                return false;
            }
        }

        private void Trip(string name, Exception cause, Action onTrip) {
            int episodes = breaker.OpenEpisodes(name);
            if (recoveryMode == FaultRecoveryMode.ResetOnTrip && onTrip == null) {
                latchedDomains.Add(name);
                report($"{name} latched FAULTED (episode #{episodes}, last: {FaultPolicy.Describe(cause, mine)}); no reset handler provided");
                return;
            }
            report($"{name} entered fault backoff #{episodes} (faults={breaker.Count(name)}, last: {FaultPolicy.Describe(cause, mine)}); mode={recoveryMode}");
            if (onTrip != null && !TryRunReset(name, onTrip) && recoveryMode == FaultRecoveryMode.ResetOnTrip) {
                latchedDomains.Add(name);
                report($"{name} latched FAULTED after failed reset");
            }
        }

        public void Reset() {
            latchedDomains.Clear();
            breaker.Reset();
        }
    }
}
