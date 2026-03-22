# 🎤🕵️ AudioSpy

**Real-time system audio capture, transcription & speaker diarization for Windows.**

AudioSpy listens to everything playing on your PC — Teams meetings, Zoom calls, YouTube videos, Spotify — transcribes it in real-time using AI, identifies who's speaking, and saves timestamped logs.

Everything runs **100% locally** on your machine. No cloud APIs, no subscriptions, no data leaves your PC.

![Python](https://img.shields.io/badge/Python-3.10+-blue)
![CUDA](https://img.shields.io/badge/NVIDIA-CUDA-green)
![License](https://img.shields.io/badge/License-MIT-yellow)
![Platform](https://img.shields.io/badge/Platform-Windows-lightgrey)

---

## Features

- **System Audio Capture** — Captures all audio output via Windows WASAPI loopback (speakers, headphones, Bluetooth)
- **App Detection** — Identifies which application is producing audio (Teams, Chrome, Zoom, Discord, etc.) using Windows Audio Session API with proper COM thread handling
- **Real-Time Transcription** — GPU-accelerated speech-to-text using [faster-whisper](https://github.com/SYSTRAN/faster-whisper) (CTranslate2) with automatic CUDA fallback to CPU
- **Speaker Diarization** — Identifies individual speakers (Speaker 1, Speaker 2, etc.) using ECAPA-TDNN neural embeddings (192-dim) via ONNX Runtime — fully offline, no API keys
- **VAD-Triggered Chunking** — Smart speech detection sends complete utterances instead of fixed intervals (1.5–5s adaptive chunks)
- **Timestamped Logs** — Thread-safe logging to per-app `.txt` files with speaker labels
- **Graceful Shutdown** — Clean Ctrl+C handling on Windows with proper resource cleanup

## Output Example

**Console:**
```
[14:32:10] [Speaker 1] (MicrosoftTeams) Hello everyone, let's start the meeting.  [0.4s]
[14:32:15] [Speaker 2] (MicrosoftTeams) Thanks, I have an update on the project.  [0.3s]
[14:32:22] [Speaker 3] (MicrosoftTeams) Can you share the timeline?  [0.3s]
```

**File** (`transcriptions/2026-03-22_14-30-00_MicrosoftTeams.txt`):
```
[14:32:10] [Speaker 1] Hello everyone, let's start the meeting.
[14:32:15] [Speaker 2] Thanks, I have an update on the project.
[14:32:22] [Speaker 3] Can you share the timeline?
```

---

## Requirements

- **OS:** Windows 10/11
- **Python:** 3.10+
- **GPU:** NVIDIA GPU with CUDA support (recommended for real-time performance)
- **CPU:** Works on CPU too (use `--device cpu`), but significantly slower

## Installation

### 1. Clone the repository

```bash
git clone https://github.com/yourusername/AudioSpy.git
cd AudioSpy
```

### 2. Install dependencies

```bash
pip install -r requirements.txt
```

> **Note:** On first run, the Whisper model (~461MB for `small`) will be downloaded from HuggingFace and cached locally. The speaker embedding model (ECAPA-TDNN, 24.9MB) is bundled in `audiospy/models/`. Subsequent runs are fully offline.

### 3. Run

```bash
python -m audiospy
```

Press **Ctrl+C** to stop capturing and save all transcriptions.

---

## Usage

### Basic

```bash
# Start capturing and transcribing (defaults: small model, English, CUDA)
python -m audiospy

# Use the pre-built executable
.\dist\AudioSpy\AudioSpy.exe
```

### CLI Options

| Flag | Default | Description |
|------|---------|-------------|
| `--model` | `small` | Whisper model: `tiny`, `base`, `small`, `medium`, `large-v3` |
| `--language` | `en` | Language code (e.g., `en`, `es`, `fr`, `de`, `zh`). Always set this to avoid hallucinations. |
| `--device` | `cuda` | Compute device: `cuda`, `cpu`, `auto` |
| `--output-dir` | `./transcriptions` | Directory for output files |
| `--max-speakers` | `6` | Maximum number of speakers to detect |
| `--no-diarize` | off | Disable speaker identification |
| `--list-devices` | — | List available audio loopback devices and exit |
| `--device-index` | auto | Specific audio device index to capture from |
| `--version` | — | Show version and exit |

### Examples

```bash
# Fastest (tiny model, skip diarization)
python -m audiospy --model tiny --no-diarize

# Best accuracy
python -m audiospy --model medium --language en

# Spanish transcription, max 4 speakers
python -m audiospy --language es --max-speakers 4

# CPU-only (no NVIDIA GPU)
python -m audiospy --device cpu --model base

# List audio devices
python -m audiospy --list-devices

# Capture from specific device
python -m audiospy --device-index 3
```

---

## Architecture

```
┌─────────────────────────────────────────────────────────┐
│                    WASAPI Loopback                       │
│              (system audio capture)                      │
└──────────────────┬──────────────────────────────────────┘
                   │ callback thread (100ms frames)
                   ▼
┌─────────────────────────────────────────────────────────┐
│              VAD Chunk Loop (50ms poll)                  │
│  - Energy-based voice activity detection                │
│  - Accumulates speech, sends on silence boundary        │
│  - Min 1.5s, max 5s per chunk                           │
└──────────────────┬──────────────────────────────────────┘
                   │ Queue (non-blocking, drop-oldest)
                   ▼
┌─────────────────────────────────────────────────────────┐
│         Transcription Workers (×2 threads)              │
│                                                         │
│  ┌──────────────┐  ┌──────────────┐  ┌──────────────┐  │
│  │  App Detect   │  │  Diarizer    │  │  Whisper GPU │  │
│  │  (pycaw+COM)  │  │  (ECAPA+cos)  │  │  (CTranslate)│  │
│  └──────────────┘  └──────────────┘  └──────────────┘  │
└──────────────────┬──────────────────────────────────────┘
                   │
                   ▼
┌─────────────────────────────────────────────────────────┐
│              Logger (thread-safe)                        │
│  - Console output with timestamps + speaker labels      │
│  - Per-app .txt files with speaker annotations          │
└─────────────────────────────────────────────────────────┘
```

## Project Structure

```
AudioSpy/
├── audiospy/
│   ├── __init__.py       # CUDA DLL fix + HF warning suppression
│   ├── __main__.py       # CLI entry point & pipeline orchestration
│   ├── capture.py        # WASAPI loopback capture + VAD chunking
│   ├── diarizer.py       # Speaker identification (ECAPA-TDNN neural embeddings via ONNX)
│   ├── logger.py         # Thread-safe file logging with speaker labels
│   ├── sessions.py       # Windows audio session detection (pycaw + COM init)
│   ├── transcriber.py    # GPU-accelerated Whisper transcription with CUDA fallback
│   └── models/
│       └── ecapa_tdnn.onnx  # Pre-trained speaker embedding model (24.9MB)
├── audiospy_entry.py     # PyInstaller entry point
├── build_exe.py          # Build script for executable
├── requirements.txt
├── run.py                # Convenience runner
├── audiospy.ico          # App icon (spy hat + microphone)
├── LICENSE
├── .gitignore
└── README.md
```

## How Speaker Diarization Works

AudioSpy uses an **offline, fully local** neural speaker identification system — no API keys, no cloud services, no data leaves your PC:

1. **Per-Sentence Speaker ID** — Uses Whisper's segment timestamps to extract the exact audio for each transcribed sentence, then identifies the speaker for that specific sentence. This means two speakers in the same chunk get different labels:
   ```
   [14:32:10] [Speaker 1] So what do you think about the proposal?  [0.4s]
   [14:32:14] [Speaker 2] I think it looks great, let's move forward.  [0.4s]
   ```

2. **Neural Embeddings (ECAPA-TDNN)** — Uses a pre-trained [Wespeaker ECAPA-TDNN](https://huggingface.co/Wespeaker/wespeaker-ecapa-tdnn512-LM) model (24.9MB, trained on 5994 speakers from VoxCeleb2) running via ONNX Runtime:
   - Computes 80-dim log Mel filterbank features from audio
   - Produces 192-dimensional L2-normalized speaker embeddings
   - GPU-accelerated via ONNX Runtime CUDA provider

3. **Online Tracking** — Compares each segment's embedding against a speaker bank using cosine similarity:
   - Match (similarity ≥ 0.55) → assign to existing speaker, update running average
   - No match → create new "Speaker N"
   - Embeddings adapt over time as more speech is heard per speaker

4. **No training required** — Works out of the box with any number of speakers up to `--max-speakers`

**Works with any audio source:**
- **Meetings** (Teams, Zoom) — clear turn-taking, best results
- **Podcasts & YouTube** — per-sentence analysis identifies speakers even in mixed audio
- **Movies & media** — identifies characters by voice

> **Note:** Diarization works best with real human speech. Very similar voices may occasionally be grouped. Overlapping speech (two people talking at the same time) is assigned to the dominant voice.

## Building the Executable

```bash
# Requires PyInstaller
pip install pyinstaller

# Build (creates dist/AudioSpy/ folder)
python build_exe.py

# Run
.\dist\AudioSpy\AudioSpy.exe
```

The executable bundles all dependencies including CUDA libraries (~1.4GB total). It can run on any Windows PC with an NVIDIA GPU — no Python installation needed.

## Supported Applications

AudioSpy auto-detects these apps (and any others producing audio):

| Process | Label |
|---------|-------|
| msedge.exe | MicrosoftEdge |
| chrome.exe | GoogleChrome |
| Teams.exe | MicrosoftTeams |
| Zoom.exe | Zoom |
| Discord.exe | Discord |
| Spotify.exe | Spotify |
| slack.exe | Slack |
| firefox.exe | Firefox |
| vlc.exe | VLC |
| brave.exe | Brave |
| opera.exe | Opera |

Unrecognized apps use their sanitized process name as the label.

## Troubleshooting

### "No WASAPI loopback device found"
- Ensure an audio output device is active on your system
- Run `python -m audiospy --list-devices` to see available devices
- Try specifying a device: `--device-index N`

### "Library cublas64_12.dll is not found"
- Install CUDA runtime: `pip install nvidia-cublas-cu12==12.4.5.8`
- Or fall back to CPU: `--device cpu`
- AudioSpy automatically attempts CPU fallback if CUDA fails

### Transcription in wrong language / hallucinating
- Always specify language explicitly: `--language en`
- Use a larger model: `--model small` or `--model medium`
- This is a known Whisper issue — forced language avoids auto-detection errors

### High latency
- Use a smaller model: `--model tiny` or `--model base`
- Disable diarization: `--no-diarize`
- Ensure you're running on GPU (`--device cuda`), not CPU

### App not detected (shows "SystemAudio")
- The app must be actively producing audio to be detected
- Some UWP/Store apps may not expose audio sessions
- AudioSpy uses COM-initialized Windows Audio Session API per thread for reliable detection

### Ctrl+C not stopping the app
- Press Ctrl+C once and wait 2-3 seconds for graceful shutdown
- All buffered transcriptions are flushed and saved before exit

## Tech Stack

- **[PyAudioWPatch](https://github.com/s0d3s/PyAudioWPatch)** — WASAPI loopback audio capture
- **[faster-whisper](https://github.com/SYSTRAN/faster-whisper)** — CTranslate2-based Whisper inference (GPU accelerated)
- **[pycaw](https://github.com/AndreMiras/pycaw)** — Windows Audio Session API bindings
- **[comtypes](https://github.com/enthought/comtypes)** — COM interface for thread-safe audio session detection
- **[ONNX Runtime](https://onnxruntime.ai/)** — GPU-accelerated neural speaker embeddings (ECAPA-TDNN)
- **[NumPy](https://numpy.org/)** — Audio processing & feature extraction
- **[PyInstaller](https://pyinstaller.org/)** — Executable packaging

## License

MIT License — see [LICENSE](LICENSE) for details.
