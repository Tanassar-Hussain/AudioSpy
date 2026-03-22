"""AudioSpy CLI — real-time pipeline with threaded capture + GPU transcription."""

from __future__ import annotations

import argparse
import signal
import sys
import queue
import threading
import time
from datetime import datetime, timedelta

from . import __version__
from .capture import AudioCapture
from .sessions import get_active_audio_apps
from .transcriber import Transcriber
from .logger import TranscriptionLogger
from .diarizer import SpeakerDiarizer


def parse_args():
    parser = argparse.ArgumentParser(
        prog="audiospy",
        description="AudioSpy — Real-time system audio capture & transcription (GPU)",
    )
    parser.add_argument(
        "--version", action="version", version=f"AudioSpy {__version__}"
    )
    parser.add_argument(
        "--model",
        default="small",
        choices=["tiny", "base", "small", "medium", "large-v3"],
        help="Whisper model size (default: small). Best speed/accuracy on GPU.",
    )
    parser.add_argument(
        "--language",
        default="en",
        help="Language code (default: 'en'). Forces language to avoid hallucinations.",
    )
    parser.add_argument(
        "--output-dir",
        default="transcriptions",
        help="Output directory for transcription files (default: ./transcriptions)",
    )
    parser.add_argument(
        "--device",
        default="cuda",
        choices=["auto", "cpu", "cuda"],
        help="Compute device (default: cuda).",
    )
    parser.add_argument(
        "--list-devices",
        action="store_true",
        help="List available loopback audio devices and exit",
    )
    parser.add_argument(
        "--device-index",
        type=int,
        default=None,
        help="Specific audio device index to capture from",
    )
    parser.add_argument(
        "--no-diarize",
        action="store_true",
        help="Disable speaker diarization (don't identify who is speaking)",
    )
    parser.add_argument(
        "--max-speakers",
        type=int,
        default=6,
        help="Maximum number of speakers to detect (default: 6)",
    )
    return parser.parse_args()


def list_devices():
    capture = AudioCapture()
    devices = capture.list_loopback_devices()
    if not devices:
        print("No loopback devices found.")
    else:
        print("Available loopback devices:")
        for dev in devices:
            print(
                f"  [{dev['index']}] {dev['name']} "
                f"(channels={dev['maxInputChannels']}, rate={int(dev['defaultSampleRate'])}Hz)"
            )
    capture.stop()


def main():
    args = parse_args()

    if args.list_devices:
        list_devices()
        return

    print(f"AudioSpy v{__version__}")
    print("=" * 50)

    # Shared queue: capture thread pushes chunks, transcription thread consumes
    audio_queue = queue.Queue(maxsize=10)

    # 1. Audio capture (producer)
    print("[1/4] Initializing audio capture...")
    capture = AudioCapture(
        device_index=args.device_index,
        output_queue=audio_queue,
    )

    # 2. Transcriber (GPU)
    print("[2/4] Loading transcription model...")
    try:
        transcriber = Transcriber(
            model_size=args.model,
            device=args.device,
            language=args.language,
        )
    except Exception as e:
        print(f"ERROR: Failed to load model: {e}")
        sys.exit(1)

    # 3. Speaker diarizer
    diarizer = None
    if not args.no_diarize:
        print("[3/4] Initializing speaker diarization...")
        diarizer = SpeakerDiarizer(max_speakers=args.max_speakers)
        print(f"  Speaker detection: ON (max {args.max_speakers} speakers)")
    else:
        print("[3/4] Speaker diarization: OFF")

    # 4. Logger
    print("[4/4] Setting up logger...")
    logger = TranscriptionLogger(output_dir=args.output_dir)

    # Start capture
    try:
        capture.start()
    except RuntimeError as e:
        print(f"ERROR: {e}")
        sys.exit(1)

    diarize_status = "ON" if diarizer else "OFF"
    print("=" * 50)
    print(f"  Capturing from: {capture.device_name}")
    print(f"  Mode:           VAD-triggered (speech-aware chunking)")
    print(f"  Model:          {args.model} | Language: {args.language} | GPU: {args.device}")
    print(f"  Diarization:    {diarize_status}")
    print(f"  Output dir:     {args.output_dir}")
    print(f"  Press Ctrl+C to stop.\n")

    # Graceful shutdown
    running = threading.Event()
    running.set()
    shutdown = threading.Event()
    diarize_lock = threading.Lock()

    def on_signal(sig, frame):
        running.clear()
        shutdown.set()
        print("\n  Stopping...")

    signal.signal(signal.SIGINT, on_signal)
    signal.signal(signal.SIGTERM, on_signal)

    # Transcription consumer thread
    def transcribe_loop():
        while running.is_set():
            try:
                chunk = audio_queue.get(timeout=0.5)
            except queue.Empty:
                continue

            try:
                audio = chunk["audio"]
                chunk_time = chunk["timestamp"]

                # Detect which app is playing audio
                apps = get_active_audio_apps()
                app_label = apps[0] if apps else "SystemAudio"

                # Transcribe on GPU
                t0 = time.perf_counter()
                segments = transcriber.transcribe(audio)
                elapsed = time.perf_counter() - t0

                if segments:
                    # Per-segment speaker identification using Whisper timestamps
                    if diarizer:
                        seg_starts = [s["start"] for s in segments]
                        seg_ends = [s["end"] for s in segments]
                        with diarize_lock:
                            speaker_labels = diarizer.identify_segments(
                                audio, sample_rate=16000,
                                seg_starts=seg_starts, seg_ends=seg_ends,
                            )
                    else:
                        speaker_labels = [None] * len(segments)

                    for seg, speaker in zip(segments, speaker_labels):
                        seg_time = chunk_time + timedelta(seconds=seg["start"])
                        ts = seg_time.strftime("%H:%M:%S")
                        seg["speaker"] = speaker
                        if speaker:
                            print(f"  [{ts}] [{speaker}] ({app_label}) {seg['text']}  [{elapsed:.1f}s]")
                        else:
                            print(f"  [{ts}] ({app_label}) {seg['text']}  [{elapsed:.1f}s]")

                    logger.log(app_label, segments, chunk_time)
            except Exception as e:
                print(f"  [error] Worker failed: {e}")

    # Start consumer threads (2 workers for pipeline overlap)
    workers = []
    for i in range(2):
        t = threading.Thread(target=transcribe_loop, daemon=True, name=f"transcriber-{i}")
        t.start()
        workers.append(t)

    # Main thread waits for shutdown signal
    # Use short polling because Event.wait() swallows KeyboardInterrupt on Windows
    try:
        while not shutdown.is_set():
            shutdown.wait(timeout=0.5)
    except KeyboardInterrupt:
        print("\n  Stopping...")
    finally:
        running.clear()
        shutdown.set()
        for t in workers:
            t.join(timeout=3)
        capture.stop()
        logger.close()
        print("  Done. Transcriptions saved to:", args.output_dir)


if __name__ == "__main__":
    main()
