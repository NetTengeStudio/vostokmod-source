using System;
using System.Collections.Generic;
using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Core;
#if SERVER
using Barotrauma.Networking;
#endif

namespace Vostok.Cinematics {
    internal sealed class CinematicActorLease : IDisposable {
        internal readonly Character Character;
        internal readonly ulong Owner;
        private readonly bool aiEnabled;
        private readonly AIController originalAi;
        private CinematicCue movement;
        private Vector2 destination;
        private double remaining, poseTime;
        private uint held;
        private float radiusDisplay;
        private string pose = "Stand";
        private bool faceSet;
        private Direction facing;
        private Vector2? finishLook;
        private CinematicLocomotion body;

        internal const float RunSpeed = 2f;
        private const float DisplayPerMetre = 100f;
        internal bool Done { get; private set; } = true;
        internal bool Failed { get; private set; }
        internal string Failure { get; private set; } = "";
        private bool disposed;
#if SERVER
        internal Client Player { get; private set; }
        internal bool PlayerDisconnected;
#endif
        internal CinematicActorLease(Character character, ulong owner) {
            Character = character; Owner = owner;
            originalAi = character.AIController; aiEnabled = originalAi?.Enabled == true;
        }
        internal void TakeControl() {
            if (originalAi != null) originalAi.Enabled = false;
            if (Character.AnimController is { SimplePhysicsEnabled: true } anim) anim.SimplePhysicsEnabled = false;
            CharacterControlKernel.ResetInput(Character);
#if SERVER
            if (FindOwnerClient(Character) is { } client) {
                Player = client;
                ModLog.Message("Cinematic input leased for " + client.Name + " over " + Character.Name + " #" + Character.ID);
            }
#endif
        }
#if SERVER
        private static Client FindOwnerClient(Character character) {
            if (GameMain.Server == null || character == null) return null;
            foreach (Client client in GameMain.Server.ConnectedClients)
                if (client.Connection != null && ReferenceEquals(client.Character, character)) return client;
            return null;
        }
#endif
        internal float StrideSpeed => hasMovement && !Done ? body.Speed : 0;
        private float moveSpeed;
        private bool hasMovement;
        internal void Move(CinematicCue cue, Vector2 target, float unitsPerMetre) { movement = cue; hasMovement = cue != null; moveSpeed = cue?.Speed ?? 0f; destination = target; radiusDisplay = (cue?.Radius ?? 0.5f) * unitsPerMetre; remaining = cue?.Duration ?? 0; Done = !hasMovement; body = default; }
        internal void MoveTo(Vector2 target, float speedMetresPerSec, float radiusMetres, double durationSec, float unitsPerMetre) { movement = null; hasMovement = true; moveSpeed = speedMetresPerSec; destination = target; radiusDisplay = radiusMetres * unitsPerMetre; remaining = durationSec; Done = false; body = default; }
        internal bool Pose(string value, double duration) {
            if (value != "Stand" && value != "Crouch" && value != "Aim") return false;
            pose = value; poseTime = duration; return true;
        }
        internal void LookWhenStopped(Vector2 point) {
            if (Done) Face(point);
            else finishLook = point;
        }
        internal void Face(Vector2 point) {
            Character.CursorPosition = point - (Character.Submarine?.Position ?? Vector2.Zero);
            facing = point.X >= Character.WorldPosition.X ? Direction.Right : Direction.Left; faceSet = true;
            if (Character.AnimController != null) Character.AnimController.TargetDir = facing;
        }
        internal void AfterControl() {
            if (disposed || Character.Removed || Character.AnimController == null) return;
            if (faceSet) Character.AnimController.TargetDir = facing;
            if (hasMovement && !Done && !Character.InWater) {
                Vector2 target = Character.AnimController.TargetMovement;
                target.X = MathF.CopySign(MathF.Min(MathF.Abs(target.X), MathF.Abs(body.Speed)), body.Speed);
                Character.AnimController.TargetMovement = target;
            }
        }
        internal void Step(float dt) {
            if (disposed) return;
            if (Character.Removed || Character.IsDead || Character.IsIncapacitated)
            { Fail("Actor is unavailable (removed=" + Character.Removed + " dead=" + Character.IsDead + " incapacitated=" + Character.IsIncapacitated + " vitality=" + Character.Vitality.ToString("F0") + " pressureTimer=" + Character.PressureTimer.ToString("F0") + ")"); return; }
#if SERVER
            if (PlayerDisconnected) { Fail("Actor player disconnected"); return; }
            if (Player != null && (!ReferenceEquals(Player.Character, Character) || Character.ClientDisconnected)) { Fail("Actor player ownership changed"); return; }
            if (Player == null && Character.IsRemotePlayer) {
                Client adopter = FindOwnerClient(Character);
                if (adopter != null) {
                    Player = adopter;
                    ModLog.Message("Cinematic input adopted for " + adopter.Name + " over " + Character.Name + " #" + Character.ID);
                } else {
                    Fail("Actor player ownership changed");
                    return;
                }
            }
#endif
            if (!ReferenceEquals(Character.AIController, originalAi) || originalAi?.Enabled == true) { Fail("Actor AI ownership changed"); return; }
            if (poseTime > 0 && (poseTime -= dt) <= 0) pose = "Stand";
            held = pose == "Crouch" ? Bit(InputType.Crouch) : pose == "Aim" ? Bit(InputType.Aim) : 0;
            if (!hasMovement || Done) return;
            remaining -= dt;
            Vector2 delta = destination - Character.WorldPosition;
            float radius = radiusDisplay;
            if (Character.InWater) {
                if (delta.LengthSquared() <= radius * radius) { Arrive(); return; }
                if (remaining <= 0) { Fail("Actor movement timed out"); return; }
                if (MathF.Abs(delta.X) > radius) held |= Bit(delta.X < 0 ? InputType.Left : InputType.Right);
                if (MathF.Abs(delta.Y) > radius) held |= Bit(delta.Y < 0 ? InputType.Down : InputType.Up);
                Face(destination);
                return;
            }

            bool run = moveSpeed > RunSpeed;
            float cruise = MathF.Min(moveSpeed, Character.AnimController.GetCurrentSpeed(run));
            body.Step(dt, delta.X / DisplayPerMetre, cruise, radius / DisplayPerMetre);
            if (body.Settled) { Arrive(); return; }
            if (remaining <= 0) { Fail("Actor movement timed out"); return; }
            if (MathF.Abs(body.Speed) > 0) held |= Bit(body.Speed < 0 ? InputType.Left : InputType.Right);
            if (run) held |= Bit(InputType.Run);

            if (MathF.Abs(delta.X) > radius * 3f) Face(destination);
        }
        private void Arrive() {
            Done = true;
            movement = null;
            hasMovement = false;
            if (finishLook is Vector2 point) { finishLook = null; Face(point); }
        }
        internal bool Held(InputType input) => (held & Bit(input)) != 0;
        internal void BeforeControl() {
            if (disposed || Failed || Character.Removed) return;
            if (Character.AnimController != null) {
                Character.AnimController.Frozen = false;
                if (Character.AnimController.SimplePhysicsEnabled) Character.AnimController.SimplePhysicsEnabled = false;
            }
            Character.SetInput(InputType.Aim, false, Held(InputType.Aim));
            Character.SetInput(InputType.Crouch, false, Held(InputType.Crouch));
            if (Character is AICharacter) {
                Character.AnimController.TargetMovement = Character.GetTargetMovement();
                Character.AnimController.IgnorePlatforms = Character.AnimController.TargetMovement.Y < -.1f;
            }
        }
        internal void Fail(string reason) { Failure = reason; Failed = true; Done = true; held = 0; }
        private static uint Bit(InputType input) => (uint)input < 32 ? 1u << (int)input : 0;
        public void Dispose() {
            if (disposed) return;
            disposed = true; held = 0; movement = null;
            CinematicActors.Remove(this);
            if (!Character.Removed) {
                if (ReferenceEquals(Character.AIController, originalAi) && originalAi?.Enabled != true) {
                    CharacterControlKernel.ResumeMovement(Character, true);
                    if (originalAi != null) originalAi.Enabled = aiEnabled;
                }
            }
        }
    }

