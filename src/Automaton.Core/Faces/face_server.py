"""
Automaton face server - FaceDetect's person identification, served over HTTP.

The pipeline is the one in C:\\Users\\developer\\dev\\FaceDetect\\webcam_identification.py:
YOLO26s finds people, InsightFace (antelopev2) finds faces and turns each into a 512-number
embedding, and a face is named by cosine similarity against the registered people in
known_people.json. The window, the keyboard and the tkinter dialog are replaced by HTTP, so
Automaton's Models page can show the camera and a chat can ask who is there.

Models load once at startup and stay loaded. The camera is separate: it runs only between
/camera/start and /camera/stop, and /look can take a single frame without leaving it on.

known_people.json keeps FaceDetect's format, so both programs share one set of registered
people. It is read with utf-8-sig (a file saved with a byte order mark is still read) and
written without one, at the absolute path given by --db.

Run by Automaton (FaceServerLauncher); by hand:
    python -u face_server.py --folder C:\\Users\\developer\\dev\\FaceDetect --port 8095
"""

import argparse
import datetime
import json
import os
import sys
import threading
import time
import traceback

import cv2
import numpy as np
import uvicorn
from fastapi import FastAPI, HTTPException
from fastapi.responses import JSONResponse, Response
from pydantic import BaseModel

from camera_snapshot import encode_within_budget, grab_frame

# --- Drawing, as FaceDetect draws it ---------------------------------------------------------

PERSON_COLOR = (0, 255, 0)
IDENTITY_COLORS = [
    (255, 0, 0),
    (0, 0, 255),
    (255, 255, 0),
    (0, 255, 255),
    (255, 0, 255),
    (0, 255, 128),
    (128, 0, 255),
    (255, 128, 0),
]


def log(message):
    """Timestamped line to stdout, which Automaton captures in server.log."""
    stamp = datetime.datetime.now().strftime("%H:%M:%S")
    print(f"{stamp} {message}", flush=True)


class FPSCounter:
    def __init__(self, window_size=30):
        self.fps_list = []
        self.window_size = window_size
        self.last_time = time.time()

    def update(self):
        current = time.time()
        delta = current - self.last_time
        self.last_time = current
        if delta > 0:
            self.fps_list.append(1.0 / delta)
            if len(self.fps_list) > self.window_size:
                self.fps_list = self.fps_list[-self.window_size:]
        return self.get_fps()

    def get_fps(self):
        if not self.fps_list:
            return 0.0
        return sum(self.fps_list) / len(self.fps_list)


# --- The registered people -------------------------------------------------------------------

class PeopleDatabase:
    """known_people.json, in FaceDetect's format: {"people": {name: {...}}, "embeddings": {name: [512]}}."""

    def __init__(self, path):
        self.path = os.path.abspath(path)
        self.lock = threading.Lock()
        self.embeddings = {}
        self.people = {}
        self.load()

    def _read(self):
        if not os.path.exists(self.path):
            return {"people": {}, "embeddings": {}}
        # utf-8-sig: a file saved by PowerShell or an editor with a byte order mark is read too.
        with open(self.path, "r", encoding="utf-8-sig") as f:
            text = f.read()
        if not text.strip():
            return {"people": {}, "embeddings": {}}
        db = json.loads(text)
        db.setdefault("people", {})
        db.setdefault("embeddings", {})
        return db

    def _write(self, db):
        folder = os.path.dirname(self.path)
        if folder:
            os.makedirs(folder, exist_ok=True)
        temp = self.path + ".tmp"
        with open(temp, "w", encoding="utf-8") as f:
            json.dump(db, f, indent=2)
        os.replace(temp, self.path)

    def load(self):
        with self.lock:
            db = self._read()
            self.people = dict(db["people"])
            self.embeddings = {name: np.array(emb, dtype=np.float32) for name, emb in db["embeddings"].items()}
        log(f"people: loaded {len(self.embeddings)} registered from {self.path}")

    def names(self):
        with self.lock:
            return sorted(self.embeddings.keys())

    def identify(self, embedding, threshold):
        """FaceDetect's identify_face: the best cosine similarity, named when it reaches the threshold."""
        with self.lock:
            best_name, best = None, 0.0
            for name, known in self.embeddings.items():
                score = float(np.dot(embedding, known) / (np.linalg.norm(embedding) * np.linalg.norm(known) + 1e-8))
                if score > best:
                    best, best_name = score, name
        if best_name is not None and best >= threshold:
            return best_name, best
        return None, best

    def register(self, name, embedding, source):
        with self.lock:
            db = self._read()
            db["people"][name] = {"source": source, "registered": datetime.datetime.now().isoformat(timespec="seconds")}
            db["embeddings"][name] = [float(v) for v in embedding]
            self._write(db)
            self.people = dict(db["people"])
            self.embeddings[name] = np.array(embedding, dtype=np.float32)

    def remove(self, name):
        with self.lock:
            db = self._read()
            found = name in db["embeddings"] or name in db["people"]
            db["people"].pop(name, None)
            db["embeddings"].pop(name, None)
            if found:
                self._write(db)
            self.people = dict(db["people"])
            self.embeddings.pop(name, None)
            return found

    def rename(self, old, new):
        with self.lock:
            db = self._read()
            if old not in db["embeddings"]:
                return False
            db["embeddings"][new] = db["embeddings"].pop(old)
            db["people"][new] = db["people"].pop(old, {"source": "webcam"})
            self._write(db)
            self.people = dict(db["people"])
            self.embeddings[new] = self.embeddings.pop(old)
            return True


