"""Minimap inference on the normalized 1920 × 1080 HUD."""

from pathlib import Path

import cv2 as cv
import numpy as np

ARTIFACTS = Path(__file__).resolve().parents[2] / "artifacts"
TEMPLATES = ARTIFACTS / "templates"
DATA = ARTIFACTS / "research"


def load_icon(asset: str):
    """Read BGRA templates even when the installation path contains Unicode."""
    path = TEMPLATES / f"{asset}_mm.png"
    image = cv.imdecode(np.frombuffer(path.read_bytes(), dtype=np.uint8), cv.IMREAD_UNCHANGED)
    if image is None or image.ndim != 3 or image.shape[-1] != 4:
        raise ValueError(f"Expected a BGRA icon in {path.name}")
    return image
