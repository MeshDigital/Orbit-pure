"""
Export HTDemucs (v4) to ONNX with STFT/iSTFT moved outside the ONNX graph (#677 V6).

Why:
  Community htdemucs ONNX exports bake 4096-point STFT/iSTFT DFT matmuls into the graph (~316 MB),
  which causes DirectML OOMs on 8 GB GPUs. Moving STFT/iSTFT into C# (`DemucsStft.cs`) shrinks
  each model to ~166 MB and enables ~10x faster DirectML GPU inference (~0.13 s / 7.8 s chunk on
  an RTX 5060 Laptop GPU) on any Windows GPU with zero CUDA DLLs.

Usage:
  python Tools/export_htdemucs_external_stft.py --model htdemucs --out htdemucs_ext_stft.onnx
  python Tools/export_htdemucs_external_stft.py --model htdemucs_ft --out-dir ./models
"""

import argparse
import os
import time
import torch
import torch.nn as nn
from einops import rearrange
from demucs.pretrained import get_model

torch.backends.mha.set_fastpath_enabled(False)


class HTDemucsExternalStft(nn.Module):
    def __init__(self, core):
        super().__init__()
        self.core = core

    def forward(self, mix, mag):
        core = self.core
        x = mag
        B, C, Fq, T = x.shape

        mean = x.mean(dim=(1, 2, 3), keepdim=True)
        std = x.std(dim=(1, 2, 3), keepdim=True)
        x = (x - mean) / (1e-5 + std)

        xt = mix
        meant = xt.mean(dim=(1, 2), keepdim=True)
        stdt = xt.std(dim=(1, 2), keepdim=True)
        xt = (xt - meant) / (1e-5 + stdt)

        saved, saved_t, lengths, lengths_t = [], [], [], []
        for idx, encode in enumerate(core.encoder):
            lengths.append(x.shape[-1])
            inject = None
            if idx < len(core.tencoder):
                lengths_t.append(xt.shape[-1])
                tenc = core.tencoder[idx]
                xt = tenc(xt)
                if not tenc.empty:
                    saved_t.append(xt)
                else:
                    inject = xt
            x = encode(x, inject)
            if idx == 0 and core.freq_emb is not None:
                frs = torch.arange(x.shape[-2], device=x.device)
                emb = core.freq_emb(frs).t()[None, :, :, None].expand_as(x)
                x = x + core.freq_emb_scale * emb
            saved.append(x)

        if core.crosstransformer:
            if core.bottom_channels:
                b, c, f, t = x.shape
                x = rearrange(x, "b c f t -> b c (f t)")
                x = core.channel_upsampler(x)
                x = rearrange(x, "b c (f t) -> b c f t", f=f)
                xt = core.channel_upsampler_t(xt)
            x, xt = core.crosstransformer(x, xt)
            if core.bottom_channels:
                x = rearrange(x, "b c f t -> b c (f t)")
                x = core.channel_downsampler(x)
                x = rearrange(x, "b c (f t) -> b c f t", f=f)
                xt = core.channel_downsampler_t(xt)

        for idx, decode in enumerate(core.decoder):
            skip = saved.pop(-1)
            x, pre = decode(x, skip, lengths.pop(-1))
            offset = core.depth - len(core.tdecoder)
            if idx >= offset:
                tdec = core.tdecoder[idx - offset]
                length_t = lengths_t.pop(-1)
                if tdec.empty:
                    pre = pre[:, :, 0]
                    xt, _ = tdec(pre, None, length_t)
                else:
                    skip = saved_t.pop(-1)
                    xt, _ = tdec(xt, skip, length_t)

        S = len(core.sources)
        x = x.view(B, S, -1, Fq, T) * std[:, None] + mean[:, None]
        xt = xt.view(B, S, -1, mix.shape[-1]) * stdt[:, None] + meant[:, None]
        return xt, x


def export_one(core, out_path: str):
    t0 = time.time()
    wrapper = HTDemucsExternalStft(core.eval()).eval()
    length = int(core.segment * core.samplerate)
    dummy_mix = torch.randn(1, 2, length)
    with torch.no_grad():
        dummy_mag = core._magnitude(core._spec(dummy_mix))
        torch.onnx.export(
            wrapper,
            (dummy_mix, dummy_mag),
            out_path,
            input_names=["mix", "mag"],
            output_names=["xt", "x"],
            opset_version=17,
            do_constant_folding=True,
        )
    mb = os.path.getsize(out_path) / (1024 * 1024)
    print(f"Exported {out_path} ({mb:.1f} MB) in {time.time() - t0:.1f}s")


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--model", default="htdemucs", choices=["htdemucs", "htdemucs_ft"])
    p.add_argument("--out", help="Output ONNX path (for single-model htdemucs)")
    p.add_argument("--out-dir", default=".", help="Output directory (for htdemucs_ft 4-model bag)")
    args = p.parse_args()

    bag = get_model(args.model)
    if args.model == "htdemucs":
        export_one(bag.models[0], args.out or os.path.join(args.out_dir, "htdemucs_ext_stft.onnx"))
    else:
        os.makedirs(args.out_dir, exist_ok=True)
        # htdemucs_ft bag order matches Demucs sources: drums, bass, other, vocals
        names = ["drums", "bass", "other", "vocals"]
        for name, sub in zip(names, bag.models):
            export_one(sub, os.path.join(args.out_dir, f"htdemucs_ft_{name}_ext_stft.onnx"))


if __name__ == "__main__":
    main()
