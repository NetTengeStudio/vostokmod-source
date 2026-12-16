using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal enum ComputerMarkerKind : byte { Own, Vehicle, Friendly, Observer, Target, Impact, Flare, Cursor }

internal struct ComputerMarker
{
    internal ComputerMarkerKind Kind;
    internal Vector2 World;
    internal ushort MissionId;
    internal string Label;
    internal int State;
    internal bool Selected;
    internal float Uncertainty;
}

internal struct ComputerMissionRow
{
    internal ushort Id;
    internal string Title, Detail, Status;
    internal int State;
    internal bool Selected, Mine;
    internal int Fired, Rounds;
}

internal struct ChargeBand
{
    internal string Name;
    internal float LowMin, LowMax, HighMin, HighMax;
}

internal enum ComputerButtonId : byte
{
    None, Accept, Release, Cancel, RoundsMinus, RoundsPlus, AutoLay, AutoFire, Fire,
    CorrectLeft20, CorrectLeft5, CorrectLeft1, CorrectRight1, CorrectRight5, CorrectRight20, ApplySplash,
    CenterSelf, CenterTarget, ZoomIn, ZoomOut, CallFire,
    Charge, Trajectory, Ammunition, Met, Close
}

internal sealed class ComputerModel
{
    internal string HeaderLeft = "", HeaderRight = "", Title = "FIRE DIRECTION COMPUTER";
    internal string MetStatus = "";
    internal Color MetColor = Color.White;

    internal Texture2D Map;
    internal float MapProgress = 1f;
    internal Vector2 WorldMin, WorldSize;
    internal Vector2 ViewCenter;
    internal float PixelsPerUnit = .02f;
    internal readonly List<ComputerMarker> Markers = new();
    internal Vector2[] Arc = Array.Empty<Vector2>();
    internal Vector2 Pivot;
    internal float MinRange, MaxRange;
    internal bool HasRanges;
    internal float UnitsPerMetre = 12f;
    internal readonly List<ChargeBand> Charges = new();
    internal int RecommendedCharge = -1, CurrentCharge;
    internal float ScatterHalfWidth;
    internal Vector2 AimPoint;
    internal bool HasAim;
    internal float DangerRadius;
    internal bool DangerClose;
    internal Vector2 WindWorld;
    internal string DesignateHint = "";
    internal bool Designating;

    internal readonly List<ComputerMissionRow> Missions = new();

    internal bool HasMission, HasSolution;
    internal string SolutionStatus = "", SolutionDetail = "";
    internal Color SolutionColor = Color.White;
    internal string Ammunition = "", Charge = "", Trajectory = "", Side = "";
    internal float ElevationDegrees, RangeMetres, DeltaHeightMetres, FlightSeconds, ApexMetres, ImpactAngleDegrees, ImpactSpeed;
    internal float ProbableRangeMetres, CircularErrorMetres, MinRangeMetres, MaxRangeMetres;
    internal float ReloadFraction = 1f;
    internal int RoundsReady = -1, RoundsCalled, RoundsFired;
    internal bool Laid, GunnerSeat;
    internal float LastMissMetres;
    internal bool HasMiss;
    internal string MissText = "";

    internal bool HasMet;
    internal float TemperatureC = 15, PressureHpa = 1013, DensityPercent = 100, VelocityCorrectionPercent;
    internal string WindText = "", MetAge = "";
    internal float MetTrust = 1;
    internal float CorrectionWindMil, CorrectionAirMil, CorrectionPowderMil;

    internal const int ButtonCount = 32;
    internal readonly Rectangle[] ButtonRect = new Rectangle[ButtonCount];
    internal readonly bool[] ButtonEnabled = new bool[ButtonCount], ButtonActive = new bool[ButtonCount], ButtonVisible = new bool[ButtonCount];
    internal readonly string[] ButtonLabel = new string[ButtonCount];
    internal ComputerButtonId Hover;
    internal Point Cursor;
    internal bool CursorOnMap;
    internal Vector2 CursorWorld;
    internal string CursorText = "";
    internal readonly List<string> Log = new();
    internal string Toast = "";
    internal float ToastAge = 99;
    internal double Time;
    internal string KeyHint = "";
    internal bool Russian;
    internal bool NoTerrain;
}
