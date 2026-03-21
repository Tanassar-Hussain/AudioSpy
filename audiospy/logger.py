"""Transcription output logger — writes timestamped text files."""

import os
import threading
from datetime import datetime, timedelta


class TranscriptionLogger:
    """Writes transcriptions to per-app timestamped text files."""

    def __init__(self, output_dir: str = "transcriptions"):
        self.output_dir = os.path.abspath(output_dir)
        os.makedirs(self.output_dir, exist_ok=True)
        self._files: dict[str, tuple] = {}
        self._lock = threading.Lock()
        self._session_start = datetime.now()

    def _get_file(self, app_name: str):
        """Get or create the output file for an app (must hold _lock)."""
        if app_name not in self._files:
            timestamp = self._session_start.strftime("%Y-%m-%d_%H-%M-%S")
            filename = f"{timestamp}_{app_name}.txt"
            filepath = os.path.join(self.output_dir, filename)
            try:
                fh = open(filepath, "a", encoding="utf-8")
                self._files[app_name] = (fh, filepath)
                print(f"  Logging to: {filepath}")
            except OSError as e:
                print(f"  [error] Cannot create log file: {e}")
                return None
        return self._files[app_name][0]

    def log(self, app_name: str, segments: list[dict], chunk_time: datetime):
        """Write transcription segments to the app's log file."""
        if not segments:
            return

        with self._lock:
            fh = self._get_file(app_name)
            if fh is None:
                return
            try:
                for seg in segments:
                    seg_time = chunk_time + timedelta(seconds=seg["start"])
                    timestamp = seg_time.strftime("%H:%M:%S")
                    speaker = seg.get("speaker")
                    if speaker:
                        line = f"[{timestamp}] [{speaker}] {seg['text']}\n"
                    else:
                        line = f"[{timestamp}] {seg['text']}\n"
                    fh.write(line)
                fh.flush()
            except OSError as e:
                print(f"  [error] Write failed: {e}")

    def close(self):
        """Close all open file handles."""
        with self._lock:
            for app_name, (fh, filepath) in self._files.items():
                try:
                    fh.close()
                except OSError:
                    pass
            self._files.clear()