# --- The pipeline -------------------------------------------------------------------------------

class FacePipeline:
    """YOLO26 people + InsightFace faces on one frame, and the drawing of both."""

    def __init__(self, folder, yolo_model, yolo_device, face_ctx, face_model, yolo_conf, threshold, people):
        from ultralytics import YOLO
        from insightface.app import FaceAnalysis
        import onnxruntime as ort

        self.yolo_conf = yolo_conf
        self.threshold = threshold
        self.people = people
        self.lock = threading.Lock()
        self.name_colors = {}

        yolo_path = yolo_model if os.path.isabs(yolo_model) else os.path.join(folder, yolo_model)
        log(f"models: loading YOLO {yolo_path} on {yolo_device}")
        self.yolo = YOLO(yolo_path, task="detect")
        if yolo_device and yolo_device != "cpu":
            self.yolo.to(yolo_device)
        self.yolo_device = str(next(self.yolo.model.parameters()).device)

        providers = ["CPUExecutionProvider"]
        if face_ctx >= 0 and "CUDAExecutionProvider" in ort.get_available_providers():
            providers = ["CUDAExecutionProvider", "CPUExecutionProvider"]
        log(f"models: loading InsightFace {face_model} on ctx {face_ctx} with {providers}")
        self.face = FaceAnalysis(name=face_model, providers=providers)
        self.face.prepare(ctx_id=face_ctx, det_size=(640, 640))
        self.face_device = "CUDA" if providers[0] == "CUDAExecutionProvider" else "CPU"

        dummy = np.zeros((640, 640, 3), dtype=np.uint8)
        _ = self.yolo(dummy, verbose=False)
        _ = self.face.get(dummy)
        log(f"models: ready - YOLO on {self.yolo_device}, faces on {self.face_device}")

    def color_for(self, name):
        if name not in self.name_colors:
            self.name_colors[name] = IDENTITY_COLORS[len(self.name_colors) % len(IDENTITY_COLORS)]
        return self.name_colors[name]

    def analyse(self, frame):
        """Runs both models. Returns (people boxes, faces, raw InsightFace faces, milliseconds)."""
        with self.lock:
            started = time.time()
            yolo_result = list(self.yolo(frame, conf=self.yolo_conf, verbose=False, stream=True))[0]
            raw_faces = self.face.get(frame)
            elapsed = (time.time() - started) * 1000.0

        persons = []
        if yolo_result.boxes is not None:
            for box, conf, cls_id in zip(yolo_result.boxes.xyxy, yolo_result.boxes.conf, yolo_result.boxes.cls):
                if int(cls_id) == 0:
                    x1, y1, x2, y2 = (int(v) for v in box)
                    persons.append({"box": [x1, y1, x2, y2], "confidence": round(float(conf), 3)})

        faces = []
        for face in raw_faces:
            x1, y1, x2, y2 = (int(v) for v in face.bbox)
            name, similarity = self.people.identify(face.embedding, self.threshold)
            if name:
                self.color_for(name)
            faces.append({
                "box": [x1, y1, x2, y2],
                "width": x2 - x1,
                "name": name,
                "known": name is not None,
                "similarity": round(float(similarity), 3),
                "detectionScore": round(float(getattr(face, "det_score", 0.0)), 3),
            })
        return persons, faces, raw_faces, elapsed

    def draw(self, frame, persons, faces, fps, inference_ms, registered):
        for person in persons:
            x1, y1, x2, y2 = person["box"]
            cv2.rectangle(frame, (x1, y1), (x2, y2), PERSON_COLOR, 2)

        for face in faces:
            x1, y1, x2, y2 = face["box"]
            if face["name"]:
                color = self.name_colors.get(face["name"], (255, 255, 255))
                text_color = (0, 0, 0)
                label = f"{face['name']} ({face['similarity']:.2f})"
            else:
                color = (128, 128, 128)
                text_color = (255, 255, 255)
                label = f"Unknown ({face['similarity']:.2f})"
            cv2.rectangle(frame, (x1, y1), (x2, y2), color, 2)
            (tw, th), _ = cv2.getTextSize(label, cv2.FONT_HERSHEY_SIMPLEX, 0.5, 1)
            label_y = max(y1 - 10, th + 5)
            cv2.rectangle(frame, (x1, label_y - th - 5), (x1 + tw + 5, label_y + 5), color, -1)
            cv2.putText(frame, label, (x1 + 2, label_y), cv2.FONT_HERSHEY_SIMPLEX, 0.5, text_color, 1)

        hud_x, hud_y, panel_w, panel_h = 10, 10, 320, 120
        overlay = frame.copy()
        cv2.rectangle(overlay, (hud_x, hud_y), (hud_x + panel_w, hud_y + panel_h), (0, 0, 0), -1)
        cv2.addWeighted(overlay, 0.5, frame, 0.5, 0, frame)
        cv2.putText(frame, f"FPS: {fps:.1f}", (hud_x + 10, hud_y + 25), cv2.FONT_HERSHEY_SIMPLEX, 0.6, (255, 255, 255), 1)
        cv2.putText(frame, f"Inference: {inference_ms:.0f}ms", (hud_x + 10, hud_y + 48), cv2.FONT_HERSHEY_SIMPLEX, 0.5, (255, 255, 255), 1)
        cv2.putText(frame, f"YOLO: {self.yolo_device} | Face: {self.face_device}", (hud_x + 10, hud_y + 71), cv2.FONT_HERSHEY_SIMPLEX, 0.5, (0, 255, 0), 1)
        identified = sum(1 for f in faces if f["known"])
        cv2.putText(frame, f"People: {len(persons)} seen, {identified} identified", (hud_x + 10, hud_y + 94), cv2.FONT_HERSHEY_SIMPLEX, 0.55, (0, 255, 0), 1)
        cv2.putText(frame, f"Registered: {registered}", (hud_x + 10, hud_y + 114), cv2.FONT_HERSHEY_SIMPLEX, 0.5, (255, 255, 255), 1)
        return frame


