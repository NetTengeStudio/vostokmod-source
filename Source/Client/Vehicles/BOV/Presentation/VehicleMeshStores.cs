using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static partial class VehicleMeshRenderer
{
    private static void AddStores(GraphicsDevice graphics, Model model, VehicleGeometry geometry)
    {
        StoresSpec stores = geometry.Rotorcraft.Stores;
        if (stores.Stations.Length == 0) return;
        if (!model.Textures.TryGetValue("@solid", out Texture2D solid))
        { solid = new Texture2D(graphics, 1, 1); solid.SetData(new[] { Color.White }); model.Textures.Add("@solid", solid); }
        foreach (StorePiece piece in AircraftStoreGeometry.Build(stores))
        {
            var vertices = new MeshVertex[piece.Vertices.Length];
            for (int i = 0; i < vertices.Length; i++)
            {
                ref readonly StoreVertex v = ref piece.Vertices[i];
                vertices[i] = new MeshVertex { Position = v.Position, Normal = v.Normal, UV = Vector2.Zero, Occlusion = v.Colour };
            }
            Part part = new() { Kind = piece.Kind, Wheel = piece.Wheel, Pivot = piece.Pivot, Alpha = 1f, Texture = solid, VertexAlbedo = true,
                Count = vertices.Length, VertexCount = vertices.Length, IndexCount = vertices.Length };
            model.Parts.Add(part);
            Index(graphics, model, part, vertices);
        }
    }
}
