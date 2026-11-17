"""Prepare an AOSP Cuttlefish x86-64 image set for PersonaBot's own QEMU.

Reads the pinned image archive published by Android's CI, takes the kernel and ramdisks out of
its boot images, and writes the kernel, a combined initrd and the two disks PersonaBot boots.
Nothing from the archive is executed.
"""
import hashlib
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import zipfile

# Isolated mode (-I) leaves this script's folder off the module path.
sys.path.insert(0, str(Path(__file__).resolve().parent))
import imgtools

IMAGES = {"boot.img", "init_boot.img", "vendor_boot.img", "super.img", "vbmeta.img",
          "vbmeta_system.img", "vbmeta_system_dlkm.img", "vbmeta_vendor_dlkm.img"}
FSTAB = "first_stage_ramdisk/system/etc/fstab.cf.ext4.cts"
PROPERTIES = "system/etc/ramdisk/build.prop"

# Added to the image's own bootconfig. The device has no Cuttlefish host services, so the
# vendor modules that need them are left out and graphics render in the guest (SwiftShader).
BOOTCONFIG = """
androidboot.vendor.apex.com.google.emulated.camera.provider.hal=com.google.emulated.camera.provider.hal
androidboot.vendor.apex.com.android.hardware.gatekeeper=com.android.hardware.gatekeeper.nonsecure.apex
androidboot.vendor.apex.com.android.hardware.keymint=com.android.hardware.keymint.rust_nonsecure.apex
androidboot.vendor.apex.com.android.hardware.graphics.composer=com.android.hardware.graphics.composer.drm_hwcomposer.apex
androidboot.vendor.apex.com.google.cf.light=none
androidboot.vendor.apex.com.google.cf.oemlock=none
androidboot.vendor.apex.com.google.cf.bt=none
androidboot.vendor.apex.com.google.cf.uwb=none
androidboot.vendor.apex.com.android.hardware.threadnetwork=none
androidboot.fstab_suffix=cf.ext4.cts
androidboot.force_normal_boot=1
androidboot.veritymode=disabled
androidboot.vbmeta.invalidate=yes
androidboot.verifiedbootstate=orange
androidboot.selinux=permissive
androidboot.debuggable=1
androidboot.serialno=PERSONABOTX64
androidboot.slot_suffix=_a
androidboot.boot_devices=pci0000:00/0000:00:01.0,pci0000:00/0000:00:05.0
androidboot.cpuvulkan.version=4202496
androidboot.opengles.version=196609
androidboot.hardware.gralloc=minigbm
androidboot.hardware.egl=angle
androidboot.hardware.vulkan=pastel
androidboot.hardware.hwcomposer=drm_hwcomposer
androidboot.hardware.hwcomposer.display_finder_mode=drm
androidboot.hardware.hwcomposer.display_framebuffer_format=bgra
androidboot.hardware.hwcomposer.mode=client
androidboot.lcd_density=213
androidboot.setupwizard_mode=DISABLED
androidboot.hw_timeout_multiplier=3
androidboot.hypervisor.vm.supported=0
androidboot.hypervisor.protected_vm.supported=0
androidboot.cuttlefish_service_bluetooth_checker=false
"""

# Loaded by init before any other property file (second-stage resources).
EXTRA_PROPERTIES = """
ro.vendor.disable_rename_eth0=1
service.adb.tcp.port=5555
ro.adb.secure=0
ro.control_privapp_permissions=log
ro.debuggable=1
ro.frp.pst=/dev/block/by-name/frp
persist.sys.sf.disable_blurs=1
debug.sf.disable_blurs=1
ro.surface_flinger.supports_background_blur=0
ro.sf.blurs_are_expensive=1
ro.radio.noril=yes
ro.telephony.default_network=0
ro.telephony.disable_call=true
keyguard.no_require_sim=true
ro.carrier=unknown
"""


def pad(size, page):
    return (size + page - 1) // page * page


def boot_image(path):
    """Kernel and ramdisk of a version 3 or 4 boot image."""
    data = Path(path).read_bytes()
    if data[:8] != b"ANDROID!":
        raise ValueError(f"{path.name} is not an Android boot image")
    kernel_size, ramdisk_size = struct.unpack_from("<2I", data, 8)
    version = struct.unpack_from("<I", data, 40)[0]
    if version not in (3, 4):
        raise ValueError(f"{path.name} has unsupported boot header version {version}")
    kernel_end = 4096 + pad(kernel_size, 4096)
    return data[4096:4096 + kernel_size], data[kernel_end:kernel_end + ramdisk_size]


def vendor_boot_image(path):
    """Ramdisk and bootconfig of a version 4 vendor boot image."""
    data = Path(path).read_bytes()
    if data[:8] != b"VNDRBOOT":
        raise ValueError(f"{path.name} is not a vendor boot image")
    version, page = struct.unpack_from("<2I", data, 8)
    if version != 4:
        raise ValueError(f"{path.name} has unsupported vendor boot header version {version}")
    ramdisk_size = struct.unpack_from("<I", data, 24)[0]
    header_size, dtb_size = struct.unpack_from("<2I", data, 2096)
    table_size, _, _, bootconfig_size = struct.unpack_from("<4I", data, 2112)
    offset = pad(header_size, page)
    ramdisk = data[offset:offset + ramdisk_size]
    offset += pad(ramdisk_size, page) + pad(dtb_size, page) + pad(table_size, page)
    return ramdisk, data[offset:offset + bootconfig_size]


