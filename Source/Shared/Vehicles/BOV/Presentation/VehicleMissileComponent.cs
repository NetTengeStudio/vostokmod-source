using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
#endif

namespace Vostok.Vehicles;

public sealed class VostokVehicleMissileComponent : ItemComponent
#if CLIENT
    , IDrawableComponent
#endif
{
    public VostokVehicleMissileComponent(Item item, ContentXElement element) : base(item, element)
    {
        name = "VehicleMissileComponent";
        VehicleProjectileCatalog.Initialize(VehicleModelCatalog.PackageRoot(element.ContentPackage.Dir));
    }

#if CLIENT
    private const float BeaconShare = .35f, PlumeDiameters = 9f;

    private float Reach => VehicleProjectileCatalog.TryGetMissileLook(item.Prefab.Identifier.Value, out VehicleMissileLook look)
        ? look.LengthMetres * VehiclePicture.PixelsPerMetre : 0f;

    public Vector2 DrawSize => new(Reach * 1.2f);

    public void Draw(SpriteBatch spriteBatch, bool editing, float itemDepth = -1, Color? overrideColor = null)
    {
        if (item.Removed || item.HiddenInGame || item.body == null ||
            !VehicleProjectileCatalog.TryGetMissileLook(item.Prefab.Identifier.Value, out VehicleMissileLook look)) return;
        Texture2D texture = VehicleMissileBody.Get(spriteBatch.GraphicsDevice);
        float length = look.LengthMetres * VehiclePicture.PixelsPerMetre, diameter = look.DiameterMetres * VehiclePicture.PixelsPerMetre;
        Vector2 position = new(item.body.DrawPosition.X, -item.body.DrawPosition.Y);
        float rotation = -item.body.DrawRotation, depth = itemDepth < 0 ? item.GetDrawDepth() : itemDepth;
        Color colour = overrideColor is { } tint ? new Color(look.Colour.ToVector3() * tint.ToVector3()) : look.Colour;
        spriteBatch.Draw(texture, position, null, colour, rotation, new Vector2(VehicleMissileBody.Width * .5f, VehicleMissileBody.Height * .5f),
            new Vector2(length / VehicleMissileBody.Width, diameter / VehicleMissileBody.BodyRows), SpriteEffects.None, depth);
        Vector2 tail = position - new Vector2(MathF.Cos(rotation), MathF.Sin(rotation)) * length * .5f;
        float glow = VehicleMotorPlume.Glow(item);
        if (glow > 0f)
        {
            Vector2 forward = new(MathF.Cos(item.body.DrawRotation), MathF.Sin(item.body.DrawRotation));
            float flicker = .85f + .15f * MathF.Sin((float)(Timing.TotalTime * 97.0) + item.ID * 1.7f);
            VehicleTacticalVisuals.MotorFlame(new Vector2(tail.X, -tail.Y), forward, diameter * PlumeDiameters * glow * flicker, glow * flicker);
        }
        if (!VehicleProjectileCatalog.TryGetMissile(item.Prefab.Identifier.Value, out VehicleMissileSpec missile) || !missile.Guided) return;
        float beacon = diameter * BeaconShare;
        spriteBatch.Draw(texture, tail, new Rectangle(0, 0, 1, 1), new Color(255, 236, 196), 0f, new Vector2(.5f), beacon, SpriteEffects.None,
            MathF.Max(0f, depth - .0001f));
    }

#endif
}
