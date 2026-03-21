"""Offline speaker diarization using voice feature embeddings + cosine clustering.

No API keys, no heavy models — runs fully locally using numpy + sklearn.
Extracts rich voice features (MFCCs + deltas + spectral + pitch) from audio
segments and uses online cosine-similarity tracking to identify speakers.

Note: Works best with real human speech. Synthetic/TTS voices may be harder
to distinguish since they lack natural vocal tract variation.
"""

from __future__ import annotations

import numpy as np


# ── MFCC extraction ──────────────────────────────────────────────────────

def _hz_to_mel(hz: float) -> float:
    return 2595.0 * np.log10(1.0 + hz / 700.0)


def _mel_to_hz(mel: float) -> float:
    return 700.0 * (10.0 ** (mel / 2595.0) - 1.0)


_filterbank_cache: dict[tuple, np.ndarray] = {}


def _mel_filterbank(num_filters: int, fft_size: int, sample_rate: int) -> np.ndarray:
    key = (num_filters, fft_size, sample_rate)
    if key in _filterbank_cache:
        return _filterbank_cache[key]

    low_mel = _hz_to_mel(80)
    high_mel = _hz_to_mel(sample_rate / 2)
    mel_points = np.linspace(low_mel, high_mel, num_filters + 2)
    hz_points = np.array([_mel_to_hz(m) for m in mel_points])
    bins = np.floor((fft_size + 1) * hz_points / sample_rate).astype(int)

    filters = np.zeros((num_filters, fft_size // 2 + 1))
    for i in range(num_filters):
        for j in range(bins[i], bins[i + 1]):
            filters[i, j] = (j - bins[i]) / max(bins[i + 1] - bins[i], 1)
        for j in range(bins[i + 1], bins[i + 2]):
            filters[i, j] = (bins[i + 2] - j) / max(bins[i + 2] - bins[i + 1], 1)

    _filterbank_cache[key] = filters
    return filters


_dct_cache: dict[tuple, np.ndarray] = {}


def _dct_matrix(n_mfcc: int, n_mels: int) -> np.ndarray:
    key = (n_mfcc, n_mels)
    if key in _dct_cache:
        return _dct_cache[key]
    mat = np.zeros((n_mfcc, n_mels))
    for k in range(n_mfcc):
        mat[k] = np.cos(np.pi * k * (2 * np.arange(n_mels) + 1) / (2 * n_mels))
    _dct_cache[key] = mat
    return mat


def extract_mfcc(audio: np.ndarray, sample_rate: int = 16000,
                 n_mfcc: int = 20, n_fft: int = 1024, hop: int = 256,
                 n_mels: int = 40) -> np.ndarray:
    """Extract MFCC features. Returns shape (n_frames, n_mfcc)."""
    emphasized = np.append(audio[0], audio[1:] - 0.97 * audio[:-1])

    n_frames = 1 + (len(emphasized) - n_fft) // hop
    if n_frames < 1:
        return np.zeros((1, n_mfcc))

    indices = np.arange(n_fft)[None, :] + hop * np.arange(n_frames)[:, None]
    frames = emphasized[indices] * np.hamming(n_fft)

    power = np.abs(np.fft.rfft(frames, n=n_fft)) ** 2 / n_fft

    fb = _mel_filterbank(n_mels, n_fft, sample_rate)
    mel_spec = np.maximum(power @ fb.T, np.finfo(float).eps)
    log_mel = np.log(mel_spec)

    return log_mel @ _dct_matrix(n_mfcc, n_mels).T


def _compute_deltas(features: np.ndarray, width: int = 2) -> np.ndarray:
    padded = np.pad(features, ((width, width), (0, 0)), mode="edge")
    denom = 2 * sum(n * n for n in range(1, width + 1))
    deltas = np.zeros_like(features)
    for n in range(1, width + 1):
        deltas += n * (padded[width + n: width + n + len(features)] -
                       padded[width - n: width - n + len(features)])
    return deltas / denom


def _spectral_features(audio: np.ndarray, sample_rate: int, n_fft: int = 1024, hop: int = 256) -> np.ndarray:
    n_frames = 1 + (len(audio) - n_fft) // hop
    if n_frames < 1:
        return np.zeros((1, 4))

    indices = np.arange(n_fft)[None, :] + hop * np.arange(n_frames)[:, None]
    frames = audio[indices] * np.hamming(n_fft)
    mag = np.abs(np.fft.rfft(frames, n=n_fft))

    freqs = np.fft.rfftfreq(n_fft, 1.0 / sample_rate)
    mag_sum = np.maximum(mag.sum(axis=1, keepdims=True), 1e-8)

    centroid = (mag * freqs).sum(axis=1) / mag_sum[:, 0]
    bandwidth = np.sqrt((mag * (freqs - centroid[:, None]) ** 2).sum(axis=1) / mag_sum[:, 0])

    # Spectral rolloff 85%
    cumsum = np.cumsum(mag, axis=1)
    rolloff = freqs[np.argmax(cumsum >= 0.85 * cumsum[:, -1:], axis=1)]

    # Spectral flatness (geometric mean / arithmetic mean of power)
    power = mag ** 2 + 1e-10
    geo_mean = np.exp(np.mean(np.log(power), axis=1))
    arith_mean = np.mean(power, axis=1)
    flatness = geo_mean / (arith_mean + 1e-10)

    return np.stack([centroid, bandwidth, rolloff, flatness], axis=1)


def _pitch_estimate(audio: np.ndarray, sample_rate: int = 16000) -> float:
    min_samples = sample_rate // 4
    if len(audio) < min_samples:
        return 0.0

    center = len(audio) // 2
    half = sample_rate // 8
    chunk = audio[max(0, center - half): center + half]

    corr = np.correlate(chunk, chunk, mode="full")
    corr = corr[len(corr) // 2:]

    min_lag = sample_rate // 500  # 500 Hz max pitch
    max_lag = min(sample_rate // 60, len(corr) - 1)  # 60 Hz min pitch
    if min_lag >= max_lag:
        return 0.0

    search = corr[min_lag:max_lag]
    if len(search) == 0 or np.max(search) < 0.1 * corr[0]:
        return 0.0

    return sample_rate / (np.argmax(search) + min_lag)


def segment_embedding(audio: np.ndarray, sample_rate: int = 16000) -> np.ndarray:
    """Extract a rich embedding vector for speaker identification.

    87-dim: 20 MFCCs (mean+std) + 20 delta MFCCs (mean+std) + 4 spectral (mean+std) + pitch
    """
    mfcc = extract_mfcc(audio, sample_rate)
    delta = _compute_deltas(mfcc)
    spectral = _spectral_features(audio, sample_rate)
    pitch = _pitch_estimate(audio, sample_rate)

    return np.concatenate([
        mfcc.mean(axis=0), mfcc.std(axis=0),
        delta.mean(axis=0), delta.std(axis=0),
        spectral.mean(axis=0), spectral.std(axis=0),
        np.array([pitch / 500.0]),
    ])


# ── Speaker tracker ──────────────────────────────────────────────────────

def _cosine_sim(a: np.ndarray, b: np.ndarray) -> float:
    na, nb = np.linalg.norm(a), np.linalg.norm(b)
    if na < 1e-8 or nb < 1e-8:
        return 0.0
    return float(np.dot(a, b) / (na * nb))


class SpeakerDiarizer:
    """Tracks and identifies speakers across audio chunks.

    Uses online cosine-similarity matching against a speaker bank.
    Each speaker's embedding is a running average that adapts over time.
    """

    def __init__(self, similarity_threshold: float = 0.85, max_speakers: int = 10):
        self.similarity_threshold = similarity_threshold
        self.max_speakers = max_speakers
        # (label, embedding_sum, count)
        self._speakers: list[tuple[str, np.ndarray, int]] = []
        self._next_id = 1

    def identify(self, audio: np.ndarray, sample_rate: int = 16000) -> str:
        """Identify the speaker. Returns 'Speaker 1', 'Speaker 2', etc."""
        emb = segment_embedding(audio, sample_rate)

        if not self._speakers:
            return self._add_speaker(emb)

        best_sim, best_idx = max(
            ((_cosine_sim(emb, s[1] / s[2]), i) for i, s in enumerate(self._speakers)),
            key=lambda x: x[0],
        )

        if best_sim >= self.similarity_threshold:
            label, emb_sum, count = self._speakers[best_idx]
            self._speakers[best_idx] = (label, emb_sum + emb, count + 1)
            return label

        if len(self._speakers) < self.max_speakers:
            return self._add_speaker(emb)

        return self._speakers[best_idx][0]

    def _add_speaker(self, emb: np.ndarray) -> str:
        label = f"Speaker {self._next_id}"
        self._speakers.append((label, emb.copy(), 1))
        self._next_id += 1
        return label

    def reset(self):
        self._speakers.clear()
        self._next_id = 1

    @property
    def speaker_count(self) -> int:
        return len(self._speakers)
