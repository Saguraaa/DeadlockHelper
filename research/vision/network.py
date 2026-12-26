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
        self.base = nn.Sequential(
            block(3, 24, 2),
            block(24, 32),
            block(32, 48, 2),
            Skip(48),
            block(48, 64),
            Skip(64),
            Skip(64),
        )
        self.center = nn.Sequential(block(64, 32), nn.Conv2d(32, 4, 1))
        self.identity = nn.Sequential(block(64, 64), nn.Conv2d(64, classes, 1))
        self.direct = nn.Sequential(block(64, 64), nn.Conv2d(64, classes + 1, 1))

    def forward(self, x):
        feat = self.base(x)
        return self.center(feat), self.identity(feat), self.direct(feat)
