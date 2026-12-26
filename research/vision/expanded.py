"""Check larger portraits when minimap landmarks restore a readable HUD."""

import csv
import math

import cv2 as cv
import numpy as np

from . import TEMPLATES, load_icon
from .portrait import ORIGIN


class Expanded:
    def __init__(self):
        with (TEMPLATES / "heroes.tsv").open(encoding="utf-8-sig") as stream:
            self.assets = {
                int(r["hero_id"]): r["asset"] for r in csv.DictReader(stream, delimiter="\t")
            }
        self.bank = {}
        angles = np.arange(32) * np.pi / 16
        radius = np.arange(13, 18)[:, None]
        self.rx = np.rint(np.cos(angles) * radius).astype(int)
        self.ry = np.rint(np.sin(angles) * radius).astype(int)

    def icon(self, hero, enemy):
        if (hero, enemy) not in self.bank:
            raw = load_icon(self.assets[hero])
            icon = cv.resize(raw, (28, 28), interpolation=cv.INTER_AREA)
            a = icon[:, :, 3:4] / 255
            bg = (4, 6, 224) if enemy else (222, 245, 249)
            rgb = np.uint8(np.clip(icon[:, :, :3] * 1.26 - 12, 0, 255) * a + (1 - a) * bg)
            self.bank[hero, enemy] = cv.cvtColor(rgb[2:-2, 2:-2], cv.COLOR_BGR2GRAY)
        return self.bank[hero, enemy]

    def check(self, image, hud, result):
        if result["t"] != hud["t"]:
            raise ValueError("Not the same observation")
        if not result["restored"] or not result["hud"] or not hud["header"] or hud["shop"]:
            return {}
        roster = [p["hero_id"] for p in hud["players"]]
        if None in roster or hud["self_slot"] is None:
            return {}
        gray = cv.cvtColor(image, cv.COLOR_BGR2GRAY)
        candidates = []
        for i, p in enumerate(hud["players"]):
            hero = roster[i]
            enemy = i >= 6
            if (
                i == hud["self_slot"]
                or str(hero) in result["positions"]
                or p["alive"] is not True
                or (enemy and p["bar"] is not True)
            ):
                continue
            template = self.icon(hero, enemy)
            response = cv.matchTemplate(gray, template, cv.TM_CCOEFF_NORMED)
            _, score, _, (u, v) = cv.minMaxLoc(response)
            x, y = u + 12, v + 12
            if (
                score < 0.76
                or min(x, y, 404 - x, 404 - y) < 17
                or math.hypot(x - 202, y - 208) > 193
            ):
                continue
            # Avoid duplicate peak assignments and a near tie with another identity.
            response[max(0, v - 16) : v + 17, max(0, u - 16) : u + 17] = -1.0
            if score - cv.minMaxLoc(response)[1] < 0.1:
                continue
            local = gray[y - 15 : y + 15, x - 15 : x + 15]
            rivals = roster[6:] if enemy else roster[:6]
            if any(
                score
                - cv.minMaxLoc(cv.matchTemplate(local, self.icon(j, enemy), cv.TM_CCOEFF_NORMED))[1]
                < 0.15
                for j in rivals
                if j != hero
            ):
                continue
            ring = image[y + self.ry, x + self.rx].astype(np.int16)
            b, g, r = cv.split(ring)
            edge = (
                ((r > 110) & (r - g > 43) & (r - b > 50))
                if enemy
                else ((b > 123) & (g > 169) & (r > 175))
            )
            if np.count_nonzero(edge.sum(axis=0) >= 2) < 24:
                continue
            candidates.append((str(hero), [x + ORIGIN[0], y + ORIGIN[1]]))
        # If two new hypotheses overlap, neither is a separated portrait.
        all_points = [*result["positions"].items(), *candidates]
        return {
            j: p
            for j, p in candidates
            if all(k == j or math.dist(p, q) > 32 for k, q in all_points)
        }
