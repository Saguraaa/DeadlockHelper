"""Pipe v1 client. The caller owns capture, foreground gating and alert policy."""

import argparse
import json
import os
import re
import struct
from typing import BinaryIO

from .models import MODEL_IDS
from .observations import ObservationMerger, SampleClock
from .playback import DecisionStream
from .vision import PortraitReader, needs_top

_LENGTH = struct.Struct("<I")
_LIMIT = 1 << 20
_MAP_SHAPE = (405, 405, 3)
_TOP_SHAPE = (135, 1440, 3)


def read_exact(pipe: BinaryIO, size: int, *, allow_eof=False):
    data = bytearray(size)
    target = memoryview(data)
    while target:
        count = pipe.readinto(target)
        if not count:
            if allow_eof and len(target) == size:
                return None
            raise EOFError("Pipe ended inside a message")
        target = target[count:]
    return data


def receive(pipe: BinaryIO) -> dict | None:
    # 管道按字节传输。先读 4 字节小端长度，再按长度收齐一条 JSON，后续图像数据另行读取。
    prefix = read_exact(pipe, _LENGTH.size, allow_eof=True)
    if prefix is None:
        return None
    (length,) = _LENGTH.unpack(prefix)
    if not 0 < length <= _LIMIT:
        raise ValueError("Invalid JSON message length")
    message = json.loads(read_exact(pipe, length).decode("utf-8"))
    if not isinstance(message, dict):
        raise TypeError("Expected a JSON object")
    return message


def send(pipe: BinaryIO, message: dict):
    data = json.dumps(message, allow_nan=False, separators=(",", ":")).encode("utf-8")
    if len(data) > _LIMIT:
        raise ValueError("Reply exceeds protocol limit")
    remaining = memoryview(_LENGTH.pack(len(data)) + data)
    while remaining:
        count = pipe.write(remaining)
        if not count:
            raise BrokenPipeError("Cannot send response")
        remaining = remaining[count:]


class LiveSession:
    def __init__(self, reader, scorer):
        self.reader = reader
        self.scorer = scorer
        self.reset()

    def reset(self):
        # 换局时复用已加载的网络，清除上一局的头像轨迹、阵容、重生计时和评分窗口。
        self.reader.reset()
        self.observations = ObservationMerger()
        self.clock = SampleClock()
        self.decisions = DecisionStream(self.scorer)

    def frame(self, index, hud, minimap, top):
        if (
            type(index) is not int
            or index <= self.observations.frame
            or hud["frame"] != index
            or hud["t"] != index / 5
        ):
            raise ValueError("Expected increasing frame indices with t = index / 5")
        # 采集频率为 5 Hz。与录像共用同一条观测处理流程，每半秒对齐一次样本，每个整秒最多返回一条决策。
        detected = self.reader.recognize(hud, minimap, top)
        observation = self.observations.merge(hud, detected)
        tick = None
        for result in self.decisions.consume(self.clock, observation):
            # Any earlier ticks belong to missing input. C# handles those gap
            # seconds independently, and must never receive a late prediction.
            if result["second"] == hud["t"]:
                tick = result
        return tick


def serve(pipe: BinaryIO, session: LiveSession, model: str):
    import numpy as np

    if getattr(session.scorer, "model_id", model) != model:
        raise ValueError("Mismatched pipe model")

    def image(shape):
        pixels = read_exact(pipe, shape[0] * shape[1] * shape[2])
        return np.frombuffer(pixels, dtype=np.uint8).reshape(shape)

    send(
        pipe,
        {
            "type": "ready",
            "version": 1,
            "model": model,
            "device": session.scorer.device,
            "optional_top": True,
        },
    )
    while (request := receive(pipe)) is not None:
        if request == {"type": "reset"}:
            session.reset()
            send(pipe, {"type": "reset"})
        elif request.get("type") in ("frame", "frame_no_top") and request.keys() == {
            "type",
            "index",
            "hud",
        }:
            index = request["index"]
            hud = request["hud"]
            with_top = request["type"] == "frame"
            if not with_top and needs_top(hud):
                raise ValueError("Ambiguous enemy bar requires top pixels")
            tick = session.frame(
                index, hud, image(_MAP_SHAPE), image(_TOP_SHAPE) if with_top else None
            )
            send(pipe, {"type": "result", "index": index, "tick": tick})
        else:
            raise ValueError("Unknown pipe request")


def pipe_path(name: str) -> str:
    if not re.fullmatch(r"[A-Za-z0-9_.-]{1,240}", name) or name in (".", ".."):
        raise ValueError("Expected a simple local pipe name")
    return "\\\\.\\pipe\\" + name


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pipe", required=True)
    parser.add_argument("--device", choices=("auto", "cpu", "cuda"), default="auto")
    parser.add_argument("--model", choices=MODEL_IDS, default="a2")
    args = parser.parse_args()
    print(f"DLA_PID={os.getpid()}", flush=True)
    # Connect before importing Torch. Closing the unbuffered handle at EOF is
    # sufficient; no video, observations, or model responses are stored.
    with open(pipe_path(args.pipe), "r+b", buffering=0) as pipe:
        from .st import STScorer

        reader = PortraitReader()
        scorer = STScorer(args.device, model_id=MODEL_IDS[args.model])
        scorer.warm_up()
        serve(pipe, LiveSession(reader, scorer), scorer.model_id)


if __name__ == "__main__":
    main()
