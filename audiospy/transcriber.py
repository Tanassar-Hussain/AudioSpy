"""GPU-accelerated transcription using faster-whisper."""

from __future__ import annotations

import numpy as np
from faster_whisper import WhisperModel


class Transcriber:
    """Transcribes audio using faster-whisper with CUDA GPU acceleration."""

    def __init__(
        self,
        model_size: str = "small",
        device: str = "cuda",
        compute_type: str = "float16",
        language: str = "en",
    ):
        self.language = language

        if device == "auto":
            try:
                import ctranslate2
                device = "cuda" if ctranslate2.get_cuda_device_count() > 0 else "cpu"
            except Exception:
                device = "cpu"

        if device == "cpu":
            compute_type = "int8"

        print(f"  Loading Whisper '{model_size}' on {device} ({compute_type})...")
        try:
            self.model = WhisperModel(
                model_size,
                device=device,
                compute_type=compute_type,
                num_workers=2,
                cpu_threads=4,
            )
        except Exception as e:
            if device == "cuda":
                print(f"  [warn] CUDA failed ({e}), falling back to CPU...")
                self.model = WhisperModel(
                    model_size, device="cpu", compute_type="int8",
                    num_workers=2, cpu_threads=4,
                )
                device = "cpu"
            else:
                raise
        print(f"  Model loaded on {device.upper()}.")

    def transcribe(self, audio: np.ndarray) -> list[dict]:
        """Transcribe float32 16kHz mono audio array."""
        segments, _ = self.model.transcribe(
            audio,
            language=self.language,
            beam_size=3,
            best_of=1,
            temperature=0.0,
            vad_filter=True,
            vad_parameters=dict(
                min_silence_duration_ms=200,
                speech_pad_ms=100,
                threshold=0.3,
            ),
            condition_on_previous_text=False,
            no_speech_threshold=0.45,
            log_prob_threshold=-0.8,
            without_timestamps=False,
        )

        results = []
        for seg in segments:
            text = seg.text.strip()
            if text and not self._is_hallucination(text):
                results.append({
                    "start": seg.start,
                    "end": seg.end,
                    "text": text,
                })
        return results

    def _is_hallucination(self, text: str) -> bool:
        t = text.lower().strip()
        hallucinations = {
            "thank you", "thanks for watching", "subscribe",
            "like and subscribe", "please subscribe",
            "thank you for watching", "you", "...", "the end",
            "bye", "goodbye", "thanks", "thank you.",
        }
        if t in hallucinations:
            return True
        words = t.split()
        if len(words) >= 3 and len(set(words)) == 1:
            return True
        return False
