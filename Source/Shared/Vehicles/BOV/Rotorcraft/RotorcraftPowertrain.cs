using System;

namespace Vostok.Vehicles.Rotorcraft;

internal enum TurboshaftMode : byte { Off, Cranking, LightOff, Running, Stopping, Failed }

internal struct TurboshaftState
{
    internal TurboshaftMode Mode;
    internal float GasGenerator, Timer, Power;
}

internal struct EngineCondition
{
    internal float Health;
    internal bool Fuel;
}

internal struct RotorcraftPowertrain
{
    internal const int MaximumEngines = 2;
    private const float StallTorqueRatio = 2.2f, IntegralLimit = .25f, IdlePowerShare = .06f, DamagedPowerFloor = .25f, StressRate = 6f, StressRecovery = .01f, SpoolDecaySeconds = 3.5f, CrankGasGenerator = .25f;
    internal TurboshaftState Engine0, Engine1;
    internal float RotorSpeed, GovernorIntegral, Auxiliary, TransmissionStress, FuelFlowKgPerSecond, ShaftPower, Overtorque;
    internal bool AuxiliaryRunning, MasterOn;

    internal static ref TurboshaftState Engine(ref RotorcraftPowertrain power, int index) => ref index == 0 ? ref power.Engine0 : ref power.Engine1;

    internal readonly bool AnyRunning => Engine0.Mode == TurboshaftMode.Running || Engine1.Mode == TurboshaftMode.Running;
    internal readonly int RunningCount => (Engine0.Mode == TurboshaftMode.Running ? 1 : 0) + (Engine1.Mode == TurboshaftMode.Running ? 1 : 0);
    internal readonly bool Starting => Engine0.Mode is TurboshaftMode.Cranking or TurboshaftMode.LightOff || Engine1.Mode is TurboshaftMode.Cranking or TurboshaftMode.LightOff || AuxiliaryRunning && !AnyRunning && MasterOn;

    private static float HealthPower(float health) => DamagedPowerFloor + (1f - DamagedPowerFloor) * Math.Clamp(health, 0f, 1f);

    internal readonly float AvailableRotorPower(TurboshaftSpec spec, float densityRatio, EngineCondition first, EngineCondition second, float gearbox)
    {
        float lapse = MathF.Pow(Math.Clamp(densityRatio, .2f, 1.3f), .8f);
        float ceiling = (RunningCount < spec.Count ? spec.EmergencyPowerWatts : spec.TakeoffPowerWatts) * lapse;
        float total = RatedPower(spec, ceiling, first, second);
        return MathF.Max(0f, MathF.Min(total, spec.TransmissionLimitWatts * Math.Clamp(gearbox, 0f, 1f)) * spec.TransmissionEfficiency - spec.AccessoryWatts);
    }

    private readonly float RatedPower(TurboshaftSpec spec, float ceiling, EngineCondition first, EngineCondition second)
    {
        float total = 0f;
        for (int i = 0; i < spec.Count; i++)
        {
            TurboshaftState engine = i == 0 ? Engine0 : Engine1;
            EngineCondition condition = i == 0 ? first : second;
            if (engine.Mode == TurboshaftMode.Running && condition.Fuel && condition.Health > 0f)
                total += ceiling * HealthPower(condition.Health);
        }
        return total;
    }

