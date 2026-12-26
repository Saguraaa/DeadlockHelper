"""Independent per-hero heatmaps. Multiple heroes may share a spatial cell."""

from torch import nn

from .network import Localizer, Skip, block


class Crowd(nn.Module):
    def __init__(self):
        super().__init__()
        self.base = Localizer().base
        self.head = nn.Sequential(block(64, 96), Skip(96), nn.Conv2d(96, 44, 1))
        nn.init.constant_(self.head[-1].bias, -3.0)

    def forward(self, x):
        return self.head(self.base(x))
