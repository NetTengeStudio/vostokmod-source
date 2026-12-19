using System;
using System.Collections.Generic;

namespace Vostok.Intro;

// A traversal can refer to an airframe which is already being dismantled.
// No passenger's input lease may depend on that operation or another passenger.
internal static class IntroCrewCleanup
{
    internal static void Drain<T>(List<T> crew, Action<T> cancelTraversal, Action<T> releaseInput, Action<Exception> report)
    {
        for (int i = crew.Count - 1; i >= 0; i--)
        {
            T member = crew[i];
            try { cancelTraversal(member); } catch (Exception ex) { report(ex); }
            try { releaseInput(member); } catch (Exception ex) { report(ex); }
        }
        crew.Clear();
    }
}