def cpio_file(archive, wanted):
    """One file's content from a newc cpio archive."""
    position = 0
    while archive[position:position + 6] == b"070701":
        fields = [int(archive[position + 6 + n * 8:position + 14 + n * 8], 16) for n in range(13)]
        name = archive[position + 110:position + 110 + fields[11] - 1].decode()
        start = (position + 110 + fields[11] + 3) & ~3
        if name == wanted:
            return archive[start:start + fields[6]]
        if name == "TRAILER!!!":
            break
        position = (start + fields[6] + 3) & ~3
    raise ValueError(f"The Android ramdisk has no {wanted}")


def cpio_archive(files):
    """A newc cpio archive of {name: (content, mode)}."""
    out = bytearray()
    def record(name, content, mode, inode):
        header = "070701" + "".join(f"{value:08X}" for value in
                                    [inode, mode, 0, 0, 1, 0, len(content), 0, 0, 0, 0, len(name) + 1, 0])
        out.extend(header.encode() + name.encode() + b"\0")
        while len(out) % 4:
            out.append(0)
        out.extend(content)
        while len(out) % 4:
            out.append(0)
    for number, (name, (content, mode)) in enumerate(files.items()):
        record(name, content, mode, 722 + number)
    record("TRAILER!!!", b"", 0, 0)
    return bytes(out)


def without_verity(fstab):
    """The first-stage fstab with its verified-boot flags removed: this image boots unlocked."""
    lines = []
    for line in fstab.splitlines():
        fields = line.split()
        if len(fields) >= 5 and not fields[0].startswith("#"):
            fields[4] = ",".join(flag for flag in fields[4].split(",")
                                 if flag != "avb" and not flag.startswith(("avb=", "avb_keys=")))
            line = " ".join(fields)
        lines.append(line)
    return ("\n".join(lines) + "\n").encode()


def bootconfig(vendor):
    body = (vendor.decode("ascii").strip() + "\n" + BOOTCONFIG.strip() + "\n").encode("ascii")
    while len(body) % 4:
        body += b"\0"
    return body + struct.pack("<II", len(body), sum(body) & 0xFFFFFFFF) + b"#BOOTCONFIG\n"


def build_initrd(image):
    kernel, _ = boot_image(image / "boot.img")
    if kernel[0x202:0x206] != b"HdrS":
        raise ValueError("The Android kernel is not an x86 boot image")
    _, generic = boot_image(image / "init_boot.img")
    vendor, vendor_bootconfig = vendor_boot_image(image / "vendor_boot.img")
    fstab = cpio_file(imgtools.lz4_decompress(vendor), FSTAB).decode()
    properties = cpio_file(imgtools.lz4_decompress(generic), PROPERTIES)
    # Later archives override earlier ones when the kernel unpacks the initrd.
    extra = cpio_archive({
        "debug_ramdisk": (b"", 0o40755),
        FSTAB: (without_verity(fstab), 0o100644),
        PROPERTIES: (properties + EXTRA_PROPERTIES.encode(), 0o100644),
        "force_debuggable": (b"", 0o100644),
        "adb_debug.prop": (b"ro.control_privapp_permissions=log\nro.adb.secure=0\nro.debuggable=1\n", 0o100644),
    })
    (image / "kernel").write_bytes(kernel)
    (image / "initrd.img").write_bytes(generic + vendor + imgtools.lz4_compress(extra) + bootconfig(vendor_bootconfig))


def main():
    package, root = (Path(arg).resolve() for arg in sys.argv[1:3])
    image = root / "image"
    image.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(package) as archive:
        names = {info.filename for info in archive.infolist()}
        if not IMAGES <= names:
            raise ValueError("Android image package is incomplete")
        for name in sorted(IMAGES):
            print(f"Extracting {name}...", flush=True)
            with archive.open(name) as source, (image / name).open("wb") as target:
                while block := source.read(8 * 1024 * 1024):
                    target.write(block)
    build_initrd(image)
    # The upstream assembler's 'disk' stage creates only private image files. No launcher runs.
    environment = dict(os.environ, QARM_BUNDLE=str(root), QARM_DISK_GB="16", QARM_FS="ext4")
    subprocess.run([sys.executable, "-I", str(Path(__file__).with_name("m0_build.py")), "disk"],
                   check=True, env=environment, creationflags=subprocess.CREATE_NO_WINDOW)
    # Only the kernel, initrd and the two disks are booted; the inputs are large.
    for name in IMAGES | {"super_raw.img"}:
        (image / name).unlink(missing_ok=True)
    with package.open("rb") as source:
        package_hash = hashlib.file_digest(source, "sha256").hexdigest()
    (root / "ready.json").write_text(json.dumps({"android": 17, "architecture": "x86_64",
        "source": "AOSP Cuttlefish aosp_cf_x86_64_only_phone-userdebug 16644040", "graphics": "guest SwiftShader",
        "package_sha256": package_hash}), encoding="utf-8")


if __name__ == "__main__":
    main()
