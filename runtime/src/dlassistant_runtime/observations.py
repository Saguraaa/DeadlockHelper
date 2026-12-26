"""Merge the normalized HUD and portrait streams on a single timeline.

The caller pairs files from one recording. Legacy files do not carry match IDs.
All positions come from the supplied portrait stream, never the old HUD detector.
Samples and overlapping windows share objects and should be treated as read-only.
"""

import hashlib
import json
import math
from collections import deque
from collections.abc import Iterable, Iterator
from pathlib import Path


def _number(value) -> bool:
    return type(value) in (int, float) and math.isfinite(value)


def _track(locked, seen, field):
    if locked is not None and seen is not None and seen != locked:
        raise ValueError(f"Changed {field} within recording")
    return seen if locked is None else locked


class ObservationMerger:
    """Reject a splice or timeline reset instead of mixing observations."""

    def __init__(self):
        self.t = self.frame = -1
        self.team = self.slot = self.match = None
        self.heroes = [None] * 12

    def check(self, row):
        t, frame = row["t"], row["frame"]
        if not _number(t) or t < 0 or t <= self.t:
            raise ValueError("Expected strictly increasing video times")
        if type(frame) is not int or frame <= self.frame:
            raise ValueError("Expected strictly increasing video frame indices")
        self.t, self.frame = t, frame

        self.match = _track(self.match, row.get("match_id"), "match ID")
        team = row["map"]["observer_team"]
        if team not in (0, 2, 3):
            raise ValueError("Unknown observer team")
        self.team = _track(self.team, team or None, "observer team")
        slot = row["self_slot"]
        if slot is not None and (type(slot) is not int or not 0 <= slot < 6):
            raise ValueError("Expected self on the allied side")
        self.slot = _track(self.slot, slot, "self slot")
        if len(row["players"]) != 12:
            raise ValueError("Expected 12 players")
        for i, p in enumerate(row["players"]):
            hero = p["hero_id"]
            if hero is not None and (type(hero) is not int or hero <= 0):
                raise ValueError("Invalid hero ID")
            self.heroes[i] = _track(self.heroes[i], hero, f"hero in slot {i}")
        ids = [j for j in self.heroes if j is not None]
        if len(ids) != len(set(ids)):
            raise ValueError("Duplicate hero ID")

    def merge(self, h: dict, z: dict) -> dict:
        """Merge one fresh HUD message and its same-frame portrait detections in place."""
        self.check(h)
        if not _number(z["t"]) or z["t"] != h["t"] or z.get("frame", h["frame"]) != h["frame"]:
            raise ValueError(f"HUD and portrait times differ at frame {self.frame}")
        self.match = _track(self.match, z.get("match_id"), "match ID")
        if self.match is not None:
            h["match_id"] = self.match
        h["observer_team"] = self.team or 0
        header = h["header"] is True and h["shop"] is False
        if not header:
            h.update(header=False, clock_s=None, clock_text=None, clock_source=None)
        if not header or h["map"]["map_valid"] is not True:
            h["map"] = _empty_map(h["map"])
        h["hud"] = header and z["hud"] is True and (h["hud"] is True or z.get("restored") is True)
        points = z["positions"]
        ids = {str(p["hero_id"]) for p in h["players"] if p["hero_id"] is not None}
        if not isinstance(points, dict) or not points.keys() <= ids:
            raise ValueError(f"Portraits outside current roster at frame {self.frame}")
        for i, p in enumerate(h["players"]):
            if not header:
                h["players"][i] = _unobserved(p)
                continue
            # 先清空初步定位，只有同帧复核后的坐标才能写回。敌人还必须存活且顶栏确认可见。
            p.update(marker=None, observer_xy=None, world_xy=None)
            if not h["hud"] or p["alive"] is not True:
                continue
            if i >= 6 and (p["bar"] is not True or p["visible"] is not True):
                continue
            key = str(p["hero_id"])
            if key in points:
                _position(p, points[key], h["observer_team"])
        return h


def _position(player, point, team):
    # Match FrameReader.Read and MapReader.World, including pixel-centre offsets.
    if (
        not isinstance(point, list)
        or len(point) != 2
        or not all(map(_number, point))
        or not (1496 <= point[0] < 1901 and 645 <= point[1] < 1050)
    ):
        raise ValueError(f"Invalid 1080p minimap point {point!r}")
    px, py = point
    u = (px + 0.5) * 854 / 1920 - 0.5
    v = (py + 0.5) * 480 / 1080 - 0.5
    x, y = round((u - 755.2) * 128, 1), round((379.3 - v) * 128, 1)
    player["marker"] = {"native_x": px, "native_y": py, "x": round(u), "y": round(v), "score": None}
    # 模型使用己方视角的坐标。还原统一世界坐标时，第 3 队视角需绕原点旋转 180 度。
    player["observer_xy"] = [x, y]
    if team:
        player["world_xy"] = [x, y] if team == 2 else [-x, -y]


