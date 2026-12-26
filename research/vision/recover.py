"""Recheck minimap landmarks and ambiguous health bars against the current HUD."""

import math

import cv2 as cv
import numpy as np

from .portrait import ORIGIN


def diamonds(crop):
    # The large base arcs dim late in the match. The offset diamonds remain.
    def count(x, y, enemy, w=11, h=11):
        b, g, r = cv.split(crop[y - h : y + h, x - w : x + w].astype(np.int16))
        return int(
            ((r > 155) & (r - g > 70) & (r - b > 70)).sum()
            if enemy
            else ((r > 155) & (g > 155) & (b > 110)).sum()
        )

    top, bottom = count(224, 51, True), count(180, 370, False)
    if (
        top >= 110
        and bottom >= 150
        and top - count(180, 51, True) > 70
        and bottom - count(224, 370, False) > 70
    ):
        return True
    # At spawn the local arrow may cover the white diamond. Require both
    # broad arcs at their opposite offsets, each stronger than its mirror.
    red = count(224, 37, True, 23, 12)
    white = count(180, 383, False, 23, 12)
    return (
        red >= 450
        and white >= 300
        and red - count(180, 37, True, 23, 12) > 275
        and white - count(224, 383, False, 23, 12) > 130
    )


def short_bar(top, slot):
    """Require a contiguous sliver of saturated red at the bottom of the fill."""
    # Top is the original 1440 x 135 strip at x=240. Detect the spectator offset.
    line = top[0, 52:1380]
    shifted = np.mean((line[:, 2] > 205) & (line[:, 1] < 170)) > 0.8
    run = 0
    for y in range(62, 75):
        x = 1104 + (slot - 6) * 88 + round(26.7 + (74 - y) * 0.17) - 240
        colors = top[y + 9 * int(shifted), x - 4 : x + 5].astype(np.int16)
        red = colors[:, 2] - colors[:, :2].max(axis=1)
        run = run + 1 if np.count_nonzero(red >= 190) >= 2 else 0
        if run >= 2:
            return True
    return False


def confirm(portrait, crop, j, enemies, positions):
    """A weak health bar alone cannot create a location."""
    gray = cv.cvtColor(crop, cv.COLOR_BGR2GRAY)
    peaks = []
    for template in portrait.bank[j, True]:
        _, score, _, (x, y) = cv.minMaxLoc(cv.matchTemplate(gray, template, cv.TM_CCOEFF_NORMED))
        peaks.append((score, x + template.shape[1] // 2, y + template.shape[0] // 2))
    score, x, y = max(peaks)
    if score < 0.72 or math.hypot(x - 202, y - 208) > 193:
        return None
    point = [ORIGIN[0] + x, ORIGIN[1] + y]
    if any(math.dist(p, point) <= 26 for p in positions.values()):
        return None
    v = portrait.evidence(crop, point, j, True, enemies)
    if v and v[0] >= 0.72 and v[1] >= 0.15 and v[2] >= 24:
        return point
    return None


def resolve(reader, portrait, crop, hud, get_top):
    if crop.shape != (405, 405, 3) or crop.dtype != np.uint8:
        raise ValueError("Expected native 1080p crop")
    restored = not hud["hud"] and hud["header"] and not hud["shop"] and diamonds(crop)
    status = dict(hud, hud=hud["hud"] or restored)
    original = reader.step(crop, status)
    check = portrait.check(crop, status, original)
    coords = dict(check["light"])
    weak = []
    if status["hud"]:
        enemies = [p["hero_id"] for p in hud["players"][6:]]
        top = None
        for i, p in enumerate(hud["players"][6:], 6):
            j = p["hero_id"]
            if j is None or p["alive"] is not True or p["bar"] is not None:
                continue
            if top is None:
                top = get_top()
            if not short_bar(top, i):
                continue
            point = confirm(portrait, crop, j, enemies, coords)
            if point:
                coords[str(j)] = point
                weak.append(j)
    return {
        "t": hud["t"],
        "hud": status["hud"],
        "restored": restored,
        "short_bar": weak,
        "removed": check["markers"],
        "positions": coords,
    }
