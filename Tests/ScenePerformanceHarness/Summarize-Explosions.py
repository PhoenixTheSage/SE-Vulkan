"""Summarize an explosion-lane run (SE_VULKAN_FLIGHT_EXPLOSIONS=1).

Usage: python -I Summarize-Explosions.py <run root or Reports dir> [<second run> ...]

Per leg: present intervals (mean, p99, max, frames over 25/50/100 ms) and the game update tick max. For -boom
legs, the slowest presents within 1 s after each volley with the renderer's slowest phases (needs -CpuDetail), so
a stall can be pinned on the game thread (gameupdate) or a renderer phase. flight-phases.json's per-leg Slowest
frames and PhaseMax follow.
"""
import csv, json, os, sys


def reports(path):
    return path if os.path.basename(path).lower() == "reports" else os.path.join(path, "Reports")


def pct(values, q):
    if not values:
        return 0.0
    values = sorted(values)
    return values[min(len(values) - 1, int(q * (len(values) - 1) + 0.5))]


def cadence_check(rep, legs):
    """Flag a run whose control (-hold/-after) legs present locked to a refresh multiple: a throttled run (idle or
    off display, background window) carries stall counts but no frame-rate comparison."""
    cond = os.path.join(rep, "present-conditions.json")
    hz = 0
    if os.path.exists(cond):
        c = json.load(open(cond))
        for l in c.get("Legs", []):
            hz = max(hz, l.get("MaxRefreshHz") or 0)
            if l["Leg"].endswith(("-hold", "-after", "-boom")):
                print(f"  conditions {l['Leg']:12s} foreground={l['ForegroundFraction']:.2f} max_idle={l['MaxIdleSeconds']:.0f}s refresh={l['MinRefreshHz']}-{l['MaxRefreshHz']} Hz")
        print(f"  display held: {c.get('DisplayHeld')}; game window found: {c.get('GameWindowFound')} (refresh/foreground need it)")
    launch = os.path.join(os.path.dirname(os.path.dirname(rep)), "launch.json")
    uncapped = None
    if os.path.exists(launch):
        uncapped = json.load(open(launch, encoding='utf-8-sig')).get('Uncapped')
        print(f"  harness -Uncapped: {uncapped}")
    status = os.path.join(rep, "vulkan-status.txt")
    if os.path.exists(status):
        for line in open(status, encoding="utf-8", errors="replace"):
            if line.startswith("Render frame cap"):
                print("  " + line.strip()[:120])
    locked = []
    for leg, rs in legs.items():
        if not leg.endswith(("-hold", "-after")):
            continue
        iv = sorted(float(r["interval_ms"]) for r in rs[1:])
        if not iv:
            continue
        med = iv[len(iv) // 2]
        # Locked: most presents land on whole vblanks of one rate (frames that miss one take two). Rates at or
        # under 144 Hz only, so an uncapped run near a fast monitor's refresh is not mistaken for a lock.
        for ref in sorted({hz, 60, 120, 144} - {0}):
            if ref > 144:
                continue
            period = 1000.0 / ref
            near = sum(abs(v - period * max(1, round(v / period))) < 1.6 for v in iv) / len(iv)
            if near > .7 and med > period * .9:
                locked.append(f"{leg} median {med:.2f} ms, {near:.0%} on {ref} Hz vblanks")
                break
    # Capped runs follow the monitor maximum, which an unattended box reports as 60 Hz: only -Uncapped runs compare.
    if uncapped is False:
        locked.append("run not launched with -Uncapped (frame cap follows the monitor maximum)")
    if locked:
        print("  CADENCE LOCKED (frame rates NOT comparable): " + "; ".join(locked))
    else:
        print("  cadence: uncapped in control legs (frame rates comparable)")


UMBRELLA = {"Frame", "Draw", "Scene", "BuildThread"}


def slow_causes(legs):
    """Frames over 7 ms per leg, tallied by their largest non-umbrella renderer phase (slow_phases, -CpuDetail)."""
    for leg, rs in legs.items():
        slow = [r for r in rs[1:] if float(r["interval_ms"]) > 7]
        if not slow:
            continue
        tally = {}
        for r in slow:
            text = (r.get("slow_phases") or "").split("||")[0]
            parts = [p.split("=") for p in text.split(":", 1)[-1].split() if "=" in p]
            parts = [(k, float(v)) for k, v in parts if k not in UMBRELLA]
            key = max(parts, key=lambda kv: kv[1])[0] if parts else "(none recorded)"
            tally[key] = tally.get(key, 0) + 1
        top = sorted(tally.items(), key=lambda kv: -kv[1])[:8]
        print(f"  slow>7ms {leg:12s} {len(slow):3d}: " + ", ".join(f"{k} {n}" for k, n in top))


def lane_sections(text):
    """The ' || age@sequence Phase=wall/Mcycles' sections of a slow_phases cell: {age: {phase: (wall_ms, mcycles)}}."""
    out = {}
    for sec in text.split("||")[1:]:
        tokens = sec.split()
        if not tokens or "@" not in tokens[0]:
            continue
        age = int(tokens[0].split("@")[0])
        phases = {}
        for t in tokens[1:]:
            name, _, value = t.partition("=")
            wall, _, cyc = value.partition("/")
            try:
                phases[name] = (float(wall), float(cyc) if cyc != "na" else None)
            except ValueError:
                pass
        out[age] = phases
    return out


def lane_starvation(legs):
    """For frames over 7 ms: was the build lane they waited on (age 1) and the launch lane behind it (age 2) running?
    Lost time is wall minus cycles at the box's full clock (the 90th percentile of cycles per ms over all dumped
    phases of 1 ms and up). Umbrella phases (BuildThread, Frame, Draw) count only in the busy share."""
    rates = []
    parsed = {}
    for leg, rs in legs.items():
        items = []
        for r in rs[1:]:
            if float(r["interval_ms"]) <= 7 or "||" not in (r.get("slow_phases") or ""):
                continue
            lanes = lane_sections(r["slow_phases"])
            items.append((float(r["interval_ms"]), lanes))
            for phases in lanes.values():
                rates += [c / w for w, c in phases.values() if c and w >= 1]
        parsed[leg] = items
    if not rates:
        return
    rates.sort()
    ghz = rates[int(len(rates) * 0.9)]
    print(f"  lanes: full clock ~{ghz:.2f} Mcycles/ms (p90 of dumped phases)")
    leaves_skip = {"Frame", "Draw", "BuildThread", "Scene"}
    for leg, items in parsed.items():
        if not items:
            continue
        busy = {1: [], 2: []}
        lost = {1: {}, 2: {}}
        for _, lanes in items:
            for age in (1, 2):
                ph = lanes.get(age, {})
                if "BuildThread" in ph and ph["BuildThread"][1] is not None:
                    w, c = ph["BuildThread"]
                    busy[age].append((w, c / ghz / w if w else 1))
                for name, (w, c) in ph.items():
                    if name in leaves_skip or c is None:
                        continue
                    lost[age][name] = lost[age].get(name, 0) + max(0.0, w - c / ghz)
        for age, label in ((1, "waited-on frame"), (2, "frame before it")):
            if not busy[age]:
                continue
            walls = [w for w, _ in busy[age]]
            share = sum(w * f for w, f in busy[age]) / max(1e-9, sum(walls))
            top = sorted(lost[age].items(), key=lambda kv: -kv[1])[:6]
            print(f"  lanes {leg:10s} {label}: {len(walls)} frames, BuildThread mean {sum(walls)/len(walls):.1f} ms, running {share:.0%}; lost ms: "
                  + ", ".join(f"{k} {v:.0f}" for k, v in top))


def slow_recordings(rep, legs):
    """Native recordings over SE_VULKAN_SLOW_RECORD_US (slow-draws.json Recordings; needs CRITICAL_PROFILE=1 and
    CRITICAL_STRIDE=1), matched to frames over 7 ms that they ended inside. Rows are the recording owner lane only (the critical path);
    owner rows and API rows overlap, so they are not additive."""
    path = os.path.join(rep, "slow-draws.json")
    if not os.path.exists(path):
        return
    recs = json.load(open(path)).get("Recordings") or []
    if not recs:
        return
    recs.sort(key=lambda r: r["T"])
    times = [r["T"] for r in recs]
    import bisect
    for leg, rs in legs.items():
        slow = [r for r in rs[1:] if float(r["interval_ms"]) > 7]
        if not slow:
            continue
        matched, rows = 0, {}
        own_wall = own_cyc = 0.0
        for r in slow:
            end = float(r["t_ms"]) / 1000
            start = end - float(r["interval_ms"]) / 1000 - 0.004
            i = bisect.bisect_left(times, start)
            hit = False
            while i < len(recs) and recs[i]["T"] <= end + 0.001:
                hit = True
                for name, (w, c) in recs[i]["Rows"].items():
                    a = rows.setdefault(name, [0.0, 0.0])
                    a[0] += w
                    a[1] += c
                i += 1
            matched += hit
        if not rows:
            print(f"  recordings {leg:10s}: none of {len(slow)} slow frames matched a slow recording")
            continue
        clock = 3.55
        top = sorted(rows.items(), key=lambda kv: -kv[1][0])[:9]
        print(f"  recordings {leg:10s}: {matched}/{len(slow)} slow frames end a slow recording; rows wall ms (running %): "
              + ", ".join(f"{k} {w:.0f} ({c / clock / w:.0%})" for k, (w, c) in top if w))


def summarize(root):
    rep = reports(root)
    rows = list(csv.DictReader(open(os.path.join(rep, "flight-frames.csv"), newline="")))
    print(f"== {root}")
    legs = {}
    for r in rows:
        legs.setdefault(r["phase"], []).append(r)
    for leg, rs in legs.items():
        iv = [float(r["interval_ms"]) for r in rs[1:]]
        gu = [float(r["gameupdate_max_ms"]) for r in rs]
        booms = sum(int(r.get("booms") or 0) for r in rs)
        print(f"  {leg:12s} frames={len(rs):5d} booms={booms:3d} mean={sum(iv)/max(1,len(iv)):6.2f} p99={pct(iv,.99):7.2f} max={max(iv or [0]):7.2f} "
              f">25={sum(v>25 for v in iv):3d} >50={sum(v>50 for v in iv):3d} >100={sum(v>100 for v in iv):3d} gameupdate_max={max(gu or [0]):7.2f}")
    cadence_check(rep, legs)
    for leg, rs in legs.items():
        if not leg.endswith("-boom"):
            continue
        print(f"  -- {leg}: worst present within 1 s of each volley")
        times = [float(r["t_ms"]) for r in rs]
        for i, r in enumerate(rs):
            if int(r.get("booms") or 0) == 0:
                continue
            t0 = times[i]
            window = [x for x in rs[i:] if float(x["t_ms"]) - t0 <= 1000]
            worst = max(window, key=lambda x: float(x["interval_ms"]))
            print(f"     t={t0/1000:7.2f}s booms={r['booms']} worst={float(worst['interval_ms']):7.2f} ms at +{(float(worst['t_ms'])-t0):5.0f} ms "
                  f"gameupdate={float(worst['gameupdate_max_ms']):6.2f} gc={worst['gc0']}/{worst['gc1']}/{worst['gc2']} {worst['slow_phases'][:220]}")
    slow_causes(legs)
    lane_starvation(legs)
    slow_recordings(rep, legs)
    phases = os.path.join(rep, "flight-phases.json")
    if os.path.exists(phases):
        for leg in json.load(open(phases)):
            print(f"  -- phases {leg['Leg']}: PhaseMax {json.dumps(leg.get('PhaseMax'))[:600]}")
            for f in (leg.get("Slowest") or [])[:4]:
                print(f"     frame {f['Sequence']} {f['FrameWallMs']:.1f} ms gc={f['Gen0Collections']}/{f['Gen1Collections']}/{f['Gen2Collections']} {json.dumps(f['Phases'])[:400]}")
    ex = os.path.join(rep, "explosions.json")
    if os.path.exists(ex):
        e = json.load(open(ex))
        print(f"  -- explosions: grid {e.get('Grid')}; volleys {len(e.get('Volleys', []))}, fired {sum(v['Fired'] for v in e.get('Volleys', []))}, missed {sum(v['Missed'] for v in e.get('Volleys', []))}")


for arg in sys.argv[1:]:
    summarize(arg)
