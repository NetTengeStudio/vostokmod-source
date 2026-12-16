using System;
using Vostok.Vehicles.Rotorcraft;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal readonly struct RotorVisualMotion
{
    private const float ExposureSeconds = 1f / 24f;
    private const float BlurStart = .14f, BlurEnd = .42f;
    internal readonly float Phase, Sweep, Blur;

    // Real 5-blade BPF (~16 Hz for Mi-8 at 192 RPM) anti-aliasing against actual display FPS:
    // prevents wagon-wheel reverse-strobing when BPF approaches Nyquist (0.5 * fps).
    internal static float BpfVisibility(float rotorSpeedRadPerSec, int blades, float fps)
    {
        if (blades <= 0 || fps <= 1f) return 0f;
        float bpfHz = MathF.Abs(rotorSpeedRadPerSec) * blades / MathF.Tau;
        float ratio = bpfHz / fps;
        // Full discrete visibility below 0.25*Nyquist, smoothly faded to 0 by 0.45*fps (Nyquist anti-alias)
        float t = Math.Clamp((ratio - 0.25f) / 0.20f, 0f, 1f);
        return 1f - t * t * (3f - 2f * t);
    }

    internal RotorVisualMotion(RotorcraftRuntime rotor, int index, float interpolationSeconds, float fps = 60f)
    {
        float speed = rotor.State.Power.RotorSpeed * rotor.Spec.RotationRatio(index);
        int blades = rotor.Spec.RotorAt(index).Blades;
        Phase = MathHelper.WrapAngle(rotor.PhaseAt(index) + speed * interpolationSeconds);
        Sweep = speed * ExposureSeconds;
        float blend = Math.Clamp((MathF.Abs(Sweep) - BlurStart) / (BlurEnd - BlurStart), 0f, 1f);
        float motionBlur = blend * blend * (3f - 2f * blend);
        float aliasBlur = 1f - BpfVisibility(speed, blades, fps);
        Blur = MathF.Max(motionBlur, aliasBlur);
    }

    internal void Exposure(RotorcraftRuntime rotor, int index, out Vector4 exposure, out Vector4 first, out Vector4 second)
    {
        RotorSpec spec = rotor.Spec.RotorAt(index);
        float middle = Phase - .5f * Sweep;
        bool tail = index == 1 && rotor.Spec.TailRotor != null;
        exposure = new Vector4(middle / MathF.Tau, MathF.Abs(Sweep) / MathF.Tau, (tail ? -1f : 1f) * spec.Chord / spec.Radius, Blur);
        byte active = rotor.Blades(index);
        bool regular = active == RotorBlades.Full(spec.Blades) && spec.Blades > 1;
        float baseAngle = spec.BladeAzimuth(0);
        for (int i = 1; regular && i < spec.Blades; i++)
            regular = MathF.Abs(MathHelper.WrapAngle((spec.BladeAzimuth(i) - baseAngle) * spec.Blades)) <= .002f;
        if (regular)
        {
            first = new Vector4((baseAngle + spec.BladePhase(index)) / MathF.Tau, 2f, 2f, 2f);
            second = new Vector4(2f, 2f, 2f, -spec.Blades);
            return;
        }
        Span<float> angles = stackalloc float[8];
        angles.Fill(2f);
        for (int i = 0; i < Math.Min(spec.Blades, angles.Length); i++)
            if ((active & (1 << i)) != 0) angles[i] = (spec.BladeAzimuth(i) + spec.BladePhase(index)) / MathF.Tau;
        first = new Vector4(angles[0], angles[1], angles[2], angles[3]);
        second = new Vector4(angles[4], angles[5], angles[6], angles[7]);
    }
}
