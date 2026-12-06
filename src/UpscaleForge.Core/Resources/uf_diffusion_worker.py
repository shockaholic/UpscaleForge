"""
UpscaleForge diffusion worker: SeedVR2, FlashVSR+ and SUPIR on the GPU (CUDA on Windows, MPS on Apple Silicon),
in the app's own Python.

  --engine seedvr2|flashvsr|supir --code DIR --weights DIR --model ID --scale N --input PATH --output PATH
  [--batch N] [--tile N] [--steps N] [--seed N]

INPUT/OUTPUT are two image files, or two folders: every PNG in the input folder is one video frame (sorted by name)
and is written to the output folder under the same name, exactly scale x the input size. Progress goes to stdout
as "12.34%" lines; errors to stderr.

The upstream projects are written for CUDA. The patches below (no float64, autocast on MPS, attention without
xformers / block-sparse kernels, CUDA-only calls) are applied at run time; the upstream files are not edited.
The code folders are pinned to the commits these patches were tested with (see ToolCatalog.cs).
"""
import argparse
import math
import os
import sys
import time
import types

os.environ.setdefault("PYTORCH_ENABLE_MPS_FALLBACK", "1")
os.environ.setdefault("PYTORCH_MPS_HIGH_WATERMARK_RATIO", "0.0")
os.environ.setdefault("PYTORCH_MPS_LOW_WATERMARK_RATIO", "0.0")
# SeedVR2's CLI asks for the cudaMallocAsync allocator when it is imported, which is after torch has started here;
# PyTorch then aborts ("allocator backend parsed at runtime != at load time"). Fix the allocator before torch loads.
os.environ.setdefault("PYTORCH_CUDA_ALLOC_CONF", "backend:native")

import numpy as np
import torch
from PIL import Image

DEV = (torch.device("cuda") if torch.cuda.is_available()
       else torch.device("mps") if torch.backends.mps.is_available() else torch.device("cpu"))
MPS = DEV.type == "mps"


def log(*parts):
    print(*parts, file=sys.stderr, flush=True)


def progress(fraction):
    print(f"{max(0.0, min(1.0, fraction)) * 100:.2f}%", flush=True)


# ---------------------------------------------------------------------------------------------- frames in and out

def list_frames(folder):
    return sorted(f for f in os.listdir(folder) if f.lower().endswith(".png"))


def load_rgb(path):
    img = Image.open(path)
    alpha = img.getchannel("A") if img.mode in ("RGBA", "LA") or (img.mode == "P" and "transparency" in img.info) else None
    return img.convert("RGB"), alpha


def exact_size(img, w, h):
    return img if img.size == (w, h) else img.resize((w, h), Image.Resampling.LANCZOS)


def save(img, path, alpha=None):
    if alpha is not None:
        img = img.convert("RGBA")
        img.putalpha(exact_size(alpha, *img.size))
    ext = os.path.splitext(path)[1].lower()
    if ext in (".jpg", ".jpeg"):
        img.convert("RGB").save(path, quality=95)
    elif ext == ".webp":
        img.save(path, quality=95)
    else:
        img.save(path, compress_level=1)


def tensor_to_images(t):
    """[T,H,W,C] float in [0,1] -> list of PIL images."""
    a = (t.clamp(0, 1) * 255.0 + 0.5).to(torch.uint8).cpu().numpy()
    return [Image.fromarray(f) for f in a]


# ---------------------------------------------------------------------------------------------- SeedVR2

SEEDVR2_FILES = {
    "3b": "seedvr2_ema_3b_fp16.safetensors",
    "7b": "seedvr2_ema_7b_fp16.safetensors",
    "7b-sharp": "seedvr2_ema_7b_sharp_fp16.safetensors",
}