# --- The camera ---------------------------------------------------------------------------------

class CameraWorker:
    """Reads the webcam on its own thread, runs the pipeline on every frame, keeps the latest result."""

    def __init__(self, pipeline, people, width, height):
        self.pipeline = pipeline
        self.people = people
        self.width = width
        self.height = height
        self.lock = threading.Lock()
        self.thread = None
        self.stop_event = threading.Event()
        self.index = None
        self.running = False
        self.error = ""
        self.fps = FPSCounter()
        self.latest_jpeg = None
        self.latest_raw = None
        self.latest_faces_raw = []
        self.latest = {"persons": [], "faces": [], "time": None, "inferenceMs": 0.0, "frameSize": None}
        self.frames = 0

    def open_capture(self, index):
        capture = cv2.VideoCapture(index, cv2.CAP_DSHOW)
        if not capture.isOpened():
            capture.release()
            return None
        capture.set(cv2.CAP_PROP_FRAME_WIDTH, self.width)
        capture.set(cv2.CAP_PROP_FRAME_HEIGHT, self.height)
        capture.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*"MJPG"))
        return capture

    def start(self, index):
        with self.lock:
            if self.running:
                if self.index == index:
                    return True, f"The camera {index} is already running."
                return False, f"The camera {self.index} is running; stop it first."
            capture = self.open_capture(index)
            if capture is None:
                self.error = f"Camera {index} could not be opened (missing, or another program has it)."
                log(f"camera: {self.error}")
                return False, self.error
            self.index = index
            self.error = ""
            self.stop_event.clear()
            self.running = True
            self.frames = 0
            self.thread = threading.Thread(target=self._run, args=(capture,), name="camera", daemon=True)
            self.thread.start()
            log(f"camera: started on index {index}")
            return True, f"Camera {index} started."

    def stop(self):
        with self.lock:
            if not self.running:
                return False
            self.stop_event.set()
            thread = self.thread
        if thread is not None:
            thread.join(timeout=5)
        with self.lock:
            self.running = False
            self.thread = None
        log("camera: stopped")
        return True

    def _run(self, capture):
        time.sleep(1.0)  # the webcam settles its exposure, as FaceDetect waits
        failures = 0
        try:
            while not self.stop_event.is_set():
                ok, frame = capture.read()
                if not ok or frame is None or not isinstance(frame, np.ndarray):
                    failures += 1
                    if failures >= 30:
                        self.error = "The camera stopped sending frames."
                        log(f"camera: {self.error}")
                        break
                    time.sleep(0.05)
                    continue
                failures = 0
                self.process(frame)
        except Exception as ex:  # a failure must end the loop cleanly, never hang the server
            self.error = f"{type(ex).__name__}: {ex}"
            log(f"camera: loop failed - {self.error}")
            traceback.print_exc()
        finally:
            capture.release()
            with self.lock:
                self.running = False

    def process(self, frame):
        raw = frame.copy()
        persons, faces, raw_faces, inference_ms = self.pipeline.analyse(frame)
        fps = self.fps.update()
        drawn = self.pipeline.draw(frame, persons, faces, fps, inference_ms, len(self.people.names()))
        ok, jpeg = cv2.imencode(".jpg", drawn, [int(cv2.IMWRITE_JPEG_QUALITY), 80])
        with self.lock:
            self.frames += 1
            self.latest_raw = raw
            self.latest_faces_raw = raw_faces
            if ok:
                self.latest_jpeg = jpeg.tobytes()
            self.latest = {
                "persons": persons,
                "faces": faces,
                "time": datetime.datetime.now().isoformat(timespec="seconds"),
                "inferenceMs": round(inference_ms, 1),
                "frameSize": [int(raw.shape[1]), int(raw.shape[0])],
            }

    def snapshot(self):
        with self.lock:
            return dict(self.latest), self.latest_jpeg, self.latest_raw, list(self.latest_faces_raw)

    def look_once(self, index):
        """One frame without leaving the camera on: open, let it settle, analyse, close."""
        capture = self.open_capture(index)
        if capture is None:
            raise RuntimeError(f"Camera {index} could not be opened (missing, or another program has it).")
        try:
            frame = None
            deadline = time.time() + 1.5
            while time.time() < deadline:  # the first frames after opening are dark
                ok, candidate = capture.read()
                if ok and candidate is not None:
                    frame = candidate
            if frame is None:
                raise RuntimeError(f"Camera {index} opened but sent no frame.")
        finally:
            capture.release()
        self.process(frame)


