"""Match fresh minimap texture close to recent trusted detections.

Use an Online instance for one match. Only baseline/network agreements create
templates. Recovery decisions never train the templates or advance the track.
"""

import math
from collections import defaultdict

import cv2 as cv
import numpy as np

ORIGIN = (1496, 645)


def _features(tile):
    gray = cv.cvtColor(tile, cv.COLOR_BGR2GRAY)
    hp = cv.addWeighted(gray, 1.25, cv.GaussianBlur(gray, (7, 7), 1.5), -1.25, 128.0)
    return np.dstack([cv.GaussianBlur(tile, (3, 3), 0.61), hp])


def _template(tiles):
    median = np.median(np.stack(tiles), axis=0).astype(np.uint8)
    feat = _features(median)[2:23, 2:23]
    b, g, _r, h = cv.split(feat.astype(np.float32))
    # Exclude dark backgrounds and solid red structure icons from the support.
    w = np.clip((g + b - 70) / 180, 0.0, 1.0) * 0.68 + np.minimum(abs(h - 128) / 60, 1.0) * 0.32
    yy, xx = np.mgrid[-10:11, -10:11]
    idx = np.flatnonzero((w > 0.18) & ((xx + yy) % 2 == 0) & (np.hypot(xx, yy) <= 10.3))
    if len(idx) < 18:
        return None
    idx = idx[w.flat[idx].argsort()[-76:]]
    return yy.flat[idx], xx.flat[idx], feat.reshape(-1, 4)[idx]


def _scores(feat, ys, xs, tpl):
    dy, dx, pattern = tpl
    v = feat[ys[:, None] + dy, xs[:, None] + dx]
    d = cv.absdiff(v, np.broadcast_to(pattern[None], v.shape))
    diff = cv.transform(d, np.float32([[0.24, 0.30, 0.22, 0.24]]))
    return 1.0 - np.minimum(diff, 60).mean(axis=1) / 60.0


class Online:
    def __init__(self):
        self.banks = defaultdict(list)
        self.templates = {}
        self.previous = {}
        self.last_time = None

    def _learn(self, tile, j, location):
        bank = self.banks[j]
        if len(bank) >= 21:
            return
        x = round(location[0]) - ORIGIN[0]
        y = round(location[1]) - ORIGIN[1]
        patch = tile[y - 16 : y + 17, x - 16 : x + 17]
        if patch.shape != (33, 33, 3):
            return
        if bank:
            a = _features(patch)[4:-4, 4:-4, 3]
            b = _features(bank[0])[4:-4, 4:-4, 3]
            _, score, _, (u, v) = cv.minMaxLoc(cv.matchTemplate(a, b, cv.TM_CCOEFF_NORMED))
            if score < 0.36:
                return
            patch = patch[v : v + 25, u : u + 25]
        else:
            patch = patch[4:-4, 4:-4]
        bank.append(patch.copy())
        if len(bank) in (3, 7, 13, 21):
            self.templates[j] = _template(bank)

    @staticmethod
    def _search(tile, tpl, previous, dt):
        x = round(previous[0]) - ORIGIN[0]
        y = round(previous[1]) - ORIGIN[1]
        radius = 6
        span = radius + 15
        if x < span or y < span or x + span >= tile.shape[1] or y + span >= tile.shape[0]:
            return None
        patch = tile[y - span : y + span + 1, x - span : x + span + 1]
        feat = _features(patch)
        red = cv.inRange(cv.cvtColor(patch, cv.COLOR_BGR2HSV), (0, 120, 150), (12, 255, 255))
        density = cv.blur(red, (23, 23))
        texture = cv.blur(cv.absdiff(feat[:, :, 3], 128), (15, 15))
        ys, xs = np.where((density > 18) & (texture > 24))
        inside = (xs - span) ** 2 + (ys - span) ** 2 <= radius**2
        ys, xs = ys[inside], xs[inside]
        if not len(xs):
            return None
        scores = _scores(feat, ys, xs, tpl)
        ix = int(np.argmax(scores))
        score = float(scores[ix])
        if score < 0.26 + 0.05 * dt:
            return None
        point = [int(x + xs[ix] - span + ORIGIN[0]), int(y + ys[ix] - span + ORIGIN[1])]
        # Search a wider area than the admissible displacement. If the best
        # fresh match is farther out, reject rather than snap to the edge.
        if math.dist(point, previous) > 3.5:
            return None
        return [*point, score]

    def step(self, crop, status, base):
        t = status["t"]
        if base["t"] != t:
            raise ValueError("Unaligned HUD and minimap")
        if self.last_time is not None and (t <= self.last_time or t - self.last_time > 0.61):
            self.previous.clear()
        self.last_time = t
        if not status["hud"] or not base["hud"]:
            self.previous.clear()
            return {}
        visible = {
            p["hero_id"]
            for p in status["players"][6:]
            if p["hero_id"] is not None and p["alive"] is True and p["bar"] is True
        }.intersection(base["visible"])
        self.previous = {
            j: p for j, p in self.previous.items() if j in visible and t - p[0] <= 0.61
        }
        methods = base["outputs"]
        recovered = {}
        for j in visible:
            k = str(j)
            old = methods["baseline"].get(k)
            new = methods["two_stage"].get(k)
            if old and new and math.dist(old, new) <= 4:
                self._learn(crop, j, old)
            observed = methods["fusion"].get(k)
            if observed:
                self.previous[j] = (t, observed)
                continue
            tpl = self.templates.get(j)
            if tpl is None or j not in self.previous:
                continue
            last, prior = self.previous[j]
            item = self._search(crop, tpl, prior, t - last)
            if item:
                recovered[j] = item
        return recovered
