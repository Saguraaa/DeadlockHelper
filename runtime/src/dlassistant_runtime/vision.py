"""Shared minimap reader for the live pipe and the video importer."""

import hashlib
import json
import sys
from pathlib import Path

_ROOT = Path(__file__).resolve().parents[3]
_MAP_SHAPE = (405, 405, 3)
VISION_MANIFEST_SHA256 = "46be08eaef44548f0a350014f90d011c4262878f6ed7c94b80a604a05ca9029b"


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

        result = self.resolve(self.reader, self.check, minimap, hud, current_top)
        result["positions"].update(self.expanded.check(minimap, hud, result))
        return result
