using System;
using Barotrauma;
using Barotrauma.Items.Components;

namespace Vostok.Vehicles.Physics;

public sealed class VostokVehicleDesignatorComponent : ItemComponent
{
    internal readonly float RangeMetres, CooldownSeconds;
    private float wait;

    public VostokVehicleDesignatorComponent(Item item, ContentXElement element) : base(item, element)
    {
        name = "VehicleDesignatorComponent";
        float range = element.GetAttributeFloat("rangemetres", 800f);
        float cooldown = element.GetAttributeFloat("cooldown", 1.2f);
        RangeMetres = float.IsFinite(range) ? Math.Clamp(range, 100f, 3000f) : 800f;
        CooldownSeconds = float.IsFinite(cooldown) ? Math.Clamp(cooldown, .3f, 10f) : 1.2f;
        IsActive = true;
    }

    internal float Ready => wait <= 0 ? 1 : 1 - wait / CooldownSeconds;

    public override void Update(float deltaTime, Camera cam) => wait = MathF.Max(0, wait - deltaTime);

    public override bool Use(float deltaTime, Character character = null)
    {
        if (character == null || wait > 0) return false;
        wait = CooldownSeconds;
#if CLIENT
        if (character == Character.Controlled) VehicleDesignatorHud.Pulse();
#endif
        if (GameMain.NetworkMember?.IsClient == true) return true;
        VehicleFireSupport.Lase(character, item, character.CursorWorldPosition, RangeMetres);
        return true;
    }

    internal static VostokVehicleDesignatorComponent InHand(Character character)
    {
        Item right = character?.Inventory?.GetItemInLimbSlot(InvSlotType.RightHand);
        if (right?.GetComponent<VostokVehicleDesignatorComponent>() is { } held) return held;
        return character?.Inventory?.GetItemInLimbSlot(InvSlotType.LeftHand)?.GetComponent<VostokVehicleDesignatorComponent>();
    }
}

public sealed class VostokVehicleFlareComponent : ItemComponent
{
    private const float SettleSeconds = .9f, SettleSpeedSquared = .04f;
    private float still;
    private bool marked;
    private ushort holder;

    public VostokVehicleFlareComponent(Item item, ContentXElement element) : base(item, element) { name = "VehicleFlareComponent"; IsActive = true; }

    public override void Update(float deltaTime, Camera cam)
    {
        if (GameMain.NetworkMember?.IsClient == true || item.Removed) return;
        if (item.ParentInventory != null)
        {
            if (item.ParentInventory.Owner is Character carrier) holder = carrier.ID;
            still = 0; marked = false;
            return;
        }
        if (item.GetComponent<LightComponent>() is not { IsOn: true } || item.body is not { Enabled: true } body) { still = 0; return; }
        if (body.LinearVelocity.LengthSquared() < SettleSpeedSquared) still += deltaTime; else still = 0;
        if (marked || still < SettleSeconds) return;
        marked = true;
        VehicleFireSupport.Flare(item, holder);
    }
}
