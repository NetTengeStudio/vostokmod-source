using System;
using Vostok.Core;

namespace Vostok.Intro;

public enum IntroState : byte
{
    Idle, Preparing, Opening, SlowDrift, FlybyPass, ApproachFlare, Touchdown, Disembark, Handoff, Takeoff, Departure, Cleanup, Completed
}

public readonly record struct IntroAnchor(Vec2 PadCenterMetres, float PadGroundYMetres);

public readonly struct IntroDisembarkSlot
{
    public readonly int SlotIndex;
    public readonly float ExitDelaySec;
    public readonly Vec2 ScatterTargetMetres;
    public readonly float MoveSpeedMetresPerSec;
    public readonly float CrouchDurationSec;
    public readonly float PauseBeforeLookSec;
    public readonly Vec2 InitialLookOffsetMetres;
    public readonly Vec2 SecondaryLookOffsetMetres;

    public IntroDisembarkSlot(
        int slotIndex, float exitDelaySec, Vec2 scatterTargetMetres,
        float moveSpeedMetresPerSec, float crouchDurationSec, float pauseBeforeLookSec,
        Vec2 initialLookOffsetMetres, Vec2 secondaryLookOffsetMetres)
    {
        SlotIndex = slotIndex;
        ExitDelaySec = exitDelaySec;
        ScatterTargetMetres = scatterTargetMetres;
        MoveSpeedMetresPerSec = moveSpeedMetresPerSec;
        CrouchDurationSec = crouchDurationSec;
        PauseBeforeLookSec = pauseBeforeLookSec;
        InitialLookOffsetMetres = initialLookOffsetMetres;
        SecondaryLookOffsetMetres = secondaryLookOffsetMetres;
    }
}

public static class IntroTimeline
{
    public const float HandoffDuration = 2.2f;
    public const float DoorCloseBufferSec = 1.25f;
    public const float TakeoffClearHeightMetres = 9.5f;
    public const float TakeoffDuration = 5.5f;
    public const float DepartureDistanceMetres = 148f;
    public const float DepartureMaxDuration = 18.0f;
    public const float HardFailSafeDuration = 260f;
    public const float FlybyX = -76f;
    internal static readonly float OpeningDuration = (float)ComputeIntroDuration(SyncIntroParagraph1);
    internal const string SyncIntroParagraph1 = "Вы прибываете на антарктическую базу «Восток-10». Многие из вас отправились сюда по разным причинам. Большинство из вас заключило с отделом кадров долгосрочный трудовой договор. Работа здесь считается солидной и престижной.. Ведь действительно.. Платят неплохо, но тогда вопрос. Почему сотрудники предыдущей смены решили уволиться? Информацию об этом вы на большой земле так и не получили. Возможно, со временем вы сами узнаете причину..";
    internal const string SyncIntroParagraph2 = "Впрочем, вам всё равно некуда уходить. Ведь так?";
    internal const double SyncCharStep = 0.036, SyncCommaPause = 0.10, SyncSentencePause = 0.26, SyncEllipsisPause = 0.42, SyncParagraphGap = 1.05, SyncFadeRamp = 0.085, SyncClickMinInterval = 0.044, SyncEndHoldSeconds = 2.2, SyncReducedHoldSeconds = 4.5;
    internal static double ComputeIntroDuration(string introFirstParagraph) =>
        .25 + ParagraphDuration(introFirstParagraph) + SyncParagraphGap + ParagraphDuration(SyncIntroParagraph2) + SyncFadeRamp + SyncEndHoldSeconds;

    internal static double ParagraphDuration(string text) {
        double total = 0;
        for (int c = 0; c < text.Length; c++) {
            char ch = text[c];
            double step = SyncCharStep;
            if (ch == ',') step += SyncCommaPause;
            else if (ch == '.') {
                bool isDoubleDotSecond = c > 0 && text[c - 1] == '.';
                bool isDoubleDotFirst = c + 1 < text.Length && text[c + 1] == '.';
                if (isDoubleDotSecond) step += SyncEllipsisPause;
                else if (!isDoubleDotFirst) step += SyncSentencePause;
            } else if (ch == '?') {
                step += SyncSentencePause;
            }
            total += step;
        }
        return total;
    }

    public static IntroDisembarkSlot[] BuildDisembarkPlan(uint seed, int crewCount, in IntroAnchor anchor)
    {
        if (crewCount <= 0) return Array.Empty<IntroDisembarkSlot>();
        var plan = new IntroDisembarkSlot[crewCount];

        // Organic scatter offsets (metres relative to pad center) outside the rotor disc & well inside helipad rails with >=2.4m spacing so bots never clump.
        float[] baseLateralSlots = { 9.2f, -8.8f, 13.6f, -11.4f, 16.8f, 11.4f, -7.4f, 7.6f, 15.2f, -10.1f, 8.2f, -8.1f, 12.5f };
        float cumulativeDelay = 0.45f;

        for (int i = 0; i < crewCount; i++)
        {
            uint h0 = Mix(seed ^ (uint)(i * 2654435761u + 0x9E3779B9u));
            uint h1 = Mix(h0 ^ 0x85EBCA6Bu);
            uint h2 = Mix(h1 ^ 0xC2B2AE35u);
            uint h3 = Mix(h2 ^ 0x27D4EB2Fu);

            float u0 = ToUnit(h0);
            float u1 = ToUnit(h1);
            float u2 = ToUnit(h2);
            float u3 = ToUnit(h3);

            // Organic staggered exit: varied pauses and micro-group cadence
            if (i > 0)
            {
                bool sameGroup = (i % 3) == 1;
                float step = sameGroup ? (0.38f + 0.24f * u0) : (0.72f + 0.46f * u0);
                cumulativeDelay += step;
            }

            float baseX = i < baseLateralSlots.Length
                ? baseLateralSlots[i]
                : ((i & 1) == 0 ? 1f : -1f) * (8.0f + ((i * 1.73f) % 4.2f));
            float jitterX = (u1 - 0.5f) * 0.75f;
            float clampedX = Math.Clamp(baseX + jitterX, -11.9f, 17.2f);
            float targetX = anchor.PadCenterMetres.X + clampedX;

            // Varied natural speed & brief rotor-duck duration while clearing fuselage (never crouching stationary under nose gear)
            float speed = (i % 3 == 0) ? (2.15f + 0.55f * u2) : (1.55f + 0.55f * u2);
            float crouchSec = 0.55f + 0.45f * u3;
            float pauseLookSec = 0.45f + 0.85f * u1;

            // Varied perimeter look directions (never all staring identically)
            float lookDir1 = (clampedX < 0f ? -1f : 1f) * (3.0f + 2.5f * u2);
            float lookDir2 = -lookDir1 * (0.75f + 0.30f * u0);
            Vec2 look1 = new(lookDir1, 0.30f + 0.55f * u0);
            Vec2 look2 = new(lookDir2, 0.15f + 0.45f * u3);

            plan[i] = new IntroDisembarkSlot(
                slotIndex: i,
                exitDelaySec: cumulativeDelay,
                scatterTargetMetres: new Vec2(targetX, anchor.PadGroundYMetres),
                moveSpeedMetresPerSec: speed,
                crouchDurationSec: crouchSec,
                pauseBeforeLookSec: pauseLookSec,
                initialLookOffsetMetres: look1,
                secondaryLookOffsetMetres: look2);
        }

        return plan;
    }

    private static uint Mix(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }

    private static float ToUnit(uint x) => (x & 0x00FFFFFFu) * (1f / 16777216f);
}
