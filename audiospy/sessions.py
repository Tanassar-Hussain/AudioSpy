"""Detect which Windows applications are currently producing audio."""

import re
import comtypes
from pycaw.pycaw import AudioUtilities, ISimpleAudioVolume


def get_active_audio_apps() -> list[str]:
    """Return list of application names currently producing audio."""
    app_names = []
    try:
        # COM must be initialized per thread on Windows
        comtypes.CoInitialize()
        try:
            sessions = AudioUtilities.GetAllSessions()
            for session in sessions:
                try:
                    if session.Process:
                        volume = session._ctl.QueryInterface(ISimpleAudioVolume)
                        if not volume.GetMute() and volume.GetMasterVolume() > 0.0:
                            name = _clean_app_name(session.Process.name())
                            if name and name not in app_names:
                                app_names.append(name)
                except Exception:
                    continue
        finally:
            comtypes.CoUninitialize()
    except Exception:
        pass

    return app_names if app_names else ["SystemAudio"]


# Sanitize for safe filenames
_UNSAFE_CHARS = re.compile(r'[<>:"/\\|?*\x00-\x1f]')


def _clean_app_name(process_name: str) -> str:
    """Clean process name for use as filename component."""
    name = process_name.replace(".exe", "").replace(".EXE", "")

    name_map = {
        "msedge": "MicrosoftEdge",
        "chrome": "GoogleChrome",
        "firefox": "Firefox",
        "Teams": "MicrosoftTeams",
        "ms-teams": "MicrosoftTeams",
        "Zoom": "Zoom",
        "Spotify": "Spotify",
        "Discord": "Discord",
        "slack": "Slack",
        "vlc": "VLC",
        "wmplayer": "WindowsMediaPlayer",
        "Video.UI": "WindowsMediaPlayer",
        "brave": "Brave",
        "opera": "Opera",
    }

    name = name_map.get(name, name)
    return _UNSAFE_CHARS.sub("_", name) or "UnknownApp"
