"""Match minimap portraits to the corresponding ReplayHud observations."""

import argparse
import hashlib
import json
import sys
from pathlib import Path

import cv2 as cv
import numpy as np


def read_crop(path: Path, shape: tuple[int, int, int]):
    image = cv.imdecode(np.frombuffer(path.read_bytes(), dtype=np.uint8), cv.IMREAD_COLOR)
    if image is None or image.shape != shape:
        raise ValueError(f"Invalid HUD crop: {path.name}")
    return image


def run(folder: Path):
    sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "runtime/src"))
    from dlassistant_runtime.vision import PortraitReader, needs_top

    reader = PortraitReader()
    dest = folder / "positions.tmp"
    count = 0
    with (
        (folder / "hud.jsonl").open(encoding="utf-8-sig") as hud,
        dest.open("w", encoding="utf-8") as output,
    ):
        for i, line in enumerate(hud):
            h = json.loads(line)
            if h["t"] != i / 5:
                raise ValueError("HUD timeline mismatch")
            image = read_crop(folder / "minimap" / f"{i:05}.png", (405, 405, 3))
            top = None
            if needs_top(h):
                top = read_crop(folder / "headers" / f"{i}.png", (135, 1920, 3))[:, 240:1680]
            result = reader.recognize(h, image, top)
            result.update(frame=h["frame"], hud_sha256=hashlib.sha256(line.encode()).hexdigest())
            output.write(json.dumps(result, separators=(",", ":")) + "\n")
            count += 1
            if i % 150 == 0:
                print("Processed", i, flush=True)
    if count == 0:
        raise ValueError("Empty HUD stream")
    dest.replace(folder / "positions.jsonl")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dir", type=Path, required=True)
    run(parser.parse_args().dir.resolve())
