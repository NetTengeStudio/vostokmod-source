using System;
using System.Collections.Generic;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Vostok.Net;
using Vostok.Weather;
#if CLIENT
using Barotrauma.Sounds;
using Vostok.Vehicles;
using Vostok.Vehicles.Core;
#endif

namespace Vostok.Core
{
    public enum WeaponAcousticClass : byte
    {
        Subsonic = 0,
        Pistol = 1,
        Smg = 2,
        Shotgun = 3,
        Rifle = 4,
        Marksman = 5,
        HeavyMg = 6,
        Autocannon = 7
    }

    public readonly struct WeaponAcousticProfile
    {
        public readonly float Range, NearStart, FarStart, CrackPitch, BoomPitch, TailPitch, Energy, Mach;
        public readonly bool Supersonic;
        public WeaponAcousticProfile(float range, float nearStart, float farStart, float crackPitch, float boomPitch, float tailPitch, float energy, float mach)
        {
            Range = range; NearStart = nearStart; FarStart = farStart;
            CrackPitch = crackPitch; BoomPitch = boomPitch; TailPitch = tailPitch;
            Energy = energy; Mach = mach; Supersonic = mach > 1.05f;
        }
    }

    internal sealed class GunfireAcoustics : IModule, IRoundEnd
    {
        private const string Channel = "vostok.gunfire.v2";
        private const int BatchSize = 32, EventSize = 16, HeaderSize = 11;
        private const float SpeedOfSound = 34300f;
        private const byte DynamicPistol = 254, DynamicSmall = 255;

        private static Harmony attached;
        private static bool running;
        private static uint serial;

        private static readonly WeaponAcousticProfile[] Profiles = {
            new(6800f,  520f, 1550f, 1.38f, 1.32f, 1.18f, 0.36f, 0.82f),
            new(12000f, 650f, 1850f, 1.30f, 1.22f, 1.10f, 0.62f, 0.96f),
            new(15000f, 740f, 2050f, 1.18f, 1.10f, 1.02f, 0.72f, 1.18f),
            new(17500f, 780f, 2250f, 0.86f, 0.72f, 0.78f, 0.96f, 0.98f),
            new(22500f, 860f, 2450f, 1.02f, 0.94f, 0.92f, 0.92f, 2.35f),
            new(29000f, 980f, 2850f, 1.10f, 0.76f, 0.80f, 1.15f, 2.65f),
            new(32000f, 1100f, 3200f, 0.92f, 0.78f, 0.82f, 1.12f, 2.45f),
            new(45000f, 2100f, 5800f, 0.72f, 0.58f, 0.66f, 1.35f, 2.80f)
        };

        private static readonly float[] BroadcastRadiiSq = BuildBroadcastRadiiSq();
        private static readonly Vector2[] DirLut = BuildDirLut();
        private static readonly Dictionary<ItemPrefab, byte> ClassCache = new(128);

        private static readonly Identifier TagShotgun = "shotgun".ToIdentifier();
        private static readonly Identifier TagSmg = "smg".ToIdentifier();
        private static readonly Identifier TagPistol = "pistol".ToIdentifier();
        private static readonly Identifier TagRevolver = "revolver".ToIdentifier();
        private static readonly Identifier TagSmallItem = "smallitem".ToIdentifier();

        private static readonly string[] SubsonicSub = { "suppress", "silenc", "vss", "asval", "pb_", "welrod", "tranq", "dart", "syringe", "harpoon", "flare", "spear" };
        private static readonly string[] SubsonicWord = { "val" };
        private static readonly string[] AutocannonSub = { "autocannon", "flak", "railgun", "chaingun", "coilgun", "cannon", "2a42", "zu23", "kord", "dshk", "kpvt" };
        private static readonly string[] MarksmanSub = { "sniper", "svd", "sv98", "dmr", "marksman", "mosin", "bolt", "anti_mat", "ptrs", "barrett", "awm", "vintorez" };
        private static readonly string[] HeavyMgSub = { "pkm", "pkp", "rpk", "lmg", "hmg", "mg42", "m249", "minigun", "machinegun", "pecheneg" };
        private static readonly string[] ShotgunSub = { "shotgun", "saiga", "mp133", "mp153", "ks23", "toz", "benelli", "remington", "spas", "riot" };
        private static readonly string[] SmgSub = { "smg", "mp5", "pp19", "pp2000", "kedr", "vityaz", "bizon", "uzi", "mac10", "p90", "mp7", "vector", "ppsh" };
        private static readonly string[] PistolSub = { "pistol", "revolver", "makarov", "pmm", "glock", "beretta", "deagle", "handcannon", "colt", "luger", "nagant", "tokarev", "mp443", "grach" };
        private static readonly string[] PistolWord = { "pm", "tt", "aps" };
        private static readonly string[] RifleSub = { "rifle", "m16", "ar15", "scar", "carbine", "an94", "groza", "famas" };
        private static readonly string[] RiflePrefix = { "ak", "m4", "g3" };
        private static readonly string[] RifleWord = { "fal", "sks", "aug" };

        private static float[] BuildBroadcastRadiiSq()
        {
            var arr = new float[Profiles.Length];
            for (int i = 0; i < Profiles.Length; i++)
            {
                float r = Profiles[i].Range + 3200f;
                arr[i] = r * r;
            }
            return arr;
        }

        private static Vector2[] BuildDirLut()
        {
            var lut = new Vector2[256];
            for (int i = 1; i < 255; i++)
            {
                (float s, float c) = MathF.SinCos(i * (MathF.Tau / 255f));
                lut[i] = new Vector2(c, s);
            }
            lut[255] = Vector2.UnitX;
            return lut;
        }

        private static bool Finite(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y);
        private static float ClampFinite(float v, float min, float max, float fallback) => float.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

        internal static ref readonly WeaponAcousticProfile ProfileOf(WeaponAcousticClass kind) =>
            ref Profiles[(uint)kind < (uint)Profiles.Length ? (uint)kind : (uint)WeaponAcousticClass.Rifle];

        internal static float Range(byte kind) => ProfileOf((WeaponAcousticClass)kind).Range;