def run_seedvr2(a, frames, out_w, out_h):
    """frames: list of PIL images (one video chunk, or one image). Returns PIL images at out_w x out_h."""
    sys.path.insert(0, a.code)
    argv = sys.argv
    sys.argv = ["inference_cli.py", "unused.png"]
    import inference_cli as cli  # sets the MPS allocator environment and imports the project
    args = cli.parse_arguments()
    sys.argv = argv
    args.dit_model = SEEDVR2_FILES[a.model]
    args.model_dir = a.weights
    args.resolution = min(out_w, out_h)
    args.max_resolution = 0
    args.batch_size = max(1, a.batch)
    args.uniform_batch_size = False
    args.seed = a.seed
    args.color_correction = "lab"
    tile = a.tile if a.tile > 0 else 512
    args.vae_encode_tiled = args.vae_decode_tiled = True
    args.vae_encode_tile_size = args.vae_decode_tile_size = tile
    args.vae_encode_tile_overlap = args.vae_decode_tile_overlap = max(32, tile // 8)
    x = torch.from_numpy(np.stack([np.asarray(f) for f in frames])).to(torch.float16).div_(255.0)
    log(f"NOTE SeedVR2 {a.model}: {len(frames)} frame(s) -> {out_w}x{out_h}, batch {args.batch_size}, VAE tile {tile}")
    progress(0.05)
    y = cli._process_frames_core(x, args, "0", cli.debug, None)
    if y.shape[0] != len(frames):
        raise RuntimeError(f"SeedVR2 returned {y.shape[0]} frames for {len(frames)}")
    return [exact_size(im, out_w, out_h) for im in tensor_to_images(y)]


# ---------------------------------------------------------------------------------------------- FlashVSR+

def patch_flashvsr():
    import models.attention as matt
    import torch.nn.functional as F

    if DEV.type == "cuda":
        # Upstream runs as written on CUDA when its block-sparse kernel is installed. Without it (no wheel for
        # Windows on Arm, nor in most installs) its SDPA fallback refuses frames of about 720p and up.
        import importlib.util
        if importlib.util.find_spec("block_sparse_attn") is None:
            patch_flashvsr_attention(matt, F)
        return
    for name in ("set_device", "reset_peak_memory_stats", "synchronize", "empty_cache"):
        setattr(torch.cuda, name, lambda *a, **k: None)
    import models.embeddings as emb
    import models.dit as mdit

    original_sin = emb.sinusoidal_embedding_1d

    def sinusoidal(dim, position):  # float64 on the CPU (MPS has none), result back on the GPU
        return original_sin(dim, position.cpu()).to(position.device)

    def rope(x, shape, *, temporal_offset=0):  # rotation in float32 instead of float64
        angles = emb.rope_angles_3d(shape, x.shape[-1], x.device, temporal_offset=temporal_offset)
        xf = x.float().reshape(*x.shape[:-1], -1, 2)
        cos = angles.cos().view(1, 1, angles.shape[0], -1)
        sin = angles.sin().view(1, 1, angles.shape[0], -1)
        p, q = xf[..., 0], xf[..., 1]
        return torch.stack((p * cos - q * sin, q * cos + p * sin), dim=-1).flatten(-2).to(dtype=x.dtype)

    mdit.sinusoidal_embedding_1d = sinusoidal
    matt.apply_rope_3d = rope
    patch_flashvsr_attention(matt, F)


def patch_flashvsr_attention(matt, F):
    """Replaces upstream's SDPA fallback for block masks on big frames (MPS, and CUDA without block_sparse_attn)."""

    def sparse_sdpa(q, k, v, block_mask, bts):
        """Block-sparse attention without a dense token mask: each group of query blocks attends only to the key
        blocks it selected, gathered into a compact tensor. Same result as upstream's exact SDPA expansion."""
        B, H, Sq, D = q.shape
        Sk = k.shape[2]
        Qb, Kb = math.ceil(Sq / bts), math.ceil(Sk / bts)
        bm = block_mask.bool()[..., :Qb, :Kb].expand(B, H, Qb, Kb)
        empty = ~bm.any(-1)
        if empty.any():  # upstream falls back to the diagonal for rows that select nothing
            diag = torch.zeros_like(bm)
            r = torch.arange(min(Qb, Kb), device=bm.device)
            diag[..., r, r] = True
            bm = torch.where(empty.unsqueeze(-1), diag, bm)
        C = int(bm.sum(-1).max())
        sel, idx = bm.to(torch.int8).topk(C, dim=-1)
        if Kb * bts > Sk:
            k = F.pad(k, (0, 0, 0, Kb * bts - Sk))
            v = F.pad(v, (0, 0, 0, Kb * bts - Sk))
        valid_tok = torch.ones(Kb * bts, dtype=torch.bool, device=q.device)
        valid_tok[Sk:] = False
        valid_tok = valid_tok.view(Kb, bts)
        if Qb * bts > Sq:
            q = F.pad(q, (0, 0, 0, Qb * bts - Sq))
        qb, kb, vb = q.view(B, H, Qb, bts, D), k.view(B, H, Kb, bts, D), v.view(B, H, Kb, bts, D)
        out = torch.empty_like(qb)
        g = max(1, 192_000_000 // max(1, B * H * C * bts * D))
        for s0 in range(0, Qb, g):
            s1 = min(Qb, s0 + g)
            n = s1 - s0
            ix = idx[:, :, s0:s1]
            gi = ix.reshape(B, H, n * C, 1, 1).expand(B, H, n * C, bts, D)
            kg = kb.gather(2, gi).view(B, H, n, C * bts, D)
            vg = vb.gather(2, gi).view(B, H, n, C * bts, D)
            valid = (sel[:, :, s0:s1].bool().unsqueeze(-1) & valid_tok[ix]).view(B, H, n, 1, C * bts)
            out[:, :, s0:s1] = F.scaled_dot_product_attention(qb[:, :, s0:s1], kg, vg, attn_mask=valid)
        return out.view(B, H, Qb * bts, D)[:, :, :Sq]

    original_attention = matt.run_attention

    def run_attention(q, k, v, *, kernel="auto", token_mask=None, block_mask=None, block_token_size=None):
        # Upstream's SDPA fallback expands the block mask to one entry per token pair: fine up to ~720p, far too
        # big above. The gathered version is slower on small frames, so it only takes over for big ones.
        if block_mask is not None and q.shape[0] * q.shape[1] * q.shape[2] * k.shape[2] > 400_000_000:
            return sparse_sdpa(q, k, v, block_mask, block_token_size)
        return original_attention(q, k, v, kernel=kernel, token_mask=token_mask, block_mask=block_mask,
                                  block_token_size=block_token_size)

    matt.run_attention = run_attention


def run_flashvsr(a, frames, out_w, out_h):
    sys.path.insert(0, a.code)
    patch_flashvsr()
    import torch.nn.functional as F
    from inference import InferenceRequest, build_inference_pipeline
    from inference.loading import ModelPaths
    from inference.presets import stream_config_for_mode

    mode = a.model
    cfg = stream_config_for_mode(mode, device=str(DEV), seed=a.seed, hardware_profile="generic", color_correction=True)
    paths = ModelPaths(
        dit=os.path.join(a.weights, mode, "dit.safetensors"),
        lq_projection=os.path.join(a.weights, mode, "lq_proj_in.safetensors"),
        context=os.path.join(a.code, "prompt_tensor", "posi_prompt.pth"),
        tiny_decoder=os.path.join(a.weights, "TCDecoder.ckpt"),
    )
    t0 = time.time()
    pipe = build_inference_pipeline(cfg, paths)
    # The model works on sizes divisible by 128: upscale to the exact output size, pad the edges, crop afterwards.
    pw, ph = math.ceil(out_w / 128) * 128, math.ceil(out_h / 128) * 128
    log(f"NOTE FlashVSR+ {mode}: {len(frames)} frame(s) -> {out_w}x{out_h} (model {pw}x{ph}), loaded in {time.time() - t0:.1f}s")
    x = torch.from_numpy(np.stack([np.asarray(f) for f in frames])).permute(0, 3, 1, 2).float()  # F,C,H,W
    x = F.interpolate(x, size=(out_h, out_w), mode="bicubic", align_corners=False).clamp_(0, 255)
    x = F.pad(x, (0, pw - out_w, 0, ph - out_h), mode="replicate")
    x = x.div_(127.5).sub_(1.0).permute(1, 0, 2, 3).unsqueeze(0)  # 1,C,F,H,W in [-1,1]
    progress(0.05)
    res = pipe.infer(InferenceRequest(lq_video=x, height=ph, width=pw, fps=24.0))
    y = res.video[0].permute(1, 2, 3, 0)[:, :out_h, :out_w]  # F,H,W,C
    if y.shape[0] != len(frames):
        raise RuntimeError(f"FlashVSR+ returned {y.shape[0]} frames for {len(frames)}")
    return tensor_to_images((y.float() + 1.0) / 2.0)


# ---------------------------------------------------------------------------------------------- SUPIR

def patch_supir(code, weights):
    if MPS:  # upstream autocasts on "cuda"
        _autocast = torch.autocast

        class autocast_mps(_autocast):
            def __init__(self, device_type, *args, **kwargs):
                super().__init__("mps" if device_type == "cuda" else device_type, *args, **kwargs)

        torch.autocast = autocast_mps
        torch.cuda.amp.autocast = lambda *args, **kwargs: autocast_mps("mps", *args, **kwargs)

    import importlib.util
    kd = types.ModuleType("k_diffusion")  # only k_diffusion.sampling is used; the package __init__ needs training deps
    kd.__path__ = [os.path.dirname(importlib.util.find_spec("k_diffusion").origin)]
    sys.modules["k_diffusion"] = kd
    mac = types.ModuleType("modules.mac_specific")  # SUPIR's tiled VAE expects AUTOMATIC1111's helper module
    mac.has_mps = MPS
    mac.torch_mps_gc = torch.mps.empty_cache if MPS else (lambda: None)
    mods = types.ModuleType("modules")
    mods.mac_specific = mac
    sys.modules["modules"] = mods
    sys.modules["modules.mac_specific"] = mac

    sys.path.insert(0, code)
    import CKPT_PTH
    CKPT_PTH.SDXL_CLIP1_PATH = os.path.join(weights, "clip-vit-large-patch14")
    CKPT_PTH.SDXL_CLIP2_CKPT_PTH = None
    import transformers
    import open_clip
    import sgm.modules.encoders.modules as enc
    enc.SDXL_CLIP1_PATH = CKPT_PTH.SDXL_CLIP1_PATH
    enc.SDXL_CLIP2_CKPT_PTH = None
    # Both text encoders are built empty: their weights come from the SDXL checkpoint.
    enc.CLIPTextModel.from_pretrained = classmethod(
        lambda cls, path, *args, **kwargs: cls(transformers.CLIPTextConfig.from_pretrained(path)))
    create = open_clip.create_model_and_transforms
    enc.open_clip.create_model_and_transforms = lambda arch, device=None, pretrained=None, **kw: create(
        arch, device=device, pretrained=None, **kw)

    def text_forward(self, x, attn_mask=None):  # open_clip blocks are batch-first now; upstream permutes to LND
        outputs, blocks = {}, self.model.transformer.resblocks
        for i, r in enumerate(blocks):
            if i == len(blocks) - 1:
                outputs["penultimate"] = x
            x = r(x, attn_mask=attn_mask)
        outputs["last"] = x
        return outputs

    def encode(self, text):
        x = self.model.token_embedding(text) + self.model.positional_embedding
        x = self.text_transformer_forward(x, attn_mask=self.model.attn_mask)
        x["pooled"] = self.pool(self.model.ln_final(x["last"]), text)
        return x

    enc.FrozenOpenCLIPEmbedder2.text_transformer_forward = text_forward
    enc.FrozenOpenCLIPEmbedder2.encode_with_transformer = encode

    import SUPIR.utils.devices as sdev
    sdev.device = sdev.device_interrogate = DEV
    import SUPIR.utils.tilevae as tvae

    def vae_attention(net, h_):  # upstream always takes its xformers path
        q, k, v = net.q(h_), net.k(h_), net.v(h_)
        B, C, H, W = q.shape
        q, k, v = (t.reshape(B, 1, C, H * W).transpose(2, 3) for t in (q, k, v))
        out = torch.nn.functional.scaled_dot_product_attention(q, k, v)
        return net.proj_out(out.transpose(2, 3).reshape(B, C, H, W))

    tvae.xformer_attn_forward = vae_attention

    import sgm.modules.diffusionmodules.sampling as sampling

    def gaussian_weights(tile_width, tile_height, nbatches):  # tiled sampler: float64 on "cuda" upstream
        var = 0.01
        xs = np.arange(tile_width, dtype=np.float64)
        ys = np.arange(tile_height, dtype=np.float64)
        xp = np.exp(-(xs - (tile_width - 1) / 2) ** 2 / (tile_width * tile_width) / (2 * var)) / np.sqrt(2 * np.pi * var)
        yp = np.exp(-(ys - tile_height / 2) ** 2 / (tile_height * tile_height) / (2 * var)) / np.sqrt(2 * np.pi * var)
        w = torch.tensor(np.outer(yp, xp), dtype=torch.float32, device=DEV)
        return torch.tile(w, (nbatches, 4, 1, 1))

    sampling.gaussian_weights = gaussian_weights


SUPIR_POSITIVE = ("Cinematic, High Contrast, highly detailed, taken using a Canon EOS R camera, hyper detailed photo - "
                  "realistic maximum detail, 32k, Color Grading, ultra HD, extreme meticulous detailing, skin pore "
                  "detailing, hyper sharpness, perfect without deformations.")
SUPIR_NEGATIVE = ("painting, oil painting, illustration, drawing, art, sketch, oil painting, cartoon, CG Style, 3D render, "
                  "unreal engine, blurring, dirty, messy, worst quality, low quality, frames, watermark, signature, jpeg "
                  "artifacts, deformed, lowres, over-smooth")


def run_supir(a, frames, out_w, out_h):
    patch_supir(a.code, a.weights)
    from omegaconf import OmegaConf
    from SUPIR.util import instantiate_from_config, load_state_dict, PIL2Tensor, Tensor2PIL, convert_dtype

    tiled = out_w * out_h > 2048 * 2048
    cfg = OmegaConf.load(os.path.join(a.code, "options", "SUPIR_v0_tiled.yaml" if tiled else "SUPIR_v0.yaml"))
    cfg.model.params.sampler_config.params.device = str(DEV)
    t0 = time.time()
    model = instantiate_from_config(cfg.model).cpu()
    want = set(model.state_dict().keys())
    sd = load_state_dict(os.path.join(a.weights, "sd_xl_base_1.0_0.9vae.safetensors"))

    def rename(key):  # transformers 5 dropped the text_model level of CLIPTextModel
        r = key.replace(".transformer.text_model.", ".transformer.", 1)
        return r if r in want else key

    model.load_state_dict({rename(k): v for k, v in sd.items()}, strict=False)
    del sd
    missing = model.load_state_dict(load_state_dict(os.path.join(a.weights, f"SUPIR-{a.model}_fp16.safetensors")),
                                    strict=False).missing_keys
    missing = [k for k in missing if k != "denoiser.sigmas"]
    if missing:
        log(f"WARNING {len(missing)} weights not loaded, e.g. {missing[:3]}")
    model = model.half()
    model.ae_dtype = convert_dtype("bf16")
    model.model.dtype = convert_dtype("fp16")
    tile = a.tile if a.tile > 0 else 512
    model.init_tile_vae(encoder_tile_size=tile, decoder_tile_size=64)
    model = model.to(DEV)
    for obj in model.modules():  # the text encoders default to device="cuda"
        if getattr(obj, "device", None) in ("cuda", torch.device("cuda")):
            try:
                obj.device = str(DEV)
            except Exception:
                pass
    log(f"NOTE SUPIR {a.model}: loaded in {time.time() - t0:.1f}s; {a.steps} steps -> {out_w}x{out_h}" + (" (tiled)" if tiled else ""))
    progress(0.1)
    results = []
    for i, img in enumerate(frames):
        lq, h0, w0 = PIL2Tensor(img, upsacle=a.scale, min_size=1024)
        lq = lq.unsqueeze(0).to(DEV)[:, :3]
        quality = a.model == "v0Q"
        with torch.no_grad():
            samples = model.batchify_sample(
                lq, [""], num_steps=a.steps, restoration_scale=-1, s_churn=5, s_noise=1.003,
                cfg_scale=7.5 if quality else 4.0, control_scale=1.0, seed=a.seed, num_samples=1,
                p_p=SUPIR_POSITIVE, n_p=SUPIR_NEGATIVE, color_fix_type="Wavelet", use_linear_CFG=True,
                use_linear_control_scale=False, cfg_scale_start=4.0 if quality else 1.0, control_scale_start=0.0)
        results.append(exact_size(Tensor2PIL(samples[0], h0, w0), out_w, out_h))
        progress(0.1 + 0.9 * (i + 1) / len(frames))
    return results


# ---------------------------------------------------------------------------------------------- main

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--engine", required=True, choices=["seedvr2", "flashvsr", "supir"])
    p.add_argument("--code", required=True)
    p.add_argument("--weights", required=True)
    p.add_argument("--model", required=True)
    p.add_argument("--scale", type=int, required=True)
    p.add_argument("--input", required=True)
    p.add_argument("--output", required=True)
    p.add_argument("--batch", type=int, default=5)
    p.add_argument("--tile", type=int, default=0)
    p.add_argument("--steps", type=int, default=50)
    p.add_argument("--seed", type=int, default=42)
    a = p.parse_args()
    if DEV.type == "cpu":
        log("WARNING no GPU is available to PyTorch (CUDA or MPS); this will be extremely slow on the CPU")

    folder = os.path.isdir(a.input)
    names = list_frames(a.input) if folder else [os.path.basename(a.input)]
    if not names:
        raise SystemExit("no PNG frames in " + a.input)
    frames, alphas = [], []
    for n in names:
        img, alpha = load_rgb(os.path.join(a.input, n) if folder else a.input)
        frames.append(img)
        alphas.append(alpha)
    w, h = frames[0].size
    out_w, out_h = w * a.scale, h * a.scale
    t0 = time.time()
    run = {"seedvr2": run_seedvr2, "flashvsr": run_flashvsr, "supir": run_supir}[a.engine]
    out = run(a, frames, out_w, out_h)
    if folder:
        os.makedirs(a.output, exist_ok=True)
        for n, img in zip(names, out):
            save(img, os.path.join(a.output, n))
    else:
        save(out[0], a.output, alphas[0])
    progress(1.0)
    log(f"NOTE {len(out)} frame(s) in {time.time() - t0:.1f}s")


if __name__ == "__main__":
    main()
