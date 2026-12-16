namespace Vostok.Vehicles.Core;

internal enum VehicleClass : byte { Tank, SelfPropelledGun, ArmouredCarrier, Helicopter, Transport }

internal enum VehicleMobilityKind : byte { Tracked, Wheeled, Rotorcraft }

internal enum VehicleSeatRole : byte { Driver, Gunner, Commander, Loader, Passenger, Engineer }

internal enum VehicleEntryKind : byte { Hatch, Door }

internal enum VehicleWeaponKind : byte { Cannon, Howitzer, Automatic, None }

internal enum VehicleAmmunitionStowage : byte { Exposed, Isolated, Belts }

internal enum VehicleAutomaticStation : byte { Main, Coaxial }
