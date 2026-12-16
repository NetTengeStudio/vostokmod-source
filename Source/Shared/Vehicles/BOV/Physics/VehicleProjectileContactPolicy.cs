using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using HarmonyLib;

namespace Vostok.Vehicles.Physics;

internal static class VehicleProjectileContactPolicy
{
    internal static void Install(Harmony harmony)
    {
        MethodInfo filter = AccessTools.Method(typeof(Projectile), "OnProjectileCollision") ??
            throw new MissingMethodException(typeof(Projectile).FullName, "OnProjectileCollision");
        MethodInfo impact = AccessTools.Method(typeof(Projectile), "HandleProjectileCollision") ??
            throw new MissingMethodException(typeof(Projectile).FullName, "HandleProjectileCollision");
        HarmonyMethod massPolicy = new(typeof(VehicleProjectileContactPolicy), nameof(ResolveAttachedMass));
        harmony.Patch(filter, transpiler: massPolicy);
        harmony.Patch(impact, transpiler: massPolicy);
    }

    private static IEnumerable<CodeInstruction> ResolveAttachedMass(IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> code = new(instructions);
        MethodInfo getter = AccessTools.PropertyGetter(typeof(Body), nameof(Body.Mass)) ??
            throw new InvalidOperationException("BOV: Body.Mass getter not found");
        MethodInfo threshold = AccessTools.Method(typeof(Projectile), "GetLightTargetMassThreshold") ??
            throw new InvalidOperationException("BOV: Projectile.GetLightTargetMassThreshold not found");
        MethodInfo replacement = AccessTools.Method(typeof(VehicleProjectileContactPolicy), nameof(TargetMass));
        int count = 0;
        for (int i = 0; i < code.Count; i++)
        {
            if (!code[i].Calls(getter)) continue;
            bool beforeThreshold = false;
            for (int j = i + 1; j < code.Count && j <= i + 6; j++)
            {
                if (!code[j].Calls(threshold)) continue;
                beforeThreshold = true;
                break;
            }
            if (!beforeThreshold)
                throw new InvalidOperationException("BOV: Body.Mass callsite in Projectile is outside GetLightTargetMassThreshold comparison");
            code[i].opcode = OpCodes.Call;
            code[i].operand = replacement;
            count++;
        }
        if (count != 1) throw new InvalidOperationException($"BOV: expected 1 Body.Mass threshold check in Projectile, found {count}");
        return code;
    }

    private static float TargetMass(Body target)
        => target.BodyType == BodyType.Kinematic && target.UserData is Item item && item.HasTag(Plugin.VehicleTagId) &&
            item.GetComponent<VostokVehicleComponent>() is { } tracked ? tracked.SimulationMassKg : target.Mass;
}
