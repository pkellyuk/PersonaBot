"""Persistent JSON-lines bridge between Automaton and the local Kitten TTS runtime."""

import contextlib
import ctypes
import json
import os
from pathlib import Path
import sys
import traceback


def send(message):
    sys.__stdout__.write(json.dumps(message, ensure_ascii=False) + "\n")
    sys.__stdout__.flush()


def main():
    # Kitten and Hugging Face currently print progress on stdout. Keep stdout solely
    # for the machine-readable protocol and send library diagnostics to stderr.
    with contextlib.redirect_stdout(sys.stderr):
        import onnxruntime as ort

        # cuDNN 9 loads some component DLLs lazily during the first inference.
        # Keep directory handles alive for the worker lifetime so those dependent
        # DLLs remain discoverable without changing PATH.
        dll_directory_handles = []
        if sys.platform == "win32":
            nvidia_root = Path(sys.prefix) / "Lib" / "site-packages" / "nvidia"
            for dll_directory in sorted(nvidia_root.glob("*/bin")):
                dll_directory_handles.append(os.add_dll_directory(dll_directory))

        # Load CUDA and cuDNN from the venv's NVIDIA wheels before KittenTTS
        # creates its inference session. This avoids relying on a machine-wide
        # CUDA installation or PATH modifications.
        if not hasattr(ort, "preload_dlls"):
            raise RuntimeError(
                "KittenTTS GPU acceleration requires onnxruntime-gpu 1.21 or newer"
            )
        ort.preload_dlls(directory="")

        # preload_dlls loads cuDNN's entry DLL, but recent cuDNN 9 wheels split
        # kernels into sublibraries that are opened later with LoadLibrary. Load
        # those components now while their package directory is explicit.
        if sys.platform == "win32":
            cudnn_bin = nvidia_root / "cudnn" / "bin"
            for dll_path in sorted(cudnn_bin.glob("cudnn*_9.dll")):
                dll_directory_handles.append(ctypes.WinDLL(str(dll_path)))

        if "CUDAExecutionProvider" not in ort.get_available_providers():
            raise RuntimeError(
                "CUDAExecutionProvider is unavailable; install the KittenTTS GPU "
                "requirements in its Python environment"
            )

        from kittentts import KittenTTS
        import soundfile as sf

        model_name = os.environ.get(
            "AUTOMATON_KITTENTTS_MODEL", "KittenML/kitten-tts-mini-0.8"
        )
        model = KittenTTS(model_name, backend="cuda")
        model.model.session.disable_fallback()
        session_providers = model.model.session.get_providers()
        if "CUDAExecutionProvider" not in session_providers:
            raise RuntimeError(
                "KittenTTS requested CUDA but ONNX Runtime initialized providers: "
                + ", ".join(session_providers)
            )

    send(
        {
            "status": "ready",
            "model": model_name,
            "provider": "CUDAExecutionProvider",
            "providers": session_providers,
        }
    )

    for line in sys.stdin:
        try:
            request = json.loads(line)
            request_id = request["id"]
            output_path = request["outputPath"]

            with contextlib.redirect_stdout(sys.stderr):
                audio = model.generate(
                    text=request["text"],
                    voice=request.get("voice", "Jasper"),
                    speed=float(request.get("speed", 1.0)),
                    clean_text=True,
                )
                sf.write(output_path, audio, 24000)

            send({"id": request_id, "ok": True})
        except Exception as exc:
            traceback.print_exc(file=sys.stderr)
            send(
                {
                    "id": locals().get("request_id"),
                    "ok": False,
                    "error": str(exc),
                }
            )


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        traceback.print_exc(file=sys.stderr)
        send({"status": "failed", "error": str(exc)})
        raise
