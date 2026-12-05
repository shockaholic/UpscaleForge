"""
UpscaleForge PyTorch worker: runs any spandrel-supported model (OpenModelDB) on the GPU:
CUDA (NVIDIA, Windows) or MPS (Apple Silicon).

  --info MODEL                      print the model's properties as one JSON line and exit
  --model MODEL --width W --height H [--tile N] [--fp16 0|1] [--device cuda|mps|cpu]
                                    read raw rgb48le frames (W*H*6 bytes each) from stdin until EOF and write
                                    the upscaled rgb48le frames to stdout. Progress and errors go to stderr.

Frames are never written to disk: FFmpeg's decoder feeds stdin and an FFmpeg encoder reads stdout.
"""
import argparse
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


def load(path, device, fp16):
    desc = ModelLoader(device="cpu").load_from_file(path)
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
    desc = ModelLoader(device="cpu").load_from_file(path)
    print(json.dumps({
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
        h, w = x.shape[2], x.shape[3]
        ph = max(self.minimum, -(-h // self.multiple) * self.multiple) - h
        pw = max(self.minimum, -(-w // self.multiple) * self.multiple) - w
        if ph or pw:
            x = torch.nn.functional.pad(x, (0, pw, 0, ph), mode="replicate")
        y = self.model(x)
        return y[:, :, : h * self.scale, : w * self.scale]

    def upscale(self, x):
        while True:
            try:
                if self.tile <= 0:
                    return self.run_tile(x)
                return self.tiled(x)
            except RuntimeError as e:
                if "out of memory" not in str(e).lower() and "invalid buffer size" not in str(e).lower():
                    raise
                empty_cache(self.device)
                h, w = x.shape[2], x.shape[3]
                new = 512 if self.tile <= 0 else self.tile // 2
                new = min(new, max(h, w) // 2 if self.tile <= 0 else new)
                if new < 64:
                    raise
                log(f"NOTE out of GPU memory; using {new} px tiles")
                self.tile = new

    def tiled(self, x):
        _, c, h, w = x.shape
        s, t, p = self.scale, self.tile, self.pad
        out = torch.empty((1, c, h * s, w * s), dtype=x.dtype, device=x.device)
        for y0 in range(0, h, t):
            for x0 in range(0, w, t):
                y1, x1 = min(y0 + t, h), min(x0 + t, w)
                py0, px0 = max(y0 - p, 0), max(x0 - p, 0)
                py1, px1 = min(y1 + p, h), min(x1 + p, w)
                r = self.run_tile(x[:, :, py0:py1, px0:px1])
                out[:, :, y0 * s:y1 * s, x0 * s:x1 * s] = \
                    r[:, :, (y0 - py0) * s:(y0 - py0 + y1 - y0) * s, (x0 - px0) * s:(x0 - px0 + x1 - x0) * s]
        return out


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


@torch.inference_mode()
def process(up, frame, w, h, device):
    a = np.frombuffer(frame, dtype="<u2").reshape(h, w, 3)
    x = torch.from_numpy(a.astype(np.float32)).to(device)
    x = (x / 65535.0).permute(2, 0, 1).unsqueeze(0).to(up.dtype)
    y = up.upscale(x)
    y = (y.float().clamp(0, 1) * 65535.0).round().squeeze(0).permute(1, 2, 0)
    return y.to(torch.int32).cpu().numpy().astype("<u2").tobytes()


def stream(args):
    device = pick_device(args.device)
    desc, half = load(args.model, device, args.fp16)
    up = Upscaler(desc, half, device, args.tile)
    w, h, s = args.width, args.height, desc.scale
    in_bytes = w * h * 6
    log(f"READY scale={s} arch={desc.architecture.id} device={device.type} dtype={'fp16' if half else 'fp32'}")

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

    n, t0 = 0, time.time()
    while True:
        frame = inq.get()
        if frame is None:
            break
        outq.put(process(up, frame, w, h, device))
        n += 1
        if n == 1 or n % 10 == 0:
            log(f"FRAME {n} {n / max(time.time() - t0, 1e-6):.2f}fps")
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
