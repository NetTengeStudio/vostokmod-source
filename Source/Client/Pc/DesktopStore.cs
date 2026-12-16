using System;
using System.Collections.Generic;
using Vostok.Xp;

namespace Vostok.Pc {

    public sealed class DesktopStore {
        private readonly Dictionary<DesktopIdentity, XpShell> desktops = new Dictionary<DesktopIdentity, XpShell>();
        public int Count => desktops.Count;
        public XpShell Open(in DesktopIdentity identity, Func<XpShell> create) {
            if (!identity.Valid) { throw new ArgumentException("An authenticated desktop identity is required.", nameof(identity)); }
            if (desktops.TryGetValue(identity, out XpShell retained)) { retained.Resume(); return retained; }
            XpShell shell = create() ?? throw new InvalidOperationException("Desktop factory returned no shell.");
            desktops.Add(identity, shell); return shell;
        }
        public void Clear() {
            foreach (XpShell desktop in desktops.Values) { desktop.Shutdown(); }
            desktops.Clear();
        }
    }
}
