"""AudioSpy — Windows Audio Capture & Transcription CLI."""
__version__ = "1.0.0"

# Fix CUDA DLL loading — pip installs cublas/cudnn into site-packages/nvidia/*/bin
# but CTranslate2 expects them on PATH. Must run before any ctranslate2 import.
import os
import sys
import glob
import site


def _fix_cuda_dlls():
    sp_dirs = site.getsitepackages()
    user_sp = site.getusersitepackages()
    if isinstance(user_sp, str):
        sp_dirs = [user_sp] + sp_dirs

    for sp in sp_dirs:
        nvidia_dir = os.path.join(sp, "nvidia")
        if not os.path.isdir(nvidia_dir):
            continue
        # Add all nvidia/*/bin directories
        for sub in os.listdir(nvidia_dir):
            bin_dir = os.path.join(nvidia_dir, sub, "bin")
            if os.path.isdir(bin_dir):
                os.environ["PATH"] = bin_dir + os.pathsep + os.environ.get("PATH", "")
                try:
                    os.add_dll_directory(bin_dir)
                except (OSError, AttributeError):
                    pass
            lib_dir = os.path.join(nvidia_dir, sub, "lib")
            if os.path.isdir(lib_dir):
                os.environ["PATH"] = lib_dir + os.pathsep + os.environ.get("PATH", "")
                try:
                    os.add_dll_directory(lib_dir)
                except (OSError, AttributeError):
                    pass


_fix_cuda_dlls()

# Suppress HuggingFace cosmetic warnings
os.environ["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1"
import warnings
warnings.filterwarnings("ignore", message=".*huggingface_hub.*")
warnings.filterwarnings("ignore", message=".*unauthenticated.*")