    internal void Step(TurboshaftSpec spec, RotorSpec rotor, bool master, bool rotorBrake, float rotorTorque,
        float densityRatio, EngineCondition first, EngineCondition second, float transmissionHealth, float dt,
        float bladeShare = 1f, float drivenInertia = 0, float collectiveLead = 0f)
    {
        float inertia = rotor.Inertia * Math.Clamp(bladeShare, 1f / Math.Max(1, rotor.Rotors * rotor.Blades), 1f) + MathF.Max(0, drivenInertia);
        if (!(dt > 0f) || !float.IsFinite(dt)) return;
        MasterOn = master;
        StepSequence(spec, master, first, second, dt);
        float nominal = rotor.NominalSpeed;
        float speedRatio = RotorSpeed / nominal;
        float error = 1f - speedRatio;
        bool governing = RunningCount == spec.Count || RunningCount > 0 && !Starting;
        float lapse = MathF.Pow(Math.Clamp(densityRatio, .2f, 1.3f), .8f);
        float rated = spec.TakeoffPowerWatts * lapse;
        int alive = RunningCount;
        float ceiling = alive < spec.Count ? spec.EmergencyPowerWatts * lapse : rated;
        float load = MathF.Max(0f, rotorTorque) * nominal / spec.TransmissionEfficiency + spec.AccessoryWatts;
        float integrity = Math.Clamp(transmissionHealth, 0f, 1f);
        float limit = spec.TransmissionLimitWatts * integrity;
        float ratedTotal = RatedPower(spec, ceiling, first, second);
        float feedForward = ratedTotal > 0f ? load / ratedTotal : 0f;
        float demandLimit = ratedTotal > 0f ? MathF.Min(1f, limit / ratedTotal) : 0f;
        // Collective pitch anticipator (BARK-78 FADEC lead compensation) prevents RPM droop on aggressive pulls
        float anticipator = governing ? Math.Clamp(collectiveLead, -.25f, .35f) * .45f : 0f;
        float requested = feedForward + anticipator + spec.GovernorGain * error + GovernorIntegral;
        if (!governing) GovernorIntegral = 0f;
        else if ((requested < demandLimit || error < 0f) && (requested > 0f || error > 0f))
            GovernorIntegral = Math.Clamp(GovernorIntegral + error * spec.GovernorIntegral * dt, -IntegralLimit, IntegralLimit);
        float demand = governing ? Math.Clamp(requested, 0f, demandLimit) : 0f;
        float total = 0f;
        for (int i = 0; i < spec.Count; i++)
        {
            ref TurboshaftState engine = ref Engine(ref this, i);
            EngineCondition condition = i == 0 ? first : second;
            float idle = spec.IdleGasGenerator;
            // Torque-match across twin engines: if peer engine is degraded, healthy engine smoothly picks up proportional share up to ceiling
            float engineDemand = demand;
            if (spec.Count == 2 && alive == 2 && engine.Mode == TurboshaftMode.Running)
            {
                float selfH = HealthPower(condition.Health);
                float peerH = HealthPower((i == 0 ? second : first).Health);
                if (selfH > peerH + .05f)
                    engineDemand = Math.Clamp(demand * (2f * selfH / (selfH + peerH)), 0f, 1.08f);
            }
            float target = engine.Mode switch
            {
                TurboshaftMode.Running => idle + Math.Clamp(alive > 0 ? engineDemand : 0f, 0f, 1.1f) * (1f - idle),
                TurboshaftMode.Cranking or TurboshaftMode.LightOff => engine.GasGenerator,
                _ => 0f
            };
            if (engine.Mode == TurboshaftMode.Running)
            {
                float rate = target > engine.GasGenerator ? (1f - idle) / spec.SpoolUpSeconds : (1f - idle) / spec.SpoolDownSeconds;
                engine.GasGenerator += Math.Clamp(target - engine.GasGenerator, -rate * dt, rate * dt);
                float share = Math.Clamp((engine.GasGenerator - idle) / (1f - idle), 0f, 1.1f);
                engine.Power = ceiling * MathF.Max(IdlePowerShare, share) * HealthPower(condition.Health);
            }
            else if (engine.Mode is TurboshaftMode.Stopping or TurboshaftMode.Failed or TurboshaftMode.Off)
            {
                engine.GasGenerator *= MathF.Exp(-dt / SpoolDecaySeconds);
                if (engine.GasGenerator < .02f) engine.GasGenerator = 0f;
                engine.Power = 0f;
            }
            else engine.Power = 0f;
            total += engine.Power;
        }
        float delivered = MathF.Min(total, limit * 1.1f) * spec.TransmissionEfficiency;
        Overtorque = integrity > 0f ? MathF.Max(0f, total / MathF.Max(1f, limit) - 1f) : 0f;
        if (Overtorque > 0f) TransmissionStress += Overtorque * Overtorque * dt * StressRate;
        else TransmissionStress = MathF.Max(0f, TransmissionStress - dt * StressRecovery);
        float driveTorque = MathF.Min(delivered / MathF.Max(RotorSpeed, .5f), StallTorqueRatio * delivered / nominal);
        float accessory = spec.AccessoryWatts / nominal * Math.Clamp(speedRatio * 4f, 0f, 1f);
        float brake = rotorBrake ? spec.RotorBrakeTorque : 0f;
        float net = driveTorque - rotorTorque - accessory;
        float acceleration = net / inertia;
        RotorSpeed += acceleration * dt;
        if (brake > 0f && RotorSpeed > 0f) RotorSpeed = MathF.Max(0f, RotorSpeed - brake / inertia * dt);
        RotorSpeed = Math.Clamp(RotorSpeed, 0f, nominal * 1.35f);
        ShaftPower = delivered;
        float idleBurn = AnyRunning ? spec.TakeoffPowerWatts * .03f * lapse * spec.SpecificFuelKgPerJoule : 0f;
        float apuBurn = AuxiliaryRunning ? Auxiliary * spec.TakeoffPowerWatts * .012f * spec.SpecificFuelKgPerJoule : 0f;
        FuelFlowKgPerSecond = total * spec.SpecificFuelKgPerJoule + idleBurn + apuBurn;
    }

