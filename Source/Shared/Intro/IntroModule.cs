using System;
using Barotrauma;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Vostok.Core;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
#endif

namespace Vostok.Intro;

/// <summary>
/// Greenfield module hosting the Server-Authoritative Mi-8 Intro Director (Server + Client).
/// </summary>
public sealed class IntroModule : IModule, IRoundEnd
{
    public void Attach(Harmony harmony)
    {
        IntroDirectorServer.Attach();
        IntroPerformance.Attach(harmony);
#if CLIENT
        IntroDirectorClient.Attach();
        harmony.Patch(AccessTools.Method(typeof(GameScreen), nameof(GameScreen.Draw),
            new[] { typeof(double), typeof(GraphicsDevice), typeof(SpriteBatch) }),
            postfix: ModuleHost.Bind(typeof(IntroDirectorClient), nameof(IntroDirectorClient.TraceFrame)));
#endif

        ModCommands.Register("vostok_intro_trace", "on|off: record arrival pose, frame and camera on this process", args =>
        {
            if (args.Length != 1 || !string.Equals(args[0], "on", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(args[0], "off", StringComparison.OrdinalIgnoreCase))
            {
                ModLog.Message("Usage: vostok_intro_trace on|off");
                return;
            }
            IntroPoseTrace.SetEnabled(string.Equals(args[0], "on", StringComparison.OrdinalIgnoreCase));
            ModLog.Message(IntroPoseTrace.Enabled ? "Intro pose tracing enabled locally." : "Intro pose tracing disabled locally.");
        });
        ModCommands.Register("vostok_intro_status", "reports server/client Mi-8 intro state, clock sync, and RTT", _ =>
        {
            ModLog.Message($"[VostokIntro] Server: state={IntroDirectorServer.State} t={IntroDirectorServer.ElapsedSec:F2}s epoch={IntroDirectorServer.Epoch} seed={IntroDirectorServer.Seed:X8} mask=0x{IntroDirectorServer.DisembarkedMask:X}");
#if CLIENT
            ModLog.Message($"[VostokIntro] Client: state={IntroDirectorClient.ActiveState} t={IntroDirectorClient.LocalElapsed:F2}s cam={IntroDirectorClient.IsCameraActive} rtt={IntroDirectorClient.SmoothedRttMs:F1}ms scale={IntroDirectorClient.TimeScale:F3}");
#endif
        });
        ModCommands.Register("vostok_intro_skip", "release the camera and skip the presentation while the landing continues", _ =>
        {
#if CLIENT
            IntroDirectorClient.RequestSkip();
#else
            IntroDirectorServer.SkipToComplete("console skip");
#endif
        });
        ModCommands.Register("vostok_intro_restart", "report replay requirements for the physical arrival", _ =>
        {
            if (IntroDirectorServer.Authority) IntroDirectorServer.RestartNow();
        });
    }

    public void RoundStart()
    {
        IntroDirectorServer.OnRoundStart();
#if CLIENT
        IntroDirectorClient.OnRoundStart();
#endif
    }

    public void RoundEnd()
    {
        IntroDirectorServer.Reset("round ended");
#if CLIENT
        IntroDirectorClient.Reset();
#endif
    }

    public void Release()
    {
        IntroPoseTrace.SetEnabled(false);
        IntroDirectorServer.Release();
#if CLIENT
        IntroDirectorClient.Reset();
#endif
    }
}
