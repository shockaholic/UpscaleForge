"""
UpscaleForge PyTorch worker: runs any spandrel-supported model (OpenModelDB) on the GPU:
CUDA (NVIDIA, Windows) or MPS (Apple Silicon).

  --info MODEL                      print the model's properties as one JSON line and exit
  --model MODEL --width W --height H [--tile N] [--fp16 0|1] [--device cuda|mps|cpu] [--steady 0|1] [--colour 0|1]
                                    read raw rgb48le frames (W*H*6 bytes each) from stdin until EOF and write
                                    the upscaled rgb48le frames to stdout. Progress and errors go to stderr.

Frames are never written to disk: FFmpeg's decoder feeds stdin and an FFmpeg encoder reads stdout.
"""
import argparse
import collections
import json
import os
import queue
import sys
import threading
import time

os.environ.setdefault("PYTORCH_ENABLE_MPS_FALLBACK", "1")

import numpy as np
import torch
from spandrel import ModelLoader


def log(*parts):
    print(*parts, file=sys.stderr, flush=True)


def pick_device(name):
    if name == "cpu":
        return torch.device("cpu")
    if torch.cuda.is_available():
        torch.backends.cudnn.benchmark = True  # every frame has the same size
        return torch.device("cuda")
    if torch.backends.mps.is_available():
        return torch.device("mps")
    log("WARNING no GPU is available to PyTorch (CUDA or MPS); running on the CPU")
    return torch.device("cpu")


def empty_cache(device):
    if device.type == "cuda":
        torch.cuda.empty_cache()
    elif device.type == "mps":
        torch.mps.empty_cache()


# ---------------------------------------------------------------------------------------------------------------
# Multi-frame models: TemporalSPANv2 (TSPANv2) from traiNNer-redux (Apache License 2.0,
# https://github.com/the-database/traiNNer-redux, traiNNer/archs/temporal_span_v2_arch.py), inference only.
# spandrel does not know this architecture, so the layers are rebuilt here with the same state-dict keys.
# ---------------------------------------------------------------------------------------------------------------
import math
import torch.nn as nn
import torch.nn.functional as F


class Conv3XC(nn.Module):
    """SPAN's re-parameterised conv: the 1x1-3x3-1x1 branch plus the 1x1 skip are folded into one 3x3 conv."""

    def __init__(self, c_in, c_out, gain1=1, s=1, bias=True, relu=False):
        super().__init__()
        self.has_relu = relu
        self.sk = nn.Conv2d(c_in, c_out, 1, padding=0, stride=s, bias=bias)
        self.conv = nn.Sequential(
            nn.Conv2d(c_in, c_in * gain1, 1, padding=0, bias=bias),
            nn.Conv2d(c_in * gain1, c_out * gain1, 3, stride=s, padding=0, bias=bias),
            nn.Conv2d(c_out * gain1, c_out, 1, padding=0, bias=bias),
        )
        self.eval_conv = nn.Conv2d(c_in, c_out, 3, padding=1, stride=s, bias=bias)

    @torch.no_grad()
    def fold(self):
        w1, b1 = self.conv[0].weight, self.conv[0].bias
        w2, b2 = self.conv[1].weight, self.conv[1].bias
        w3, b3 = self.conv[2].weight, self.conv[2].bias
        w = F.conv2d(w1.flip(2, 3).permute(1, 0, 2, 3), w2, padding=2, stride=1).flip(2, 3).permute(1, 0, 2, 3)
        b = (w2 * b1.reshape(1, -1, 1, 1)).sum((1, 2, 3)) + b2
        wc = F.conv2d(w.flip(2, 3).permute(1, 0, 2, 3), w3, padding=0, stride=1).flip(2, 3).permute(1, 0, 2, 3)
        bc = (w3 * b.reshape(1, -1, 1, 1)).sum((1, 2, 3)) + b3
        self.eval_conv.weight.copy_(wc + F.pad(self.sk.weight, [1, 1, 1, 1]))
        self.eval_conv.bias.copy_(bc + self.sk.bias)

    def forward(self, x):
        out = self.eval_conv(x)
        return F.leaky_relu(out, negative_slope=0.05) if self.has_relu else out


