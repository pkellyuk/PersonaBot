"""Persistent JSON-lines bridge between Automaton and the local Kitten TTS runtime."""

import contextlib
import json
import os
import sys
import traceback


def send(message):
    sys.__stdout__.write(json.dumps(message, ensure_ascii=False) + "\n")
    sys.__stdout__.flush()


def main():
    # Kitten and Hugging Face currently print progress on stdout. Keep stdout solely
    # for the machine-readable protocol and send library diagnostics to stderr.
    with contextlib.redirect_stdout(sys.stderr):
        from kittentts import KittenTTS
        import soundfile as sf

        model_name = os.environ.get(
            "AUTOMATON_KITTENTTS_MODEL", "KittenML/kitten-tts-mini-0.8"
        )
        model = KittenTTS(model_name)

    send({"status": "ready", "model": model_name})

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
