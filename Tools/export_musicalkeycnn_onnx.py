"""Export MusicalKeyCNN (KeyNet) to ONNX for ORBIT's in-process key detection (#698).

MusicalKeyCNN: https://github.com/a1ex90/MusicalKeyCNN (MIT, code and weights), a PyTorch
re-implementation of Korzeniowski & Widmer (2018), "Genre-Agnostic Key Classification with
Convolutional Neural Networks". 24 classes: 0-11 = Camelot 1A-12A (minor), 12-23 = 1B-12B (major).

Input: a log-magnitude CQT, log1p(|librosa.cqt(y, sr=44100, hop_length=8820, n_bins=105,
bins_per_octave=24, fmin=65)|), last two frames dropped, shaped (batch, 1, 105, frames). ORBIT
rebuilds that CQT in C# (Services/AudioAnalysis/MusicalKeyCqt.cs); --fixture writes librosa's
output and the model's logits for a fixed test signal so the C# side can be checked against it.

Usage (any Python with torch, onnx, onnxruntime, librosa):
  python Tools/export_musicalkeycnn_onnx.py --weights keynet.pt --out Tools/Models/musicalkeycnn.onnx
  python Tools/export_musicalkeycnn_onnx.py --weights keynet.pt --out x.onnx \
      --fixture Tests/SLSKDONET.Tests/Services/AudioAnalysis/Fixtures/musicalkeycnn_cqt_fixture.json

keynet.pt: https://raw.githubusercontent.com/a1ex90/MusicalKeyCNN/main/checkpoints/keynet.pt
(SHA-256 fc92072f1b9b19552ce3b74a9c8ce0cecb97633a12ae524ac0d93c05800e354e). It is loaded with
weights_only=True, so the file can't run code.
"""

import argparse
import hashlib
import json

import numpy as np
import torch
import torch.nn as nn

KEYNET_SHA256 = "fc92072f1b9b19552ce3b74a9c8ce0cecb97633a12ae524ac0d93c05800e354e"
SR, HOP, N_BINS, BPO, FMIN = 44100, 8820, 105, 24, 65


# ── KeyNet, as in MusicalKeyCNN's model.py (MIT) ─────────────────────────────
class BasicConv2d(nn.Module):
    def __init__(self, in_channels, out_channels, kernel_size):
        super().__init__()
        self.conv = nn.Conv2d(in_channels, out_channels, kernel_size, padding="same", bias=False)
        self.bn = nn.BatchNorm2d(out_channels)
        self.elu = nn.ELU(inplace=True)

    def forward(self, x):
        return self.elu(self.bn(self.conv(x)))


class KeyNet(nn.Module):
    def __init__(self, num_classes=24, in_channels=1, Nf=20, p=0.5):
        super().__init__()
        self.conv1 = BasicConv2d(in_channels, Nf, 5)
        self.conv2 = BasicConv2d(Nf, Nf, 3)
        self.pool1 = nn.MaxPool2d(2)
        self.dropout1 = nn.Dropout2d(p)
        self.conv3 = BasicConv2d(Nf, 2 * Nf, 3)
        self.conv4 = BasicConv2d(2 * Nf, 2 * Nf, 3)
        self.pool2 = nn.MaxPool2d(2)
        self.dropout2 = nn.Dropout2d(p)
        self.conv5 = BasicConv2d(2 * Nf, 4 * Nf, 3)
        self.conv6 = BasicConv2d(4 * Nf, 4 * Nf, 3)
        self.pool3 = nn.MaxPool2d(2)
        self.dropout3 = nn.Dropout2d(p)
        self.conv7 = BasicConv2d(4 * Nf, 8 * Nf, 3)
        self.dropout4 = nn.Dropout2d(p)
        self.conv8 = BasicConv2d(8 * Nf, 8 * Nf, 3)
        self.dropout5 = nn.Dropout2d(p)
        self.conv9 = BasicConv2d(8 * Nf, num_classes, 1)
        self.global_avgpool = nn.AdaptiveAvgPool2d((1, 1))

    def forward(self, x):
        x = self.dropout1(self.pool1(self.conv2(self.conv1(x))))
        x = self.dropout2(self.pool2(self.conv4(self.conv3(x))))
        x = self.dropout3(self.pool3(self.conv6(self.conv5(x))))
        x = self.dropout4(self.conv7(x))
        x = self.dropout5(self.conv8(x))
        x = self.conv9(x)
        return torch.flatten(self.global_avgpool(x), 1)


