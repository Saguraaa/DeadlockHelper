"""Two detection paths sharing a convolutional encoder, stride 4."""

from torch import nn


def block(a, b, stride=1):
    return nn.Sequential(
        nn.Conv2d(a, b, 3, stride, 1, bias=False), nn.BatchNorm2d(b), nn.SiLU(inplace=True)
    )


class Skip(nn.Module):
    def __init__(self, n):
        super().__init__()
        self.conv = nn.Sequential(
            block(n, n), nn.Conv2d(n, n, 3, 1, 1, bias=False), nn.BatchNorm2d(n)
        )
        self.act = nn.SiLU(inplace=True)

    def forward(self, x):
        return self.act(self.conv(x) + x)


class Localizer(nn.Module):
    def __init__(self, classes=44):
        super().__init__()
        # 两次步长为 2 的卷积将特征图的采样间隔扩大到 4 像素，两个检测分支共享这份特征。
        self.base = nn.Sequential(
            block(3, 24, 2),
            block(24, 32),
            block(32, 48, 2),
            Skip(48),
            block(48, 64),
            Skip(64),
            Skip(64),
        )
        # 第一条路径先定位再辨认。center 的前两通道分别检测己方和敌方头像中心，后两通道回归格内横纵偏移。
        # identity 在候选中心处给出各英雄的分类分数。
        self.center = nn.Sequential(block(64, 32), nn.Conv2d(32, 4, 1))
        self.identity = nn.Sequential(block(64, 64), nn.Conv2d(64, classes, 1))
        # 第二条路径直接对每个网格位置分类。第 0 类表示背景，其余类别对应英雄。
        self.direct = nn.Sequential(block(64, 64), nn.Conv2d(64, classes + 1, 1))

    def forward(self, x):
        feat = self.base(x)
        return self.center(feat), self.identity(feat), self.direct(feat)