class SPAB(nn.Module):
    def __init__(self, ch, bias=False):
        super().__init__()
        self.c1_r = Conv3XC(ch, ch, gain1=2)
        self.c2_r = Conv3XC(ch, ch, gain1=2)
        self.c3_r = Conv3XC(ch, ch, gain1=2)

    def forward(self, x, return_intermediate=False):
        # The original applies SiLU in place, so its "intermediate" out1 is the activated one too.
        out1 = F.silu(self.c1_r(x))
        out2 = self.c2_r(out1)
        out3 = self.c3_r(F.silu(out2))
        sim_att = torch.sigmoid(out3) - 0.5
        out = (out3 + x) * sim_att
        return (out, out1) if return_intermediate else out


class TemporalSPANBlock(nn.Module):
    """Turns three frames' features (concatenated) into one frame's features."""

    def __init__(self, in_nc, out_nc, dim, num_blocks, bias=False):
        super().__init__()
        self.m_head = Conv3XC(in_nc, dim, gain1=2)
        self.blocks = nn.ModuleList([SPAB(dim, bias=bias) for _ in range(num_blocks)])
        self.conv_cat = nn.Conv2d(dim * 4, dim, 1, bias=True)
        self.conv_post = Conv3XC(dim, dim, gain1=2)
        self.m_tail = nn.Sequential(nn.Conv2d(dim, out_nc, 3, 1, 1, bias=False), nn.LeakyReLU(0.2, True))

    def forward(self, x):
        feat = self.m_head(x)
        b1 = self.blocks[0](feat)
        y = b1
        for blk in self.blocks[1:-1]:
            y = blk(y)
        b_last, b_last_in = self.blocks[-1](y, return_intermediate=True)
        b_last = self.conv_post(b_last)
        return self.m_tail(self.conv_cat(torch.cat([feat, b_last, b1, b_last_in], 1)))


