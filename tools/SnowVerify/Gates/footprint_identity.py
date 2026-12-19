"""Pure validator for the instrumented MP boot-contact fixture (metres)."""
import math

MIN_COMMON_NODES = 10
MIN_DEPRESSION_M = 0.010
MAX_REBOUND_M = 0.005
CHECKPOINTS = ("t2", "t5", "t10", "observer")


def require(ok, message):
    if not ok:
        raise ValueError(message)


def sample_map(snapshot):
    epoch = int(snapshot["weatherEpoch"])
    layout = snapshot["snowLayout"]
    topology_epoch = int(snapshot["topologyEpoch"])
    require(epoch > 0 and topology_epoch > 0 and isinstance(layout, str) and int(layout, 16) != 0,
            "missing weather epoch or snow topology identity")
    rows = {}
    for row in snapshot["snowSamples"]:
        key = (epoch, int(row["chain"]), int(row["id"]))
        require(key not in rows, f"duplicate snow sample {key}")
        for field in ("x", "y", "hTread", "displayTread"):
            require(math.isfinite(row[field]), f"nonfinite {field} for {key}")
        rows[key] = row
    return (epoch, layout, topology_epoch), rows


def loaded_nodes(snapshot, actor_id, chain):
    _, rows = sample_map(snapshot)
    ids = {int(foot["loadedBootNode"])
           for char in snapshot["characters"]
           if char["id"] == actor_id and char["controlled"]
           for foot in char["feet"] if foot["loadedBootNode"] >= 0}
    return {key for key in rows if key[1] == chain and key[2] in ids}


def support_identity(row):
    support = row.get("support")
    require(isinstance(support, dict), "missing stable snow support identity")
    surface, segment = support["surface"], support["segment"]
    require(isinstance(surface, str) and int(surface, 16) != 0 and
            type(support["owner"]) is int and type(support["flags"]) is int and
            isinstance(segment, list) and len(segment) == 4 and all(math.isfinite(v) for v in segment)
            and segment[0] < segment[2], "invalid stable snow support identity")
    return (int(surface, 16), support["owner"], support["flags"], *segment)


def same_contact(base, probe, name, key):
    require(support_identity(base) == support_identity(probe), f"{name}: {key} support identity changed")
    require(not any(abs(probe[axis] - base[axis]) > .002 for axis in ("x", "y")),
            f"{name}: {key} moved in the pinned topology")


def boot_imprints(before, after, contacts):
    ident, mb = sample_map(before)
    other, ma = sample_map(after)
    require(ident == other, "weather epoch or snow topology changed during boot contact")
    touched = sorted(key for key in contacts & mb.keys() & ma.keys()
                     if mb[key]["displayTread"] - ma[key]["displayTread"] >= MIN_DEPRESSION_M)
    for key in touched:
        same_contact(mb[key], ma[key], "after", key)
    return touched


def evaluate(before, after, checkpoints, contacts, chain):
    """Return all defects; do not silently discard disappeared/out-of-view contacts."""
    if set(checkpoints) != set(CHECKPOINTS):
        return ["missing required checkpoint (2s, 5s, 10s or late observer)"]
    try:
        ident, mb = sample_map(before)
        sources = {}
        for name, snap in (("after", after), *checkpoints.items()):
            other, sources[name] = sample_map(snap)
            # TopologyEpoch is a local allocator: the late observer need not
            # have seen the walker's previous topology generations. Its actual
            # owner/surface/segment identity is compared for each measured node.
            require(ident[:2] == other[:2], f"{name}: weather epoch or topology layout mismatch")
            if name != "observer":
                require(ident[2] == other[2], f"{name}: local topology epoch changed")
        touched = boot_imprints(before, after, set(contacts))
    except (ValueError, KeyError, TypeError) as err:
        return [str(err)]
    common = {key for key in mb if key[1] == chain}
    for rows in sources.values():
        common.intersection_update(rows)
    errors = []
    if len(common) < MIN_COMMON_NODES:
        errors.append(f"only {len(common)}/{MIN_COMMON_NODES} common profile nodes on chain {chain}")
    if not touched:
        errors.append(f"no loaded boot trace sank by {100 * MIN_DEPRESSION_M:.1f} cm")
    for key in touched:
        if key[1] != chain:
            errors.append(f"boot contact {key} is outside the pinned deck chain")
            continue
        if key not in common:
            errors.append(f"boot contact {key} missing at one or more checkpoints")
            continue
        first = sources["after"][key]["displayTread"]
        for name in CHECKPOINTS:
            row = sources[name][key]
            try:
                same_contact(mb[key], row, name, key)
            except (ValueError, KeyError, TypeError) as err:
                errors.append(str(err))
                continue
            rebound = row["displayTread"] - first
            if rebound > MAX_REBOUND_M:
                errors.append(f"{name}: {key} rebounded {100 * rebound:.2f} cm")
            if name in ("t10", "observer"):
                # The persistent print must exist in the adopted field, not just a
                # prediction/HOT correction still visible on the walking client.
                adopted_rebound = row["hTread"] - first
                if adopted_rebound > MAX_REBOUND_M:
                    errors.append(f"{name}: {key} adopted profile rebounded {100 * adopted_rebound:.2f} cm")
    return errors
