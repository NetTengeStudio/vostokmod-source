using System;
using System.Collections.Generic;
using System.IO;
using System.Xml.Linq;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal sealed class AirframeSection
{
    internal readonly string Id, Band, Prefab;
    internal readonly VehicleModuleId Module;
    internal readonly float MassKg, CutX, MeshCut;
    internal readonly Vector3 Centre, Gyration, Products;
    internal readonly PayloadMoments Removal;

    internal AirframeSection(XElement e, Vector3 centerOfMass)
    {
        Id = VehicleModelData.Text(e, "id");
        Band = VehicleModelData.Text(e, "band");
        Prefab = VehicleModelData.Text(e, "prefab");
        if (!Enum.TryParse((string)e.Attribute("module"), out Module) || Module >= VehicleModuleId.Count || VehicleModuleState.IsCrew(Module))
            throw new InvalidDataException("A detachable section names a structural module: " + Id);
        MassKg = VehicleModelData.Number(e, "massKg", 1, 20000);
        MeshCut = -VehicleModelData.Number(e, "cutX", -20, 20);
        CutX = -MeshCut - centerOfMass.X;
        Centre = new Vector3(VehicleModelData.Number(e, "x", -20, 20), VehicleModelData.Number(e, "y", -10, 10),
            VehicleModelData.Number(e, "z", -10, 10)) - centerOfMass;
        Gyration = new Vector3(VehicleModelData.Number(e, "rollGyration", 0, 100), VehicleModelData.Number(e, "yawGyration", 0, 100),
            VehicleModelData.Number(e, "pitchGyration", 0, 100));
        Products = new Vector3(VehicleModelData.Number(e, "productXY", -100, 100), VehicleModelData.Number(e, "productXZ", -100, 100),
            VehicleModelData.Number(e, "productYZ", -100, 100));
        if (Centre.X >= CutX) throw new InvalidDataException("A detachable section lies behind its own cut: " + Id);
        if (!new InertiaTensor(Gyration, Products).Positive) throw new InvalidDataException("A detachable section has no positive own inertia: " + Id);
        Vector3 c = Centre;
        Removal = new PayloadMoments(-MassKg, -c * MassKg,
            -(Gyration + new Vector3(c.Y * c.Y + c.Z * c.Z, c.X * c.X + c.Z * c.Z, c.X * c.X + c.Y * c.Y)) * MassKg,
            -(Products - new Vector3(c.X * c.Y, c.X * c.Z, c.Y * c.Z)) * MassKg);
    }

    internal InertiaTensor OwnInertia => new(Gyration * MassKg, Products * MassKg);
}

internal static class AirframeSections
{
    internal const int Maximum = 8;

    internal static AirframeSection[] Read(XElement rotorcraft, AirframeSpec airframe)
    {
        var sections = new List<AirframeSection>(2);
        foreach (XElement element in rotorcraft.Elements("Section"))
        {
            AirframeSection section = new(element, airframe.CenterOfMass);
            foreach (AirframeSection other in sections)
                if (other.Id == section.Id || other.Module == section.Module)
                    throw new InvalidDataException("Detachable sections need distinct ids and modules: " + section.Id);
            sections.Add(section);
        }
        if (sections.Count > Maximum) throw new InvalidDataException("Too many detachable sections");
        AirframeSection[] result = sections.ToArray();
        uint all = result.Length == 0 ? 0u : (1u << result.Length) - 1u;
        for (uint lost = 1; lost <= all; lost++)
        {
            PayloadMoments removed = Detached(result, lost);
            float mass = airframe.EmptyMassKg + removed.Mass;
            if (mass <= 0f) throw new InvalidDataException("Detachable sections outweigh the empty airframe");
            try { RotorcraftMass.Compose(airframe, mass, removed.FirstMoment, removed.Inertia, removed.Products); }
            catch (InvalidOperationException) { throw new InvalidDataException("Losing detachable sections leaves a non-physical airframe inertia"); }
        }
        return result;
    }

    internal static uint Lost(AirframeSection[] sections, VehicleModuleState modules)
    {
        uint lost = 0;
        for (int i = 0; i < sections.Length; i++)
            if (modules.Health(sections[i].Module) <= 0f) lost |= 1u << i;
        return lost;
    }

    internal static uint Modules(AirframeSection[] sections)
    {
        uint mask = 0;
        for (int i = 0; i < sections.Length; i++) mask |= 1u << (int)sections[i].Module;
        return mask;
    }

    internal static PayloadMoments Detached(AirframeSection[] sections, uint lost)
    {
        PayloadMoments sum = default;
        for (int i = 0; i < sections.Length; i++)
            if ((lost >> i & 1) != 0) sum = PayloadMoments.Sum(sum, sections[i].Removal);
        return sum;
    }

    internal static bool Aft(AirframeSection section, Vector3 airframePoint) => airframePoint.X < section.CutX;
}