    internal static class CinematicActors {
        private static readonly Dictionary<Character, CinematicActorLease> owners = new Dictionary<Character, CinematicActorLease>();
        internal static int Count => owners.Count;
        internal static bool Available(Character character) => character != null && !character.Removed && !character.IsDead && !owners.ContainsKey(character);
        internal static void Reset() {
            if (owners.Count == 0) return;
            var leases = new CinematicActorLease[owners.Count]; owners.Values.CopyTo(leases, 0);
            for (int i = leases.Length - 1; i >= 0; i--) leases[i].Dispose();
        }
        internal static void AfterControl(Character character) {
            if (owners.TryGetValue(character, out CinematicActorLease lease)) lease.AfterControl();
#if CLIENT
            else CinematicClient.ApplyLocalActorMovement(character);
#endif
        }
        internal static void Invalidate(Character character) {
            if (!owners.TryGetValue(character, out CinematicActorLease lease)) return;
            lease.Fail("Actor died");
            lease.Dispose();
        }
        internal static void BeforeControl(Character character) { if (owners.TryGetValue(character, out CinematicActorLease lease)) lease.BeforeControl(); }
#if SERVER
        internal static Character Disconnected(Client client) {
            foreach (CinematicActorLease lease in owners.Values) if (ReferenceEquals(lease.Player, client)) { lease.PlayerDisconnected = true; return lease.Character; }
            return client.Character;
        }
#endif
        internal static CinematicActorLease Acquire(Character character, ulong owner) {
            if (owners.ContainsKey(character)) throw new InvalidOperationException("Character already belongs to a cinematic");
            var lease = new CinematicActorLease(character, owner);
            owners.Add(character, lease);
            try { lease.TakeControl(); }
            catch { lease.Dispose(); throw; }
            return lease;
        }
        internal static void Remove(CinematicActorLease lease) { if (owners.TryGetValue(lease.Character, out var current) && ReferenceEquals(current, lease)) owners.Remove(lease.Character); }
        internal static bool Input(Character character, InputType input, bool hit, out bool result) {
            if (owners.TryGetValue(character, out CinematicActorLease lease)) { result = !hit && lease.Held(input); return true; }
#if CLIENT
            if (ReferenceEquals(character, Character.Controlled) && CinematicClient.BlocksInput) { result = false; return true; }
#endif
            result = false; return false;
        }
    }
}