# --- HTTP ---------------------------------------------------------------------------------------

class RegisterRequest(BaseModel):
    name: str


class RenameRequest(BaseModel):
    newName: str


class CameraRequest(BaseModel):
    index: int | None = None


def build_app(args):
    app = FastAPI(title="Automaton face server")
    state = {"pipeline": None, "camera": None, "loading": True, "error": ""}
    people = PeopleDatabase(args.db)

    def load_models():
        try:
            pipeline = FacePipeline(args.folder, args.yolo_model, args.yolo_device, args.face_ctx,
                                    args.face_model, args.yolo_conf, args.threshold, people)
            state["pipeline"] = pipeline
            state["camera"] = CameraWorker(pipeline, people, args.width, args.height)
            if args.start_camera:
                state["camera"].start(args.camera)
        except Exception as ex:
            state["error"] = f"{type(ex).__name__}: {ex}"
            log(f"models: failed to load - {state['error']}")
            traceback.print_exc()
        finally:
            state["loading"] = False

    threading.Thread(target=load_models, name="load-models", daemon=True).start()

    def camera():
        if state["pipeline"] is None:
            detail = "The face models are still loading." if state["loading"] else f"The face models failed to load: {state['error']}"
            raise HTTPException(status_code=503, detail=detail)
        return state["camera"]

    def summary(latest):
        faces = latest.get("faces", [])
        return {
            **latest,
            "peopleSeen": len(latest.get("persons", [])),
            "facesSeen": len(faces),
            "identified": sorted({f["name"] for f in faces if f["known"]}),
            "unknownFaces": sum(1 for f in faces if not f["known"]),
        }

    @app.get("/health")
    def health():
        return {"ok": True, "ready": state["pipeline"] is not None, "loading": state["loading"], "error": state["error"]}

    @app.get("/status")
    def status():
        worker = state["camera"]
        pipeline = state["pipeline"]
        return {
            "ready": pipeline is not None,
            "loading": state["loading"],
            "error": state["error"] or (worker.error if worker else ""),
            "cameraRunning": bool(worker and worker.running),
            "cameraIndex": worker.index if worker and worker.running else args.camera,
            "fps": round(worker.fps.get_fps(), 1) if worker and worker.running else 0.0,
            "frames": worker.frames if worker else 0,
            "yoloDevice": pipeline.yolo_device if pipeline else args.yolo_device,
            "faceDevice": pipeline.face_device if pipeline else "",
            "threshold": args.threshold,
            "registered": len(people.names()),
            "database": people.path,
        }

    @app.post("/camera/start")
    def camera_start(request: CameraRequest | None = None):
        index = request.index if request and request.index is not None else args.camera
        ok, message = camera().start(index)
        if not ok:
            raise HTTPException(status_code=409, detail=message)
        return {"ok": True, "message": message}

    @app.post("/camera/stop")
    def camera_stop():
        worker = state["camera"]
        stopped = worker.stop() if worker else False
        return {"ok": True, "stopped": stopped}

    @app.get("/frame.jpg")
    def frame():
        worker = camera()
        _, jpeg, _, _ = worker.snapshot()
        if jpeg is None:
            raise HTTPException(status_code=404, detail="No frame yet.")
        return Response(content=jpeg, media_type="image/jpeg", headers={"Cache-Control": "no-store"})

    @app.get("/snapshot.jpg")
    def snapshot(max_bytes: int = 180 * 1024):
        """A plain picture of the room for a chat to look at - no boxes, no models needed.

        The camera can only be open once, so while the live loop runs this is its latest
        raw frame; otherwise one frame is taken and the camera closed again.
        """
        worker = state["camera"]
        raw = None
        source = "single frame"
        if worker is not None and worker.running:
            _, _, raw, _ = worker.snapshot()
            source = "running camera"
        if raw is None:
            try:
                raw = grab_frame(args.camera, args.width, args.height)
            except RuntimeError as ex:
                raise HTTPException(status_code=409, detail=str(ex))
        jpeg, width, height = encode_within_budget(raw, max_bytes)
        log(f"snapshot: {width}x{height}, {len(jpeg) // 1024}KB from the {source}")
        return Response(content=jpeg, media_type="image/jpeg",
                        headers={"Cache-Control": "no-store", "X-Snapshot-Source": source})

    @app.get("/detections")
    def detections():
        worker = camera()
        latest, _, _, _ = worker.snapshot()
        return {"cameraRunning": worker.running, **summary(latest)}

    @app.post("/look")
    def look():
        """Who is there now. Uses the running camera, or takes one frame and closes it again."""
        worker = camera()
        if not worker.running:
            try:
                worker.look_once(args.camera)
            except RuntimeError as ex:
                raise HTTPException(status_code=409, detail=str(ex))
        else:
            deadline = time.time() + 2.0
            while worker.snapshot()[0].get("time") is None and time.time() < deadline:
                time.sleep(0.1)
        latest, _, _, _ = worker.snapshot()
        return {"cameraRunning": worker.running, **summary(latest)}

    @app.get("/people")
    def list_people():
        return {"people": [{"name": name, **people.people.get(name, {})} for name in people.names()], "database": people.path}

    @app.post("/people")
    def register(request: RegisterRequest):
        """FaceDetect's 'C' in register mode: the largest face in the latest frame becomes this person."""
        name = (request.name or "").strip()
        if not name:
            raise HTTPException(status_code=400, detail="A name is required.")
        worker = camera()
        if not worker.running:
            try:
                worker.look_once(args.camera)
            except RuntimeError as ex:
                raise HTTPException(status_code=409, detail=str(ex))
        _, _, _, raw_faces = worker.snapshot()
        if not raw_faces:
            raise HTTPException(status_code=409, detail="No face is visible to register. Face the camera and try again.")
        face = max(raw_faces, key=lambda f: (f.bbox[2] - f.bbox[0]) * (f.bbox[3] - f.bbox[1]))
        width = int(face.bbox[2] - face.bbox[0])
        people.register(name, face.embedding, "automaton")
        log(f"people: registered '{name}' from a face {width}px wide ({len(raw_faces)} face(s) visible)")
        return {"ok": True, "name": name, "faceWidth": width, "facesVisible": len(raw_faces)}

    @app.delete("/people/{name}")
    def remove(name: str):
        if not people.remove(name):
            raise HTTPException(status_code=404, detail=f"No registered person called '{name}'.")
        log(f"people: removed '{name}'")
        return {"ok": True}

    @app.post("/people/{name}/rename")
    def rename(name: str, request: RenameRequest):
        new_name = (request.newName or "").strip()
        if not new_name:
            raise HTTPException(status_code=400, detail="A new name is required.")
        if not people.rename(name, new_name):
            raise HTTPException(status_code=404, detail=f"No registered person called '{name}'.")
        log(f"people: renamed '{name}' to '{new_name}'")
        return {"ok": True}

    @app.post("/people/reload")
    def reload_people():
        people.load()
        return {"ok": True, "registered": len(people.names())}

    @app.exception_handler(Exception)
    def failure(_, ex):
        log(f"http: {type(ex).__name__}: {ex}")
        return JSONResponse(status_code=500, content={"detail": f"{type(ex).__name__}: {ex}"})

    return app


