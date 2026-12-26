"""Versioned ST inference. No replay labels or training checkout at runtime."""

from __future__ import annotations

import hashlib
import importlib.abc
import importlib.util
import io
import json
import math
import re
from contextlib import contextmanager, nullcontext
from pathlib import Path

import numpy as np
import torch

from .models import A1_ID, A2_ID, MODEL_IDS

MODEL_ID = A1_ID
PACKAGE = Path(__file__).resolve().parents[3] / "artifacts/model" / MODEL_ID
A2_PACKAGE = PACKAGE.parent / A2_ID
SOURCE_SHA = "5cfbfd59874da3e3be4a1da8f7a67fbac88408f93c0f5ece7fb212b633d9b1a3"
WEIGHTS_SHA = "cc4b62e069a8751854a39aab215bb4672553b7890a19321f67086055fd24abb5"
MANIFEST_SHA = "0034da139508de2c2a2929369de71d2ac5ed2a1252d71f0aecaacb61b84bbf69"
A2_WEIGHTS_SHA = "bc6f7fd81f2476dc33a97a0e0b57ed9d7e9722e0e4f97c5ac8f8fa2966e7e51e"
A2_MANIFEST_SHA = "1005c5955c09745614507f09b99d0d897e447900e2581fc4664066c82ab796ca"
CALIBRATION_SHA = "9690534b52eba986873c3c00800cd0e8176a576773cdaa7ebf97ac3595fad18e"
SIDE = 64
EXTENT = 12_000
TICKS = 60
# Team 2 lanes 1/4/6. Columns are own/enemy guardians, own/enemy walkers.
_BUILDINGS = np.array(
    [
        [[-8192, -1856], [-7040, 1984], [-6272, -4736], [-5416, 5024]],
        [[0, -1792], [0, 1792], [-1288, -3472], [1288, 3472]],
        [[7040, -1984], [8128, 1856], [5628, -5060], [6443.9375, 4776.375]],
    ]
)
LANES = {2: (1, 4, 6), 3: (6, 4, 1)}
_SOULS = re.compile(r"[1-9][0-9]{2}|[1-9]\.?[0-9]k")


def verified(path: Path, digest: str) -> bytes:
    data = path.read_bytes()
    if hashlib.sha256(data).hexdigest() != digest:
        raise ValueError(f"Unexpected ST file version: {path.name}")
    return data


class _Definition(importlib.abc.SourceLoader):
    """Use only the pinned source bytes, ignoring Python caches and the import path."""

    def __init__(self, package):
        self.package = package

    def get_filename(self, fullname):
        return str(self.package / "st_model.py")

    def get_data(self, path):
        return verified(Path(path), SOURCE_SHA)


def _calibration(data: bytes) -> tuple[float, float]:
    record = json.loads(data)
    if (
        record.get("model_sha256") != A2_WEIGHTS_SHA
        or record.get("horizon_s") != 30
        or record.get("transform") != "sigmoid(a * risk_logit + b)"
        or not all(
            type(record.get(k)) in (float, int) and math.isfinite(record[k]) for k in ("a", "b")
        )
        or record["a"] <= 0
    ):
        raise ValueError("Incompatible A2 calibration")
    return record["a"], record["b"]


def _load(model_id=MODEL_ID):
    if model_id not in MODEL_IDS.values():
        raise ValueError(f"Unsupported ST model: {model_id}")
    a2 = model_id == A2_ID
    package = A2_PACKAGE if a2 else PACKAGE
    mode = "A2" if a2 else "A1"
    weights = verified(package / "model.pt", A2_WEIGHTS_SHA if a2 else WEIGHTS_SHA)
    checkpoint = torch.load(io.BytesIO(weights), map_location="cpu", weights_only=True)
    # 校验权重所属训练阶段和观测协议。A1、A2 即使张量维度兼容，启用的地图特征和训练范围仍有区别。
    expected = {
        "kind": "defense",
        "protocol": "v2-fight-site",
        "mode": mode,
        "epoch": 19 if a2 else 11,
        "version": 2,
        "manifest_sha256": A2_MANIFEST_SHA if a2 else MANIFEST_SHA,
    }
    scope = checkpoint["scope"]
    if (
        any(checkpoint.get(k) != v for k, v in expected.items())
        or scope["observation_version"] != 2
        or scope["supervision_version"] != 2
        or scope["hero_map"] is not True
        or (scope.get("map_version") != "map-v1" if a2 else "map_version" in scope)
    ):
        raise ValueError("Incompatible ST feature contract")
    loader = _Definition(package)
    spec = importlib.util.spec_from_loader("_dlassistant_st_" + mode.lower(), loader)
    module = importlib.util.module_from_spec(spec)
    loader.exec_module(module)
    model = module.STDefense().float()
    model.configure(mode)
    model.load_state_dict(checkpoint["model"], strict=True)
    return model.eval()


