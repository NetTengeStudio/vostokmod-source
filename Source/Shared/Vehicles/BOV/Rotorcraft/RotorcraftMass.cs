using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal readonly struct InertiaTensor(Vector3 diagonal, Vector3 products)
{
    internal readonly Vector3 Diagonal = diagonal, Products = products;

    internal Vector3 Multiply(Vector3 v) => new(Diagonal.X * v.X + Products.X * v.Y + Products.Y * v.Z,
        Products.X * v.X + Diagonal.Y * v.Y + Products.Z * v.Z,
        Products.Y * v.X + Products.Z * v.Y + Diagonal.Z * v.Z);

    internal Vector3 Solve(Vector3 torque) => Factor().Solve(torque);

    internal InertiaSolver Factor() => new(in this);

    internal float About(Vector3 axis) => Vector3.Dot(axis, Multiply(axis));

    internal bool Positive
    {
        get
        {
            if (!Attitude.Finite(Diagonal) || !Attitude.Finite(Products)) return false;
            double x = Diagonal.X, y = Diagonal.Y, z = Diagonal.Z, xy = Products.X, xz = Products.Y, yz = Products.Z;
            return x > 0d && x * y > xy * xy &&
                x * y * z + 2d * xy * xz * yz - x * yz * yz - y * xz * xz - z * xy * xy > 0d;
        }
    }
}

internal readonly struct InertiaSolver
{
    private readonly double inverseA, inverseD, inverseF, b, c, e;

    internal InertiaSolver(in InertiaTensor inertia)
    {
        double a = Math.Sqrt(inertia.Diagonal.X);
        b = inertia.Products.X / a;
        c = inertia.Products.Y / a;
        double d = Math.Sqrt(inertia.Diagonal.Y - b * b);
        e = (inertia.Products.Z - c * b) / d;
        double f = Math.Sqrt(inertia.Diagonal.Z - c * c - e * e);
        inverseA = 1d / a; inverseD = 1d / d; inverseF = 1d / f;
    }

    internal Vector3 WorldRate(in Attitude attitude, Vector3 momentum)
    {
        Vector3 f = attitude.Forward, u = attitude.Up, l = attitude.Left;
        double fx = (double)u.Y * l.Z - (double)u.Z * l.Y, fy = (double)u.Z * l.X - (double)u.X * l.Z, fz = (double)u.X * l.Y - (double)u.Y * l.X;
        double ux = (double)l.Y * f.Z - (double)l.Z * f.Y, uy = (double)l.Z * f.X - (double)l.X * f.Z, uz = (double)l.X * f.Y - (double)l.Y * f.X;
        double lx = (double)f.Y * u.Z - (double)f.Z * u.Y, ly = (double)f.Z * u.X - (double)f.X * u.Z, lz = (double)f.X * u.Y - (double)f.Y * u.X;
        double inverseDeterminant = 1d / (f.X * fx + f.Y * fy + f.Z * fz);
        double tx = (fx * momentum.X + fy * momentum.Y + fz * momentum.Z) * inverseDeterminant;
        double ty = (ux * momentum.X + uy * momentum.Y + uz * momentum.Z) * inverseDeterminant;
        double tz = (lx * momentum.X + ly * momentum.Y + lz * momentum.Z) * inverseDeterminant;
        double y0 = tx * inverseA, y1 = (ty - b * y0) * inverseD, y2 = (tz - c * y0 - e * y1) * inverseF;
        double z = y2 * inverseF, y = (y1 - e * z) * inverseD, x = (y0 - b * y - c * z) * inverseA;
        return new Vector3((float)((fx * x + ux * y + lx * z) * inverseDeterminant),
            (float)((fy * x + uy * y + ly * z) * inverseDeterminant), (float)((fz * x + uz * y + lz * z) * inverseDeterminant));
    }

    internal Vector3 Solve(Vector3 torque)
    {
        double y0 = torque.X * inverseA, y1 = (torque.Y - b * y0) * inverseD, y2 = (torque.Z - c * y0 - e * y1) * inverseF;
        double z = y2 * inverseF, y = (y1 - e * z) * inverseD, x = (y0 - b * y - c * z) * inverseA;
        return new Vector3((float)x, (float)y, (float)z);
    }
}

internal readonly struct RotorcraftMass(float mass, Vector3 center, InertiaTensor inertia)
{
    internal readonly float Mass = mass;
    internal readonly Vector3 Center = center;
    internal readonly InertiaTensor Inertia = inertia;

    internal static RotorcraftMass Compose(AirframeSpec airframe, float mass, Vector3 first, Vector3 diagonal, Vector3 products)
    {
        Vector3 center = first / mass;
        Vector3 shiftDiagonal = new(center.Y * center.Y + center.Z * center.Z,
            center.X * center.X + center.Z * center.Z, center.X * center.X + center.Y * center.Y);
        Vector3 shiftProducts = new(center.X * center.Y, center.X * center.Z, center.Y * center.Z);
        InertiaTensor inertia = new(airframe.Inertia + diagonal - shiftDiagonal * mass, products + shiftProducts * mass);
        if (!(mass > 0f) || !float.IsFinite(mass) || !Attitude.Finite(center) || !inertia.Positive)
            throw new InvalidOperationException("Rotorcraft mass distribution must have finite positive centroidal inertia");
        return new RotorcraftMass(mass, center, inertia);
    }

    internal float PlanarInertia(in Attitude attitude) => 1f / Inertia.Factor().WorldRate(in attitude, Vector3.UnitZ).Z;
}
