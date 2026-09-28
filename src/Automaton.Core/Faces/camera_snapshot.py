"""
One still from the webcam, for a chat's camera_look tool - no models, just OpenCV.

Opens the camera the way FaceDetect does (DirectShow, MJPG, 1280x720), lets it settle so
the first dark frames are skipped, keeps the last frame, closes the camera, and writes a
JPEG sized to fit a byte budget (a vision request through nginx must stay under its body
limit - see JpegBudgetEncoder in Automaton.Core).

face_server.py imports grab_frame and encode_within_budget from here, so both share one
way of taking a picture.

    python camera_snapshot.py --camera 0 --out C:\\temp\\room.jpg
prints one line of JSON: {"ok": true, "path": ..., "width": ..., "height": ..., "bytes": ...}
or {"ok": false, "error": "..."} (exit code 1).
"""

import argparse
import json
import sys
import time

import cv2

QUALITY_LADDER = [90, 85, 80, 72, 65, 55]
DEFAULT_MAX_BYTES = 180 * 1024
DEFAULT_MAX_WIDTH = 1280


def grab_frame(index, width=1280, height=720, settle_seconds=1.5):
    """Opens camera `index`, reads for `settle_seconds`, returns the last frame. Raises RuntimeError."""
    capture = cv2.VideoCapture(index, cv2.CAP_DSHOW)
    if not capture.isOpened():
        capture.release()
        raise RuntimeError(f"Camera {index} could not be opened (missing, or another program has it).")
    try:
        capture.set(cv2.CAP_PROP_FRAME_WIDTH, width)
        capture.set(cv2.CAP_PROP_FRAME_HEIGHT, height)
        capture.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*"MJPG"))
        frame = None
        deadline = time.time() + settle_seconds
        while time.time() < deadline:
            ok, candidate = capture.read()
            if ok and candidate is not None:
                frame = candidate
        if frame is None:
            raise RuntimeError(f"Camera {index} opened but sent no picture.")
        return frame
    finally:
        capture.release()


def encode_within_budget(frame, max_bytes=DEFAULT_MAX_BYTES, max_width=DEFAULT_MAX_WIDTH):
    """JPEG bytes no larger than max_bytes where possible, stepping quality down, then size."""
    height, width = frame.shape[:2]
    if width > max_width:
        scale = max_width / float(width)
        frame = cv2.resize(frame, (max_width, int(height * scale)), interpolation=cv2.INTER_AREA)

    encoded = None
    for _ in range(3):
        for quality in QUALITY_LADDER:
            ok, jpeg = cv2.imencode(".jpg", frame, [int(cv2.IMWRITE_JPEG_QUALITY), quality])
            if not ok:
                raise RuntimeError("OpenCV could not encode the picture as JPEG.")
            encoded = jpeg.tobytes()
            if len(encoded) <= max_bytes:
                return encoded, frame.shape[1], frame.shape[0]
        # Still too big at the lowest quality: a busy room at full size. Shrink and try again.
        frame = cv2.resize(frame, (int(frame.shape[1] * 0.75), int(frame.shape[0] * 0.75)), interpolation=cv2.INTER_AREA)
    return encoded, frame.shape[1], frame.shape[0]


def main():
    parser = argparse.ArgumentParser(description="One webcam still as a JPEG")
    parser.add_argument("--camera", type=int, default=0)
    parser.add_argument("--out", required=True)
    parser.add_argument("--max-bytes", type=int, default=DEFAULT_MAX_BYTES)
    parser.add_argument("--max-width", type=int, default=DEFAULT_MAX_WIDTH)
    args = parser.parse_args()
    try:
        frame = grab_frame(args.camera)
        jpeg, width, height = encode_within_budget(frame, args.max_bytes, args.max_width)
        with open(args.out, "wb") as f:
            f.write(jpeg)
        print(json.dumps({"ok": True, "path": args.out, "width": width, "height": height, "bytes": len(jpeg)}), flush=True)
        return 0
    except Exception as ex:  # reported as JSON so the caller always has a reason
        print(json.dumps({"ok": False, "error": f"{type(ex).__name__}: {ex}" if not isinstance(ex, RuntimeError) else str(ex)}), flush=True)
        return 1


if __name__ == "__main__":
    sys.exit(main())
