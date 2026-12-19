"""Contract for the twelve SnowPersistenceSim measures, independent of graphics."""

EXPECTED_CHECKS = {
    "T1.Sim.FootCalm90s",
    "T1.Sim.ShovelCutCalm90s",
    "T1.Sim.TyreRutCalm90s",
    "T1.Sim.NoDoubleCavityLift",
    "T3.Sim.PredictionHoldAllWriters",
    "T3.Sim.AdoptNoBlindRollback",
    "T3.Sim.HotStampDepthHonest",
    "T3.Sim.Net16ReconcileParityAndHatches",
    "T4.Sim.BlizzardNo22xCavityRefill",
    "T4.Sim.SnowfallNoNaturalCapPitHealing",
    "T4.Sim.MassConservationOverLockedWalls",
    "T5.Sim.ZeroAllocHotPathAndContinuity",
}


def validate_sim_receipt(sim, process_exit, hashes):
    if type(process_exit) is not int or process_exit not in (0, 1):
        raise ValueError(f"unexpected simulation exit: {process_exit!r}")
    if sim["sha256"].upper() != hashes["VostokModClient.dll"].upper() or sim["mvid"] != hashes["mvid"]:
        raise ValueError("simulation client SHA/MVID mismatch")
    checks = sim["checks"]
    if not isinstance(checks, list):
        raise ValueError("missing simulation checks")
    found = set()
    for check in checks:
        cid = check["Id"]
        if not isinstance(cid, str) or cid not in EXPECTED_CHECKS or cid in found:
            raise ValueError(f"duplicate or unexpected simulation check: {cid!r}")
        found.add(cid)
        if (check["Group"] != cid.split(".", 1)[0] or type(check["Passed"]) is not bool
                or not isinstance(check["Detail"], str)):
            raise ValueError(f"invalid simulation check {cid}")
    if found != EXPECTED_CHECKS:
        raise ValueError(f"missing simulation checks: {sorted(EXPECTED_CHECKS - found)}")
    passed = sum(c["Passed"] for c in checks)
    failed = len(EXPECTED_CHECKS) - passed
    if type(sim["passed"]) is not int or type(sim["failed"]) is not int or (sim["passed"], sim["failed"]) != (passed, failed):
        raise ValueError("simulation summary disagrees with check results")
    if process_exit != int(failed != 0):
        raise ValueError("simulation process exit disagrees with check results")
    return checks
