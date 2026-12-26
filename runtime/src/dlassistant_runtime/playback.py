"""One-way adapter from local observation pairs to the playback v1 contract."""

import argparse
import csv
import json
import math
import statistics
from collections import Counter, deque
from pathlib import Path
from time import perf_counter

from .models import A2_ID, MODEL_IDS
from .observations import SampleClock, iter_observations

SCHEMA = "dlassistant.playback.v1"


def visible_slot(player, ally):
    xy = player["observer_xy"] or (None, None)
    return {
        "id": player["hero_id"],
        "alive": player["alive"],
        "visible": player["visible"],
        "x": xy[0],
        "y": xy[1],
        "health": player["allied_health"] if ally else None,
        "souls": player["souls_text"] if ally else None,
    }


class DecisionStream:
    """Rolling model state shared by the CLI and the long-lived pipe client."""

    def __init__(self, scorer):
        self.scorer = scorer
        self.window = deque(maxlen=60)
        self.origin = None
        self.awaiting_return = False

    def observe_life(self, observation):
        # A short death can fall between samples. The spectator highlight
        # can also belong to a living teammate.
        slot = observation["self_slot"]
        # 本人阵亡或进入观战时清空历史，复活后重新收集 60 个半秒样本，避免把队友视角拼进当前生命。
        if observation.get("spectating") or (
            slot is not None and observation["players"][slot]["alive"] is False
        ):
            self.window.clear()
            self.awaiting_return = True

    def consume(self, clock, observation):
        # A 5 Hz death must not affect an earlier half-second sample.
        for sample in clock.push(observation):
            decision = self.push(sample)
            if decision is not None:
                yield decision
        self.observe_life(observation)

    def push(self, sample: dict) -> dict | None:
        t = sample["tick_s"]
        clock = sample["clock_s"]
        if clock is not None:
            # Discard pre-pause history if the game and recording clocks diverge.
            offset = t - clock
            if self.origin is None or abs(offset - self.origin) > 2.5:
                self.window.clear()
                self.origin = offset
        players, slot = sample["players"], sample["self_slot"]
        subject = players[slot] if slot is not None else None
        self.observe_life(sample)
        if (
            clock is not None
            and sample["hud"]
            and not sample.get("spectating")
            and subject
            and subject["alive"] is True
            and subject["world_xy"] is not None
        ):
            self.awaiting_return = False
        if self.origin is not None and not self.awaiting_return:
            self.window.append(sample)
        # 历史每半秒更新一次，只在整秒产生决策。先判断阵亡、比赛时钟尚未确定或缺测，再检查历史是否齐全。
        if t % 1:
            return None
        score = elapsed = None
        if subject and subject["alive"] is False:
            state = "dead"
        elif self.origin is None:
            state = "inactive"
        elif (
            self.awaiting_return
            or clock is None
            or not sample["hud"]
            or not subject
            or subject["world_xy"] is None
        ):
            state = "missing"
        # 时序注意力按英雄身份关联各帧。即使已满 60 帧，只要窗口内仍有未确认的本人槽位或英雄，就继续预热。
        elif len(self.window) < 60 or any(
            row["self_slot"] is None or any(p["hero_id"] is None for p in row["players"])
            for row in self.window
        ):
            state = "warming"
        else:
            start = perf_counter()
            score = self.scorer.score(tuple(self.window))
            elapsed = round((perf_counter() - start) * 1000, 3)
            if not math.isfinite(score):
                raise ValueError(f"Non-finite logit at {t}s")
            state = "ready"
        game_map = sample["map"]
        result = {
            "second": int(t),
            "state": state,
            "samples": len(self.window),
            "score": score,
            "clock_s": clock,
            "self_slot": slot,
            "model_ms": elapsed,
            "camps": sum(game_map["camp_mask"]),
            "fronts": sum(game_map["own_wave_progress_mask"])
            + sum(game_map["enemy_wave_progress_mask"]),
            "players": [visible_slot(p, i < 6) for i, p in enumerate(players)],
        }
        # A2 同时输出原始分数和校准概率，前者供提醒策略比较阈值，后者供界面展示。未评分时概率留空。
        if getattr(self.scorer, "model_id", None) == A2_ID:
            probability = None
            if state == "ready":
                probability = self.scorer.probability(score)
                if probability is None or not 0 <= probability <= 1:
                    raise ValueError(f"Invalid calibrated probability at {t}s")
            result["gank_probability"] = probability
        return result


def decisions(observations, scorer):
    """Wait for a running match clock. Never use post-game information or a future point."""
    stream = DecisionStream(scorer)
    clock = SampleClock()
    for observation in observations:
        yield from stream.consume(clock, observation)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dir", type=Path, required=True)
    parser.add_argument("--device", choices=["auto", "cpu", "cuda"], default="auto")
    parser.add_argument("--model", choices=MODEL_IDS, default="a2")
    parser.add_argument("--session")
    args = parser.parse_args()
    from .st import STScorer

    started = perf_counter()
    scorer = STScorer(device=args.device, model_id=MODEL_IDS[args.model])
    loaded = perf_counter()
    scorer.warm_up()
    warm = perf_counter()
    print(
        "Model load ms",
        round((loaded - started) * 1000, 2),
        "warmup ms",
        round((warm - loaded) * 1000, 2),
        flush=True,
    )
    rows = iter_observations(args.dir / "hud.jsonl", args.dir / "positions.jsonl")
    ticks = []
    for i, tick in enumerate(decisions(rows, scorer)):
        if tick["second"] != i:
            raise ValueError("Recording must start at second zero")
        ticks.append(tick)
        if i % 60 == 0:
            print("Processed", i, flush=True)
    if not ticks:
        raise ValueError("Empty recording")
    hero = next(
        (
            t["players"][t["self_slot"]]["id"]
            for t in ticks
            if t["self_slot"] is not None and t["players"][t["self_slot"]]["id"]
        ),
        None,
    )
    templates = Path(__file__).resolve().parents[3] / "artifacts/templates/heroes.tsv"
    with templates.open(encoding="utf-8-sig") as src:
        names = {int(row["hero_id"]): row["name_en"] for row in csv.DictReader(src, delimiter="\t")}
    if hero not in names:
        raise ValueError("Could not identify the POV hero")
    result = {
        "schema": SCHEMA,
        "session": args.session or args.dir.name,
        "model": scorer.model_id,
        "device": scorer.device,
        "subject": names[hero],
        "ticks": ticks,
    }
    output = args.dir / "playback.json"
    tmp = output.with_suffix(".tmp")
    tmp.write_text(json.dumps(result, allow_nan=False, separators=(",", ":")), encoding="utf8")
    tmp.replace(output)
    print("Saved", scorer.model_id, output)
    print(Counter(t["state"] for t in ticks))
    times = [t["model_ms"] for t in ticks if t["model_ms"] is not None]
    if times:
        print(
            scorer.device,
            "scored windows",
            len(times),
            "p50 ms",
            statistics.median(times),
            "p95 ms",
            sorted(times)[math.ceil(0.95 * len(times)) - 1],
        )


if __name__ == "__main__":
    main()