def _unobserved(player):
    return {k: v if k == "hero_id" else None for k, v in player.items()}


def _empty_map(current):
    return dict(
        current,
        map_valid=False,
        observer_team=0,
        lane_ids=[0] * 3,
        own_wave_progress=[0] * 3,
        own_wave_progress_mask=[False] * 3,
        enemy_wave_progress=[0] * 3,
        enemy_wave_progress_mask=[False] * 3,
        building_alive=[[False] * 4 for _ in range(3)],
        building_mask=[[False] * 4 for _ in range(3)],
        camp_available=[False] * len(current["camp_xy"]),
        camp_mask=[False] * len(current["camp_xy"]),
    )


def iter_observations(hud_path: str | Path, positions_path: str | Path) -> Iterator[dict]:
    """Stream one pair of chronological JSONL files. Do not zip unrelated POVs.

    Restored portraits never promote map masks. Missing or ambiguous
    enemy bars are not used as positive evidence, even with a candidate icon.
    """
    session = ObservationMerger()
    with (
        Path(hud_path).open(encoding="utf-8-sig") as hud,
        Path(positions_path).open(encoding="utf-8-sig") as portraits,
    ):
        for n, (line, z) in enumerate(zip(hud, map(json.loads, portraits), strict=True), 1):
            if "hud_sha256" in z and z["hud_sha256"] != hashlib.sha256(line.encode()).hexdigest():
                raise ValueError(f"HUD fingerprint differs at line {n}")
            yield session.merge(json.loads(line), z)


def _sample(row, tick):
    # At 5 Hz a lag of one full frame means a missing observation. Retain
    # static metadata but no previous clock, life state, positions or masks.
    if tick - row["t"] >= 0.2 - 1e-9:
        row = dict(
            row,
            t=None,
            frame=None,
            hud=False,
            header=False,
            shop=False,
            clock_text=None,
            clock_s=None,
            clock_source=None,
            players=[_unobserved(p) for p in row["players"]],
            map=_empty_map(row["map"]),
        )
    return dict(row, tick_s=tick)


class SampleClock:
    """Half-second samples and public respawn ages for one stream in arrival order."""

    def __init__(self):
        self.session = ObservationMerger()
        self.previous = None
        self.tick = 0.0
        self.dead = set()
        self.returned_at = {}
        self.last_clock = 0

    def push(self, row: dict) -> Iterator[dict]:
        self.session.check(row)
        t = row["t"]
        if self.previous is None:
            self.tick = math.ceil(t * 2) / 2
        # 按半秒对齐 5 Hz 观测，只选采样时刻或更早的画面。滞后至少一帧的观测由 _sample 标记为缺测。
        while self.tick <= t:
            # At .6 the previous .4 observation is eligible for the .5 tick.
            # No pixel or HUD value from .6 can influence that earlier sample.
            source = row if self.tick == t else self.previous
            sample = _sample(source, self.tick)
            self.tick += 0.5
            yield self._with_respawn(sample)
        self.previous = row

    def _with_respawn(self, row: dict) -> dict:
        # The HUD's short "estimate" extrapolates video time even in pauses.
        clock = row.get("clock_s")
        if row.get("clock_source") != "ocr" or not _number(clock) or clock < self.last_clock:
            clock = None
        else:
            self.last_clock = clock
        players = []
        for p in row["players"]:
            hero = p["hero_id"]
            elapsed = None
            # 确认死亡后跨缺测帧保留状态。首次确认复活时，以能读到的比赛时钟为起点，避免把暂停时长算进来。
            if hero is not None and p["alive"] is False:
                self.dead.add(hero)
                self.returned_at.pop(hero, None)
            elif hero is not None and p["alive"] is True:
                if hero in self.dead:
                    self.dead.remove(hero)
                    # A missing start time cannot be inferred from a later frame.
                    if clock is not None:
                        self.returned_at[hero] = clock
                if clock is not None and hero in self.returned_at:
                    elapsed = clock - self.returned_at[hero]
            players.append(dict(p, seconds_since_respawn=elapsed))
        return dict(row, players=players)


def iter_samples(observations: Iterable[dict]) -> Iterator[dict]:
    """Track public respawns across windows using only observed match time."""
    clock = SampleClock()
    for row in observations:
        yield from clock.push(row)


def iter_windows(observations: Iterable[dict]) -> Iterator[tuple[dict, ...]]:
    """Accept raw merged observations, emit 60 samples ending at each whole second."""
    history = deque(maxlen=60)
    for row in iter_samples(observations):
        history.append(row)
        if len(history) == 60 and row["tick_s"] % 1 == 0:
            yield tuple(history)
