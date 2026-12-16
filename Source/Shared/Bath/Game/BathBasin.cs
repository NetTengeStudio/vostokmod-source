using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Bath {

    public readonly struct BathBasin {
        public readonly float Capacity, Setpoint, WaterShare, PumpRate, DrainRate, UnitsPerLitre;
        public readonly float Left, Bottom, Width, Height;
        public readonly float SnowCapacity, HopperLeft, HopperBottom, HopperWidth, HopperHeight;

        public BathBasin(Item item) {
            var config = item.Prefab.ConfigElement;
            Capacity = config.GetAttributeFloat("vostokcapacity", config.GetAttributeFloat("scpitdcapacity", 200f));
            Setpoint = config.GetAttributeFloat("vostoksetpoint", config.GetAttributeFloat("scpitdsetpoint", 60f));
            WaterShare = config.GetAttributeFloat("vostokwatershare", config.GetAttributeFloat("scpitdwatershare", .6f));
            PumpRate = config.GetAttributeFloat("vostokpump", config.GetAttributeFloat("scpitdpump", 3f));
            DrainRate = config.GetAttributeFloat("vostokdrain", config.GetAttributeFloat("scpitddrain", 4f));

            UnitsPerLitre = config.GetAttributeFloat("vostokunits", config.GetAttributeFloat("scpitdunits", 100f));

            Rectangle local = config.GetAttributeRect("vostokbasin", config.GetAttributeRect("scpitdbasin", Rectangle.Empty));
            Left = local.X; Bottom = local.Y; Width = local.Width; Height = local.Height;

            Rectangle hopper = config.GetAttributeRect("vostokhopper", config.GetAttributeRect("scpitdhopper", Rectangle.Empty));
            HopperLeft = hopper.X; HopperBottom = hopper.Y; HopperWidth = hopper.Width; HopperHeight = hopper.Height;
            SnowCapacity = config.GetAttributeFloat("vostoksnowkg", config.GetAttributeFloat("scpitdsnowkg", 60f));
        }

        public bool InsideHopper(float x, float y, float s) =>
            x >= HopperLeft * s && x <= (HopperLeft + HopperWidth) * s && y >= HopperBottom * s && y <= (HopperBottom + HopperHeight) * s;

        public float SurfaceLocal(float litres, float s) => BathMath.SurfaceY(Bottom * s, Height * s, litres, Capacity);

        public bool InsideLocal(float x, float y, float s) =>
            x >= Left * s && x <= (Left + Width) * s && y >= Bottom * s && y <= (Bottom + Height) * s;
    }
}