        internal static float FarWeight(float distance, float close, float far)
        {
            if (!float.IsFinite(distance) || !float.IsFinite(close) || !float.IsFinite(far)) return 0f;
            if (far <= close) return distance >= far ? 1f : 0f;
            float t = Math.Clamp((distance - close) / (far - close), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        internal static float NativeFarWeight(float distance, byte kind)
        {
            ref readonly WeaponAcousticProfile p = ref ProfileOf((WeaponAcousticClass)kind);
            return FarWeight(distance, p.NearStart, p.FarStart);
        }

        internal static byte PackDirection(Vector2 dir)
        {
            float lenSq = dir.LengthSquared();
            if (!float.IsFinite(lenSq) || lenSq < 1e-6f) return 0;
            float a = MathF.Atan2(dir.Y, dir.X);
            if (a < 0f) a += MathF.Tau;
            int bin = (int)MathF.Round(a * (255f / MathF.Tau));
            return bin <= 0 || bin >= 255 ? (byte)255 : (byte)bin;
        }

        internal static bool UnpackDirection(byte code, out Vector2 dir)
        {
            if (code == 0) { dir = default; return false; }
            dir = DirLut[code];
            return true;
        }

        internal static bool ComputeSupersonicCrack(Vector2 muzzle, Vector2 dir, Vector2 listener, float soundSpeed, float mach,
            out Vector2 cpa, out float crackDelay, out float missDistance)
        {
            cpa = default; crackDelay = 0f; missDistance = float.PositiveInfinity;
            if (!Finite(muzzle) || !Finite(dir) || !Finite(listener) || !float.IsFinite(soundSpeed) || soundSpeed <= 0f || !float.IsFinite(mach) || mach <= 1.05f)
                return false;
            float lenSq = dir.LengthSquared();
            if (!float.IsFinite(lenSq) || lenSq < 0.5f) return false;
            if (MathF.Abs(lenSq - 1f) > 1e-3f) dir /= MathF.Sqrt(lenSq);
            Vector2 rel = listener - muzzle;
            float along = Vector2.Dot(rel, dir);
            if (along < 120f || along > 26000f) return false;
            float perp = MathF.Abs(rel.X * dir.Y - rel.Y * dir.X);
            if (perp > 3200f) return false;
            float emitAlong = MathF.Max(0f, along - perp / MathF.Sqrt(mach * mach - 1f));
            cpa = muzzle + dir * emitAlong;
            float delay = emitAlong / (soundSpeed * mach) + Vector2.Distance(cpa, listener) / soundSpeed;
            if (!float.IsFinite(delay)) return false;
            crackDelay = delay;
            missDistance = perp;
            return true;
        }

        internal static WeaponAcousticClass ClassifyWeapon(Item weapon, Projectile projectile, bool isTurret)
        {
            if (isTurret) return WeaponAcousticClass.Autocannon;
            if (weapon?.Prefab is not { } prefab) return WeaponAcousticClass.Rifle;
            if (!ClassCache.TryGetValue(prefab, out byte entry))
            {
                entry = InferEntry(weapon, prefab);
                ClassCache[prefab] = entry;
            }
            if (entry < Profiles.Length) return (WeaponAcousticClass)entry;
            if (projectile != null)
            {
                float imp = projectile.LaunchImpulse;
                return imp >= 26f ? WeaponAcousticClass.Marksman : imp >= 16f ? WeaponAcousticClass.Pistol : WeaponAcousticClass.Subsonic;
            }
            return entry == DynamicPistol ? WeaponAcousticClass.Pistol : WeaponAcousticClass.Subsonic;
        }

        private static byte InferEntry(Item weapon, ItemPrefab prefab)
        {
            ReadOnlySpan<char> id = prefab.Identifier.Value.AsSpan();
            if (!id.IsEmpty)
            {
                if (HasSub(id, SubsonicSub) || HasTok(id, SubsonicWord, true)) return (byte)WeaponAcousticClass.Subsonic;
                if (id.IndexOf("handcannon", StringComparison.OrdinalIgnoreCase) >= 0) return (byte)WeaponAcousticClass.Pistol;
                if (HasSub(id, AutocannonSub)) return (byte)WeaponAcousticClass.Autocannon;
                if (HasSub(id, MarksmanSub)) return (byte)WeaponAcousticClass.Marksman;
                if (HasSub(id, HeavyMgSub)) return (byte)WeaponAcousticClass.HeavyMg;
                if (HasSub(id, ShotgunSub)) return (byte)WeaponAcousticClass.Shotgun;
                if (HasSub(id, SmgSub)) return (byte)WeaponAcousticClass.Smg;
                if (HasSub(id, PistolSub) || HasTok(id, PistolWord, true)) return (byte)WeaponAcousticClass.Pistol;
                if (HasSub(id, RifleSub) || HasTok(id, RiflePrefix, false) || HasTok(id, RifleWord, true)) return (byte)WeaponAcousticClass.Rifle;
            }
            if (weapon.HasTag(TagShotgun)) return (byte)WeaponAcousticClass.Shotgun;
            if (weapon.HasTag(TagSmg)) return (byte)WeaponAcousticClass.Smg;
            if (weapon.HasTag(TagPistol) || weapon.HasTag(TagRevolver)) return DynamicPistol;
            if (weapon.HasTag(TagSmallItem)) return DynamicSmall;
            if (weapon.GetComponent<RangedWeapon>() is { } rw)
            {
                if (rw.Reload >= 1.25f) return (byte)WeaponAcousticClass.Marksman;
                if (rw.Reload <= 0.14f) return (byte)WeaponAcousticClass.Smg;
            }
            return (byte)WeaponAcousticClass.Rifle;
        }

        private static bool HasSub(ReadOnlySpan<char> text, string[] tokens)
        {
            for (int i = 0; i < tokens.Length; i++)
                if (text.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static bool HasTok(ReadOnlySpan<char> text, string[] tokens, bool rightBoundary)
        {
            for (int i = 0; i < tokens.Length; i++)
            {
                ReadOnlySpan<char> tok = tokens[i].AsSpan();
                int offset = 0;
                while (offset <= text.Length - tok.Length)
                {
                    int idx = text.Slice(offset).IndexOf(tok, StringComparison.OrdinalIgnoreCase);
                    if (idx < 0) break;
                    int pos = offset + idx, end = pos + tok.Length;
                    bool leftOk = pos == 0 || !IsLetter(text[pos - 1]);
                    bool rightOk = !rightBoundary || end == text.Length || !IsLetter(text[end]);
                    if (leftOk && rightOk) return true;
                    offset = pos + 1;
                }
            }
            return false;
        }

        private static bool IsLetter(char c) => (uint)((c | 0x20) - 'a') <= ('z' - 'a');

        private struct Shot
        {
            internal Vector2 Position;
            internal uint Sequence;
            internal ushort Hull;
            internal byte Kind;
            internal byte DirByte;
        }

        private struct Capture
        {
            internal RangedWeapon Weapon;
            internal Projectile Projectile;
            internal Vector2 Direction;
            internal bool Launched;
        }

        [ThreadStatic] private static Capture captured;
#if CLIENT
        private struct ActiveWeapon {
            internal Vector2 Pos;
            internal WeaponAcousticClass Class;
            internal bool Active;
        }

        private struct HookState {
            internal Capture PrevCapture;
            internal ActiveWeapon PrevWeapon;
        }

        [ThreadStatic] private static ActiveWeapon activeWeapon;
#endif

        public void Attach(Harmony harmony)
        {
            if (harmony == null || ReferenceEquals(attached, harmony)) return;
            Type here = typeof(GunfireAcoustics);

            Patch(harmony, AccessTools.Method(typeof(RangedWeapon), nameof(RangedWeapon.Use), new[] { typeof(float), typeof(Character) }), "RangedWeapon.Use",
                ModuleHost.Bind(here, nameof(BeginShot)), ModuleHost.Bind(here, nameof(EndShot)), ModuleHost.Bind(here, nameof(RestoreCapture)));
            Patch(harmony, AccessTools.Method(typeof(Projectile), nameof(Projectile.Shoot),
                new[] { typeof(Character), typeof(Vector2), typeof(Vector2), typeof(float), typeof(List<Body>), typeof(bool), typeof(float), typeof(float) }), "Projectile.Shoot",
                postfix: ModuleHost.Bind(here, nameof(ProjectileLaunched)));
            Patch(harmony, AccessTools.Method(typeof(Turret), "Launch", new[] { typeof(Item), typeof(Character), typeof(float?), typeof(float) }), "Turret.Launch",
#if CLIENT
                ModuleHost.Bind(here, nameof(BeginTurret)), ModuleHost.Bind(here, nameof(TurretLaunched)), ModuleHost.Bind(here, nameof(RestoreTurret)));
#else
                postfix: ModuleHost.Bind(here, nameof(TurretLaunched)));
#endif
            Patch(harmony, AccessTools.Method(typeof(GameScreen), nameof(GameScreen.Update), new[] { typeof(double) }), "GameScreen.Update",
                postfix: ModuleHost.Bind(here, nameof(Update)));
#if CLIENT
            VostokNet.ReceiveSpan(Channel, HeaderSize + BatchSize * EventSize, Receive);
            Patch(harmony, AccessTools.Method(typeof(ItemComponent), nameof(ItemComponent.PlaySound), new[] { typeof(ItemSound), typeof(Vector2) }), "ItemComponent.PlaySound",
                ModuleHost.Bind(here, nameof(BeforeVanillaSound)), ModuleHost.Bind(here, nameof(AfterVanillaSound)));
            Patch(harmony, AccessTools.Method(typeof(StatusEffect), "PlaySound", new[] { typeof(Entity), typeof(Hull), typeof(Vector2) }), "StatusEffect.PlaySound",
                ModuleHost.Bind(here, nameof(BeforeStatusEffectSound)), ModuleHost.Bind(here, nameof(AfterStatusEffectSound)));
#endif
            attached = harmony;
        }

        private static void Patch(Harmony harmony, MethodBase target, string name, HarmonyMethod prefix = null, HarmonyMethod postfix = null, HarmonyMethod finalizer = null)
        {
            if (target == null) { DebugConsole.Log($"missing gunfire hook {name}"); return; }
            harmony.Patch(target, prefix, postfix, finalizer: finalizer);
        }

#if CLIENT
        private static void BeginShot(RangedWeapon __instance, out HookState __state) {
            __state = new HookState { PrevCapture = captured, PrevWeapon = activeWeapon };
            if (running && GameMain.NetworkMember?.IsClient != true) captured = new Capture { Weapon = __instance };
            if (running && __instance?.Item is { } item) {
                activeWeapon = new ActiveWeapon {
                    Pos = item.WorldPosition + ConvertUnits.ToDisplayUnits(__instance.TransformedBarrelPos),
                    Class = ClassifyWeapon(item, null, false),
                    Active = true
                };
            }
        }

        private static Exception RestoreCapture(HookState __state, Exception __exception) {
            captured = __state.PrevCapture;
            activeWeapon = __state.PrevWeapon;
            return __exception;
        }

        private static void BeginTurret(Turret __instance, out ActiveWeapon __state) {
            __state = activeWeapon;
            if (running && __instance?.Item != null)
                activeWeapon = new ActiveWeapon { Pos = __instance.GetFiringPosition(), Class = WeaponAcousticClass.Autocannon, Active = true };
        }

        private static Exception RestoreTurret(ActiveWeapon __state, Exception __exception) {
            activeWeapon = __state;
            return __exception;
        }
#else
        private static void BeginShot(RangedWeapon __instance, out Capture __state)
        {
            __state = captured;
            if (running && GameMain.NetworkMember?.IsClient != true) captured = new Capture { Weapon = __instance };
        }

        private static Exception RestoreCapture(Capture __state, Exception __exception)
        {
            captured = __state;
            return __exception;
        }
#endif

        private static void ProjectileLaunched(Projectile __instance, Vector2 __1, Vector2 __2)
        {
            if (!captured.Launched && captured.Weapon is { } active && __instance != null && ReferenceEquals(__instance.Launcher, active.Item))
            {
                captured.Launched = true;
                captured.Projectile = __instance;
                float lenSq = __2.LengthSquared();
                if (float.IsFinite(lenSq) && lenSq > 1e-6f) captured.Direction = __2 / MathF.Sqrt(lenSq);
            }
        }

        private static void EndShot(RangedWeapon __instance, bool __result)
        {
            if (!__result || !captured.Launched || !ReferenceEquals(captured.Weapon, __instance) || __instance?.Item is not { } item) return;
            Vector2 muzzle = item.WorldPosition + ConvertUnits.ToDisplayUnits(__instance.TransformedBarrelPos);
            Vector2 dir = captured.Direction;
            if (dir.LengthSquared() < 0.5f && item.body != null)
            {
                (float s, float c) = MathF.SinCos(item.body.Rotation);
                dir = new Vector2(c * item.body.Dir, s * item.body.Dir);
            }
            Emit(item, muzzle, (byte)ClassifyWeapon(item, captured.Projectile, false), PackDirection(dir));
        }

        private static void TurretLaunched(Turret __instance, Item __0)
        {
            if (__0 == null || !running || GameMain.NetworkMember?.IsClient == true || __instance?.Item is not { } item) return;
            (float s, float c) = MathF.SinCos(__instance.FiringRotation);
            Emit(item, __instance.GetFiringPosition(), (byte)WeaponAcousticClass.Autocannon, PackDirection(new Vector2(c, -s)));
        }

        private static void Emit(Item weapon, Vector2 position, byte kind, byte dirByte)
        {
            if (!running || weapon == null || !Finite(position)) return;
            uint seq = unchecked(++serial);
            if (seq == 0) seq = ++serial;
            var shot = new Shot { Position = position, Sequence = seq, Hull = weapon.CurrentHull?.ID ?? 0, Kind = kind, DirByte = dirByte };
#if SERVER
            if (count < shots.Length) shots[count++] = shot;
            else if (!overflowLogged) { overflowLogged = true; DebugConsole.Log("gunfire queue full, dropping shots"); }
#else
            ScheduleSingle(in shot, 0f);
#endif
        }

        public void RoundStart()
        {
            RoundEnd();
            running = true;
#if SERVER
            overflowLogged = false;
#else
            SoundStore.Warm(SoundPaths);
#endif
        }

        public void RoundEnd()
        {
            running = false;
            captured = default;
            ClassCache.Clear();
#if SERVER
            count = 0;
#else
            activeWeapon = default;
            queued = 0;
            reflections = default;
            voices = default;
            replay.Reset();
            connection = null;
            replayEpoch = 0;
#endif
        }

        public void Release() { RoundEnd(); attached = null; }

#if SERVER
        private static readonly Shot[] shots = new Shot[BatchSize * 8];
        private static readonly WireWriter writer = new(HeaderSize + BatchSize * EventSize);
        private static int count;
        private static bool overflowLogged;

        private static void Update() {
            int pending = count;
            if (pending == 0) return;
            count = 0;
            if (!running || GameMain.Server is not { GameStarted: true } server) return;
            uint epoch = WeatherService.Active ? WeatherService.Epoch : 0;
            float age = GameMain.GameSession?.RoundDuration ?? 0f;
            if (!float.IsFinite(age) || age < 0f) age = 0f;

            foreach (Client client in server.ConnectedClients) {
                if (client == null || !client.InGame || client.Connection == null || client.NeedsMidRoundSync) continue;
                Vector2? posOpt = client.Character?.WorldPosition ?? client.SpectatePos;
                bool hasPos = posOpt.HasValue && Finite(posOpt.Value);
                Vector2 pos = hasPos ? posOpt.Value : default;
                ushort ping = client.Ping;

                int i = 0;
                while (i < pending) {
                    byte written = 0;
                    for (; i < pending && written < BatchSize; i++) {
                        ref readonly Shot shot = ref shots[i];
                        if (hasPos) {
                            float dx = pos.X - shot.Position.X, dy = pos.Y - shot.Position.Y;
                            uint idx = shot.Kind < BroadcastRadiiSq.Length ? shot.Kind : (uint)WeaponAcousticClass.Rifle;
                            if (dx * dx + dy * dy > BroadcastRadiiSq[idx]) continue;
                        }
                        if (written == 0) {
                            writer.Clear();
                            writer.U32(epoch); writer.F32(age); writer.U16(ping); writer.U8(0);
                        }
                        writer.U32(shot.Sequence); writer.F32(shot.Position.X); writer.F32(shot.Position.Y);
                        writer.U16(shot.Hull); writer.U8(shot.Kind); writer.U8(shot.DirByte);
                        written++;
                    }
                    if (written == 0) continue;
                    writer.Buffer[HeaderSize - 1] = written;
                    VostokNet.SendBytes(Channel, client.Connection, writer.Span, DeliveryMethod.Unreliable, false);
                }
            }
        }
#else
        private const int QueueLimit = 96;
        private static readonly string[] SoundPaths = {
            "Content/Audio/Gunfire/pop_air.ogg", "Content/Audio/Gunfire/pop_low.ogg", "Content/Audio/Gunfire/reflection.ogg"
        };

        private enum LayerKind : byte { Direct, Crack, Reflection }

        private struct Arrival
        {
            internal Vector2 Position;
            internal double Due;
            internal float Gain, Brightness, CrackPitch, BoomPitch;
            internal LayerKind Layer;
            internal bool Muffled;
        }

        private struct ListenerCtx
        {
            internal Vector2 Pos, Air;
            internal Hull Room;
            internal float Speed, HearingScale;
            internal double Now;
            internal bool CabinMuffled, Valid;
        }

        private static readonly Arrival[] arrivals = new Arrival[QueueLimit];
        private static readonly Arrival[] dueScratch = new Arrival[QueueLimit];
        private static readonly Func<Fixture, Vector2, Vector2, float, float> traceClosest = TraceClosest;
        private static readonly Func<Fixture, Vector2, Vector2, float, float> traceAny = TraceAny;
        private static int queued;
        private static Gate reflections, voices;
        private static Replay replay;
        private static object connection;
        private static uint replayEpoch;
        private static Vector2 hitPoint, hitNormal;
        private static bool hitAny;
        private static int absT, absRh, absP;
        private static bool absInit;
        private static Vector2 absorption;

        private static ListenerCtx CaptureListener(SoundManager manager, float baseSpeed, float volume)
        {
            Vector2 pos = new(manager.ListenerPosition.X, manager.ListenerPosition.Y);
            if (!Finite(pos) || !float.IsFinite(baseSpeed) || baseSpeed <= 1f || !float.IsFinite(volume) || volume <= 0f) return default;
            float hearingScale = VehicleCabinAcoustics.Gain(in SoundOrigin.Open, out bool cabinMuffled) * volume;
            if (!float.IsFinite(hearingScale) || hearingScale <= 0f) return default;

            WeatherState w = WeatherService.Current;
            float temp = WeatherService.Active ? ClampFinite(w.Temperature, -70f, 50f, 20f) : 20f;
            float hum = WeatherService.Active ? ClampFinite(w.Humidity, 0.01f, 1f, 0.55f) : 0.55f;
            float pres = WeatherService.Active ? ClampFinite(w.Pressure * 0.1f, 55f, 110f, 101.325f) : 101.325f;
            float speed = baseSpeed * MathF.Sqrt((273.15f + temp) / 293.15f);
            if (!float.IsFinite(speed) || speed <= 1f) return default;

            Character ch = Cinematics.CinematicClient.BlocksInput ? null : Character.Controlled;
            return new ListenerCtx
            {
                Pos = pos,
                Air = AirAbsorption(temp, hum, pres),
                Room = Hull.FindHull(pos, ch?.CurrentHull),
                Speed = speed,
                HearingScale = hearingScale,
                Now = Timing.TotalTime,
                CabinMuffled = cabinMuffled,
                Valid = true
            };
        }

        private static void Receive(ReadOnlySpan<byte> payload)
        {
            if (!running || GameMain.Client is not { MidRoundSyncing: false } client || Screen.Selected is not GameScreen || payload.Length < HeaderSize) return;
            var reader = new WireReader(payload);
            uint epoch = reader.U32();
            float roundTime = reader.F32(), transit = Math.Min(2f, reader.U16() * .0005f);
            int n = reader.U8();
            if (reader.Failed || n == 0 || n > BatchSize || reader.Remaining != n * EventSize || !float.IsFinite(roundTime) || roundTime < 0f) return;
            if (WeatherService.Active) { if (!WeatherService.Synchronized || epoch != WeatherService.Epoch) return; }
            else if (epoch != 0) return;

            if (!ReferenceEquals(connection, client) || replayEpoch != epoch)
            {
                connection = client; replayEpoch = epoch; replay.Reset(); queued = 0;
            }
            if (GameMain.SoundManager is not { Disabled: false } manager) return;

            bool hasCtx = false;
            ListenerCtx ctx = default;
            for (int i = 0; i < n; i++)
            {
                var shot = new Shot
                {
                    Sequence = reader.U32(),
                    Position = new Vector2(reader.F32(), reader.F32()),
                    Hull = reader.U16(),
                    Kind = reader.U8(),
                    DirByte = reader.U8()
                };
                if (reader.Failed) break;
                if (shot.Sequence == 0 || shot.Kind >= Profiles.Length || !Finite(shot.Position) || !replay.Accept(shot.Sequence)) continue;
                if (!hasCtx)
                {
                    ctx = CaptureListener(manager, SpeedOfSound, 1f);
                    hasCtx = true;
                    if (!ctx.Valid) return;
                }
                ScheduleShot(in shot, in ctx, transit);
            }
        }

        private static bool VanillaAttenuation(Vector2 pos, WeaponAcousticClass cls, out float weight, out bool muffle)
        {
            weight = 1f; muffle = false;
            if (GameMain.SoundManager is not { Disabled: false } manager || !Finite(pos)) return false;
            if (WeatherService.Active && GameMain.Client != null && !WeatherService.Synchronized) return false;
            Vector2 listener = new(manager.ListenerPosition.X, manager.ListenerPosition.Y);
            if (!Finite(listener)) return false;
            float dist = Vector2.Distance(listener, pos);
            if (!float.IsFinite(dist)) return false;
            float far = NativeFarWeight(dist, (byte)cls);
            weight = 1f - far;
            muffle = far > .35f;
            return true;
        }

        private static bool BeforeVanillaSound(ItemComponent __instance, ItemSound __0, Vector2 __1, List<SoundChannel> ___playingOneshotSoundChannels,
            out (int First, SoundChannel Last, SoundChannel LastPlaying, float Weight, bool Muffle) __state)
        {
            __state = default;
            if (!running || __0 == null || __0.Type != ActionType.OnUse || __0.Loop || __0.OnlyPlayInSameSub ||
                (__instance is not RangedWeapon && __instance is not Turret) || __instance.Item == null) return true;
            if (!VanillaAttenuation(__1, ClassifyWeapon(__instance.Item, null, __instance is Turret), out float weight, out bool muffle)) return true;
            if (weight <= .001f) return false;
            if (weight < 1f && ___playingOneshotSoundChannels != null)
            {
                int c = ___playingOneshotSoundChannels.Count;
                SoundChannel last = c > 0 ? ___playingOneshotSoundChannels[c - 1] : null, lastPlaying = null;
                for (int i = c - 1; i >= 0; i--) if (___playingOneshotSoundChannels[i] is { IsPlaying: true } ch) { lastPlaying = ch; break; }
                __state = (c, last, lastPlaying, weight, muffle);
            }
            return true;
        }

        private static void AfterVanillaSound(List<SoundChannel> ___playingOneshotSoundChannels,
            (int First, SoundChannel Last, SoundChannel LastPlaying, float Weight, bool Muffle) __state)
        {
            if (!(__state.Weight > 0f) || ___playingOneshotSoundChannels is not { Count: > 0 } list) return;
            if (list.Count > __state.First && (__state.First == 0 || ReferenceEquals(list[__state.First - 1], __state.Last)))
            {
                for (int i = __state.First; i < list.Count; i++)
                {
                    if (list[i] is not { } ch) continue;
                    ch.Gain *= __state.Weight;
                    if (__state.Muffle) ch.Muffled = true;
                }
            }
            else
            {
                SoundChannel tail = list[list.Count - 1];
                if (tail != null && !ReferenceEquals(tail, __state.Last) && !ReferenceEquals(tail, __state.LastPlaying))
                {
                    tail.Gain *= __state.Weight;
                    if (__state.Muffle) tail.Muffled = true;
                }
            }
        }

        private static bool BeforeStatusEffectSound(StatusEffect __instance, Entity __0, Vector2 __2, out (SoundChannel Prev, float Weight, bool Muffle) __state)
        {
            __state = default;
            if (!running || !activeWeapon.Active || __instance == null || __instance.Type != ActionType.OnUse) return true;
            if (!VanillaAttenuation(__2 != Vector2.Zero ? __2 : activeWeapon.Pos, activeWeapon.Class, out float weight, out bool muffle)) return true;
            if (weight <= .001f) return false;
            if (weight < 1f) __state = (__instance.soundChannel, weight, muffle);
            return true;
        }

        private static void AfterStatusEffectSound(StatusEffect __instance, (SoundChannel Prev, float Weight, bool Muffle) __state)
        {
            if (!(__state.Weight > 0f) || __instance?.soundChannel is not { IsPlaying: true } ch || ReferenceEquals(ch, __state.Prev)) return;
            ch.Gain *= __state.Weight;
            if (__state.Muffle) ch.Muffled = true;
        }

        private static void ScheduleSingle(in Shot shot, float transit)
        {
            if (GameMain.SoundManager is not { Disabled: false } manager) return;
            ListenerCtx ctx = CaptureListener(manager, SpeedOfSound, 1f);
            if (ctx.Valid) ScheduleShot(in shot, in ctx, transit);
        }

        private static void ScheduleShot(in Shot shot, in ListenerCtx ctx, float transit)
        {
            ref readonly WeaponAcousticProfile profile = ref ProfileOf((WeaponAcousticClass)shot.Kind);
            if (ctx.HearingScale * profile.Energy <= .005f) return;
            float distSq = Vector2.DistanceSquared(ctx.Pos, shot.Position);
            if (!float.IsFinite(distSq) || distSq >= profile.Range * profile.Range) return;
            float distance = MathF.Sqrt(distSq);
            float far = FarWeight(distance, profile.NearStart, profile.FarStart);
            Hull guess = shot.Hull == 0 ? null : Entity.FindEntityByID(shot.Hull) as Hull;
            bool hasDir = UnpackDirection(shot.DirByte, out Vector2 dir);
            Schedule(shot.Position, Hull.FindHull(shot.Position, guess), in ctx, distance, in profile, far, hasDir, dir, shot.Sequence, transit, 100f);
        }

        internal static float VehicleShot(Vector2 position, float reach, float near, float far, bool cabin, float pitch, uint seed)
        {
            if (cabin || !running || GameMain.SoundManager is not { Disabled: false } manager) return 1f;
            if (!Finite(position) || !float.IsFinite(reach) || reach <= 0f || !float.IsFinite(near) || !float.IsFinite(far) || !float.IsFinite(pitch) || pitch <= 0f) return 1f;
            Vector2 listener = new(manager.ListenerPosition.X, manager.ListenerPosition.Y);
            if (!Finite(listener)) return 1f;
            float distSq = Vector2.DistanceSquared(position, listener);
            if (!float.IsFinite(distSq) || distSq >= reach * reach) return 0f;
            float distance = MathF.Sqrt(distSq), weight = FarWeight(distance, near, far);
            float unitsPerMetre = 100f * VehicleWorldScale.Range;
            if (!float.IsFinite(unitsPerMetre) || unitsPerMetre <= 1f) return 1f - weight;
            ListenerCtx ctx = CaptureListener(manager, VehicleAcoustics.SoundSpeed, VehicleClientSettings.WeaponVolume);
            if (ctx.Valid)
            {
                var profile = new WeaponAcousticProfile(reach, near, far, pitch * 1.05f, pitch * 0.92f, pitch * 0.95f, 1.15f, 2.4f);
                Schedule(position, Hull.FindHull(position), in ctx, distance, in profile, weight, false, default, seed, 0f, unitsPerMetre);
            }
            return 1f - weight;
        }

        private static void Schedule(Vector2 source, Hull sourceRoom, in ListenerCtx ctx, float distance, in WeaponAcousticProfile profile,
            float far, bool hasDir, Vector2 dir, uint seed, float transit, float unitsPerMetre)
        {
            bool sameRoom = ctx.Room != null && ReferenceEquals(sourceRoom, ctx.Room);
            bool outside = ctx.Room == null && sourceRoom == null;
            bool crossBoundary = !sameRoom && !outside;
            float effectiveFar = crossBoundary ? MathF.Max(far, FarWeight(distance, 260f, 1100f) * .65f) : far;
            if (!sameRoom && effectiveFar <= .001f && (!outside || distance > 2400f)) return;

            float hearing = ctx.HearingScale * profile.Energy;
            if (hearing <= .005f) return;

            float invUpm = 1f / unitsPerMetre;
            float variation = .95f + .10f * WeatherNoise.Unit(seed ^ 0x9e3779b9u);
            float distFrac = Math.Clamp(distance / MathF.Max(1f, profile.Range), 0f, 1f);
            float distPitchDrop = 1f - .10f * distFrac;
            float path = distance, low = 1f, high = 1f;
            bool occluded = ctx.CabinMuffled;
            Vector2 origin = source;

            if ((effectiveFar > .001f || crossBoundary) && distance > 60f)
            {
                if (sameRoom || outside)
                {
                    Submarine frame = ctx.Room?.Submarine;
                    Vector2 offset = frame?.Position ?? Vector2.Zero;
                    if (Ray(source - offset, ctx.Pos - offset, out Vector2 barrier, out Vector2 normal))
                    {
                        barrier += offset; occluded = true; low = .28f; high = .065f;
                        Vector2 tangent = new(-normal.Y, normal.X);
                        float radius = Math.Clamp(distance * .13f, 40f, 440f);
                        bool diffracted = false;
                        for (int side = -1; side <= 1; side += 2)
                        {
                            Vector2 around = barrier + tangent * (radius * side) + normal * 12f;
                            float length = Vector2.Distance(source, around) + Vector2.Distance(around, ctx.Pos);
                            if (length >= profile.Range || (diffracted && length >= path) || !Clear(source, around, frame) || !Clear(around, ctx.Pos, frame)) continue;
                            diffracted = true; path = length; origin = around;
                            float bend = 1f / (1f + MathF.Max(0f, length - distance) / 130f);
                            low = .30f + bend * .50f; high = .08f + bend * .36f;
                        }
                    }
                    else if (outside && !SnowClear(source, ctx.Pos))
                    {
                        occluded = true; low = .38f; high = .12f;
                    }
                }
                else if (TryPortalPath(source, sourceRoom, ctx.Pos, ctx.Room, profile.Range, out float length, out Vector2 exit, out float aperture))
                {
                    path = MathF.Max(distance, length); origin = exit;
                    low = .30f + .58f * MathF.Sqrt(aperture);
                    high = .06f + .68f * aperture;
                    if (aperture < .65f) occluded = true;
                }
                else
                {
                    occluded = true; low = .22f; high = .030f;
                }
            }

            float material = ctx.CabinMuffled ? .32f : 1f;
            float pathM = path * invUpm;
            float directSpread = Spreading(path, profile.Range);
            float pressure = hearing * directSpread * MathF.Exp(-ctx.Air.X * pathM);
            float brightness = high * material * MathF.Exp((ctx.Air.X - ctx.Air.Y) * pathM);
            float relBright = Math.Clamp(brightness / MathF.Max(.05f, low), 0f, 1f);
            bool muffleDirect = occluded || relBright < .42f || distFrac > .48f;
            double directArrival = ctx.Now + Math.Max(0.0, path / ctx.Speed - transit);

            if (effectiveFar > .001f)
            {
                Add(new Arrival
                {
                    Position = origin,
                    Due = directArrival,
                    Gain = Math.Clamp(effectiveFar * pressure * low, 0f, 1f),
                    Brightness = relBright,
                    CrackPitch = profile.CrackPitch * variation * distPitchDrop,
                    BoomPitch = profile.BoomPitch * variation * distPitchDrop,
                    Layer = LayerKind.Direct,
                    Muffled = muffleDirect
                });
            }

            if (hasDir && profile.Supersonic && !ctx.CabinMuffled && outside && distance > 420f &&
                ComputeSupersonicCrack(source, dir, ctx.Pos, ctx.Speed, profile.Mach, out Vector2 cpa, out float crackSec, out float miss))
            {
                double crackDue = ctx.Now + Math.Max(0.0, crackSec - transit);
                float crackGain = Math.Clamp(hearing * (1f - miss / 3200f) * .58f * MathF.Exp(-ctx.Air.Y * (miss * invUpm / 1.4f)), 0f, .85f);
                if (crackGain > .025f && crackDue < directArrival + .02 && Clear(cpa, ctx.Pos, null))
                {
                    Add(new Arrival
                    {
                        Position = cpa,
                        Due = crackDue,
                        Gain = crackGain,
                        Brightness = 1f,
                        CrackPitch = Math.Clamp(profile.CrackPitch * 1.18f * variation, .55f, 1.85f),
                        BoomPitch = profile.BoomPitch,
                        Layer = LayerKind.Crack,
                        Muffled = false
                    });
                }
            }

            float rawSpread = path == distance ? directSpread : Spreading(distance, profile.Range);
            if ((!sameRoom && !outside) || hearing * rawSpread < .030f || !reflections.Take(ctx.Now, 14, 6)) return;

            float minRef = path + ctx.Speed * (sameRoom ? .005f : .014f);
            float maxRef = MathF.Min(profile.Range, path + .75f * ctx.Speed + 1e-3f);
            if (minRef < maxRef && Reflection(source, ctx.Pos, sameRoom ? ctx.Room : null, minRef, maxRef, out Vector2 reflected, out float refDist))
            {
                float refGain = hearing * Spreading(refDist, profile.Range) * MathF.Exp(-ctx.Air.X * (refDist * invUpm)) * (sameRoom ? .24f : .18f);
                Add(new Arrival
                {
                    Position = reflected,
                    Due = directArrival + (refDist - path) / ctx.Speed,
                    Gain = Math.Clamp(refGain, 0f, .75f),
                    Brightness = relBright * .65f,
                    CrackPitch = profile.TailPitch * variation,
                    BoomPitch = profile.TailPitch * variation * distPitchDrop,
                    Layer = LayerKind.Reflection,
                    Muffled = !sameRoom || muffleDirect
                });
            }

            if (outside && effectiveFar > .25f && profile.Energy >= .75f && distance < profile.Range * .82f)
            {
                float valleyDelay = .18f + .38f * WeatherNoise.Unit(seed ^ 0x517cc1b7u) + .22f * distFrac;
                float valleyDist = path + valleyDelay * ctx.Speed;
                float tailGain = hearing * Spreading(valleyDist, profile.Range) * MathF.Exp(-ctx.Air.X * (valleyDist * invUpm)) * .14f * effectiveFar;
                if (tailGain > .014f)
                {
                    Vector2 lat = new(-(ctx.Pos.Y - source.Y), ctx.Pos.X - source.X);
                    float latSq = lat.LengthSquared();
                    if (latSq > 1f) lat *= ((seed & 1u) == 0 ? 450f : -450f) / MathF.Sqrt(latSq);
                    Add(new Arrival
                    {
                        Position = origin + lat,
                        Due = directArrival + valleyDelay,
                        Gain = Math.Clamp(tailGain, 0f, .45f),
                        Brightness = .15f,
                        CrackPitch = profile.TailPitch * .86f * variation,
                        BoomPitch = profile.TailPitch * .82f * variation,
                        Layer = LayerKind.Reflection,
                        Muffled = true
                    });
                }
            }
        }

        private static float Spreading(float distance, float range) =>
            MathF.Min(1f, 1050f / MathF.Max(1050f, distance)) * (1f - FarWeight(distance, range * .78f, range));

        private static Vector2 AirAbsorption(float celsius, float humidity, float pressure)
        {
            int t = (int)MathF.Round(ClampFinite(celsius, -70f, 50f, 20f));
            int rh = (int)Math.Clamp(MathF.Round(ClampFinite(humidity, .01f, 1f, .55f) * 100f), 1f, 100f);
            int p = (int)Math.Clamp(MathF.Round(ClampFinite(pressure, 55f, 110f, 101.325f)), 55f, 110f);
            if (absInit && t == absT && rh == absRh && p == absP) return absorption;
            absT = t; absRh = rh; absP = p; absInit = true;

            double temp = t + 273.15, ratio = temp / 293.15, sqrtR = Math.Sqrt(ratio), dens = p / 101.325;
            double water = rh / dens * Math.Pow(10.0, 4.6151 - 6.8346 * Math.Pow(273.16 / temp, 1.261));
            double oxy = dens * (24.0 + 40400.0 * water * (.02 + water) / (.391 + water));
            double nit = dens / sqrtR * (9.0 + 280.0 * water * Math.Exp(-4.17 * (1.0 / Math.Cbrt(ratio) - 1.0)));
            double mol = 1.84e-11 * sqrtR / dens, relax = 1.0 / (ratio * ratio * sqrtR);
            double oxyE = relax * .01275 * Math.Exp(-2239.1 / temp) * oxy;
            double nitE = relax * .1068 * Math.Exp(-3352.0 / temp) * nit;
            float Absorb(double f) { double sq = f * f; return (float)(sq * (mol + oxyE / (oxy * oxy + sq) + nitE / (nit * nit + sq))); }
            return absorption = new Vector2(Absorb(160.0), Absorb(3150.0));
        }

        private static bool TryPortalPath(Vector2 source, Hull sourceRoom, Vector2 listener, Hull room, float range,
            out float length, out Vector2 point, out float aperture)
        {
            length = float.PositiveInfinity; point = source; aperture = 0f;
            if (sourceRoom != null && room != null && ReferenceEquals(sourceRoom.Submarine, room.Submarine))
            {
                Vector2 offset = sourceRoom.Submarine?.Position ?? Vector2.Zero;
                length = sourceRoom.GetApproximateDistance(source - offset, listener - offset, room, range, 0f, .05f);
                if (!float.IsFinite(length) || length >= range || room.ConnectedGaps == null) return false;
                float best = float.PositiveInfinity;
                for (int i = 0; i < room.ConnectedGaps.Count; i++)
                {
                    Gap gap = room.ConnectedGaps[i];
                    if (gap == null || gap.Removed || !gap.IsRoomToRoom || gap.Open < .05f) continue;
                    Vector2 p = gap.WorldPosition;
                    float cost = (Vector2.Distance(p, listener) + Vector2.Distance(p, source)) / (.45f + .55f * MathF.Sqrt(gap.Open));
                    if (cost >= best) continue;
                    best = cost; point = p; aperture = gap.Open;
                }
                return aperture > 0f;
            }

            float fromOpen = 1f, intoOpen = 1f;
            Vector2 exit = source, entry = listener;
            if (sourceRoom != null && !ExteriorGap(sourceRoom, source, listener, out exit, out fromOpen)) return false;
            if (room != null && !ExteriorGap(room, listener, exit, out entry, out intoOpen)) return false;
            float innerDist = Vector2.Distance(source, exit) + Vector2.Distance(entry, listener);
            if (innerDist >= range) return false;
            Vector2 travel = entry - exit;
            float outsideDist = travel.Length();
            length = innerDist + outsideDist;
            if (!float.IsFinite(length) || length >= range) return false;
            if (outsideDist > 12f)
            {
                Vector2 inset = travel * (6f / outsideDist);
                if (!Clear(exit + inset, entry - inset, null)) return false;
            }
            aperture = fromOpen * intoOpen;
            point = room == null ? exit : entry;
            return true;
        }

        private static bool ExteriorGap(Hull hull, Vector2 inside, Vector2 outside, out Vector2 point, out float aperture)
        {
            point = default; aperture = 0f;
            if (hull.ConnectedGaps == null) return false;
            float best = float.PositiveInfinity;
            for (int i = 0; i < hull.ConnectedGaps.Count; i++)
            {
                Gap gap = hull.ConnectedGaps[i];
                if (gap == null || gap.Removed || gap.IsRoomToRoom || gap.Open < .05f) continue;
                Vector2 middle = gap.WorldPosition;
                float cost = (Vector2.Distance(middle, inside) + Vector2.Distance(middle, outside)) / (.4f + .6f * MathF.Sqrt(gap.Open));
                if (cost >= best || !Clear(inside, Vector2.Lerp(middle, inside, .025f), hull.Submarine)) continue;
                best = cost; point = middle; aperture = gap.Open;
            }
            return aperture > 0f;
        }

        private static bool SnowClear(Vector2 from, Vector2 to) =>
            !WeatherService.Active || WeatherService.Grid is not { } grid || grid.Geometry.SnowSegmentClear(WeatherMap.Local(from), WeatherMap.Local(to));

        private static bool Clear(Vector2 from, Vector2 to, Submarine frame)
        {
            if (frame == null && !SnowClear(from, to)) return false;
            Vector2 offset = frame?.Position ?? Vector2.Zero;
            return !RayAny(from - offset, to - offset);
        }

        private static bool Ray(Vector2 from, Vector2 to, out Vector2 point, out Vector2 normal)
        {
            hitNormal = default;
            if (GameMain.World != null && Finite(from) && Finite(to) && Vector2.DistanceSquared(from, to) > 1f)
                GameMain.World.RayCast(traceClosest, ConvertUnits.ToSimUnits(from), ConvertUnits.ToSimUnits(to), Physics.CollisionWall | Physics.CollisionLevel);
            normal = hitNormal;
            point = normal == Vector2.Zero ? default : ConvertUnits.ToDisplayUnits(hitPoint);
            return normal != Vector2.Zero;
        }

        private static bool RayAny(Vector2 from, Vector2 to)
        {
            if (GameMain.World == null || !Finite(from) || !Finite(to) || Vector2.DistanceSquared(from, to) <= 1f) return false;
            hitAny = false;
            GameMain.World.RayCast(traceAny, ConvertUnits.ToSimUnits(from), ConvertUnits.ToSimUnits(to), Physics.CollisionWall | Physics.CollisionLevel);
            return hitAny;
        }

        private static bool Opaque(Fixture f) =>
            f?.Body is { } b && !f.IsSensor && b.BodyType != BodyType.Dynamic &&
            !Vostok.Weather.Snow.SnowContacts.OwnsSupportBody(b) && b.UserData is not Structure { IsPlatform: true };

        private static float TraceClosest(Fixture f, Vector2 point, Vector2 normal, float fraction)
        {
            if (!Opaque(f)) return -1f;
            hitPoint = point; hitNormal = normal;
            return fraction;
        }

        private static float TraceAny(Fixture f, Vector2 point, Vector2 normal, float fraction)
        {
            if (!Opaque(f)) return -1f;
            hitAny = true;
            return 0f;
        }

        private static bool Reflection(Vector2 source, Vector2 listener, Hull room, float minPath, float maxPath, out Vector2 point, out float length)
        {
            point = default; length = maxPath;
            bool found = false;
            if (room != null)
            {
                Rectangle b = room.WorldRect;
                found |= Reflect(source, listener, new Vector2(b.Left, b.Y), Vector2.UnitX, minPath, room, ref point, ref length);
                found |= Reflect(source, listener, new Vector2(b.Right, b.Y), -Vector2.UnitX, minPath, room, ref point, ref length);
                found |= Reflect(source, listener, new Vector2(b.Left, b.Y), -Vector2.UnitY, minPath, room, ref point, ref length);
                found |= Reflect(source, listener, new Vector2(b.Left, b.Y - b.Height), Vector2.UnitY, minPath, room, ref point, ref length);
            }
            else if (Ray(source, source - new Vector2(0f, 3200f), out Vector2 ground, out Vector2 normal) && normal.Y > .3f)
            {
                found = Reflect(source, listener, ground, normal, minPath, null, ref point, ref length);
            }
            return found;
        }

        private static bool Reflect(Vector2 source, Vector2 listener, Vector2 plane, Vector2 normal, float minPath, Hull room,
            ref Vector2 point, ref float best)
        {
            float a = Vector2.Dot(source - plane, normal), b = Vector2.Dot(listener - plane, normal);
            if (a < 2f || b < 2f) return false;
            Vector2 image = source - normal * (2f * a);
            float length = Vector2.Distance(image, listener);
            if (length < minPath || length >= best) return false;
            Vector2 hit = Vector2.Lerp(image, listener, a / (a + b));
            if (room != null)
            {
                Rectangle bounds = room.WorldRect;
                if (hit.X < bounds.Left - 1f || hit.X > bounds.Right + 1f || hit.Y > bounds.Y + 1f || hit.Y < bounds.Y - bounds.Height - 1f) return false;
                Vector2 offset = room.Submarine?.Position ?? Vector2.Zero;
                if (!Ray(hit + normal * 15f - offset, hit - normal * 18f - offset, out _, out Vector2 matN) || Vector2.Dot(normal, matN) < .55f) return false;
            }
            Vector2 check = hit + normal * 6f;
            if (!Clear(source, check, room?.Submarine) || !Clear(check, listener, room?.Submarine)) return false;
            point = hit; best = length;
            return true;
        }

        private static float Priority(in Arrival a) => a.Layer switch
        {
            LayerKind.Crack => a.Gain * 1.35f,
            LayerKind.Direct => a.Gain * 1.15f,
            _ => a.Gain
        };

        private static void Add(in Arrival arrival)
        {
            if (!float.IsFinite(arrival.Gain) || arrival.Gain < .008f || !double.IsFinite(arrival.Due) || !Finite(arrival.Position)) return;
            if (queued < QueueLimit) { arrivals[queued++] = arrival; return; }
            int weakest = 0;
            float weakestP = Priority(in arrivals[0]);
            for (int i = 1; i < queued; i++)
            {
                float p = Priority(in arrivals[i]);
                if (p < weakestP) { weakestP = p; weakest = i; }
            }
            if (Priority(in arrival) > weakestP) arrivals[weakest] = arrival;
        }

        private static void Update()
        {
            if (queued == 0) return;
            if (!running || Screen.Selected is not GameScreen || (connection != null && !ReferenceEquals(connection, GameMain.Client))) { queued = 0; return; }
            double now = Timing.TotalTime;
            int due = 0;
            for (int i = queued - 1; i >= 0; i--)
            {
                ref Arrival slot = ref arrivals[i];
                if (slot.Due > now) continue;
                Arrival ready = slot;
                slot = arrivals[--queued];
                if (now - ready.Due <= .25) dueScratch[due++] = ready;
            }
            for (int i = 1; i < due; i++)
            {
                Arrival item = dueScratch[i];
                float p = Priority(in item);
                int j = i - 1;
                while (j >= 0 && Priority(in dueScratch[j]) < p) { dueScratch[j + 1] = dueScratch[j]; j--; }
                dueScratch[j + 1] = item;
            }
            for (int i = 0; i < due; i++) if (!Dispatch(in dueScratch[i], now)) break;
        }

        private static bool Dispatch(in Arrival a, double now)
        {
            if (a.Layer == LayerKind.Crack)
            {
                if (a.Gain < .007f || PickSound(0) is not { } s) return true;
                if (!voices.Take(now, 48, 14)) return false;
                PlaySound(s, a.Position, a.Gain, a.CrackPitch, false);
                return true;
            }
            if (a.Layer == LayerKind.Reflection)
            {
                if (a.Gain < .007f || PickSound(2) is not { } s) return true;
                if (!voices.Take(now, 48, 14)) return false;
                PlaySound(s, a.Position, a.Gain, a.BoomPitch, a.Muffled);
                return true;
            }
            float highGain = a.Gain * a.Brightness, lowGain = a.Gain * (1f - a.Brightness * .68f);
            Sound high = highGain >= .009f ? PickSound(0) : null;
            Sound low = lowGain >= .007f ? PickSound(1) : null;
            if (high == null && low == null) return true;
            if (!voices.Take(now, 48, 14)) return false;
            if (high != null) PlaySound(high, a.Position, highGain, a.CrackPitch, a.Muffled && a.Brightness < .30f);
            if (low != null) PlaySound(low, a.Position, lowGain, a.BoomPitch, a.Muffled);
            return true;
        }

        private static Sound PickSound(int bank) =>
            SoundStore.File(SoundPaths[bank]) is { Loading: false } s && s.Owner.CountPlayingInstances(s) < s.MaxSimultaneousInstances ? s : null;

        private static void PlaySound(Sound sound, Vector2 pos, float gain, float pitch, bool muffle)
        {
            float p = float.IsFinite(pitch) ? Math.Clamp(pitch, SoundChannel.MinFrequencyMultiplier, SoundChannel.MaxFrequencyMultiplier) : 1f;
            var ch = new SoundChannel(sound, Math.Clamp(gain, 0f, 1f), new Vector3(pos, 0f), p, 119999f, 120000f, SoundManager.SoundCategoryDefault);
            if (muffle) ch.Muffled = true;
        }
#endif
    }
}