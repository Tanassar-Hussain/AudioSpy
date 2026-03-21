"""WASAPI loopback audio capture with VAD-triggered smart chunking."""

from __future__ import annotations

import threading
import queue
import time
import numpy as np
import pyaudiowpatch as pyaudio
from datetime import datetime

WHISPER_SAMPLE_RATE = 16000


class AudioCapture:
    """Captures system audio via WASAPI loopback with speech-aware chunking.

    Instead of fixed intervals, uses energy-based VAD to detect speech
    boundaries and sends complete utterances for transcription.
    """

    def __init__(
        self,
        device_index: int | None = None,
        output_queue: queue.Queue | None = None,
        min_chunk_sec: float = 1.5,
        max_chunk_sec: float = 5.0,
        silence_threshold_sec: float = 0.6,
        energy_threshold: int = 300,
    ):
        self.device_index = device_index
        self.output_queue = output_queue or queue.Queue(maxsize=10)
        self.min_chunk_sec = min_chunk_sec
        self.max_chunk_sec = max_chunk_sec
        self.silence_threshold_sec = silence_threshold_sec
        self.energy_threshold = energy_threshold
        self._pa = pyaudio.PyAudio()
        self._stream = None
        self._buffer: list[bytes] = []
        self._lock = threading.Lock()
        self._running = threading.Event()
        self._device_info = None
        self._chunk_thread = None
        self._channels = 0
        self._rate = 0

    def _get_all_loopback_devices(self) -> list[dict]:
        """Return all WASAPI loopback devices."""
        return [
            self._pa.get_device_info_by_index(i)
            for i in range(self._pa.get_device_count())
            if self._pa.get_device_info_by_index(i).get("isLoopbackDevice")
        ]

    def get_loopback_device(self) -> dict:
        if self.device_index is not None:
            return self._pa.get_device_info_by_index(self.device_index)

        try:
            wasapi_info = self._pa.get_host_api_info_by_type(pyaudio.paWASAPI)
        except OSError:
            raise RuntimeError("WASAPI not available on this system")

        default_output = self._pa.get_device_info_by_index(
            wasapi_info["defaultOutputDevice"]
        )
        default_prefix = default_output["name"].split(" (")[0]

        loopbacks = self._get_all_loopback_devices()

        # Prefer loopback matching default output
        for dev in loopbacks:
            if dev["name"].startswith(default_prefix):
                return dev

        # Fallback: any loopback
        if loopbacks:
            return loopbacks[0]

        raise RuntimeError("No WASAPI loopback device found.")

    def list_loopback_devices(self) -> list[dict]:
        return self._get_all_loopback_devices()

    def start(self):
        self._device_info = self.get_loopback_device()
        self._channels = int(self._device_info["maxInputChannels"])
        self._rate = int(self._device_info["defaultSampleRate"])
        self._running.set()

        frames_per_buffer = self._rate // 10  # ~100ms

        print(f"  [capture] Device: {self._device_info['name']}")
        print(f"  [capture] Native: {self._channels}ch @ {self._rate}Hz")
        print(f"  [capture] VAD: energy>{self.energy_threshold}, "
              f"silence>{self.silence_threshold_sec}s, "
              f"chunk={self.min_chunk_sec}-{self.max_chunk_sec}s")

        def callback(in_data, frame_count, time_info, status):
            if self._running.is_set():
                with self._lock:
                    self._buffer.append(in_data)
            return (in_data, pyaudio.paContinue)

        self._stream = self._pa.open(
            format=pyaudio.paInt16,
            channels=self._channels,
            rate=self._rate,
            input=True,
            input_device_index=self._device_info["index"],
            frames_per_buffer=frames_per_buffer,
            stream_callback=callback,
        )
        self._stream.start_stream()

        self._chunk_thread = threading.Thread(
            target=self._vad_chunk_loop, daemon=True, name="vad-chunker"
        )
        self._chunk_thread.start()

    def _resample(self, audio: np.ndarray, orig_rate: int, target_rate: int) -> np.ndarray:
        if orig_rate == target_rate:
            return audio
        target_len = int(len(audio) * target_rate / orig_rate)
        indices = np.linspace(0, len(audio) - 1, target_len)
        return np.interp(indices, np.arange(len(audio)), audio).astype(np.float32)

    def _drain_buffer(self) -> np.ndarray | None:
        """Drain raw buffer into int16 numpy array."""
        with self._lock:
            if not self._buffer:
                return None
            frames = b"".join(self._buffer)
            self._buffer.clear()
        if len(frames) == 0:
            return None
        return np.frombuffer(frames, dtype=np.int16)

    def _vad_chunk_loop(self):
        """VAD-triggered chunking: accumulate speech, send on silence boundary."""
        speech_buffer: list[np.ndarray] = []
        speech_start_time = None
        speech_duration = 0.0
        silence_duration = 0.0

        def _reset(include_silence=True):
            nonlocal speech_buffer, speech_start_time, speech_duration, silence_duration
            speech_buffer, speech_start_time, speech_duration = [], None, 0.0
            if include_silence:
                silence_duration = 0.0

        def _try_flush():
            """Flush speech buffer if we have enough, then reset."""
            self._flush_speech(speech_buffer, speech_start_time, speech_duration)
            _reset()

        while self._running.is_set():
            time.sleep(0.05)

            raw = self._drain_buffer()
            if raw is None:
                silence_duration += 0.05
                if speech_buffer and silence_duration >= self.silence_threshold_sec:
                    _try_flush()
                continue

            peak = int(np.max(np.abs(raw)))
            frame_duration = len(raw) / self._channels / self._rate

            if peak >= self.energy_threshold:
                if not speech_buffer:
                    speech_start_time = datetime.now()
                speech_buffer.append(raw)
                speech_duration += frame_duration
                silence_duration = 0.0

                if speech_duration >= self.max_chunk_sec:
                    _try_flush()
            else:
                silence_duration += frame_duration
                if speech_buffer:
                    speech_buffer.append(raw)
                    speech_duration += frame_duration
                    if silence_duration >= self.silence_threshold_sec:
                        _try_flush()

        # Flush remaining on shutdown
        if speech_buffer:
            self._flush_speech(speech_buffer, speech_start_time, speech_duration)

    def _flush_speech(self, frames: list[np.ndarray], start_time: datetime, duration: float):
        """Validate and send speech chunk."""
        if duration < self.min_chunk_sec:
            return
        self._send_chunk(frames, start_time)

    def _send_chunk(self, speech_frames: list[np.ndarray], start_time: datetime):
        """Process and enqueue a speech chunk."""
        audio_i16 = np.concatenate(speech_frames)
        peak = int(np.max(np.abs(audio_i16)))
        duration = len(audio_i16) / self._channels / self._rate

        # Mix to mono
        if self._channels > 1:
            audio_i16 = audio_i16.reshape(-1, self._channels).mean(axis=1)

        # Convert to float32 and resample to 16kHz
        audio_f32 = audio_i16.astype(np.float32) / 32768.0
        audio_f32 = self._resample(audio_f32, self._rate, WHISPER_SAMPLE_RATE)

        print(f"  [capture] {duration:.1f}s peak={peak} -> transcribing")

        chunk_data = {
            "audio": audio_f32,
            "sample_rate": WHISPER_SAMPLE_RATE,
            "timestamp": start_time,
        }

        self._enqueue(chunk_data)

    def _enqueue(self, item):
        """Put item on queue, dropping oldest if full."""
        try:
            self.output_queue.put_nowait(item)
        except queue.Full:
            try:
                self.output_queue.get_nowait()
            except queue.Empty:
                pass
            self.output_queue.put_nowait(item)

    def stop(self):
        self._running.clear()
        if self._chunk_thread:
            self._chunk_thread.join(timeout=3)
        if self._stream:
            try:
                self._stream.stop_stream()
                self._stream.close()
            except Exception:
                pass
        try:
            self._pa.terminate()
        except Exception:
            pass

    @property
    def device_name(self) -> str:
        return self._device_info["name"] if self._device_info else "Unknown"

    @property
    def sample_rate(self) -> int:
        return int(self._device_info["defaultSampleRate"]) if self._device_info else 44100
