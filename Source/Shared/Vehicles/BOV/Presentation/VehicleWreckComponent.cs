using System;
using System.Collections.Generic;
using System.Globalization;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
#endif

namespace Vostok.Vehicles;

public abstract class VehicleWreckComponent : ItemComponent
#if CLIENT
    , IDrawableComponent
#endif
{
    private const string IdentityTag = "bovdebrisepoch_", PoseTag = "bovdebrispose_";
    internal const float PitchLimit = 1.6f;
    private float age;
    internal SnapshotClock SnapshotClock;
    internal static readonly List<VehicleWreckComponent> All = new();
    internal Item Owner => item;

    [Serialize("", IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public string DebrisIdentity { get; set; } = "";

    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float WreckAgeSeconds { get => age; set { if (float.IsFinite(value)) age = Math.Clamp(value, 0, 65535); } }

    internal abstract float PoseYaw { get; set; }
    internal abstract float PosePitch { get; set; }

    protected VehicleWreckComponent(Item item, ContentXElement element) : base(item, element)
    {
        string root = VehicleModelCatalog.PackageRoot(element.ContentPackage.Dir);
        VehicleProjectileCatalog.Initialize(root);
        IsActive = true;
#if CLIENT
        TrackedVisualAssets.Initialize(item, root);
#endif
    }

    internal ulong Identity
    {
        get
        {
            if (ulong.TryParse(DebrisIdentity, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong id) && id != 0) return id;
            foreach (Identifier tag in item.GetTags())
            {
                string value = tag.Value;
                if (!value.StartsWith(IdentityTag, StringComparison.Ordinal)) continue;
                if (ulong.TryParse(value.AsSpan(IdentityTag.Length), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id) && id != 0)
                { DebrisIdentity = value[IdentityTag.Length..]; return id; }
            }
            return 0;
        }
    }

    internal void EnsureIdentity()
    {
        if (GameMain.NetworkMember?.IsClient == true) return;
        if (Identity == 0)
            DebrisIdentity = (BitConverter.ToUInt64(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)) | 1UL).ToString("x16", CultureInfo.InvariantCulture);
        item.AddTag(IdentityTag + DebrisIdentity);
    }

    internal void PublishPose(float yaw, float pitch)
    {
        PoseYaw = yaw; PosePitch = pitch;
        if (GameMain.NetworkMember?.IsClient == true) return;
        item.AddTag(FormattableString.Invariant($"{PoseTag}{VehicleTacticalChannel.Angle(PoseYaw):x4}_{BitConverter.SingleToUInt32Bits(PosePitch):x8}"));
    }

    private void ReadPose()
    {
        foreach (Identifier tag in item.GetTags())
        {
            string value = tag.Value;
            if (!value.StartsWith(PoseTag, StringComparison.Ordinal) || value.Length != PoseTag.Length + 13 || value[PoseTag.Length + 4] != '_') continue;
            if (!ushort.TryParse(value.AsSpan(PoseTag.Length, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort yaw) ||
                !uint.TryParse(value.AsSpan(PoseTag.Length + 5, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint bits)) continue;
            float pitch = BitConverter.UInt32BitsToSingle(bits);
            if (!float.IsFinite(pitch) || MathF.Abs(pitch) > PitchLimit) continue;
            PoseYaw = VehicleTacticalChannel.Angle(yaw); PosePitch = pitch;
        }
    }

    protected static bool CanAdvance(float deltaTime) =>
        float.IsFinite(deltaTime) && deltaTime > 0f && Screen.Selected is GameScreen && GameMain.GameSession?.GameMode?.Paused != true;

    public override void Update(float deltaTime, Camera cam)
    {
        if (!CanAdvance(deltaTime)) return;
        WreckAgeSeconds = MathF.Min(65535, WreckAgeSeconds + MathF.Min(deltaTime, .1f));
        ConfigureCollision();
    }

    public override void OnItemLoaded()
    {
        base.OnItemLoaded();
        if (!All.Contains(this)) All.Add(this);
        if (GameMain.NetworkMember?.IsClient == true) ReadPose();
        EnsureIdentity();
        ConfigureCollision();
    }

    protected override void RemoveComponentSpecific()
    {
        All.Remove(this);
        base.RemoveComponentSpecific();
    }

    internal abstract void ConfigureCollision();

#if CLIENT
    public Vector2 DrawSize => Vector2.One * (VehicleMeshRenderer.DrawRadius(item) * item.Scale * 2);
    public void Draw(SpriteBatch spriteBatch, bool editing, float itemDepth = -1, Color? overrideColor = null)
    {
        if (item.Removed || item.body == null) return;
        if (!VehicleMeshRenderer.Draw(spriteBatch, item, itemDepth, overrideColor ?? Color.White)) DrawFallback(spriteBatch, itemDepth, overrideColor);
    }
    protected virtual void DrawFallback(SpriteBatch spriteBatch, float itemDepth, Color? overrideColor) { }
#endif
}
