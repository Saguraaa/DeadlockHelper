"""Associate current measurements with the active roster and recent sightings."""

import math

MODES = ("baseline", "two_stage", "direct", "joined", "tracked", "fusion")


def original(p):
    m = p["marker"]
    if not m:
        return None
    return (
        (m["native_x"], m["native_y"])
        if "native_x" in m
        else (round((m["x"] + 0.5) * 1920 / 854 - 0.5, 2), round((m["y"] + 0.5) * 2.25 - 0.5, 2))
    )


def decide(players, me, t, boxes, recent):
    # Keep observed positions only. A nearby previous hit may lower the
    # threshold for a weak *current* measurement, never fill a blank frame.
    results = {name: {} for name in MODES}
    # Losing a roster slot invalidates the old identity immediately.
    for who in recent.keys() - {p["hero_id"] for p in players}:
        recent.pop(who)
    for i, p in enumerate(players):
        who = p["hero_id"]
        if who is None or p["alive"] is not True or (i >= 6 and p["bar"] is not True):
            recent.pop(who, None)
            continue
        old = original(p)
        if old:
            results["baseline"][who] = old
        if i == me:
            if old:
                for key in MODES:
                    results[key][who] = old
            continue
        prev = recent.get(who)

        def nearby(x, y, prev=prev):
            if prev is None or t - prev[0] > 0.61:
                return False
            return math.dist((x, y), prev[1]) < 5 + 24 * (t - prev[0])

        # IDs are predicted from the pixels before applying the current roster.
        a = [
            (obj * prob, x, y)
            for j, side, x, y, obj, prob, _ in boxes["two_stage"]
            if j == who and side == int(i >= 6) and prob >= 0.55
        ]
        b = [
            (score, x, y)
            for j, side, x, y, score, _, center in boxes["direct"]
            if j == who and side == int(i >= 6) and center >= 0.12
        ]
        a.sort(reverse=True)
        b.sort(reverse=True)
        if a and a[0][0] >= 0.46:
            results["two_stage"][who] = a[0][1:]
        if b and b[0][0] >= 0.72:
            results["direct"][who] = b[0][1:]
        both = []
        for score, x, y in a:
            other = max((v for v, u, w in b if math.hypot(x - u, y - w) <= 6), default=0.0)
            if score >= 0.52 or (other >= 0.70 and score >= 0.27):
                both.append((score + 0.20 * other, x, y))
        for score, x, y in b:
            if score >= 0.94 and not any(math.hypot(x - u, y - v) < 6 for _, u, v in both):
                both.append((score * 0.68, x, y))
        if both:
            results["joined"][who] = max(both)[1:]
        trace = [(score + (0.32 if nearby(x, y) else 0), x, y) for score, x, y in both]
        trace.extend((score + 0.24, x, y) for score, x, y in a if score >= 0.20 and nearby(x, y))
        trace.extend(
            (score * 0.65 + 0.22, x, y) for score, x, y in b if score >= 0.5 and nearby(x, y)
        )
        if old and nearby(*old) and p["marker"]["score"] >= 0.61:
            trace.append((0.54, *old))
        if trace:
            score, x, y = max(trace)
            if not (prev and t - prev[0] <= 0.61 and not nearby(x, y) and score < 0.94):
                results["tracked"][who] = (x, y)
                recent[who] = (t, (x, y))
        # Retain the conservative template measurement on frames where the
        # network abstains. Never use this fallback to initialize a track.
        pred = results["tracked"].get(who)
        if old and (not pred or p["marker"]["score"] >= 0.65):
            results["fusion"][who] = old
        elif pred:
            results["fusion"][who] = pred
    return results
