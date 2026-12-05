"""
Export LAION CLAP small (`laion/clap-htsat-unfused`, Apache-2.0) audio encoder + projection
to ONNX and precompute genre/mood text prototype embeddings (#699, Epic #701).

Dropping the 127 MB RoBERTa text encoder leaves a single 28.2M-param audio encoder
(111.9 MB FP32, ~56 MB FP16, ~29 MB INT8) with input `input_features [1, 1, 1001, 64]`
(48 kHz 64-bin log-mel spectrogram) and L2-normalized output `embedding [1, 512]`.

Usage:
  python Tools/export_clap_audio_onnx.py --out-dir ./clap_export
"""

import argparse
import json
import os
import time
import torch
import torch.nn as nn
from transformers import ClapModel, ClapProcessor


MOOD_PROMPTS = {
    "aggressive": ["aggressive heavy hard distorted intense electronic club music", "dark angry energetic hard bass track"],
    "dark": ["dark ominous moody industrial underground electronic music", "brooding shadowy deep bass track"],
    "energetic": ["high energy upbeat driving peak-time dancefloor banger", "fast pumping energetic rave track"],
    "uplifting": ["uplifting euphoric melodic anthemic dance music", "bright joyful hands-in-the-air club track"],
    "chill": ["chill relaxed mellow laid-back atmospheric downtempo music", "calm soothing ambient electronic track"],
    "sad": ["melancholic emotional sad bittersweet minor-key song", "heartfelt somber moody vocal track"],
}

GENRE_PROMPTS = {
    "DrumAndBass": [
        "drum and bass electronic music with fast breakbeats at 174 bpm",
        "neurofunk liquid drum and bass track with heavy reese bass",
        "jungle drum and bass club track",
    ],
    "Dubstep": [
        "dubstep electronic music with heavy wobble bass and half-time 140 bpm drums",
        "heavy bass riddim dubstep club track",
        "deep dubstep sub bass electronic music",
    ],
    "Techno": [
        "techno electronic club music with driving four on the floor kick drum",
        "dark industrial hard techno warehouse track",
        "minimal acid techno electronic dance music",
    ],
    "House": [
        "house electronic dance music with groovy four on the floor beat at 124 bpm",
        "tech house deep house club track",
        "vocal house melodic house dance music",
    ],
    "Other": [
        "pop rock hip hop rap song with singing or guitar",
        "ambient cinematic orchestral acoustic instrumental music",
        "trance electro synthpop indie disco music",
    ],
}


class ClapAudioEncoder(nn.Module):
    def __init__(self, clap: ClapModel):
        super().__init__()
        self.audio_model = clap.audio_model
        self.audio_projection = clap.audio_projection

    def forward(self, input_features: torch.Tensor) -> torch.Tensor:
        out = self.audio_model(input_features=input_features)
        emb = self.audio_projection(out.pooler_output)
        return emb / emb.norm(dim=-1, keepdim=True).clamp(min=1e-8)


def encode_prototypes(clap: ClapModel, proc: ClapProcessor, prompt_map: dict) -> dict:
    result = {}
    with torch.no_grad():
        for key, prompts in prompt_map.items():
            tin = proc(text=prompts, return_tensors="pt", padding=True)
            tf = clap.get_text_features(**tin)
            tf = tf / tf.norm(dim=-1, keepdim=True).clamp(min=1e-8)
            proto = tf.mean(dim=0)
            proto = proto / proto.norm().clamp(min=1e-8)
            result[key] = [round(float(x), 6) for x in proto.cpu().tolist()]
    return result


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--model", default="laion/clap-htsat-unfused")
    p.add_argument("--out-dir", default=".")
    args = p.parse_args()

    os.makedirs(args.out_dir, exist_ok=True)
    t0 = time.time()
    clap = ClapModel.from_pretrained(args.model).eval()
    proc = ClapProcessor.from_pretrained(args.model)

    enc = ClapAudioEncoder(clap).eval()
    dummy_audio = [torch.randn(48000 * 10).numpy()]
    inp = proc(audios=dummy_audio, sampling_rate=48000, return_tensors="pt")["input_features"]

    onnx_path = os.path.join(args.out_dir, "clap_htsat_audio_fp32.onnx")
    with torch.no_grad():
        torch.onnx.export(
            enc,
            (inp,),
            onnx_path,
            input_names=["input_features"],
            output_names=["embedding"],
            opset_version=17,
            do_constant_folding=True,
        )
    mb = os.path.getsize(onnx_path) / (1024 * 1024)
    print(f"Exported {onnx_path} ({mb:.1f} MB) in {time.time() - t0:.1f}s")

    proto_path = os.path.join(args.out_dir, "clap_text_prototypes.json")
    payload = {
        "model": args.model,
        "license": "Apache-2.0",
        "embeddingDim": 512,
        "moods": encode_prototypes(clap, proc, MOOD_PROMPTS),
        "genres": encode_prototypes(clap, proc, GENRE_PROMPTS),
    }
    with open(proto_path, "w", encoding="utf-8") as f:
        json.dump(payload, f, indent=2)
    print(f"Wrote precomputed text prototypes to {proto_path} ({os.path.getsize(proto_path) / 1024:.1f} KB)")


if __name__ == "__main__":
    main()
