"""Find overlapping portrait centers at two sampling offsets."""

import numpy as np
import torch

from . import DATA
from .heatmap import Crowd


class Detector:
    def __init__(self):
        ck = torch.load(DATA / "overlap/crowd.pt", map_location="cpu", weights_only=True)
        self.net = Crowd()
        self.net.load_state_dict(ck["model"])
        self.net.to("cuda", memory_format=torch.channels_last).eval()
        self.ids = ck["hero_ids"]
        a = torch.arange(102, device="cuda") * 4
        self.mask = ((a[:, None] - 208) ** 2 + (a[None, :] - 202) ** 2) > 193**2

    @torch.inference_mode()
    def scan(self, images):
        # Two sampling phases, offset by half the feature stride.
        x = torch.from_numpy(np.stack(images)).cuda().permute(0, 3, 1, 2).float() / 127.5 - 1.0
        shifted = torch.roll(x, (-2, -2), dims=(2, 3))
        with torch.autocast(device_type="cuda", dtype=torch.float16):
            logits = self.net(torch.cat([x, shifted]))
        logits.masked_fill_(self.mask, -40.0)
        scores, indices = logits.flatten(2).max(2)
        xy = torch.stack([indices % 102, indices // 102], dim=2) * 4
        xy[len(images) :] += 2
        raw = torch.cat([xy.float(), scores.float().sigmoid()[:, :, None]], dim=2)
        values = raw.view(2, len(images), 44, 3).transpose(0, 1).cpu().numpy()
        out = []
        for row in values:
            seq = {}
            for i in np.flatnonzero(row[:, :, 2].max(axis=0) >= 0.09):
                seq[str(self.ids[i])] = [
                    [int(x) + 1496, int(y) + 645, round(score, 5)]
                    for x, y, score in row[:, i].tolist()
                ]
            out.append(seq)
        return out
