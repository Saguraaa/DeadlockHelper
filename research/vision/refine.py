"""Fuse current observations and keep short-lived tracks of confirmed identities."""

import math
from dataclasses import dataclass


@dataclass(frozen=True)
class Config:
    high: float = 0.49
    weak: float = 0.09
    repeat: float = 0.26
    use_history: bool = True
    use_online: bool = True
    filter_old: bool = True


def structure(corr, bright, red):
    return (corr < 0.31 and red >= 100 and bright < 68) or (corr < 0.25 and bright < 14)


class Refine:
    def __init__(self, cfg=Config()):
        self.cfg = cfg
        self.confirmed = {}
        self.raw = {}
        self.last = None

    def step(self, base, appearance, online):
        t = base["t"]
        cfg = self.cfg
        assert t == appearance["t"]
        if self.last is not None and t <= self.last:
            raise ValueError("Not a chronological observation")
        if self.last is None or t - self.last > 0.61 or not base["hud"] or not cfg.use_history:
            self.confirmed.clear()
            self.raw.clear()
        self.last = t
        if not base["hud"]:
            return {}, {}
        keys = set(map(str, base["visible"]))
        self.confirmed = {j: h for j, h in self.confirmed.items() if j in keys and t - h[0] <= 0.61}
        prev = self.raw
        self.raw = {}
        old = base["outputs"]["fusion"]
        results = {j: xy for j, xy in old.items() if j not in keys and int(j) in base["roster"][:6]}
        reasons = {}

        def recent(j, point):
            if j not in self.confirmed:
                return False
            when, p = self.confirmed[j]
            return math.dist(point, p) < 3.8 + 21 * (t - when)

        queue = []
        for j in sorted(keys):
            obs = appearance["evidence"].get(j, {})
            if j in old and (not cfg.filter_old or not structure(*obs["old"])):
                # Keep the first version on trusted measurements.
                results[j] = old[j]
                reasons[j] = "first"
                continue
            if "new" in obs:
                point, score, corr, light, red = obs["new"]
                prior = recent(j, point)
                consistent = j in prev and math.dist(point, prev[j]) < 8
                if red >= 8 and corr >= 0.16 and not structure(corr, light, red):
                    if score >= cfg.repeat:
                        self.raw[j] = point
                    hit = None
                    if prior and score >= cfg.weak:
                        hit = "recent"
                    elif score >= cfg.high and corr >= 0.24:
                        hit = "strong"
                    elif consistent and score >= cfg.repeat:
                        hit = "repeated"
                    if hit and (prior or j not in self.confirmed or score > 0.72):
                        queue.append((score + (0.3 if prior else 0), j, point, hit))
            if cfg.use_online and cfg.use_history and j in online and recent(j, online[j][:2]):
                queue.append((online[j][2] + 0.25, j, online[j][:2], "template"))
        for score, j, point, reason in sorted(queue, reverse=True):
            if j in results:
                continue
            if any(math.dist(point, p) < 5 for p in results.values()):
                continue
            results[j] = point
            reasons[j] = reason
        for j, reason in reasons.items():
            # Do not chain low-score observations without a fresh anchor.
            if reason in ("strong", "first", "repeated"):
                self.confirmed[j] = (t, results[j])
        return results, reasons