    private void StepSequence(TurboshaftSpec spec, bool master, EngineCondition first, EngineCondition second, float dt)
    {
        if (master && !AnyRunning) Auxiliary = MathF.Min(1f, Auxiliary + dt / MathF.Max(.1f, spec.AuxiliarySeconds));
        else if (!master || RunningCount == spec.Count) Auxiliary = MathF.Max(0f, Auxiliary - dt / 4f);
        AuxiliaryRunning = Auxiliary > .02f;
        bool auxiliaryReady = Auxiliary >= 1f || AnyRunning;
        for (int i = 0; i < spec.Count; i++)
        {
            ref TurboshaftState engine = ref Engine(ref this, i);
            EngineCondition condition = i == 0 ? first : second;
            bool dead = condition.Health <= 0f;
            if (dead && engine.Mode != TurboshaftMode.Off) { engine.Mode = TurboshaftMode.Failed; continue; }
            if (!condition.Fuel && engine.Mode is TurboshaftMode.Running or TurboshaftMode.LightOff) { engine.Mode = TurboshaftMode.Stopping; continue; }
            switch (engine.Mode)
            {
                case TurboshaftMode.Off:
                case TurboshaftMode.Failed when !dead && engine.GasGenerator <= 0f:
                    engine.Mode = TurboshaftMode.Off;
                    bool previousReady = i == 0 || Engine(ref this, i - 1).Mode is TurboshaftMode.Running or TurboshaftMode.Failed;
                    if (master && auxiliaryReady && previousReady && condition.Fuel && !dead && engine.GasGenerator <= .05f)
                    { engine.Mode = TurboshaftMode.Cranking; engine.Timer = 0f; }
                    break;
                case TurboshaftMode.Cranking:
                    if (!master) { engine.Mode = TurboshaftMode.Stopping; break; }
                    engine.Timer += dt;
                    engine.GasGenerator = CrankGasGenerator * MathF.Min(1f, engine.Timer / spec.StarterSeconds);
                    if (engine.Timer >= spec.StarterSeconds) { engine.Mode = TurboshaftMode.LightOff; engine.Timer = 0f; }
                    break;
                case TurboshaftMode.LightOff:
                    if (!master) { engine.Mode = TurboshaftMode.Stopping; break; }
                    engine.Timer += dt;
                    float t = MathF.Min(1f, engine.Timer / spec.LightOffSeconds);
                    engine.GasGenerator = CrankGasGenerator + (spec.IdleGasGenerator - CrankGasGenerator) * t * t * (3f - 2f * t);
                    if (t >= 1f) engine.Mode = TurboshaftMode.Running;
                    break;
                case TurboshaftMode.Running:
                    if (!master) engine.Mode = TurboshaftMode.Stopping;
                    break;
                case TurboshaftMode.Stopping:
                    if (engine.GasGenerator <= .02f) engine.Mode = TurboshaftMode.Off;
                    break;
            }
        }
    }
}
