# Snow, vehicles and winter light

A boot compresses the surface over its loaded stance, with the same marks, falling snow and heat sources visible to observers arriving later. Use the existing ВОСТОК-10 helipad, shovel and truck capture scenes as scale references. Compare the platform and largeplatform layers in Content/Map/StructurePrefabs.xml lines 1742–1749 and the flare in Content/Items/Tools/tools.xml line 841.

Keep cool, finely broken snow against warm firelight. Use 2–4 pixel grains, slope-following edges, continuous shading across snow passes and irregular silhouettes for the scoop and smoke. Avoid any geometric shadow substitute under a vehicle. Test at gameplay scale and close up with daylight, low light and powered lights. Check a sequence across contact, opening, landing and departure. Camera motion should settle without noise and engine sound should follow the shot.

Server simulation owns energy, shed mass, support, input and crew transitions. The client can predict boot compression and interpolate geometry, with no second stamp when the matching state arrives.

## Engine references

BarotraumaShared/SharedSource/Map/Structure.cs 98–101 defines platform support. Characters/Character.cs 928–931 and 2007–2036 expose the world cursor and dequeued aim/shoot flags. Items/Components/Signal/LightComponent.cs 105–115 owns the light switch, replicated in BarotraumaServer/ServerSource/Items/Components/LightComponent.cs 39–43. BarotraumaClient/ClientSource/Camera.cs 206–248 computes the interpolated transform and listener.

BarotraumaShared/SharedSource/Items/Item.cs 2939–2945 dispatches zero-condition items to ItemComponent.UpdateBroken. The C-4310 keeps its wreck emitter active in that callback while the server owns the burning flag.
