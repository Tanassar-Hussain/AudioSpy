<img src="assets/logo.svg" width="96" alt="">

# AudioSpy

A Windows app that records a whole meeting and gives you a script with each person's name.

It works with Teams, Zoom, Google Meet or anything else that plays sound on your PC. Speech recognition and voice recognition run on your computer. Audio is never uploaded.

```
Release planning
Wednesday 23 December 2026, 10:30 to 11:15 (45 min)
People: George, Susan, Asha

[10:30:04] George: Great. Any problems with the migration?
[10:30:08] Susan: No.
[10:30:09] Asha: I have one concern. The mobile team is still waiting for the updated login screen.
```

## Install

You need Windows 10 or 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download) to build it. In PowerShell, from this folder:

```powershell
.\install.ps1
```

Then open **AudioSpy** from the Start menu. The first time, it downloads its speech models (about 710 MB for English). After that it works offline. To remove it, run `.\install.ps1 -Uninstall`.

## Use

1. **Tell everyone they are being recorded.** Many places require their consent, and your company may have its own rules.
2. Enter a title and press **Start recording**. Both the call and your microphone are recorded.
3. Press **Stop and make script** when the meeting ends. You can start recording the next meeting straight away.
4. Under **Who is who**, press **Play** to hear each voice and type the person's name. The script updates, and AudioSpy recognises that person in later meetings.

Good to know:

- **Pause music and videos.** Everything your PC plays is recorded, and loud music can drown people out.
- **Use a headset if you can.** On loudspeakers your microphone hears the others too. AudioSpy removes that echo, but a headset is cleaner.
- **Muting yourself in Teams does not mute AudioSpy.** Tick **Leave my microphone out** to keep your side private.
- If several people sit around one microphone, tick **Several people are sharing this microphone** so their voices are told apart.
- If one person shows up as two voices, give both the same name.
- You can edit the script file freely. AudioSpy never overwrites a script you changed; it saves a new one beside it.
- If the PC crashes, everything up to the last few seconds is kept. Open AudioSpy, choose the meeting and press **Make script**.

## Real names from Teams

In a Teams call, turn on **live captions**: More > Language and speech > Show live captions. Leave them showing until the meeting ends. AudioSpy reads who Teams says is speaking and puts those names in the script. The recording screen shows the names it has found. No admin approval or sign-in is needed.

- The words in the script are still AudioSpy's own. Only the names come from Teams.
- If captions are off, or stop partway, AudioSpy goes back to telling people apart by voice.
- A meeting room signed in as one account shows one name. AudioSpy lists its voices separately so you can name them.
- People who hide their name in captions stay as "Speaker 1".
- Names from Teams are not used to learn voices. A voice is only remembered when you type its name.
- Only the captions panel is read. Your chats are not.
- It works by reading the screen, so a Teams update can break it. It worked on one real Teams call of 5 minutes with 6 people (December 2026).

## Accuracy

Measured on real four-person meetings from the public [AMI corpus](https://groups.inf.ed.ac.uk/ami/corpus/), against transcripts written by people:

| Meeting | Recognised words credited to the right person | Words wrong or missing |
|---|---|---|
| ES2004a, never used for tuning | 95% | 19% |
| ES2011a, used for tuning, four similar voices | 87% | 20% |

Most missing words were spoken while two people talked at once. These recordings mix all microphones into one track, which is harder than a typical headset call. It has not been measured on live Teams calls.

With Teams names, tested on the same two meetings using simulated captions (1 to 4 seconds late, about one word in eight wrong), 98% and 94% of recognised words had the right name.

Someone who says very little can be missed: in ES2011a, one person spoke only 88 words in 18 minutes, and those words were put under other names. A person can also show up as an extra voice with a line or two.

Names are least reliable when people talk over each other, when two voices are very alike, and for replies of a word or two. Check the script before relying on it for anything important.

## Where things are kept

| What | Where |
|---|---|
| Scripts | `Documents\AudioSpy` (if your Documents folder syncs to OneDrive, scripts do too) |
| Recordings and Teams captions, about 230 MB an hour | `%LOCALAPPDATA%\AudioSpy\meetings` |
| Voices you have named | `%LOCALAPPDATA%\AudioSpy\voices.json` |
| Error log | `%LOCALAPPDATA%\AudioSpy\log.txt` |

A stored voice is personal data. **Forget** on the start screen removes one, and **Delete recording** removes a meeting's audio and captions.

## Languages and speed

English uses NVIDIA's Parakeet speech model and runs on the processor, so any graphics card will do. In testing it made fewer mistakes than Whisper on real meetings. On the laptop used for testing, an hour of meeting took 6 to 12 minutes to turn into a script, depending on what else was running.

Other languages use Whisper, which AudioSpy downloads the first time you choose one (574 MB). Whisper is fastest on an NVIDIA card with the [CUDA Toolkit 13](https://developer.nvidia.com/cuda-downloads). Without that it uses any other GPU, then the processor, and is much slower.

## For developers

| Folder | Contents |
|---|---|
| `src/AudioSpy.App` | The window (WPF) |
| `src/AudioSpy.Core` | Recording, transcription, voices, script |
| `src/AudioSpy.Cli` | `audiospy-cli import others.wav [me.wav]` makes a script from existing 16 kHz mono WAV files |
| `src/AudioSpy.Tests` | `dotnet test src/AudioSpy.Tests` |

Build output goes to `%LOCALAPPDATA%\AudioSpy-build`, because OneDrive locks files while a build is writing them. Set `AUDIOSPY_HOME` to keep all data in one folder of your choice.

It is built on [NAudio](https://github.com/naudio/NAudio), [Whisper.net](https://github.com/sandrohanea/whisper.net) and [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx).

The icon is drawn in `assets/logo.svg`, with a simpler version for small sizes in `assets/logo-small.svg`. Both are combined into `audiospy.ico`.

## License

MIT. See [LICENSE](LICENSE). The speech models have their own licences. [Parakeet TDT 0.6B v2](https://huggingface.co/nvidia/parakeet-tdt-0.6b-v2) is by NVIDIA, under CC BY 4.0.
