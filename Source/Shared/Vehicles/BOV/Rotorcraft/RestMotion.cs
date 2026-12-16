using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal struct RestMotion
{
    private Attitude previous;
    private Vector2 centre;
    private bool known;

    internal float Sample(Vector2 currentCentre, in Attitude pose, in InertiaTensor inertia, float mass, float scale, float dt)
    {
        float energy = float.MaxValue;
        if (known && scale > 0 && dt > 0)
        {
            Vector3 sineAxis = .5f * (Vector3.Cross(previous.Forward, pose.Forward) + Vector3.Cross(previous.Up, pose.Up) + Vector3.Cross(previous.Left, pose.Left));
            float sine = sineAxis.Length();
            float cosine = Math.Clamp(.5f * (Vector3.Dot(previous.Forward, pose.Forward) + Vector3.Dot(previous.Up, pose.Up) + Vector3.Dot(previous.Left, pose.Left) - 1), -1, 1);
            if (sine > 1e-7f || cosine >= 0)
            {
                Vector3 rate = sine > 1e-7f ? sineAxis * (MathF.Atan2(sine, cosine) / (sine * dt)) : sineAxis / dt;
                energy = RotorcraftLifecycle.SpecificEnergy((currentCentre - centre) / (scale * dt), rate, pose, inertia, mass);
            }
        }
        centre = currentCentre; previous = pose; known = true;
        return energy;
    }
}
