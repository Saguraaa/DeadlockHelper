"""Check a current-frame sprite against the roster."""

import csv
import math

import cv2 as cv
import numpy as np

from . import TEMPLATES, load_icon

ORIGIN = (1496, 645)


def make_bank():
    bank = {}
    with (TEMPLATES / "heroes.tsv").open(encoding="utf-8-sig") as f:
        for row in csv.DictReader(f, delimiter="\t"):
            original = load_icon(row["asset"])
            for side, color in [(True, (4, 6, 224)), (False, (222, 245, 249))]:
                templates = []
                for size in (22, 23):
                    card = cv.resize(original, (size, size), interpolation=cv.INTER_AREA)
                    alpha = card[:, :, 3:4] / 255
                    rgb = np.uint8(
                        np.clip(card[:, :, :3] * 1.26 - 12, 0, 255) * alpha + (1 - alpha) * color
                    )
                    templates.append(cv.cvtColor(rgb[2:-2, 2:-2], cv.COLOR_BGR2GRAY))
                bank[int(row["hero_id"]), side] = templates
    return bank


def maxfit(gray, templates):
    shape = gray.shape[0]
    out = (-1.0, 0.0, 0.0)
    for icon in templates:
        a = cv.matchTemplate(gray, icon, cv.TM_CCOEFF_NORMED)
        _, v, _, (u, w) = cv.minMaxLoc(a)
        off = (shape - icon.shape[0]) / 2
        if v > out[0]:
            out = (round(v, 4), u - off, w - off)
    return out


class Portrait:
    def __init__(self):
        self.bank = make_bank()
        self.trusted = {}
        angle = np.arange(32) * np.pi / 16
        radius = np.arange(9, 15)[:, None]
        self.dy = (14 + np.rint(np.sin(angle) * radius)).astype("int32")
        self.dx = (14 + np.rint(np.cos(angle) * radius)).astype("int32")

    def evidence(self, im, position, who, enemy, others):
        x = round(position[0]) - ORIGIN[0]
        y = round(position[1]) - ORIGIN[1]
        # The outermost ring sample uses radius 14. Do not demand an unused
        # fifteenth pixel, or treat an unavailable border as negative evidence.
        patch = im[max(y - 14, 0) : y + 15, max(x - 14, 0) : x + 15]
        if patch.shape != (29, 29, 3):
            return None
        gray = cv.cvtColor(patch, cv.COLOR_BGR2GRAY)
        fit, dx, dy = maxfit(gray[1:-1, 1:-1], self.bank[who, enemy])
        rival = max(
            (
                maxfit(gray[1:-1, 1:-1], self.bank[other, enemy])[0]
                for other in others
                if other is not None and other != who
            ),
            default=-1.0,
        )
        pixels = patch[self.dy, self.dx].astype(np.int16)
        b, g, r = pixels[:, :, 0], pixels[:, :, 1], pixels[:, :, 2]
        color = (
            ((r > 110) & (r - g > 43) & (r - b > 50))
            if enemy
            else ((b > 123) & (g > 169) & (r > 175))
        )
        support = int((color.sum(0) >= 2).sum())
        inner = gray[6:23, 6:23]
        noise = round(float(cv.absdiff(inner, cv.GaussianBlur(inner, (3, 3), 0.88)).mean()), 2)
        core = patch[6:23, 6:23]
        light = int(((core[:, :, 0] > 110) & (core[:, :, 1] > 110)).sum())
        dark = int((inner < 60).sum())
        rgb = core.astype(np.int16)
        chromatic = int((np.ptp(rgb, axis=2) > 35).sum())
        vivid_red = int(((rgb[:, :, 2] - rgb[:, :, :2].max(axis=2)) > 160).sum())
        blue = int(((patch[:, :, 0].astype(np.int16) - patch[:, :, 2]) > 65).sum())
        return [
            fit,
            round(fit - rival, 4),
            support,
            noise,
            light,
            dark,
            dx,
            dy,
            chromatic,
            vivid_red,
            blue,
        ]

    @staticmethod
    def reject(v):
        fit, margin, ring, detail, _light, dark, _dx, _dy = v[:8]
        # Negative identity margin plus weak texture, broken rim around line
        # markers, or very flat artwork. Reject, never relabel to another ID.
        return (margin < -0.08 and fit < 0.56) or (
            fit < 0.54
            and (detail < 12 or ring < 15 or (ring <= 19 and (detail < 16 or dark > 160)))
        )

    @staticmethod
    def marker(v, enemy):
        # Only consider a low-confidence candidate already rejected by the
        # stricter guard. White dots sit on dark lanes with very little colour.
        # A muted red icon lacks the vivid red border of an opposing portrait.
        _fit, margin, ring, _detail, light, dark, _, _, chromatic, vivid_red, blue = v
        if not enemy:
            return dark >= 150 and chromatic < 60 and ring < 22
        # A blue objective icon can occlude a real portrait.
        return (
            blue < 20
            and ring < 16
            and ((light < 25 and vivid_red < 5) or (dark >= 150 and chromatic < 100 and margin < 0))
        )

    def check(self, im, status, original):
        if status["t"] != original["t"]:
            raise ValueError("Mismatched observation")
        if not status["hud"] or not original["hud"]:
            self.trusted.clear()
            return {
                "t": status["t"],
                "hud": False,
                "positions": {},
                "reasons": {},
                "rejected": {},
                "markers": [],
                "light": {},
            }
        roster = [p["hero_id"] for p in status["players"]]
        active = {
            str(p["hero_id"]): i
            for i, p in enumerate(status["players"])
            if p["hero_id"] is not None and p["alive"] is True and (i < 6 or p["bar"] is True)
        }
        points = {j: p for j, p in original["positions"].items() if j in active}
        t = status["t"]
        self.trusted = {
            j: a for j, a in self.trusted.items() if j in active and 0 < t - a[0] <= 0.61
        }
        kept = {}
        rejected = {}
        supported = []
        markers = []
        for j, p in points.items():
            i = active[j]
            if i != status["self_slot"] and all(
                k == j or math.dist(q, p) > 26 for k, q in points.items()
            ):
                v = self.evidence(im, p, int(j), i >= 6, roster[6:] if i >= 6 else roster[:6])
                if v is not None:
                    if self.reject(v):
                        previous = self.trusted.get(j)
                        # Only restore a current measurement near a recent,
                        # independently matched portrait. Never extend that match.
                        if previous is None or math.dist(p, previous[1]) > 4 + 16 * (
                            t - previous[0]
                        ):
                            rejected[j] = v
                            if self.marker(v, i >= 6):
                                markers.append(j)
                            continue
                        supported.append(j)
                    elif v[0] >= 0.56 and v[1] >= 0.10 and v[2] >= 20:
                        self.trusted[j] = (t, p)
            kept[j] = p
        return {
            "t": status["t"],
            "hud": True,
            "positions": kept,
            "reasons": {j: v for j, v in original["reasons"].items() if j in kept},
            "rejected": rejected,
            "supported": supported,
            "markers": markers,
            "light": {j: p for j, p in points.items() if j not in markers},
        }
