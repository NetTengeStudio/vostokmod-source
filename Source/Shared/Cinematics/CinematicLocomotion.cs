using System;

namespace Vostok.Cinematics {

    public struct CinematicLocomotion {
        public float Speed;
        public bool Settled { get; private set; }
        public const float StartAcceleration = 1.1f, StopDeceleration = 1.6f, ResumeRadiusShare = 1.8f, StandstillSpeed = 1e-3f;

        public float Step(float dt, float distance, float cruise, float arrival) {
            if (!(dt > 0) || !float.IsFinite(distance) || !(cruise > 0) || !(arrival > 0)) { Speed = 0; return 0; }
            float remaining = MathF.Abs(distance), direction = distance < 0 ? -1f : 1f;
            if (Settled) {
                if (remaining <= arrival * ResumeRadiusShare) return 0;
                Settled = false;
            }
            if (remaining <= arrival && MathF.Abs(Speed) <= StandstillSpeed) { Speed = 0; Settled = true; return 0; }

            float brake = MathF.Sqrt(2f * StopDeceleration * MathF.Max(0f, remaining - arrival * .5f));
            float wanted = MathF.Min(cruise, brake);
            if (remaining <= arrival) wanted = 0;
            float along = Speed * direction;
            float change = Math.Clamp(wanted - along, -StopDeceleration * dt, StartAcceleration * dt);
            along = MathF.Max(0f, along + change);
            if (Speed * direction < 0) along = 0;
            Speed = along * direction;
            return Speed;
        }
    }

}