def main():
    parser = argparse.ArgumentParser(description="Automaton face server (FaceDetect over HTTP)")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=8095)
    parser.add_argument("--folder", required=True, help="The FaceDetect folder: holds the YOLO model")
    parser.add_argument("--db", default="", help="known_people.json; default is in --folder")
    parser.add_argument("--camera", type=int, default=0)
    parser.add_argument("--width", type=int, default=1280)
    parser.add_argument("--height", type=int, default=720)
    parser.add_argument("--yolo-model", default="yolo26s.pt")
    parser.add_argument("--yolo-device", default="cuda:1")
    parser.add_argument("--yolo-conf", type=float, default=0.4)
    parser.add_argument("--face-model", default="antelopev2")
    parser.add_argument("--face-ctx", type=int, default=1, help="GPU index for InsightFace; -1 for CPU")
    parser.add_argument("--threshold", type=float, default=0.35)
    parser.add_argument("--start-camera", action="store_true")
    args = parser.parse_args()
    if not args.db:
        args.db = os.path.join(args.folder, "known_people.json")

    log(f"face server: {sys.executable} on {args.host}:{args.port}, folder {args.folder}, db {args.db}")
    uvicorn.run(build_app(args), host=args.host, port=args.port, log_level="warning")


if __name__ == "__main__":
    main()
