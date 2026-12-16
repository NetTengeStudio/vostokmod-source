using System;
using Vostok.Core;

namespace Vostok.Cinematics {
    public struct CinematicCameraSubject {
        public Vec2 Position, Velocity;
        public bool Rotorcraft;
        public float RotorRadius, InducedVelocity, UnitsPerMetre;
        public static CinematicCameraSubject FromFlight(in CinematicFlightObservation observation) {
            float units = observation.Scale * 100f;
            return new CinematicCameraSubject { Position = observation.Position * units, Velocity = observation.Velocity * units, Rotorcraft = true,
                RotorRadius = observation.RotorRadius, InducedVelocity = observation.InducedVelocity, UnitsPerMetre = units };
        }
    }

    public static class CinematicCameraProfile {
        public const float BreathFraction = .0006f, HandFraction = .0016f, RotorFraction = .0075f, ImpulseFraction = .0055f;
        public const float BreathHertz = .21f, ImpulseHertz = 1.85f, ImpulseDecaySeconds = .55f;
        public const float MaximumRoll = .0065f, NoiseBaseHertz = .2f, OperatorCutoffHertz = 6.5f, MaximumPredictionFraction = .18f;
        public const int NoiseOctaves = 8;
    }

    public sealed class CinematicCameraRig {
        private Vec2 position, velocity, filteredVelocity;
        private float logZoom, logZoomVelocity, shakeScale;
        private float smoothLookAhead, smoothFrameX, smoothFrameY;
        private CinematicCue shot;
        public Vec2 Velocity => velocity;
        public Vec2 Listener { get; private set; }
        public CinematicCameraRig(Vec2 start, float startZoom) {
            position = start;
            logZoom = MathF.Log(MathF.Max(.05f, startZoom));
            smoothFrameX = .5f;
            smoothFrameY = .5f;
        }
        public void Evaluate(CinematicCue current, double shotAge, in CinematicCameraSubject subject, Vec2 anchor, Vec2 resolution, bool snap, bool reducedMotion,
            double clock, uint seed, float frameSeconds, out Vec2 camera, out float cameraZoom, out float rotation) {
            float dt = Math.Clamp(frameSeconds, 0f, .1f);
            float age = (float)Math.Max(0, shotAge), duration = (float)current.Duration;
            float u = duration > 0 ? Math.Clamp(age / duration, 0, 1) : 1;
            float ease = u * u * u * (u * (u * 6 - 15) + 10);
            Vec2 offset = Vec2.Lerp(current.Position, current.End, ease);
            Vec2 desiredVelocity = duration > 0 ? (current.End - current.Position) * (30 * u * u * (u - 1) * (u - 1) / duration) : Vec2.Zero;
            bool first = shot == null, changed = !ReferenceEquals(shot, current);
            bool hardCut = snap || first || (changed && current.Cut);
            float blendSeconds = MathF.Max(.25f, current.Blend);
            if (hardCut) {
                filteredVelocity = subject.Velocity;
                smoothLookAhead = current.LookAhead;
                smoothFrameX = current.FrameX;
                smoothFrameY = current.FrameY;
            } else if (dt > 0f) {
                float velFollow = 1f - MathF.Exp(-dt / .24f);
                filteredVelocity += (subject.Velocity - filteredVelocity) * velFollow;
                float paramFollow = 1f - MathF.Exp(-dt * 3.2f / blendSeconds);
                smoothLookAhead += (current.LookAhead - smoothLookAhead) * paramFollow;
                smoothFrameX += (current.FrameX - smoothFrameX) * paramFollow;
                smoothFrameY += (current.FrameY - smoothFrameY) * paramFollow;
            }
            shot = current;
            float targetLogZoom = MathF.Log(MathF.Max(.05f, current.Zoom));
            float zoom = MathF.Exp(logZoom);
            if (hardCut) {
                logZoom = targetLogZoom;
                logZoomVelocity = 0f;
                zoom = current.Zoom;
                shakeScale = Math.Clamp(current.Intensity, 0f, 10f);
            } else if (dt > 0f) {
                float omega = 4.6f / blendSeconds, decay = MathF.Exp(-omega * dt);
                float lz = logZoom - targetLogZoom, jz = (logZoomVelocity + omega * lz) * dt;
                logZoom = targetLogZoom + (lz + jz) * decay;
                logZoomVelocity = (logZoomVelocity - omega * jz) * decay;
                zoom = MathF.Exp(logZoom);
                float targetShake = Math.Clamp(current.Intensity, 0f, 10f);
                shakeScale += (targetShake - shakeScale) * (1f - MathF.Exp(-dt / .18f));
            }
            Vec2 desired;
            if (current.CameraMode == CinematicCameraMode.Follow) {
                Vec2 prediction = filteredVelocity * smoothLookAhead;
                float limit = resolution.Y / MathF.Max(.05f, zoom) * CinematicCameraProfile.MaximumPredictionFraction;
                float length = prediction.Length();
                if (length > limit) prediction *= limit / length;
                desired = CinematicCameraMath.Compose(subject.Position + prediction, Vec2.Zero, offset, 0, smoothFrameX, smoothFrameY, zoom, resolution);
                desiredVelocity += filteredVelocity;
            } else desired = anchor + offset;
            if (hardCut) {
                position = desired;
                velocity = !current.MatchVelocity ? desiredVelocity : snap || first ? desiredVelocity : filteredVelocity - (filteredVelocity - velocity) * (zoom / MathF.Max(.05f, current.Zoom));
            } else if (dt > 0f) {
                float omega = 4.6f / blendSeconds, decay = MathF.Exp(-omega * dt);
                Vec2 error = position - desired, relativeVelocity = velocity - desiredVelocity;
                Vec2 j = (relativeVelocity + error * omega) * dt;
                position = desired + (error + j) * decay;
                velocity = desiredVelocity + (relativeVelocity - j * omega) * decay;
            }
            Listener = position;
            Vec2 fraction = default;
            if (!reducedMotion) {
                float intensity = shakeScale;
                fraction = new Vec2((float)Math.Sin(clock * Math.Tau * CinematicCameraProfile.BreathHertz), (float)Math.Cos(clock * Math.Tau * CinematicCameraProfile.BreathHertz)) * CinematicCameraProfile.BreathFraction;
                fraction += new Vec2(CinematicCameraMath.OperatorNoise(clock, seed, frameSeconds), CinematicCameraMath.OperatorNoise(clock, seed ^ 0x9e3779b9u, frameSeconds)) * (CinematicCameraProfile.HandFraction * intensity);
                float attack = 1f - MathF.Exp(-age / .055f);
                float trauma = current.Impulse * attack * MathF.Exp(-age / CinematicCameraProfile.ImpulseDecaySeconds);
                fraction += new Vec2(.35f, 1f) * (CinematicCameraProfile.ImpulseFraction * trauma * trauma * MathF.Sin(age * MathF.Tau * CinematicCameraProfile.ImpulseHertz));
                if (subject.Rotorcraft && subject.UnitsPerMetre > 0)
                    fraction += CinematicCameraMath.Flyby(position / subject.UnitsPerMetre, subject.Position / subject.UnitsPerMetre, (filteredVelocity - velocity) / subject.UnitsPerMetre,
                        subject.RotorRadius, subject.InducedVelocity, clock, seed, intensity * CinematicCameraProfile.RotorFraction, 1, frameSeconds);
                float magnitude = fraction.Length();
                if (magnitude > CinematicCameraMath.MaximumShakeFraction) fraction *= CinematicCameraMath.MaximumShakeFraction / magnitude;
            }
            Vec2 shake = fraction * (resolution.Y / zoom);
            camera = position + shake; cameraZoom = zoom;
            rotation = Math.Clamp(CinematicCameraMath.Roll(shake, resolution.X / zoom), -CinematicCameraProfile.MaximumRoll, CinematicCameraProfile.MaximumRoll);
        }
    }
}