def _souls(text):
    if not isinstance(text, str) or not _SOULS.fullmatch(text):
        return None
    return float(text[:-1]) * 1000 if text.endswith("k") else float(text)


def _grid(heroes, mask, buildings, building_mask, team, observer):
    """Both models use count maps for heroes and binary landmark occupancy."""
    # 每帧 11 层依次为双方兵线、四类建筑、营地、保留层、己方英雄、可见敌人和敌人旧点。
    # 单独记录每层的有效性，使模型能区分观测为空和观测缺失。
    grid = np.zeros((TICKS, 11, SIDE, SIDE), np.float32)
    valid = np.zeros((TICKS, 11), bool)
    landmarks = _BUILDINGS if team == 2 else -_BUILDINGS[::-1, [1, 0, 3, 2]]
    pixels = np.floor((landmarks * (1, -1) + EXTENT) * (SIDE / (2 * EXTENT))).astype(int)
    valid[:, 2:6] = building_mask.any(axis=1)
    frame, lane, building = np.nonzero(buildings & building_mask)
    col, row = pixels[lane, building].T
    grid[frame, building + 2, row, col] = 1

    xy = heroes[..., :2]
    located = mask[..., :2].all(axis=-1) & (np.abs(xy) <= EXTENT).all(axis=-1)
    dead = mask[..., 5] & (heroes[..., 5] == 0)
    origin = (located[:, observer] & ~dead[:, observer])[:, None]
    visible = heroes[:, 6:, 6] == 1
    enemy_known = dead[:, 6:] | mask[:, 6:, 6]
    # Preserve multiple heroes occupying one cell. Layer 10 contains only
    # known historical positions, never an estimate of current movement.
    for layer, offset, present, known in (
        (8, 0, ~dead[:, :6], dead[:, :6] | located[:, :6]),
        (9, 6, ~dead[:, 6:] & visible, enemy_known),
        (10, 6, ~dead[:, 6:] & ~visible, enemy_known),
    ):
        evidence = origin & known
        position = located[:, offset : offset + 6]
        valid[:, layer] = (evidence & (~present | position)).any(axis=1)
        frame, slot = np.nonzero(evidence & present & position)
        points = xy[frame, offset + slot] * np.array([1, -1], np.float32)
        cells = (points + EXTENT) * (SIDE / (2 * EXTENT))
        col, row = np.floor(cells).astype(int).clip(0, SIDE - 1).T
        np.add.at(grid[:, layer], (frame, row, col), 1)
    return grid, valid


def _pack(heroes, mask, buildings, building_mask, frames, team, observer, *, map_v1=None):
    grid, grid_mask = _grid(heroes, mask, buildings, building_mask, team, observer)
    if map_v1 is not None:
        from .map_v1 import paint

        paint(grid, grid_mask, map_v1, team, _BUILDINGS, EXTENT)
    normalized = heroes.copy()
    normalized[..., :2] /= EXTENT
    return {
        "heroes": normalized,
        "hero_mask": mask,
        "grid": grid,
        "grid_mask": grid_mask,
        "frame_mask": frames,
        "observer_index": np.int64(observer),
    }


