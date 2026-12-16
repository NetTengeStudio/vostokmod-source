using System;
using System.IO;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;

namespace Vostok.Weather;

/// <summary>
/// Map base walls (CC concrete wall) are structural filler that must read as snow.
/// The vanilla Structure.Draw keeps all tiling, rotation, depth and damage logic;
/// only the texture of the prefab sprite is swapped for the duration of the call.
/// </summary>
internal static class MapWallSnow
{
    private static readonly Identifier WallId = "CC_CW_H4".ToIdentifier();
    private const string Asset = "Content/Weather/Snow/crystal-albedo.png";

    private static AccessTools.FieldRef<Sprite, Texture2D> textureRef;
    private static Texture2D snow;
    private static bool loadFailed;
    private static Texture2D savedTexture;
    private static Rectangle savedRect;

    internal static void Attach(Harmony harmony)
    {
        textureRef = AccessTools.FieldRefAccess<Sprite, Texture2D>("<texture>k__BackingField");
        harmony.Patch(AccessTools.Method(typeof(Structure), "Draw", new[] { typeof(SpriteBatch), typeof(bool), typeof(bool), typeof(Effect) }),
            prefix: ModuleHost.Bind(typeof(MapWallSnow), nameof(Prefix)),
            postfix: ModuleHost.Bind(typeof(MapWallSnow), nameof(Postfix)));
    }

    private static bool Matches(Structure wall, bool editing) =>
        !editing && wall.Prefab != null && wall.Prefab.Identifier == WallId &&
        wall.SpriteColor == Color.White && wall.Submarine != null && wall.Submarine.Info.Type != SubmarineType.Player;

    public static void Prefix(Structure __instance, SpriteBatch spriteBatch, bool editing, ref bool __state)
    {
        __state = false;
        if (!Matches(__instance, editing)) return;
        if (snow == null)
        {
            if (loadFailed) return;
            try
            {
                using FileStream file = File.OpenRead(ModAssets.Resolve(Asset));
                snow = Texture2D.FromStream(spriteBatch.GraphicsDevice, file);
            }
            catch (Exception e)
            {
                loadFailed = true;
                ModLog.Message("MapWallSnow: " + e.Message);
                return;
            }
        }
        Sprite sprite = __instance.Prefab.Sprite;
        if (sprite == null || !sprite.Loaded) return;
        savedTexture = textureRef(sprite);
        savedRect = sprite.SourceRect;
        textureRef(sprite) = snow;
        sprite.SourceRect = new Rectangle(0, 0, snow.Width, snow.Height);
        __state = true;
    }

    public static void Postfix(Structure __instance, bool __state)
    {
        if (!__state) return;
        Sprite sprite = __instance.Prefab.Sprite;
        textureRef(sprite) = savedTexture;
        sprite.SourceRect = savedRect;
    }
}
