"""Speaker diarization using ECAPA-TDNN neural embeddings via ONNX Runtime.

Uses a pre-trained speaker embedding model (Wespeaker ECAPA-TDNN, 24.9MB)
running on ONNX Runtime for GPU-accelerated speaker identification.
No API keys, fully offline, works with any audio source.
"""

from __future__ import annotations

import os
import numpy as np
import onnxruntime as ort


# ── Feature extraction (80-dim log Mel filterbank for ECAPA-TDNN) ────────

def _hz_to_mel(hz: float) -> float:
    return 2595.0 * np.log10(1.0 + hz / 700.0)


def _mel_to_hz(mel: float) -> float:
    return 700.0 * (10.0 ** (mel / 2595.0) - 1.0)


_filterbank_cache: dict[tuple, np.ndarray] = {}


def _mel_filterbank(num_filters: int, fft_size: int, sample_rate: int) -> np.ndarray:
    key = (num_filters, fft_size, sample_rate)
    if key in _filterbank_cache:
        return _filterbank_cache[key]

    low_mel = _hz_to_mel(20)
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


def compute_fbank(audio: np.ndarray, sample_rate: int = 16000,
                  n_mels: int = 80, n_fft: int = 512, hop: int = 160) -> np.ndarray:
    """Compute 80-dim log Mel filterbank features (what ECAPA-TDNN expects).

    Returns shape (n_frames, 80).
    """
    # Pre-emphasis
    emphasized = np.append(audio[0], audio[1:] - 0.97 * audio[:-1])

    n_frames = 1 + (len(emphasized) - n_fft) // hop
    if n_frames < 1:
        return np.zeros((1, n_mels), dtype=np.float32)

    indices = np.arange(n_fft)[None, :] + hop * np.arange(n_frames)[:, None]
    frames = emphasized[indices] * np.hamming(n_fft)

    power = np.abs(np.fft.rfft(frames, n=n_fft)) ** 2

    fb = _mel_filterbank(n_mels, n_fft, sample_rate)
    mel_spec = np.maximum(power @ fb.T, 1e-10)
    log_mel = np.log(mel_spec)

    # Mean normalization (CMVN)
    log_mel = log_mel - log_mel.mean(axis=0, keepdims=True)

    return log_mel.astype(np.float32)


# ── ONNX speaker embedding model ────────────────────────────────────────

def _find_model_path() -> str:
    """Find the ECAPA-TDNN ONNX model file."""
    # Check next to this source file
    here = os.path.dirname(os.path.abspath(__file__))
    candidates = [
        os.path.join(here, "models", "ecapa_tdnn.onnx"),
        os.path.join(here, "..", "audiospy", "models", "ecapa_tdnn.onnx"),
        os.path.join(os.getcwd(), "audiospy", "models", "ecapa_tdnn.onnx"),
    ]
    for p in candidates:
        if os.path.isfile(p):
            return p
    raise FileNotFoundError(
        "Speaker model not found. Expected at: audiospy/models/ecapa_tdnn.onnx\n"
        "Download from: https://huggingface.co/Wespeaker/wespeaker-ecapa-tdnn512-LM"
    )


class SpeakerEncoder:
    """ECAPA-TDNN speaker embedding model via ONNX Runtime.

    Always runs on CPU — the model is tiny (24.9MB, ~10ms per embedding)
    so GPU overhead isn't worth the extra CUDA DLL dependencies.
    GPU is reserved for Whisper where it matters.
    """

    def __init__(self, **kwargs):
        model_path = _find_model_path()

        # CPU-only: avoids needing cufft64_11.dll / cudart64_12.dll
        self.session = ort.InferenceSession(
            model_path, providers=["CPUExecutionProvider"]
        )
        print("  Speaker model loaded on CPU (ECAPA-TDNN, 192-dim)")

    def embed(self, audio: np.ndarray, sample_rate: int = 16000) -> np.ndarray:
        """Extract 192-dim speaker embedding from audio.

        Args:
            audio: float32 mono audio, any length
            sample_rate: must be 16000

        Returns:
            L2-normalized 192-dim embedding vector
        """
        fbank = compute_fbank(audio, sample_rate)
        # Add batch dimension: (1, T, 80)
        feats = fbank[np.newaxis, :, :]

        emb = self.session.run(["embs"], {"feats": feats})[0][0]  # (192,)

        # L2 normalize
        norm = np.linalg.norm(emb)
        if norm > 1e-8:
            emb = emb / norm
        return emb


# ── Speaker tracker ──────────────────────────────────────────────────────

class SpeakerDiarizer:
    """Tracks and identifies speakers using neural embeddings.

    Uses ECAPA-TDNN (pre-trained on 5994 speakers from VoxCeleb2) to
    extract 192-dim speaker embeddings, then tracks speakers across
    chunks using cosine similarity matching.

    Per-segment analysis: uses Whisper's segment timestamps to identify
    each sentence's speaker individually, so multiple speakers within
    one audio chunk are correctly labeled.
    """

    def __init__(self, similarity_threshold: float = 0.55,
                 max_speakers: int = 10, use_gpu: bool = True):
        self.similarity_threshold = similarity_threshold
        self.max_speakers = max_speakers
        self.encoder = SpeakerEncoder(use_gpu=use_gpu)
        # (label, embedding_sum, count)
        self._speakers: list[tuple[str, np.ndarray, int]] = []
        self._next_id = 1

    def identify_segments(self, audio: np.ndarray, sample_rate: int = 16000,
                          seg_starts: list[float] | None = None,
                          seg_ends: list[float] | None = None) -> list[str]:
        """Identify speakers for each transcription segment.

        Uses Whisper's segment timestamps to extract per-segment audio
        and identify each speaker individually.
        """
        if seg_starts is not None and seg_ends is not None:
            labels = []
            for start, end in zip(seg_starts, seg_ends):
                s = int(start * sample_rate)
                e = int(end * sample_rate)
                e = min(e, len(audio))
                # Need at least 0.3s of audio for reliable embedding
                if e - s < int(0.3 * sample_rate):
                    seg_audio = audio
                else:
                    seg_audio = audio[s:e]
                labels.append(self._identify_one(seg_audio, sample_rate))
            return labels

        return [self._identify_one(audio, sample_rate)]

    def identify(self, audio: np.ndarray, sample_rate: int = 16000) -> str:
        return self._identify_one(audio, sample_rate)

    def _identify_one(self, audio: np.ndarray, sample_rate: int) -> str:
        # Skip near-silent audio
        rms = np.sqrt(np.mean(audio ** 2))
        if rms < 0.005:
            return self._speakers[0][0] if self._speakers else "Speaker 1"

        emb = self.encoder.embed(audio, sample_rate)

        if not self._speakers:
            return self._add_speaker(emb)

        # Find best matching speaker (cosine sim on L2-normalized vectors = dot product)
        best_sim = -1.0
        best_idx = -1
        for i, (label, emb_sum, count) in enumerate(self._speakers):
            avg_emb = emb_sum / count
            avg_norm = np.linalg.norm(avg_emb)
            if avg_norm > 1e-8:
                sim = float(np.dot(emb, avg_emb / avg_norm))
            else:
                sim = 0.0
            if sim > best_sim:
                best_sim = sim
                best_idx = i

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
