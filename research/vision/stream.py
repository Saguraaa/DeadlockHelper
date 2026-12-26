"""Maintain portrait detections for one session of normalized 405 × 405 BGR maps."""

import numpy as np
import torch

from . import DATA
from .associate import decide
from .evidence import Check
from .infer import load_model, predict, unpack
from .online import Online
from .refine import Refine
from .scan import Detector


def keys(mapping):
    return {str(j): p for j, p in mapping.items()}


class Reader:
    def __init__(self, height=1080, *, width=1920):
        if width < 1920 or height < 1080:
            raise ValueError("Minimum input resolution is 1920x1080")
        if (width, height) != (1920, 1080):
            raise ValueError("The current HUD calibration is for native 1920x1080 only")
        self.net, self.device, self.ckpt = load_model(DATA / "model/localizer.pt")
        self.crowd = Detector()
        self.check = Check()
        self.reset()

    def reset(self):
        self.online = Online()
        self.refine = Refine()
        self.recent = {}
        self.last = None

    @torch.inference_mode()
    def step(self, crop, status):
        t = status["t"]
        if self.last is not None and t <= self.last:
            raise ValueError("Non-increasing observation time")
        if crop.shape != (405, 405, 3) or crop.dtype != np.uint8:
            raise ValueError("Expected a 405x405 BGR uint8 crop")
        if self.last is None or t - self.last > 0.61 or not status["hud"]:
            self.recent.clear()
        self.last = t
        if not status["hud"]:
            empty = {"t": t, "hud": False}
            self.online.step(crop, status, empty)
            self.refine.step(empty, {"t": t}, {})
            return {"t": t, "hud": False, "positions": {}, "reasons": {}}
        players = status["players"]
        boxes = unpack(predict(self.net, self.device, [crop])[0], self.ckpt["hero_ids"])
        methods = decide(players, status["self_slot"], t, boxes, self.recent)
        base = {
            "t": t,
            "hud": True,
            "roster": [p["hero_id"] for p in players],
            "player": status["self_slot"],
            "visible": [
                p["hero_id"]
                for p in players[6:]
                if p["hero_id"] is not None and p["bar"] is True and p["alive"] is True
            ],
            "outputs": {k: keys(v) for k, v in methods.items()},
        }
        scores = {"t": t, "peaks": self.crowd.scan([crop])[0]}
        evidence = {"t": t, "evidence": self.check.step(crop, base, scores)}
        online = keys(self.online.step(crop, status, base))
        result, reasons = self.refine.step(base, evidence, online)
        return {
            "t": t,
            "hud": True,
            "positions": {j: list(p) for j, p in result.items()},
            "reasons": reasons,
        }