def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def cqt_input(y):
    """MusicalKeyCNN's predict_keys.preprocess_audio, from mono float audio at 44.1 kHz."""
    import librosa

    spec = np.log1p(np.abs(librosa.cqt(y, sr=SR, hop_length=HOP, n_bins=N_BINS, bins_per_octave=BPO, fmin=FMIN)))
    return spec[:, 0:-2].astype(np.float32)


# (frequency Hz, amplitude): an A minor triad (A3, C4, E4) over a soft A2 bass.
# Pure tones, so MusicalKeyCnnTests can rebuild the exact signal in C#.
TEST_TONES = [(220.0, 0.3), (261.63, 0.25), (329.63, 0.25), (110.0, 0.2)]


def test_signal():
    """20 s at 44.1 kHz: the sum of TEST_TONES, computed in float64 and stored as float32."""
    t = np.arange(SR * 20) / SR
    y = sum(a * np.sin(2 * np.pi * f * t) for f, a in TEST_TONES)
    return y.astype(np.float32)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--weights", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--fixture", help="also write librosa's CQT and the logits for a fixed test signal")
    args = ap.parse_args()

    digest = sha256(args.weights)
    if digest != KEYNET_SHA256:
        raise SystemExit(f"{args.weights}: SHA-256 {digest} is not MusicalKeyCNN's keynet.pt")

    model = KeyNet()
    model.load_state_dict(torch.load(args.weights, map_location="cpu", weights_only=True))
    model.eval()

    dummy = torch.randn(1, 1, N_BINS, 300)
    torch.onnx.export(
        model, dummy, args.out,
        input_names=["cqt"], output_names=["logits"],
        dynamic_axes={"cqt": {0: "batch", 3: "frames"}, "logits": {0: "batch"}},
        opset_version=17, dynamo=False,
    )

    import onnxruntime as ort

    session = ort.InferenceSession(args.out, providers=["CPUExecutionProvider"])
    worst = 0.0
    for frames in (40, 300, 1700):
        x = torch.randn(1, 1, N_BINS, frames)
        with torch.no_grad():
            ref = model(x).numpy()
        got = session.run(None, {"cqt": x.numpy()})[0]
        worst = max(worst, float(np.abs(ref - got).max()))
    print(f"wrote {args.out} ({sha256(args.out)}); max |torch - onnx| = {worst:.2e}")
    if worst > 1e-3:
        raise SystemExit("ONNX output differs from PyTorch")

    if args.fixture:
        spec = cqt_input(test_signal())
        with torch.no_grad():
            logits = model(torch.from_numpy(spec)[None, None]).numpy()[0]
        with open(args.fixture, "w", encoding="utf-8") as f:
            json.dump({
                "note": "librosa CQT (MusicalKeyCNN preprocessing) and KeyNet logits for "
                        "Tools/export_musicalkeycnn_onnx.py test_signal(); regenerate with --fixture",
                "librosa": __import__("librosa").__version__,
                "bins": int(spec.shape[0]),
                "frames": int(spec.shape[1]),
                "tones": TEST_TONES,
                "cqt": [round(float(v), 5) for v in spec.flatten()],  # row-major (bin, frame)
                "logits": [round(float(v), 5) for v in logits],
                "predicted": int(np.argmax(logits)),
            }, f)
        print(f"wrote {args.fixture}: {spec.shape}, predicted class {int(np.argmax(logits))}")


if __name__ == "__main__":
    main()
