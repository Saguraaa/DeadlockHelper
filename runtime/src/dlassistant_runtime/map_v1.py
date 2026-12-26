"""Map-v1 extensions for the 11-channel ST input, independent of replay packages."""

import numpy as np


def collect(maps):
    """Collect valid HUD maps only. Missing camp geometry never implies an empty camp."""
    count = len(maps)
    lanes = np.zeros((count, 3, 2), np.float32)
    lane_mask = np.zeros_like(lanes, dtype=bool)
    centers = None
    result = {"lanes": lanes, "lane_mask": lane_mask}
    for t, game in enumerate(maps):
        if game is None:
            continue
        for side, field in enumerate(("own_wave_progress", "enemy_wave_progress")):
            if field not in game or field + "_mask" not in game:
                continue
            values = np.asarray(game[field], dtype=np.float32)
            known = np.asarray(game[field + "_mask"])
            if values.shape != (3,) or known.shape != (3,) or known.dtype != bool:
                raise ValueError("Invalid map-v1 wave shape or mask")
            lanes[t, :, side] = values
            lane_mask[t, :, side] = known
        xy = game.get("camp_xy")
        if xy is None or len(xy) == 0:
            continue
        if centers is None:
            centers = np.asarray(xy, dtype=np.float32)
            if centers.shape != (len(xy), 2) or len(xy) > 64 or not np.isfinite(centers).all():
                raise ValueError("Invalid map-v1 camp geometry")
            result["camp_xy"] = centers
            result["camp_available"] = np.zeros((count, len(xy)), bool)
            result["camp_mask"] = np.zeros((count, len(xy)), bool)
        elif not np.array_equal(centers, np.asarray(xy, dtype=np.float32)):
            raise ValueError("Camp order or geometry changed inside ST window")
        if "camp_available" not in game or "camp_mask" not in game:
            continue
        for field in ("camp_available", "camp_mask"):
            flags = np.asarray(game[field])
            if flags.shape != (len(centers),) or flags.dtype != bool:
                raise ValueError("Invalid map-v1 camp flags")
            result[field][t] = flags
    return result


def paint(grid, valid, fields, team, buildings, extent):
    """Binary occupancy on layers 0, 1 and 6. Layer 7 is always disabled."""
    size = grid.shape[-1]

    def mark(layer, xy, known, present):
        inside = (np.abs(xy) <= extent).all(axis=-1)
        # 已确认清空的营地仍是有效观测。只有已知、存在且处于地图内的目标才在网格上画点。
        valid[:, layer] = (known & (~present | inside)).any(axis=1)
        t, item = np.nonzero(known & present & inside)
        pixels = (xy[t, item] * (1, -1) + extent) * size / (2 * extent)
        col, row = pixels.astype(np.intp).clip(0, size - 1).T
        grid[t, layer, row, col] = 1

    # Team 2 starts at the first base. Reversing perspective reverses lane
    # order and path traversal. Each side advances from its own base.
    routes = np.empty((3, 6, 2), np.float64)
    routes[:, 0], routes[:, -1] = (0, -10624), (0, 10846)
    routes[:, 1:5] = buildings[:, [2, 0, 1, 3]]
    if team == 3:
        routes = -routes[::-1, ::-1]
    lengths = np.linalg.norm(np.diff(routes, axis=1), axis=2)
    knots = np.c_[np.zeros(3), lengths.cumsum(axis=1)]
    # 将各段累计路程归一化，按实际路程插值还原兵线位置。敌方从另一端出发，因此要反转推进比例。
    knots /= knots[:, -1:]
    progress = fields["lanes"][..., :2].astype(np.float64)
    known = fields["lane_mask"][..., :2] & np.isfinite(progress) & (progress >= 0) & (progress <= 1)
    for side in (0, 1):
        fraction = 1 - progress[..., side] if side else progress[..., side]
        points = np.empty((*fraction.shape, 2), np.float64)
        for j, route in enumerate(routes):
            for axis in (0, 1):
                points[:, j, axis] = np.interp(fraction[:, j], knots[j], route[:, axis])
        mark(side, points, known[..., side], known[..., side])

    if "camp_xy" in fields:
        centers = fields["camp_xy"].astype(np.float32, copy=False)
        known = fields["camp_mask"]
        xy = np.broadcast_to(-centers if team == 3 else centers, (*known.shape, 2))
        mark(6, xy, known, known & fields["camp_available"])
