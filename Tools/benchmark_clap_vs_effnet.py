"""
#699 Benchmark: Compare LAION CLAP (`laion/clap-htsat-unfused`, Apache-2.0) against
Discogs-EffNet on the exact same GenreBenchmark `--audio` sample:
  1. Zero-shot CLAP (precomputed text prompts)
  2. Clean tag-trained linear genre head (5-fold stratified CV, audio-only and +BPM)
  3. Side-by-side 20-track similarity comparison (EffNet 1280-d vs CLAP 512-d)

Usage:
  python Tools/benchmark_clap_vs_effnet.py --db library_copy.db --effnet-cache genre_audio_cache_100.json --out-dir ./clap_bench
"""

import argparse
import json
import os
import sqlite3
import time
import librosa
import numpy as np
import torch
from transformers import ClapModel, ClapProcessor
from export_clap_audio_onnx import GENRE_PROMPTS

BUCKETS = ["Other", "DrumAndBass", "Dubstep", "Techno", "House"]
CLUB = ["DrumAndBass", "Dubstep", "Techno", "House"]


def map_bucket(genres_str: str) -> str:
    g = (genres_str or "").lower()
    if any(k in g for k in ["drum & bass", "drum and bass", "dnb", "jungle", "neurofunk", "liquid funk", "jump up", "halftime"]):
        return "DrumAndBass"
    if any(k in g for k in ["dubstep", "riddim", "brostep", "deep dubstep"]):
        return "Dubstep"
    if any(k in g for k in ["techno", "hard techno", "minimal techno", "acid techno", "industrial techno"]):
        return "Techno"
    if any(k in g for k in ["house", "tech house", "deep house", "progressive house", "bass house", "afro house", "melodic house", "uk garage", "garage"]):
        return "House"
    return "Other"


def stratified_5fold_ids(labels):
    folds = np.zeros(len(labels), dtype=int)
    for bi in range(len(BUCKETS)):
        idxs = [i for i, l in enumerate(labels) if l == bi]
        for k, idx in enumerate(idxs):
            folds[idx] = k % 5
    return folds


def fit_linear_head(X_tr, y_tr, X_te, lam=0.5):
    Y_oh = np.eye(len(BUCKETS), dtype=np.float32)[y_tr]
    D = X_tr.shape[1]
    W = np.linalg.solve(X_tr.T @ X_tr + lam * np.eye(D, dtype=np.float32), X_tr.T @ Y_oh)
    return np.argmax(X_te @ W, axis=1)


