"""Verify current enemy positions using portrait texture and color."""

import csv
import math

import cv2 as cv
import numpy as np

from . import TEMPLATES, load_icon


def combine(peaks):
    # Adjacent phase estimates support the same centre. Otherwise use
    # the stronger observation with a reduced score.
    a, b = sorted(peaks, key=lambda p: -p[2])
    if math.dist(a[:2], b[:2]) > 6:
        return a[:2], round(a[2] / 2, 5)
    return [(a[0] + b[0]) / 2, (a[1] + b[1]) / 2], round((a[2] + b[2]) / 2, 5)


class Check:
    def __init__(self):
        self.icons = {}
        with (TEMPLATES / "heroes.tsv").open(encoding="utf-8-sig") as f:
            for r in csv.DictReader(f, delimiter="\t"):
                icon = load_icon(r["asset"])
                templates = []
                for size in (22, 23):
                    small = cv.resize(icon, (size, size), interpolation=cv.INTER_AREA)
                    alpha = small[:, :, 3:4] / 255
                    bgr = np.uint8(
                        np.clip(small[:, :, :3] * 1.25 - 9, 0, 255) * alpha
                        + (1 - alpha) * [2, 6, 225]
                    )
                    templates.append(cv.cvtColor(bgr[3:-3, 3:-3], cv.COLOR_BGR2GRAY))
                self.icons[r["hero_id"]] = templates

    def texture(self, im, who, p):
        x, y = round(p[0]) - 1496, round(p[1]) - 645
        patch = im[max(y - 13, 0) : y + 14, max(x - 13, 0) : x + 14]
        if patch.shape[:2] != (27, 27):
            return [0.0, 0, 0]
        gray = cv.cvtColor(patch, cv.COLOR_BGR2GRAY)
        score = max(
            cv.minMaxLoc(cv.matchTemplate(gray, t, cv.TM_CCOEFF_NORMED))[1] for t in self.icons[who]
        )
        b, g, r = cv.split(patch[5:-5, 5:-5].astype(np.int16))
        light = ((b > 115) & (g > 115)).sum()
        red = ((r > 120) & (r - b > 60) & (r - g > 45)).sum()
        return [round(score, 4), int(light), int(red)]

    def step(self, im, base, scan):
        if not base["hud"]:
            return {}
        out = {}
        for who in map(str, base["visible"]):
            first = base["outputs"]["fusion"].get(who)
            d = {}
            if first:
                d["old"] = self.texture(im, who, first)
            if who in scan["peaks"]:
                p, s = combine(scan["peaks"][who])
                d["new"] = [p, s, *self.texture(im, who, p)]
            if d:
                out[who] = d
        return out