def _read_heroes(players, heroes, mask, observer_present):
    souls = [_souls(p["souls_text"]) for p in players[:6]]
    # 以己方六人的平均经济为基准。缺少任意一人的读数时整队跳过此特征，以免改变比较基准。
    if None not in souls:
        mean = sum(souls) / 6
        heroes[:6, 3] = (np.asarray(souls) - mean) / max(1, mean)
        mask[:6, 3] = True
    for j, p in enumerate(players):
        enemy = j >= 6
        alive = p["alive"]
        heroes[j, 4] = enemy
        heroes[j, 8] = p["hero_id"]
        mask[j, 4] = mask[j, 8] = True
        if alive is None:
            continue
        if type(alive) is not bool:
            raise ValueError("Invalid public life flag")
        heroes[j, 5] = alive
        mask[j, 5] = True
        health = p["allied_health"]
        if not enemy and health is not None:
            if not 0 <= health <= 1:
                raise ValueError("Invalid health fraction")
            heroes[j, 2] = health
            mask[j, 2] = True
        if not alive:
            mask[j, 6] = True
            continue
        elapsed = p.get("seconds_since_respawn")
        if elapsed is not None:
            if elapsed < 0 or not math.isfinite(elapsed):
                raise ValueError("Invalid respawn clock")
            heroes[j, 9] = elapsed
            mask[j, 9] = True

        xy = p["observer_xy"]
        if enemy:
            # Visibility is independent of the icon reader finding a coordinate.
            # 敌方的可见性来自顶栏，坐标来自头像识别。两项独立记录，避免把未识别到的位置当成视野丢失。
            if type(p["bar"]) is not bool or p["visible"] is not p["bar"]:
                continue
            mask[j, 6] = True
            if p["bar"] is not True:
                continue
            heroes[j, 6] = 1
        if xy is None:
            continue
        if len(xy) != 2 or not all(math.isfinite(v) and abs(v) <= EXTENT for v in xy):
            raise ValueError("Invalid observer-space position")
        heroes[j, 6] = 1
        mask[j, 6:8] = True
        if observer_present:
            heroes[j, :2] = xy
            mask[j, :2] = True


def _history(window, heroes, mask, frames, observer):
    """Replay only sightings inside this window, without altering current HUD positions."""
    previous = {}
    for k, source in enumerate(window):
        if not frames[k] or not source["hud"]:
            previous.clear()
            continue
        t = source["t"]
        for j in range(6, 12):
            if not heroes[k, j, 5] or not mask[k, j, 6]:
                # Death, unknown life and unknown visibility break the evidence chain.
                previous.pop(j, None)
                continue
            if heroes[k, j, 6]:
                # A bar with an unreadable icon has no current position. It
                # must never be painted as a last-seen enemy on this frame.
                if mask[k, j, 0]:
                    previous[j] = k
                continue
            if j not in previous:
                continue
            # 只在确认敌人已离开视野时沿用最后一次可见坐标。若重生距今比该坐标的年龄还短，旧点属于上一次生命。
            last = previous[j]
            age = t - window[last]["t"]
            if mask[k, j, 9] and heroes[k, j, 9] < age:
                # An explicit respawn timer can rule out an older sighting.
                previous.pop(j)
                continue
            heroes[k, j, 7] = age
            mask[k, j, 7] = True
            if mask[k, observer, 0]:
                heroes[k, j, :2] = heroes[last, j, :2]
                mask[k, j, :2] = True


