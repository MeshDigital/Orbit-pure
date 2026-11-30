"""PyTorch reference for Tests/StemBenchmark: separates each prepared track's mix.wav with the official
Demucs package, so the benchmark can check that ORBIT's ONNX path reproduces it.

Runs in any Python with demucs + torch + soundfile (Singularity's inference venv has them):

    <python> Tools/StemBench/reference_separate.py <tracks dir> htdemucs_ft [--limit N]
    <python> Tools/StemBench/reference_separate.py <tracks dir> htdemucs

Writes <track>/torch_<model>/{drums,bass,other,vocals}.wav (float32, 44.1 kHz) and times-torch_<model>.json.
shifts=0 and no outer normalisation, so the input is exactly what the ONNX path gets (the networks
normalise each chunk themselves); overlap 0.25 as in ORBIT.
"""

from __future__ import annotations

import json
import os
import sys
import time
from pathlib import Path


def main() -> int:
    if len(sys.argv) < 3:
        print(__doc__)
        return 1
    tracks_dir, model_name = Path(sys.argv[1]), sys.argv[2]
    limit = int(sys.argv[sys.argv.index("--limit") + 1]) if "--limit" in sys.argv else 999

    import soundfile as sf
    import torch
    from demucs.apply import apply_model
    from demucs.pretrained import get_model

    device = "cuda" if torch.cuda.is_available() else "cpu"
    t0 = time.perf_counter()
    model = get_model(model_name)
    model.eval()
    print(f"{model_name} loaded on {device} in {time.perf_counter() - t0:.1f}s")

    tracks = json.loads((tracks_dir / "tracks.json").read_text(encoding="utf-8"))[:limit]
    times: dict[str, float] = {}
    for track in tracks:
        folder = tracks_dir / track["Slug"]
        audio, rate = sf.read(str(folder / "mix.wav"), dtype="float32", always_2d=True)
        assert rate == model.samplerate, f"{folder}: {rate} Hz, model wants {model.samplerate}"
        wav = torch.from_numpy(audio.T.copy())
        if device == "cuda":
            torch.cuda.synchronize()
        t = time.perf_counter()
        with torch.no_grad():
            sources = apply_model(model, wav[None], device=device, split=True, overlap=0.25, shifts=0, progress=False)[0]
        if device == "cuda":
            torch.cuda.synchronize()
        times[track["Slug"]] = time.perf_counter() - t
        out = folder / f"torch_{model_name}"
        out.mkdir(exist_ok=True)
        for i, name in enumerate(model.sources):
            sf.write(str(out / f"{name}.wav"), sources[i].T.cpu().numpy(), model.samplerate, subtype="FLOAT")
        print(f"  {track['Slug']:<50} {times[track['Slug']]:6.1f}s")

    peak = torch.cuda.max_memory_allocated() / 2**20 if device == "cuda" else 0.0
    (tracks_dir / f"times-torch_{model_name}.json").write_text(json.dumps(
        {"Set": f"torch_{model_name}", "Provider": f"PyTorch {device}", "PeakWorkingSetMb": peak, "Seconds": times}, indent=2))
    return 0


if __name__ == "__main__":
    os.environ.setdefault("TORCH_HOME", str(Path(os.environ.get("LOCALAPPDATA", Path.home())) / "Singularity" / "models" / "torch"))
    sys.exit(main())
