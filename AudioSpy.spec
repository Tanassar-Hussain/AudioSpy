# -*- mode: python ; coding: utf-8 -*-


a = Analysis(
    ['audiospy_entry.py'],
    pathex=[],
    binaries=[('C:\\Users\\hussatan\\AppData\\Local\\Packages\\PythonSoftwareFoundation.Python.3.13_qbz5n2kfra8p0\\LocalCache\\local-packages\\Python313\\site-packages\\ctranslate2\\ctranslate2.dll', 'ctranslate2'), ('C:\\Users\\hussatan\\AppData\\Local\\Packages\\PythonSoftwareFoundation.Python.3.13_qbz5n2kfra8p0\\LocalCache\\local-packages\\Python313\\site-packages\\ctranslate2\\cudnn64_9.dll', 'ctranslate2'), ('C:\\Users\\hussatan\\AppData\\Local\\Packages\\PythonSoftwareFoundation.Python.3.13_qbz5n2kfra8p0\\LocalCache\\local-packages\\Python313\\site-packages\\ctranslate2\\libiomp5md.dll', 'ctranslate2'), ('C:\\Users\\hussatan\\AppData\\Local\\Packages\\PythonSoftwareFoundation.Python.3.13_qbz5n2kfra8p0\\LocalCache\\local-packages\\Python313\\site-packages\\nvidia\\cublas\\bin\\cublas64_12.dll', '.'), ('C:\\Users\\hussatan\\AppData\\Local\\Packages\\PythonSoftwareFoundation.Python.3.13_qbz5n2kfra8p0\\LocalCache\\local-packages\\Python313\\site-packages\\nvidia\\cublas\\bin\\cublasLt64_12.dll', '.')],
    datas=[('C:\\Users\\hussatan\\AppData\\Local\\Packages\\PythonSoftwareFoundation.Python.3.13_qbz5n2kfra8p0\\LocalCache\\local-packages\\Python313\\site-packages\\faster_whisper\\assets\\silero_vad_v6.onnx', 'faster_whisper\\assets'), ('D:\\OneDrive - PERSEUS MANAGEMENT GROUP INC\\Desktop\\AudioSpy\\audiospy\\models\\ecapa_tdnn.onnx', 'audiospy\\models')],
    hiddenimports=['ctranslate2', 'faster_whisper', 'pyaudiowpatch', 'pycaw', 'pycaw.pycaw', 'comtypes', 'comtypes.stream', 'numpy', 'tokenizers', 'huggingface_hub', 'onnxruntime'],
    hookspath=[],
    hooksconfig={},
    runtime_hooks=[],
    excludes=[],
    noarchive=False,
    optimize=0,
)
pyz = PYZ(a.pure)

exe = EXE(
    pyz,
    a.scripts,
    [],
    exclude_binaries=True,
    name='AudioSpy',
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=True,
    console=True,
    disable_windowed_traceback=False,
    argv_emulation=False,
    target_arch=None,
    codesign_identity=None,
    entitlements_file=None,
    icon=['audiospy.ico'],
)
coll = COLLECT(
    exe,
    a.binaries,
    a.datas,
    strip=False,
    upx=True,
    upx_exclude=[],
    name='AudioSpy',
)
