"""Shared minimap reader for the live pipe and the video importer."""

import hashlib
import json
import sys
from pathlib import Path

_ROOT = Path(__file__).resolve().parents[3]
_MAP_SHAPE = (405, 405, 3)
VISION_MANIFEST_SHA256 = "96d13864c00b214cfe09812860b801de97a951003a918185270c2d371d0a8449"


def verify_vision():
    """Verify the release inventory before loading its recognizer and weights."""
    content = (_ROOT / "contracts/vision-runtime.json").read_bytes()
    if hashlib.sha256(content).hexdigest() != VISION_MANIFEST_SHA256:
        raise ValueError("Desktop vision manifest mismatch")
    for name, digest in json.loads(content).items():
        with (_ROOT / name).open("rb") as stream:
            if hashlib.file_digest(stream, "sha256").hexdigest() != digest:
                raise ValueError(f"Unexpected vision file version: {name}")


def needs_top(hud):
    """The secondary health-bar check may also run on a recoverable minimap."""
    return (hud["hud"] or (hud["header"] and not hud["shop"])) and any(
        p["hero_id"] is not None and p["alive"] is True and p["bar"] is None
        for p in hud["players"][6:]
    )


class PortraitReader:
    """Retain loaded weights and static VPK templates when the match changes."""

    def __init__(self):
        import cv2 as cv
        import numpy as np
        import torch

        # 模板、识别代码与权重按同一份清单校验，防止游戏更新或混用不同发布包导致类别映射错位。
        verify_vision()
        # Import the bundled recognizer only after checking its files.
        path = str(_ROOT / "research")
        if path not in sys.path:
            sys.path.insert(0, path)
        from vision.expanded import Expanded
        from vision.infer import predict
        from vision.portrait import Portrait
        from vision.recover import resolve
        from vision.stream import Reader

        cv.setNumThreads(1)
        torch.set_num_threads(2)
        if not torch.cuda.is_available():
            raise RuntimeError("The current native minimap reader requires CUDA")
        self.resolve = resolve
        self.reader = Reader()
        self.check = Portrait()
        self.expanded = Expanded()
        # Warm up both portrait networks without feeding a fabricated HUD into tracking.
        blank = np.zeros(_MAP_SHAPE, np.uint8)
        with torch.inference_mode():
            predict(self.reader.net, self.reader.device, [blank])
            self.reader.crowd.scan([blank])

    def reset(self):
        self.reader.reset()
        self.check.trusted.clear()

    def recognize(self, hud, minimap, top):
        def current_top():
            if top is None:
                raise ValueError("Missing top pixels for secondary health bar check")
            return top

        # 只有存活敌人的血条读数不确定时才按需访问顶栏像素。若地标复核恢复了小地图，再尝试较大头像模板。
        result = self.resolve(self.reader, self.check, minimap, hud, current_top)
        result["positions"].update(self.expanded.check(minimap, hud, result))
        return result
