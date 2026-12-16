using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

public sealed class VostokVehicleRepairPartsComponent : ItemComponent
{
    private int preferredModule = -1;
    private double nextSelection;
    private double nextPublication;
    private int publishedModule = -2;
    internal readonly float PartsPerFullRepair, RateMultiplier;
    public VostokVehicleRepairPartsComponent(Item item, ContentXElement element) : base(item, element)
    {
        name = "VehicleRepairPartsComponent";
        float cost = element.GetAttributeFloat("partsperfullrepair", 25);
        float rate = element.GetAttributeFloat("repairratemultiplier", 1);
        PartsPerFullRepair = float.IsFinite(cost) ? Math.Clamp(cost, 1, 100) : 25;
        RateMultiplier = float.IsFinite(rate) ? Math.Clamp(rate, .1f, 3) : 1;
    }

    [Serialize(-1, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int PreferredModule
    {
        get => preferredModule;
        set => preferredModule = value >= 0 && value < (int)VehicleModuleId.Count &&
            (VehicleRepairPolicy.ModulesFor(item) & (1u << value)) != 0 ? value : -1;
    }

    private bool TryTarget(Character character, out Item vehicle, out VehicleModuleState modules)
    {
        vehicle = character?.SelectedItem; modules = null;
        return GameMain.NetworkMember?.IsClient != true && character is
            { Removed: false, IsDead: false, IsIncapacitated: false } && character.HasEquippedItem(item) &&
            item.Condition > 0 && !VostokVehicleRiderComponent.IsSeated(character) &&
            vehicle is { Removed: false, body: { Enabled: true } } && vehicle.HasTag(Plugin.VehicleTagId) &&
            character.CanInteractWith(vehicle) && Plugin.TryGetVehicleModules(vehicle.ID, out modules);
    }

    private void Publish(Character character)
    {
        if (publishedModule != preferredModule && character?.SelectedItem is { } vehicle && VehicleRepairService.HasWrench(character))
            VehicleRepairService.Request(character, vehicle, preferredModule < 0 ? (byte)255 : (byte)preferredModule, 0);
        if (publishedModule == preferredModule && Timing.TotalTime < nextPublication) return;
        publishedModule = preferredModule; nextPublication = Timing.TotalTime + .5;
        VehicleRepairSelectionChannel.Publish(item, character);
    }

    public override bool Use(float deltaTime, Character character = null)
    {
        if (GameMain.NetworkMember?.IsClient == true) return true;
        if (!TryTarget(character, out Item vehicle, out VehicleModuleState modules) ||
            !VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition)) return false;
        Vector2 delta = (character.CursorWorldPosition - vehicle.WorldPosition) / MathF.Max(vehicle.Scale, .001f);
        float c = MathF.Cos(vehicle.body.Rotation), s = MathF.Sin(vehicle.body.Rotation);
        Vector2 local = new(-(delta.X * c + delta.Y * s) * vehicle.body.Dir, delta.X * s - delta.Y * c);
        if (!float.IsFinite(local.X) || !float.IsFinite(local.Y)) return false;
        uint mask = VehicleRepairPolicy.ModulesFor(item);
        VehicleModuleId selected = VehicleModuleId.Count;
        byte priority = 0;
        foreach (VehicleHitZone zone in definition.Zones)
            if ((mask & (1u << (int)zone.Module)) != 0 && zone.Contains(local) && modules.Health(zone.Module) < 1 &&
                (selected == VehicleModuleId.Count || zone.Priority > priority))
            { selected = zone.Module; priority = zone.Priority; }
        PreferredModule = selected == VehicleModuleId.Count ? -1 : (int)selected;
        Publish(character);
        return true;
    }

    public override bool SecondaryUse(float deltaTime, Character character = null)
    {
        if (GameMain.NetworkMember?.IsClient == true) return true;
        if (!TryTarget(character, out _, out VehicleModuleState modules) || Timing.TotalTime < nextSelection) return false;
        nextSelection = Timing.TotalTime + .5;
        uint mask = VehicleRepairPolicy.ModulesFor(item);
        for (int step = 1; step <= (int)VehicleModuleId.Count + 1; step++)
        {
            int candidate = (preferredModule + step + 1) % ((int)VehicleModuleId.Count + 1) - 1;
            if (candidate == -1 || (mask & (1u << candidate)) != 0 && modules.Health((VehicleModuleId)candidate) < 1)
            { PreferredModule = candidate; Publish(character); return true; }
        }
        PreferredModule = -1; Publish(character); return true;
    }
}