def score_preds(name, y_idx, preds_idx):
    acc = (y_idx == preds_idx).mean() * 100.0
    f1s = {}
    for bi, b in enumerate(BUCKETS):
        tp = ((y_idx == bi) & (preds_idx == bi)).sum()
        fp = ((y_idx != bi) & (preds_idx == bi)).sum()
        fn = ((y_idx == bi) & (preds_idx != bi)).sum()
        p = tp / (tp + fp) if (tp + fp) else 0.0
        r = tp / (tp + fn) if (tp + fn) else 0.0
        f1s[b] = 2 * p * r / (p + r) if (p + r) else 0.0
    club_f1 = float(np.mean([f1s[b] for b in CLUB]))
    print(f"\n-- {name} (n={len(y_idx)}) --")
    print(f"Accuracy {acc:.1f}% | club macro-F1 {club_f1:.3f}")
    print("  F1: " + "  ".join(f"{b}={f1s[b]:.3f}" for b in BUCKETS))
    return acc, club_f1, f1s


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--db", required=True, help="Read-only copy of library.db")
    p.add_argument("--effnet-cache", required=True, help="JSON cache written by GenreBenchmark --audio-cache")
    p.add_argument("--out-dir", default=".")
    args = p.parse_args()

    os.makedirs(args.out_dir, exist_ok=True)
    clap_cache_path = os.path.join(args.out_dir, "clap_embeddings.json")
    sim_report_path = os.path.join(args.out_dir, "similarity_20_side_by_side.md")

    raw_cache = json.load(open(args.effnet_cache, "r", encoding="utf-8"))
    effnet_cache = {item["Hash"]: item for item in raw_cache} if isinstance(raw_cache, list) else raw_cache
    hashes = list(effnet_cache.keys())

    conn = sqlite3.connect(f"file:{args.db}?mode=ro", uri=True)
    meta = {}
    for h in hashes:
        row = conn.execute(
            "SELECT Artist, Title, FilePath, Genres, PrimaryGenre, BPM FROM LibraryEntries WHERE UniqueHash = ? LIMIT 1",
            (h,),
        ).fetchone()
        if row:
            artist, title, path, genres, primary, bpm = row
            meta[h] = {
                "artist": artist or "",
                "title": title or "",
                "path": path or "",
                "bpm": float(bpm or effnet_cache[h].get("Bpm") or 0.0),
                "truth": map_bucket(genres or primary or ""),
            }
    conn.close()

    model = ClapModel.from_pretrained("laion/clap-htsat-unfused").eval()
    proc = ClapProcessor.from_pretrained("laion/clap-htsat-unfused")

    clap_embs = json.load(open(clap_cache_path, "r", encoding="utf-8")) if os.path.exists(clap_cache_path) else {}
    pending = [h for h in hashes if h not in clap_embs and h in meta and os.path.exists(meta[h]["path"])]
    if pending:
        t0 = time.time()
        for idx, h in enumerate(pending, 1):
            path = meta[h]["path"]
            try:
                dur = librosa.get_duration(path=path)
                crops = []
                for frac in (0.25, 0.50, 0.75):
                    off = max(0.0, min(dur - 10.0, dur * frac - 5.0))
                    y, _ = librosa.load(path, sr=48000, mono=True, offset=off, duration=10.0)
                    if len(y) > 4800:
                        crops.append(y)
                if not crops:
                    continue
                inputs = proc(audios=crops, sampling_rate=48000, return_tensors="pt", padding=True)
                with torch.no_grad():
                    feats = model.get_audio_features(**inputs)
                    feats = feats / feats.norm(dim=-1, keepdim=True).clamp(min=1e-8)
                    emb = feats.mean(dim=0)
                    emb = (emb / emb.norm().clamp(min=1e-8)).cpu().numpy().tolist()
                clap_embs[h] = emb
            except Exception as e:
                print(f"  skip {meta[h]['title']}: {e}")
            if idx % 10 == 0 or idx == len(pending):
                print(f"  CLAP embedded {idx}/{len(pending)} ({(time.time()-t0)/idx:.2f} s/track)")
                json.dump(clap_embs, open(clap_cache_path, "w", encoding="utf-8"))

    valid = [h for h in hashes if h in clap_embs and h in meta and effnet_cache[h].get("Embedding")]
    X_clap = np.array([clap_embs[h] for h in valid], dtype=np.float32)
    X_eff = np.array([effnet_cache[h]["Embedding"] for h in valid], dtype=np.float32)
    X_eff = X_eff / np.maximum(1e-8, np.linalg.norm(X_eff, axis=1, keepdims=True))
    y_idx = np.array([BUCKETS.index(meta[h]["truth"]) for h in valid])
    bpms = np.array([meta[h]["bpm"] for h in valid], dtype=np.float32)

    # Zero-shot CLAP
    proto = []
    for b in BUCKETS:
        tin = proc(text=GENRE_PROMPTS[b], return_tensors="pt", padding=True)
        with torch.no_grad():
            tf = model.get_text_features(**tin)
            tf = tf / tf.norm(dim=-1, keepdim=True).clamp(min=1e-8)
            p_vec = tf.mean(dim=0)
            p_vec = (p_vec / p_vec.norm().clamp(min=1e-8)).cpu().numpy()
        proto.append(p_vec)
    score_preds("CLAP Zero-Shot", y_idx, np.argmax(X_clap @ np.stack(proto, axis=0).T, axis=1))

    folds = stratified_5fold_ids(y_idx)
    bpm_feats = np.stack([
        (bpms - 130.0) / 40.0,
        (bpms >= 160).astype(np.float32),
        ((bpms >= 135) & (bpms < 155)).astype(np.float32),
        ((bpms >= 115) & (bpms < 135)).astype(np.float32),
    ], axis=1) * 0.25

    for label, X in [
        ("CLAP + Linear Head (5-fold CV)", X_clap),
        ("CLAP + Linear Head + BPM (5-fold CV)", np.concatenate([X_clap, bpm_feats], axis=1)),
        ("EffNet + Linear Head (5-fold CV)", X_eff),
    ]:
        preds = np.zeros_like(y_idx)
        for f in range(5):
            te = folds == f
            preds[te] = fit_linear_head(X[~te], y_idx[~te], X[te])
        score_preds(label, y_idx, preds)

    # 20-track side-by-side similarity report
    sim_c = X_clap @ X_clap.T
    sim_e = X_eff @ X_eff.T
    np.fill_diagonal(sim_c, -9.0)
    np.fill_diagonal(sim_e, -9.0)

    lines = ["# #699 Side-by-Side Similarity Comparison (20 tracks)\n"]
    picked = []
    for bi in range(len(BUCKETS)):
        picked.extend([i for i, l in enumerate(y_idx) if l == bi][:4])
    for i in picked:
        m = meta[valid[i]]
        top_e = np.argsort(-sim_e[i])[:5]
        top_c = np.argsort(-sim_c[i])[:5]
        lines.append(f"### {m['artist']} — {m['title']} (`{m['truth']}`, {m['bpm']:.0f} BPM)")
        lines.append("| Rank | Discogs-EffNet (old) | LAION CLAP (new) |")
        lines.append("|---:|---|---|")
        for r in range(5):
            me = meta[valid[top_e[r]]]
            mc = meta[valid[top_c[r]]]
            lines.append(f"| {r+1} | {me['artist']} — {me['title']} (`{me['truth']}`, {sim_e[i, top_e[r]]:.2f}) | {mc['artist']} — {mc['title']} (`{mc['truth']}`, {sim_c[i, top_c[r]]:.2f}) |")
        lines.append("")
    open(sim_report_path, "w", encoding="utf-8").write("\n".join(lines))
    print(f"Wrote {sim_report_path}")


if __name__ == "__main__":
    main()