class TSPANv2(nn.Module):
    """Input (B, T, 3, H, W) with T = clip_size frames, output the middle frame upscaled."""

    def __init__(self, clip_size, dim, num_blocks, scale, residual=True, bias=False):
        super().__init__()
        self.clip_size, self.dim, self.upscale, self.residual = clip_size, dim, scale, residual
        self.img_range = 255.0
        self.register_buffer("mean", torch.tensor((0.4488, 0.4371, 0.4040)).view(1, 3, 1, 1), persistent=False)
        self.m_head = nn.Conv2d(3, dim, 3, 1, 1, bias=False)
        self.m_layers = nn.ModuleList(
            [TemporalSPANBlock(dim * 3, dim, dim, num_blocks, bias) for _ in range((clip_size - 1) // 2)])
        if residual:
            self.m_res = nn.Conv2d(dim, dim, 3, 1, 1, bias=False)
        self.m_upsample = nn.Sequential(nn.Conv2d(dim, dim * scale * scale, 3, 1, 1), nn.PixelShuffle(scale))
        self.m_tail = nn.Conv2d(dim, 3, 3, 1, 1, bias=False)

    def fold(self):
        for m in self.modules():
            if isinstance(m, Conv3XC):
                m.fold()

    # The pieces, so a stream can reuse each frame's features for its neighbours.
    def pads(self, h, w):
        ph, pw = -(-h // 64) * 64 - h, -(-w // 64) * 64 - w
        return math.ceil(pw / 2), pw // 2, math.ceil(ph / 2), ph // 2  # left, right, top, bottom

    def head(self, x):
        h, w = x.shape[-2:]
        x = (x - self.mean.to(x.dtype)) * self.img_range
        x = F.pad(x, self.pads(h, w), mode="reflect")
        return self.m_head(x)

    def finish(self, feat, center, h, w):
        if self.residual:
            feat = feat + self.m_res(center)
        y = self.m_tail(self.m_upsample(feat))
        l, _, t, _ = self.pads(h, w)
        s = self.upscale
        y = y[..., t * s:(t + h) * s, l * s:(l + w) * s]
        return y / self.img_range + self.mean.to(y.dtype)

    def forward(self, x):
        b, t, c, h, w = x.shape
        f = self.head(x.reshape(b * t, c, h, w))
        f = f.reshape(b, t, self.dim, *f.shape[-2:])
        center = f[:, t // 2]
        for layer in self.m_layers:
            f = torch.stack([layer(f[:, i:i + 3].flatten(1, 2)) for i in range(f.shape[1] - 2)], 1)
        return self.finish(f[:, 0], center, h, w)


def tspan_from_state(sd):
    """A TSPANv2 built to match a state dict, or None if the keys are not TSPANv2's."""
    for prefix in ("params_ema", "params", "state_dict"):
        if prefix in sd and isinstance(sd[prefix], dict):
            sd = sd[prefix]
    if "m_head.weight" not in sd or "m_layers.0.m_head.sk.weight" not in sd or "m_upsample.0.weight" not in sd:
        return None, sd
    dim = sd["m_head.weight"].shape[0]
    layers = len({k.split(".")[1] for k in sd if k.startswith("m_layers.")})
    blocks = len({k.split(".")[3] for k in sd if k.startswith("m_layers.0.blocks.")})
    scale = int(round(math.sqrt(sd["m_upsample.0.weight"].shape[0] / dim)))
    net = TSPANv2(clip_size=2 * layers + 1, dim=dim, num_blocks=blocks, scale=scale, residual="m_res.weight" in sd)
    return net, sd


def load_tspan(path):
    if path.lower().endswith(".safetensors"):
        from safetensors.torch import load_file
        sd = load_file(path)
    else:
        sd = torch.load(path, map_location="cpu", weights_only=True)
    net, sd = tspan_from_state(sd)
    if net is None:
        return None
    net.load_state_dict(sd, strict=False)  # eval_conv weights are recomputed by fold()
    missing = [k for k in net.state_dict() if k not in sd and ".eval_conv." not in k]
    if missing:
        raise SystemExit(f"ERROR the TemporalSPANv2 model is missing {len(missing)} weights (first: {missing[0]})")
    net.fold()
    return net.eval()


class TemporalDesc:
    """Looks enough like a spandrel ModelDescriptor for the code below."""

    def __init__(self, net):
        self.model = net
        self.scale = net.upscale
        self.clip_size = net.clip_size
        self.input_channels = self.output_channels = 3
        self.supports_half = True
        self.supports_bfloat16 = True
        self.size_requirements = "none"
        self.tags = [f"{net.clip_size} frames", f"{net.dim}nf"]
        self.purpose = "SR"
        self.architecture = type("Arch", (), {"name": "TemporalSPANv2", "id": "TSPANv2"})()

    def to(self, device):
        self.model.to(device)

    def half(self):
        self.model.half()


def load_any(path):
    """spandrel's descriptor, or a TemporalDesc for a multi-frame model spandrel cannot read."""
    try:
        return ModelLoader(device="cpu").load_from_file(path)
    except Exception as spandrel_error:
        try:
            net = load_tspan(path)
        except SystemExit:
            raise
        except Exception:
            net = None
        if net is None:
            raise spandrel_error
        return TemporalDesc(net)


def load(path, device, fp16):
    desc = load_any(path)
    if desc.input_channels != 3 or desc.output_channels != 3:
        raise SystemExit(f"ERROR only RGB models are supported (this one has {desc.input_channels} in / {desc.output_channels} out channels)")
    desc.model.eval()
    # Half precision only pays off on the GPU; on the CPU it is many times slower than fp32.
    half = bool(fp16) and desc.supports_half and device.type != "cpu"
    desc.to(device)
    if half:
        desc.half()
    return desc, half


def info(path):
    desc = load_any(path)
    print(json.dumps({
        "frames": getattr(desc, "clip_size", 1),
        "architecture": desc.architecture.name,
        "architectureId": desc.architecture.id,
        "scale": desc.scale,
        "inputChannels": desc.input_channels,
        "outputChannels": desc.output_channels,
        "supportsHalf": bool(desc.supports_half),
        "supportsBfloat16": bool(desc.supports_bfloat16),
        "sizeRequirements": str(desc.size_requirements),
        "tags": list(desc.tags),
        "purpose": desc.purpose,
    }), flush=True)


class Upscaler:
    def __init__(self, desc, half, device, tile):
        self.desc = desc
        self.model = desc.model
        self.scale = desc.scale
        self.dtype = torch.float16 if half else torch.float32
        self.device = device
        self.tile = tile          # 0 = whole frame, shrinks on out-of-memory
        self.pad = 16
        req = desc.size_requirements
        self.multiple = max(1, getattr(req, "multiple_of", 1) or 1)
        self.minimum = max(1, getattr(req, "minimum", 1) or 1)

    @torch.inference_mode()
    def run_tile(self, x):
        # Pad to the model's size requirements (some transformers need multiples of 8/16/64).
        h, w = x.shape[-2], x.shape[-1]
        ph = max(self.minimum, -(-h // self.multiple) * self.multiple) - h
        pw = max(self.minimum, -(-w // self.multiple) * self.multiple) - w
        if ph or pw:
            x = torch.nn.functional.pad(x, (0, pw, 0, ph), mode="replicate")
        y = self.model(x)
        return y[:, :, : h * self.scale, : w * self.scale]

    def upscale(self, x):
        """x is (1, C, H, W), or (1, T, C, H, W) for a multi-frame model: tiles cut only H and W."""
        while True:
            try:
                if self.tile <= 0:
                    return self.run_tile(x)
                return self.tiled(x)
            except RuntimeError as e:
                if "out of memory" not in str(e).lower() and "invalid buffer size" not in str(e).lower():
                    raise
                empty_cache(self.device)
                h, w = x.shape[-2], x.shape[-1]
                new = 512 if self.tile <= 0 else self.tile // 2
                new = min(new, max(h, w) // 2 if self.tile <= 0 else new)
                if new < 64:
                    raise
                log(f"NOTE out of GPU memory; using {new} px tiles")
                self.tile = new

    def tiled(self, x):
        c, h, w = x.shape[-3:]
        s, t, p = self.scale, self.tile, self.pad
        out = torch.empty((1, c, h * s, w * s), dtype=x.dtype, device=x.device)
        for y0 in range(0, h, t):
            for x0 in range(0, w, t):
                y1, x1 = min(y0 + t, h), min(x0 + t, w)
                py0, px0 = max(y0 - p, 0), max(x0 - p, 0)
                py1, px1 = min(y1 + p, h), min(x1 + p, w)
                r = self.run_tile(x[..., py0:py1, px0:px1])
                out[:, :, y0 * s:y1 * s, x0 * s:x1 * s] = \
                    r[:, :, (y0 - py0) * s:(y0 - py0 + y1 - y0) * s, (x0 - px0) * s:(x0 - px0 + x1 - x0) * s]
        return out


class ColourMatcher:
    """
    Gives the upscaled picture the source's colours. Trained models drift: one made from another upscaler's output took
    2.8 / 1.4 / 1.8 levels off red / green / blue, a yellow-green tint on greys and skin. Only the broad colour is
    corrected: the output is averaged down to source size, and its difference from the source, blurred over about
    SIGMA source pixels, is added back. The model's detail, edges and noise removal stay as they are.
    """

    SIGMA = 12.0

    def __init__(self):
        self.kernel = None

    def _blur(self, d):
        # The difference is smooth after this, so a quarter of the size is plenty and quick.
        h, w = d.shape[-2:]
        small = F.interpolate(d, (max(1, h // 4), max(1, w // 4)), mode="area")
        r = max(1, round(self.SIGMA / 4 * 2.5))
        if self.kernel is None:
            t = torch.arange(-r, r + 1, device=d.device, dtype=torch.float32)
            k = torch.exp(-0.5 * (t / (self.SIGMA / 4)) ** 2)
            self.kernel = k / k.sum()
        k = self.kernel
        small = F.pad(small, (r, r, r, r), mode="replicate")
        small = F.conv2d(small, k.view(1, 1, 1, -1).expand(3, 1, 1, -1), groups=3)
        return F.conv2d(small, k.view(1, 1, -1, 1).expand(3, 1, -1, 1), groups=3)

    @torch.inference_mode()
    def match(self, x, y):
        """x: the source frame (1, 3, H, W); y: its upscaled frame."""
        x, y = x.float(), y.float().clamp(0, 1)
        low = self._blur(x - F.interpolate(y, x.shape[-2:], mode="area"))
        return y + F.interpolate(low, y.shape[-2:], mode="bilinear", align_corners=False)


class Steadier:
    """
    Calms frame-to-frame shimmer (DVD/MPEG noise that each frame's upscale draws a little differently) where the
    picture stands still: every output pixel is averaged with the same pixel up to RADIUS frames before and after,
    each neighbour weighted by how little that area changed (a 5x5 average of the difference; full weight when the
    same, none from LEVELS of 255 up). Moving things, new shots and cuts get no weight, so nothing ghosts.
    On an Angry Beavers DVD episode with a Gaia-trained model it cut the change in still areas from 0.85 to 0.46
    levels without moving the picture further from the reference. Outputs come RADIUS frames late.
    """

    RADIUS, LEVELS, BLUR = 2, 3.0, 2

    def __init__(self):
        self.buf = []    # buf[k] is output frame first + k
        self.first = 0
        self.next = 0    # the next frame to hand out

    @torch.inference_mode()
    def push(self, y):
        """Adds output frame y (1, C, H, W); returns the frames that are now complete."""
        self.buf.append(y.float().clamp(0, 1))
        return self._emit(self.first + len(self.buf) - 1 - self.RADIUS)

    @torch.inference_mode()
    def flush(self):
        return self._emit(self.first + len(self.buf) - 1)

    def _emit(self, last):
        out = []
        while self.next <= last:
            out.append(self._blend(self.next - self.first))
            self.next += 1
        drop = max(0, self.next - self.RADIUS - self.first)  # no later frame uses these as neighbours
        del self.buf[:drop]
        self.first += drop
        return out

    def _blend(self, k):
        c = self.buf[k]
        acc, wsum = c.clone(), torch.ones_like(c[:, :1])
        for j in range(-self.RADIUS, self.RADIUS + 1):
            if j == 0 or not 0 <= k + j < len(self.buf):
                continue
            nb = self.buf[k + j]
            d = F.avg_pool2d((nb - c).abs().mean(1, keepdim=True), 2 * self.BLUR + 1, 1, self.BLUR, count_include_pad=False)
            wj = (1 - d * (255.0 / self.LEVELS)).clamp(0, 1)
            acc += nb * wj
            wsum += wj
        return acc / wsum


def read_exact(stream, n):
    buf = bytearray(n)
    view = memoryview(buf)
    got = 0
    while got < n:
        k = stream.readinto(view[got:])
        if not k:
            return None if got == 0 else bytes(buf[:got])
        got += k
    return buf


def to_tensor(frame, w, h, device, dtype):
    a = np.frombuffer(frame, dtype="<u2").reshape(h, w, 3)
    x = torch.from_numpy(a.astype(np.float32)).to(device)
    return (x / 65535.0).permute(2, 0, 1).unsqueeze(0).to(dtype)


def to_bytes(y):
    y = (y.float().clamp(0, 1) * 65535.0).round().squeeze(0).permute(1, 2, 0)
    return y.to(torch.int32).cpu().numpy().astype("<u2").tobytes()


@torch.inference_mode()
def process(up, frame, w, h, device):
    return to_bytes(up.upscale(to_tensor(frame, w, h, device, up.dtype)))


class TemporalStream:
    """
    Feeds a multi-frame model: each output frame is made from itself and its neighbours (clip_size frames in all).
    Past the first or last frame, or across a scene cut, the nearest frame on the same side is repeated instead, so
    no picture from another shot leaks in. Every frame's head features and every 3-frame window's features are kept
    until no later window needs them, so a 5-frame model costs one window per level per frame instead of four.
    If the whole frame does not fit in GPU memory, it falls back to the tiled path (no reuse).
    """

    # A new shot: the small grey thumbnail (0..1) changes by more than CUT on average, or by more than SOFT_CUT when
    # that is also JUMP times the biggest change of the previous RECENT frames (a cut between similar-looking shots;
    # "recent" spans several frames because cartoons hold each drawing for two or more frames).
    # On an Angry Beavers DVD episode (16958 frames): 167 + 41 cuts; about half the soft ones are sudden movements
    # within a shot, which only costs those frames their neighbours' help.
    CUT, SOFT_CUT, JUMP, RECENT = 0.10, 0.035, 6.0, 8

    def __init__(self, up):
        self.up = up
        self.net = up.model
        self.half = self.net.clip_size // 2
        self.frames, self.thumbs, self.cuts, self.cache = {}, {}, set(), {}
        self.changes = collections.deque(maxlen=self.RECENT)
        self.reuse = up.tile <= 0

    @torch.inference_mode()
    def add(self, i, x):
        self.frames[i] = x
        g = x.float().mean(1, keepdim=True)
        t = F.adaptive_avg_pool2d(g, (max(1, g.shape[-2] // 8), max(1, g.shape[-1] // 8)))
        self.thumbs[i] = t
        if i - 1 in self.thumbs:
            d = (t - self.thumbs[i - 1]).abs().mean().item()
            recent = max(self.changes, default=1.0)
            if d > self.CUT or (d > self.SOFT_CUT and d > self.JUMP * max(recent, 0.004)):
                self.cuts.add(i - 1)  # a cut between frame i-1 and frame i
            self.changes.append(d)

    def window(self, c, n):
        idx = []
        for j in range(-self.half, self.half + 1):
            k, step = c, (1 if j > 0 else -1)
            for _ in range(abs(j)):
                nk = k + step
                if nk < 0 or nk >= n or (k if step > 0 else nk) in self.cuts:
                    break
                k = nk
            idx.append(k)
        return idx

    def feature(self, key, make):
        hit = self.cache.get(key)
        if hit is None:
            hit = self.cache[key] = make()
        return hit

    @torch.inference_mode()
    def run(self, c, n):
        idx = self.window(c, n)
        h, w = self.frames[c].shape[-2:]
        if self.reuse:
            try:
                level = [(k, self.feature(("h", k), lambda k=k: self.net.head(self.frames[k]))) for k in idx]
                for li, layer in enumerate(self.net.m_layers):
                    nxt = []
                    for a in range(len(level) - 2):
                        key = (li, level[a][0], level[a + 1][0], level[a + 2][0])
                        part = level[a:a + 3]
                        nxt.append((key, self.feature(key, lambda part=part: layer(torch.cat([f for _, f in part], 1)))))
                    level = nxt
                y = self.net.finish(level[0][1], self.cache[("h", c)], h, w)
            except RuntimeError as e:
                if "out of memory" not in str(e).lower() and "invalid buffer size" not in str(e).lower():
                    raise
                self.cache.clear()
                empty_cache(self.up.device)
                log("NOTE out of GPU memory; running the multi-frame model in tiles")
                self.reuse = False
                self.up.tile = 512
        if not self.reuse:
            y = self.up.upscale(torch.stack([self.frames[k] for k in idx], 1))
        self.forget(c + 1 - self.half)
        return y

    def forget(self, keep_from):
        """Drop frames and features that no window centred at or after frame c+1 can use."""
        for k in [k for k in self.frames if k < keep_from]:
            del self.frames[k]
            self.thumbs.pop(k - 1, None)
        for key in [key for key in self.cache if min(self._indices(key)) < keep_from]:
            del self.cache[key]

    @staticmethod
    def _indices(key):
        return [key[1]] if key[0] == "h" else [x for x in key[1:] if isinstance(x, int)] + [
            i for x in key[1:] if isinstance(x, tuple) for i in TemporalStream._indices(x)]


def stream(args):
    device = pick_device(args.device)
    desc, half = load(args.model, device, args.fp16)
    up = Upscaler(desc, half, device, args.tile)
    w, h, s = args.width, args.height, desc.scale
    in_bytes = w * h * 6
    frames = getattr(desc, "clip_size", 1)
    log(f"READY scale={s} arch={desc.architecture.id} device={device.type} dtype={'fp16' if half else 'fp32'}"
        + (f" frames={frames}" if frames > 1 else ""))

    inq, outq = queue.Queue(maxsize=3), queue.Queue(maxsize=3)
    stdin, stdout = sys.stdin.buffer, sys.stdout.buffer

    def reader():
        while True:
            frame = read_exact(stdin, in_bytes)
            if frame is None or len(frame) < in_bytes:
                inq.put(None)
                return
            inq.put(frame)

    def writer():
        while True:
            data = outq.get()
            if data is None:
                stdout.flush()
                return
            stdout.write(data)

    threading.Thread(target=reader, daemon=True).start()
    wt = threading.Thread(target=writer, daemon=True)
    wt.start()

    n, made, t0 = 0, 0, time.time()
    steady = Steadier() if args.steady else None
    if steady:
        log("NOTE steadying still areas (frames are blended with up to 2 neighbours where nothing moves)")

    colour = ColourMatcher() if args.colour else None

    def emit(x, y):
        """Hands frame x's upscaled frame y on (through the colour match and the steadier when they are on)."""
        nonlocal n
        if colour:
            y = colour.match(x, y)
        for z in (steady.push(y) if steady else [y]):
            outq.put(to_bytes(z))
            n += 1
            if n == 1 or n % 10 == 0:
                log(f"FRAME {n} {n / max(time.time() - t0, 1e-6):.2f}fps")

    if frames > 1:
        ts, got = TemporalStream(up), 0
        while True:
            frame = inq.get()
            if frame is None:
                break
            ts.add(got, to_tensor(frame, w, h, device, up.dtype))
            got += 1
            while made + ts.half < got:  # frame `made` has all the later neighbours it needs
                emit(ts.frames[made], ts.run(made, got))
                made += 1
        while made < got:  # the last frames: their later neighbours are repeats of the last frame
            emit(ts.frames[made], ts.run(made, got))
            made += 1
    else:
        while True:
            frame = inq.get()
            if frame is None:
                break
            with torch.inference_mode():
                x = to_tensor(frame, w, h, device, up.dtype)
                emit(x, up.upscale(x))
    if steady:
        for z in steady.flush():
            outq.put(to_bytes(z))
            n += 1
    outq.put(None)
    wt.join()
    log(f"DONE {n}")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--info")
    ap.add_argument("--model")
    ap.add_argument("--width", type=int)
    ap.add_argument("--height", type=int)
    ap.add_argument("--tile", type=int, default=0)
    ap.add_argument("--fp16", type=int, default=1)
    ap.add_argument("--device", default="auto")
    ap.add_argument("--steady", type=int, default=0, help="1 = calm shimmer in still areas (videos)")
    ap.add_argument("--colour", type=int, default=0, help="1 = keep the source's colours")
    args = ap.parse_args()
    if args.info:
        info(args.info)
    elif args.model and args.width and args.height:
        stream(args)
    else:
        ap.error("use --info MODEL or --model MODEL --width W --height H")


if __name__ == "__main__":
    try:
        main()
    except SystemExit:
        raise
    except BaseException as e:
        log(f"ERROR {type(e).__name__}: {e}")
        sys.exit(1)
