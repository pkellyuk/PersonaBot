"""Extract pinned Android image data without installing or executing the MSI package."""
import ctypes
import json
import hashlib
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys

FILES = {"kernel", "initrd.img", "boot.img", "init_boot.img", "vendor_boot.img", "super.img",
         "vbmeta.img", "vbmeta_system.img", "vbmeta_system_dlkm.img", "vbmeta_vendor_dlkm.img"}


def extract_images(package, root):
    msi = ctypes.WinDLL("msi")
    database = ctypes.c_uint()
    def check(code):
        if code != 0:
            raise RuntimeError(f"MSI image read failed ({code})")
    check(msi.MsiOpenDatabaseW(str(package), None, ctypes.byref(database)))

    def records(sql):
        view = ctypes.c_uint()
        check(msi.MsiDatabaseOpenViewW(database, sql, ctypes.byref(view)))
        try:
            check(msi.MsiViewExecute(view, 0))
            while True:
                record = ctypes.c_uint()
                code = msi.MsiViewFetch(view, ctypes.byref(record))
                if code == 259:
                    return
                check(code)
                try:
                    yield record
                finally:
                    msi.MsiCloseHandle(record)
        finally:
            msi.MsiCloseHandle(view)

    def text(record, field):
        buffer = ctypes.create_unicode_buffer(4096)
        count = ctypes.c_uint(4096)
        check(msi.MsiRecordGetStringW(record, field, buffer, ctypes.byref(count)))
        return buffer.value

    stage = root / "extract"
    stage.mkdir(exist_ok=True)
    try:
        images = {}
        for record in records("SELECT `File`,`FileName` FROM `File`"):
            key, name = text(record, 1), text(record, 2).split("|")[-1]
            if name in FILES:
                if not re.fullmatch(r"[A-Za-z0-9_.-]{1,160}", key):
                    raise ValueError("Unsafe cabinet file name")
                if name in images:
                    raise ValueError("Ambiguous Android image data")
                images[name] = key
        if not {"kernel", "initrd.img", "super.img", "boot.img", "vendor_boot.img"} <= images.keys():
            raise ValueError("Android image package is incomplete")
        cabinets = [text(record, 1) for record in records("SELECT `Cabinet` FROM `Media`")]
        for number, cabinet in enumerate(cabinets):
            if not cabinet.startswith("#"):
                raise ValueError("Only embedded Android image data is accepted")
            name = cabinet[1:].replace("'", "''")
            cab_path = root / f"image-{number}.cab"
            for record in records(f"SELECT `Data` FROM `_Streams` WHERE `Name`='{name}'"):
                with cab_path.open("wb") as output:
                    while True:
                        block = ctypes.create_string_buffer(1024 * 1024)
                        count = ctypes.c_uint(len(block))
                        check(msi.MsiRecordReadStream(record, 1, block, ctypes.byref(count)))
                        if count.value == 0:
                            break
                        output.write(block.raw[:count.value])
            print("Extracting Android image data...", flush=True)
            subprocess.run([str(Path(os.environ["SystemRoot"]) / "System32/expand.exe"),
                            str(cab_path), "-F:*", str(stage)], check=True,
                           stdout=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW)
            cab_path.unlink()
        image = root / "image"
        image.mkdir(exist_ok=True)
        for name, key in images.items():
            shutil.copyfile(stage / key, image / name)
    finally:
        msi.MsiCloseHandle(database)
        if stage.resolve().parent != root.resolve():
            raise ValueError("Extraction directory escaped its cache")
        shutil.rmtree(stage)


def main():
    package, root = (Path(arg).resolve() for arg in sys.argv[1:3])
    root.mkdir(parents=True, exist_ok=True)
    extract_images(package, root)
    # The upstream assembler's 'disk' stage creates only private image files. No launcher runs.
    environment = dict(os.environ, QARM_BUNDLE=str(root), QARM_DISK_GB="16", QARM_FS="ext4")
    subprocess.run([sys.executable, "-I", str(Path(__file__).with_name("m0_build.py")), "disk"],
                   check=True, env=environment, creationflags=subprocess.CREATE_NO_WINDOW)
    with package.open("rb") as source:
        package_hash = hashlib.file_digest(source, "sha256").hexdigest()
    (root / "ready.json").write_text(json.dumps({"android": 16, "architecture": "aarch64",
        "source": "QArmDroid v0.2.0 / AOSP Cuttlefish", "graphics": "guest SwiftShader",
        "package_sha256": package_hash}), encoding="utf-8")


if __name__ == "__main__":
    main()
