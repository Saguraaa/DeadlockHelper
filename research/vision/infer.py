"""Detect possible portrait centers and identities before applying HUD visibility."""

import numpy as np
import torch
import torch.nn.functional as F

from .network import Localizer


def load_model(path):
    device = "cuda" if torch.cuda.is_available() else "cpu"
    ckpt = torch.load(path, weights_only=True, map_location="cpu")
    net = Localizer()
    net.load_state_dict(ckpt["model"])
    net.to(device, memory_format=torch.channels_last).eval()
    return net, device, ckpt


@torch.inference_mode()
def predict(net, device, images):
    x = torch.from_numpy(np.stack(images)).to(device).permute(0, 3, 1, 2).float() / 127.5 - 1
    with torch.autocast(device_type=device, dtype=torch.float16, enabled=device == "cuda"):
        h, idmap, joint = net(x)
    center = h[:, :2].float().sigmoid()
    prob, label = idmap.float().softmax(1).max(1)
    direct, cls = joint.float().softmax(1)[:, 1:].max(1)
    obj, team = center.max(1)
    out = []
    # 两条路径分别寻找局部峰值，避免同一张头像占满候选列表。候选随后还要经过阵容与可见性检查。
    for signal, cl, identity in [(obj, label, prob), (direct, cls, direct)]:
        signal = signal.contiguous()
        b, _, W = signal.shape
        mx = F.max_pool2d(signal[:, None], 3, 1, 1)[:, 0]
        peaks = torch.where(mx == signal, signal, 0)
        value, ind = peaks.view(b, -1).topk(30, dim=1)

        def get(a, b=b, ind=ind):
            return a.reshape(b, -1).gather(1, ind)

        # 只有按中心定位的分支使用偏移量。乘以步长 4 后，坐标回到 405 × 405 的小地图裁剪区域。
        dx = get(h[:, 2]).float().clamp(-1, 1) if cl is label else 0
        dy = get(h[:, 3]).float().clamp(-1, 1) if cl is label else 0
        data = torch.stack(
            [
                4 * (ind % W + dx),
                4 * (ind // W + dy),
                get(cl),
                get(team),
                value,
                get(identity),
                get(obj),
            ],
            dim=-1,
        )
        out.append(data)
    return torch.stack(out, dim=1).cpu().numpy()


def unpack(result, ids):
    # 将网络的类别下标还原为英雄 ID，并将裁剪区域的相对坐标平移到 1080p 画面。
    ret = {}
    for key, arr in zip(["two_stage", "direct"], result):
        proposals = []
        for x, y, j, team, score, ident, center in arr.tolist():
            if score < 0.08:
                break
            if not (10 <= x < 395 and 10 <= y < 395 and (x - 202) ** 2 + (y - 208) ** 2 < 193**2):
                continue
            proposals.append(
                [
                    ids[int(j)],
                    int(team),
                    round(x + 1496, 2),
                    round(y + 645, 2),
                    round(score, 5),
                    round(ident, 5),
                    round(center, 5),
                ]
            )
        ret[key] = proposals
    return ret