def prepare(window, *, a2=False):
    """Encode one chronological HUD window, with no mutation or future lookups."""
    if len(window) != TICKS:
        raise ValueError("ST requires exactly 60 half-second samples")
    last = window[-1]
    team = last["observer_team"]
    slot = last["self_slot"]
    ids = [p["hero_id"] for p in last["players"]]
    if (
        team not in LANES
        or type(slot) is not int
        or not 0 <= slot < 6
        or len(ids) != 12
        or len(set(ids)) != 12
        or not all(type(i) is int and 0 < i < 1024 for i in ids)
    ):
        raise ValueError("Current observer or roster is incomplete")
    # 与训练时保持一致，己方在前，双方各按英雄 ID 排序。同步换算本人索引，供分类头取出目标玩家的表示。
    order = sorted(range(12), key=lambda i: (i >= 6, ids[i]))
    observer = order.index(slot)
    heroes = np.zeros((TICKS, 12, 10), np.float32)
    mask = np.zeros_like(heroes, bool)
    buildings = np.zeros((TICKS, 3, 4), bool)
    building_mask = np.zeros_like(buildings)
    frames = np.zeros(TICKS, bool)
    maps = [None] * TICKS
    for k, source in enumerate(window):
        # 输入固定为 [60 帧, 12 名英雄, 10 个特征]。缺测时保留原时间位置，帧掩码与各字段掩码分别生效。
        if source["tick_s"] != last["tick_s"] - (TICKS - 1 - k) * 0.5:
            raise ValueError("Irregular sample timeline")
        if source["t"] is None or not source["header"] or source["shop"]:
            continue
        players = source["players"]
        current = [p["hero_id"] for p in players]
        if source["self_slot"] is None or None in current:
            continue
        if (
            current != ids
            or source["self_slot"] != slot
            or source["observer_team"] not in (0, team)
        ):
            raise ValueError("Changed observer or roster inside ST window")
        frames[k] = True
        me = players[slot]
        present = source["hud"] and me["alive"] is True and me["observer_xy"] is not None
        _read_heroes([players[i] for i in order], heroes[k], mask[k], present)
        m = source["map"]
        if m["map_valid"] and m["observer_team"]:
            if m["observer_team"] != team or tuple(m["lane_ids"]) != LANES[team]:
                raise ValueError("Inconsistent map orientation")
            maps[k] = m
            for target, key in ((buildings, "building_alive"), (building_mask, "building_mask")):
                bits = np.asarray(m[key])
                if bits.shape != (3, 4) or bits.dtype != bool:
                    raise ValueError("Invalid building layout")
                target[k] = bits
    if not (frames[-1] and mask[-1, observer, 0]):
        raise ValueError("Missing current observer position")
    fields = None
    if a2:
        from .map_v1 import collect

        _history(window, heroes, mask, frames, observer)
        fields = collect(maps)
    return _pack(heroes, mask, buildings, building_mask, frames, team, observer, map_v1=fields)


@contextmanager
def _a2_precision():
    """Use upstream FP32 for ST only. The same process also runs the portrait CNN."""
    matmul = torch.get_float32_matmul_precision()
    tf32 = torch.backends.cudnn.allow_tf32
    try:
        if matmul != "highest":
            torch.set_float32_matmul_precision("highest")
        torch.backends.cudnn.allow_tf32 = False
        yield
    finally:
        torch.backends.cudnn.allow_tf32 = tf32
        if matmul != "highest":
            torch.set_float32_matmul_precision(matmul)


class STScorer:
    """Score always means a raw logit. Only the frozen A2 package has a calibrator."""

    def __init__(self, device="auto", model_id=MODEL_ID):
        if device == "auto":
            device = "cuda" if torch.cuda.is_available() else "cpu"
        if device not in ("cpu", "cuda"):
            raise ValueError(f"Unsupported inference device: {device}")
        self.device = device
        self.model_id = model_id
        self._model = _load(model_id).to(device)
        self._coefficients = (
            _calibration(verified(A2_PACKAGE / "calibration.json", CALIBRATION_SHA))
            if model_id == A2_ID
            else None
        )

    def probability(self, logit: float) -> float | None:
        if self._coefficients is None:
            return None
        if not math.isfinite(logit):
            raise ValueError("Non-finite risk logit")
        # Platt 校准将原始分数映射为未来 30 秒受袭概率。按正负分支计算 Sigmoid，避免指数溢出。
        a, b = self._coefficients
        value = a * logit + b
        e = math.exp(-abs(value))
        return 1 / (1 + e) if value >= 0 else e / (1 + e)

    @torch.inference_mode()
    def _run(self, sample):
        batch = {k: torch.as_tensor(v).unsqueeze(0).to(self.device) for k, v in sample.items()}
        precise = self.model_id == A2_ID and self.device == "cuda"
        with _a2_precision() if precise else nullcontext():
            result = float(self._model(batch).item())
        if not math.isfinite(result):
            raise ValueError("Non-finite ST output")
        return result

    def score(self, window) -> float:
        return self._run(prepare(window, a2=self.model_id == A2_ID))

    def warm_up(self) -> None:
        """Initialize compute kernels without borrowing a future observation."""
        heroes = np.zeros((TICKS, 12, 10), np.float32)
        buildings = np.zeros((TICKS, 3, 4), bool)
        sample = _pack(
            heroes,
            np.zeros_like(heroes, dtype=bool),
            buildings,
            buildings,
            np.ones(TICKS, bool),
            2,
            0,
        )
        self._run(sample)
