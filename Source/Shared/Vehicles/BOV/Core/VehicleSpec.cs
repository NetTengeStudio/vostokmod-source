using Barotrauma;

namespace Vostok.Vehicles.Core;

internal readonly struct VehicleSpec
{
    internal readonly ChassisSpec Chassis;
    internal readonly VehicleGeometry Geometry;
    internal readonly SuspensionSpec Suspension;
    internal readonly DrivetrainSpec Drivetrain;
    internal readonly WheeledSpec Wheeled;

    private VehicleSpec(in ChassisSpec chassis, in SuspensionSpec suspension, in DrivetrainSpec drivetrain, VehicleGeometry geometry = null, WheeledSpec wheeled = null)
    {
        Geometry = geometry ?? VehicleGeometry.Reference;
        Chassis = chassis;
        Suspension = suspension;
        Drivetrain = drivetrain;
        Wheeled = wheeled;
    }

    internal static VehicleSpec Tank
    {
        get
        {
            ChassisSpec chassis = ChassisSpec.Tank;
            SuspensionSpec suspension = SuspensionSpec.Tank;
            DrivetrainSpec drivetrain = DrivetrainSpec.Tank;
            return new VehicleSpec(in chassis, in suspension, in drivetrain);
        }
    }

    internal static VehicleSpec FromXml(ContentXElement element)
    {
        ChassisSpec chassis = ChassisSpec.FromXml(element);
        SuspensionSpec suspension = SuspensionSpec.FromXml(element);
        VehicleGeometry geometry = VehicleGeometry.FromName(element.GetAttributeString("geometry", ""));
        WheeledSpec wheeled = element.Element.Element("Wheeled") is { } wheels ? new WheeledSpec(wheels) : null;
        DrivetrainSpec drivetrain = DrivetrainSpec.FromXml(element, wheeled == null ? float.NaN : geometry.WheelRadius * geometry.NominalScale / 100);
        if (wheeled != null && (geometry.Mobility.Kind != VehicleMobilityKind.Wheeled || geometry.RoadWheelCount != 3 || drivetrain.EngineInertia <= 0))
            throw new System.ArgumentException("The locked three-axle driveline requires wheeled geometry and positive engine inertia.");
        wheeled?.ValidateAxles(geometry.LeftWheels);
        return new VehicleSpec(in chassis, in suspension, in drivetrain, geometry, wheeled);
    }
}
