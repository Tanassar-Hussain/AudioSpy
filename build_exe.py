"""Build script for AudioSpy executable."""
import PyInstaller.__main__
import site
import os

sp = site.getusersitepackages()

ct2_dir = os.path.join(sp, "ctranslate2")
cublas_dir = os.path.join(sp, "nvidia", "cublas", "bin")
fw_assets = os.path.join(sp, "faster_whisper", "assets")

PyInstaller.__main__.run([
    "audiospy_entry.py",
    "--name=AudioSpy",
    "--onedir",
    "--console",
    "--icon=audiospy.ico",

    # CUDA & CTranslate2 DLLs
    f"--add-binary={ct2_dir}\\ctranslate2.dll;ctranslate2",
    f"--add-binary={ct2_dir}\\cudnn64_9.dll;ctranslate2",
    f"--add-binary={ct2_dir}\\libiomp5md.dll;ctranslate2",
    f"--add-binary={cublas_dir}\\cublas64_12.dll;.",
    f"--add-binary={cublas_dir}\\cublasLt64_12.dll;.",

    # Silero VAD model
    f"--add-data={fw_assets}\\silero_vad_v6.onnx;faster_whisper\\assets",

    # Hidden imports
    "--hidden-import=ctranslate2",
    "--hidden-import=faster_whisper",
    "--hidden-import=pyaudiowpatch",
    "--hidden-import=pycaw",
    "--hidden-import=pycaw.pycaw",
    "--hidden-import=comtypes",
    "--hidden-import=comtypes.stream",
    "--hidden-import=numpy",
    "--hidden-import=tokenizers",
    "--hidden-import=huggingface_hub",

    # Cleanup
    "--noconfirm",
    "--clean",
])
