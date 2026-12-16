using Barotrauma;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleExplosion
{
    internal static void ApplyInfrastructure(Explosion explosion, Vector2 position, Entity source, Character attacker = null)
    {
        if (GameMain.NetworkMember?.IsClient == true) return;
        using var excluded = new ExclusionLease<Character>(explosion.IgnoredCharacters);
        foreach (Character character in Character.CharacterList) excluded.Add(character);
        Apply(explosion, position, source, attacker);
    }

    internal static void Apply(Explosion explosion, Vector2 position, Entity source, Character attacker = null)
    {
        if (GameMain.NetworkMember?.IsClient == true) return;
        explosion.DisableParticles();
        explosion.Explode(position, source, attacker);
    }
}
