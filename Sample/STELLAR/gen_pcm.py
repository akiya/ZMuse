#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
STELLAR OVERDRIVE 用 PCM8 (8-bit Signed PCM / 15,625 Hz) 波形生成スクリプト

外部サンプルを一切使用せず、すべて標準ライブラリのみで
オリジナル合成波形（ドラム・シンバル・タム・オーケストラヒット 14 種）を生成します。
出力は符号付き 8-bit 整数（-128〜127）の生バイナリ (.P8) です。
"""

import math
import os
import random
import struct

SAMPLE_RATE = 15625  # PCM8 @F6 固定レート (Hz)
OUT_DIR = os.path.dirname(os.path.abspath(__file__))


def clamp(x: float, lo: float = -1.0, hi: float = 1.0) -> float:
    return lo if x < lo else (hi if x > hi else x)


def soft_clip(x: float, drive: float = 1.0) -> float:
    """アナログ感のあるソフトクリッピング（tanh）"""
    return math.tanh(x * drive)


def write_p8(filename: str, samples: list[float], target_peak: float = 0.92) -> None:
    """浮動小数点波形 (-1..1 付近) を正規化・DC除去・フェードアウトして .P8 保存"""
    n = len(samples)
    if n == 0:
        raise ValueError(f"{filename}: サンプルが空です")

    # DC オフセット除去
    mean = sum(samples) / n
    data = [s - mean for s in samples]

    # 末尾 4ms フェードアウト（プチノイズ防止）
    fade_len = min(int(SAMPLE_RATE * 0.004), n // 4)
    for i in range(fade_len):
        data[n - 1 - i] *= i / float(fade_len)

    # 正規化
    peak = max(abs(s) for s in data)
    scale = (target_peak / peak) if peak > 1e-6 else 1.0

    # 偶数バイト長に揃える（PCM8 安全対策）
    if len(data) % 2 == 1:
        data.append(0.0)

    out_bytes = bytearray()
    for s in data:
        v = int(round(clamp(s * scale, -1.0, 1.0) * 127.0))
        v = max(-128, min(127, v))
        out_bytes.extend(struct.pack("b", v))

    path = os.path.join(OUT_DIR, filename)
    with open(path, "wb") as f:
        f.write(out_bytes)
    print(f"  生成: {filename:<10s}  {len(out_bytes):5d} bytes  ({len(out_bytes) / SAMPLE_RATE * 1000:5.1f} ms)")


def make_kick() -> list[float]:
    """タイトで重厚な STG 用バスドラム (160Hz -> 42Hz ピッチスイープ + クリック)"""
    rng = random.Random(101)
    dur = 0.145
    n = int(SAMPLE_RATE * dur)
    out = []
    phase = 0.0
    for i in range(n):
        t = i / SAMPLE_RATE
        # 鋭いピッチエンベロープ（アタックの抜けとローの芯）
        freq = 42.0 + 118.0 * math.exp(-t * 36.0) + 180.0 * math.exp(-t * 220.0)
        phase += 2.0 * math.pi * freq / SAMPLE_RATE
        body = math.sin(phase) * math.exp(-t * 21.0)
        # 2次倍音で X68000 らしいパンチ感
        punch = 0.28 * math.sin(phase * 2.0) * math.exp(-t * 48.0)
        # ビータークリック
        click = (0.45 * math.sin(2.0 * math.pi * 1900.0 * t) + 0.35 * (rng.random() * 2.0 - 1.0)) * math.exp(-t * 420.0)
        out.append(soft_clip(body + punch + click, drive=1.55))
    return out


def make_snare() -> list[float]:
    """抜ける胴鳴り＋スナッピー＋短いゲートリバーブ風スネアドラム"""
    rng = random.Random(202)
    dur = 0.225
    n = int(SAMPLE_RATE * dur)
    out = []
    phase1 = 0.0
    phase2 = 0.0
    prev1 = 0.0
    prev2 = 0.0
    lp = 0.0
    for i in range(n):
        t = i / SAMPLE_RATE
        # 胴鳴り (195Hz -> 128Hz) + 上側ハーモニック
        f1 = 128.0 + 67.0 * math.exp(-t * 38.0)
        f2 = 310.0 + 95.0 * math.exp(-t * 45.0)
        phase1 += 2.0 * math.pi * f1 / SAMPLE_RATE
        phase2 += 2.0 * math.pi * f2 / SAMPLE_RATE
        body = (0.78 * math.sin(phase1) + 0.26 * math.sin(phase2)) * math.exp(-t * 22.0)

        # バンドパス風ノイズ（HP + LP）
        raw = rng.random() * 2.0 - 1.0
        hp = raw - 0.55 * prev1
        prev1 = raw
        lp = lp + 0.42 * (hp - lp)
        snappy = (hp * 0.55 + lp * 0.65) * math.exp(-t * 15.5)

        # 短いゲートリバーブ感（80〜150ms にかけて持ち上げて落とす）
        if 0.045 <= t < 0.145:
            rev_env = 0.24 * math.exp(-(t - 0.045) * 9.0)
            snappy += (raw - 0.35 * prev2) * rev_env
        prev2 = raw

        # アタックのトランジェント
        attack = 0.35 * (raw - prev1 * 0.2) * math.exp(-t * 300.0)
        out.append(soft_clip(body * 0.95 + snappy * 1.15 + attack, drive=1.35))
    return out


def make_hihat(dur: float, decay: float, seed: int, body_gain: float = 0.55) -> list[float]:
    """金属倍音クラスタ＋ハイパスノイズによるハイハット（クローズ／オープン共用）"""
    rng = random.Random(seed)
    n = int(SAMPLE_RATE * dur)
    out = []
    # TR-808 / アーケード風の非整数比金属オシレータ群（エイリアシングも味として活用）
    freqs = [2850.0, 3490.0, 4120.0, 4870.0, 5630.0, 6480.0]
    prev_n = 0.0
    prev_hp = 0.0
    for i in range(n):
        t = i / SAMPLE_RATE
        metal = 0.0
        for f in freqs:
            metal += 1.0 if math.sin(2.0 * math.pi * f * t) >= 0.0 else -1.0
        metal /= len(freqs)

        noise = rng.random() * 2.0 - 1.0
        hp1 = noise - 0.80 * prev_n
        prev_n = noise
        hp2 = hp1 - 0.62 * prev_hp
        prev_hp = hp1

        env = math.exp(-t * decay)
        if t < 0.002:
            env *= t / 0.002
        out.append(soft_clip((metal * body_gain + hp2 * 0.95) * env, drive=1.15))
    return out


def make_crash() -> list[float]:
    """煌びやかで長い減衰のクラッシュシンバル"""
    rng = random.Random(404)
    dur = 0.88
    n = int(SAMPLE_RATE * dur)
    out = []
    freqs = [1940.0, 2380.0, 2910.0, 3520.0, 4050.0, 4690.0, 5340.0, 6190.0]
    prev_n = 0.0
    prev_hp = 0.0
    for i in range(n):
        t = i / SAMPLE_RATE
        metal = 0.0
        for idx, f in enumerate(freqs):
            w = math.sin(2.0 * math.pi * f * t + idx * 0.7)
            metal += math.tanh(w * 2.5)
        metal /= len(freqs)

        noise = rng.random() * 2.0 - 1.0
        hp1 = noise - 0.72 * prev_n
        prev_n = noise
        hp2 = hp1 - 0.48 * prev_hp
        prev_hp = hp1

        # 初撃のバースト＋ロングシマー
        env = 0.55 * math.exp(-t * 3.1) + 0.45 * math.exp(-t * 10.5)
        if t < 0.003:
            env *= t / 0.003
        # わずかなうねりでリアルなシンバル感を演出
        shimmer = 0.9 + 0.1 * math.sin(2.0 * math.pi * 19.0 * t)
        out.append(soft_clip((metal * 0.42 + hp2 * 0.88) * env * shimmer, drive=1.1))
    return out


def make_tom(f_start: float, f_end: float, dur: float, decay: float, seed: int) -> list[float]:
    """パンチのあるアーケード風エレクトリック/アコースティック系タム"""
    rng = random.Random(seed)
    n = int(SAMPLE_RATE * dur)
    out = []
    phase = 0.0
    prev = 0.0
    for i in range(n):
        t = i / SAMPLE_RATE
        freq = f_end + (f_start - f_end) * math.exp(-t * 24.0)
        phase += 2.0 * math.pi * freq / SAMPLE_RATE
        body = math.sin(phase) * 0.85 + math.sin(phase * 1.98) * 0.22
        env = math.exp(-t * decay)
        raw = rng.random() * 2.0 - 1.0
        stick = (raw - 0.4 * prev) * math.exp(-t * 180.0) * 0.35
        prev = raw
        out.append(soft_clip(body * env + stick, drive=1.35))
    return out


def midi_to_hz(midi: int) -> float:
    return 440.0 * (2.0 ** ((midi - 69) / 12.0))


def make_orch_hit(root_midi: int, is_minor: bool, seed: int) -> list[float]:
    """
    重厚なオーケストラヒット（X68000 STG の定番キメ音）
    デチューンしたノコギリ波ブラス/ストリングス和音 + 低域インパクト + ノイズアタック
    """
    rng = random.Random(seed)
    dur = 0.33
    n = int(SAMPLE_RATE * dur)
    # 構成音（パワーコード + 3度 + オクターブ上）
    third = 3 if is_minor else 4
    intervals = [0, 7, 12, 12 + third, 19, 24]
    # 各音に微デチューンを与えて厚いアンサンブル感を作る
    detunes = [-0.011, 0.0, 0.012]
    voices: list[tuple[float, float]] = []
    for iv in intervals:
        base_f = midi_to_hz(root_midi + iv)
        # 高域の折り返しノイズを抑えるため帯域制限寄りの重み付け
        w = 1.0 if iv <= 12 else (0.72 if iv <= 19 else 0.48)
        for d in detunes:
            voices.append((base_f * (1.0 + d), w))

    # 各ボイスの初期位相を分散してピーク張り付きを緩和
    phases = [rng.random() for _ in voices]
    out = []
    lp1 = 0.0
    lp2 = 0.0
    timpani_phase = 0.0
    timpani_f0 = midi_to_hz(root_midi - 12)

    for i in range(n):
        t = i / SAMPLE_RATE
        # 帯域を抑えたノコギリ波合成（基本波〜5倍音まで加算合成）
        sig = 0.0
        for idx, (f, w) in enumerate(voices):
            p = phases[idx] + f / SAMPLE_RATE
            if p >= 1.0:
                p -= int(p)
            phases[idx] = p
            ang = 2.0 * math.pi * p
            saw = math.sin(ang) * 0.62
            if f * 2.0 < 6200.0:
                saw += math.sin(ang * 2.0) * 0.34
            if f * 3.0 < 6200.0:
                saw += math.sin(ang * 3.0) * 0.22
            if f * 4.0 < 6200.0:
                saw += math.sin(ang * 4.0) * 0.14
            if f * 5.0 < 6200.0:
                saw += math.sin(ang * 5.0) * 0.09
            sig += saw * w
        sig /= len(voices) * 0.45

        # 2段ローパスで「ブラスが開いて閉じる」フィルタスイープを表現
        cutoff_coeff = 0.18 + 0.58 * math.exp(-t * 14.0)
        lp1 += cutoff_coeff * (sig - lp1)
        lp2 += cutoff_coeff * (lp1 - lp2)

        # ティンパニ＋打撃アタック
        tf = timpani_f0 * (1.0 + 0.35 * math.exp(-t * 40.0))
        timpani_phase += 2.0 * math.pi * tf / SAMPLE_RATE
        timp = 0.55 * math.sin(timpani_phase) * math.exp(-t * 11.0)
        burst = (rng.random() * 2.0 - 1.0) * 0.38 * math.exp(-t * 75.0)

        env = math.exp(-t * 7.8)
        if t < 0.004:
            env *= t / 0.004
        out.append(soft_clip((lp2 * 1.15 + timp + burst) * env, drive=1.45))
    return out


def main() -> None:
    os.makedirs(OUT_DIR, exist_ok=True)
    print(f"PCM8 波形生成開始 -> {OUT_DIR}")

    # ドラム・パーカッション 8 種
    write_p8("KICK.P8",  make_kick(), 0.94)
    write_p8("SNARE.P8", make_snare(), 0.92)
    write_p8("HH_CL.P8", make_hihat(dur=0.056, decay=58.0, seed=301, body_gain=0.58), 0.78)
    write_p8("HH_OP.P8", make_hihat(dur=0.256, decay=11.0, seed=302, body_gain=0.52), 0.80)
    write_p8("CRASH.P8", make_crash(), 0.86)
    write_p8("TOM_H.P8", make_tom(245.0, 152.0, dur=0.180, decay=15.0, seed=501), 0.88)
    write_p8("TOM_M.P8", make_tom(180.0, 108.0, dur=0.205, decay=13.0, seed=502), 0.88)
    write_p8("TOM_L.P8", make_tom(130.0,  72.0, dur=0.240, decay=11.0, seed=503), 0.90)

    # オーケストラヒット 6 種 (D minor キー構成音)
    write_p8("HIT_D.P8",  make_orch_hit(50, True,  seed=601), 0.92)  # Dm
    write_p8("HIT_F.P8",  make_orch_hit(53, False, seed=602), 0.92)  # F
    write_p8("HIT_G.P8",  make_orch_hit(55, True,  seed=603), 0.92)  # Gm
    write_p8("HIT_A.P8",  make_orch_hit(57, False, seed=604), 0.92)  # A
    write_p8("HIT_BB.P8", make_orch_hit(58, False, seed=605), 0.92)  # Bb
    write_p8("HIT_C.P8",  make_orch_hit(60, False, seed=606), 0.92)  # C

    print("全 14 種類の PCM8 波形生成が完了しました。")


if __name__ == "__main__":
    main()
