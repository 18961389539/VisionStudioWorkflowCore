#!/usr/bin/env python3
"""Build a standard Debian .deb package (ar archive: debian-binary + control.tar.gz + data.tar.gz)
without requiring dpkg-deb on the build host. Works identically on Windows and Linux."""
from __future__ import annotations

import argparse
import io
import os
import pathlib
import stat
import tarfile
import time


AR_MAGIC = b"!<arch>\n"


def _ar_entry(name: str, payload: bytes, mtime: int) -> bytes:
    padded_name = f"{name:<16}"[:16].encode("ascii")
    header = (
        padded_name
        + f"{mtime:<12}"[:12].encode("ascii")
        + b"0     "
        + b"0     "
        + b"100644  "
        + f"{len(payload):<10}"[:10].encode("ascii")
        + b"`\n"
    )
    out = header + payload
    if len(out) % 2 == 1:
        out += b"\n"
    return out


def _build_tar_gz(root: pathlib.Path, mtime: int, executable_names: set[str]) -> bytes:
    buf = io.BytesIO()
    with tarfile.open(fileobj=buf, mode="w:gz", format=tarfile.GNU_FORMAT) as tf:
        for path in sorted(root.rglob("*")):
            rel = path.relative_to(root).as_posix()
            arcname = f"./{rel}"
            info = tarfile.TarInfo(name=arcname)
            info.mtime = mtime
            info.uid = 0
            info.gid = 0
            info.uname = "root"
            info.gname = "root"
            if path.is_dir():
                info.type = tarfile.DIRTYPE
                info.mode = 0o755
                tf.addfile(info)
            elif path.is_file():
                data = path.read_bytes()
                info.size = len(data)
                is_exec = (
                    path.name in executable_names
                    or path.suffix == ".sh"
                    or (os.name != "nt" and bool(path.stat().st_mode & stat.S_IXUSR))
                )
                info.mode = 0o755 if is_exec else 0o644
                tf.addfile(info, io.BytesIO(data))
    return buf.getvalue()


def build_deb(staging_dir: pathlib.Path, output_deb: pathlib.Path) -> None:
    debian_dir = staging_dir / "DEBIAN"
    if not (debian_dir / "control").is_file():
        raise FileNotFoundError(f"Missing {debian_dir / 'control'}")

    mtime = int(time.time())
    control_tar = _build_tar_gz(
        debian_dir,
        mtime,
        executable_names={"postinst", "prerm", "postrm", "preinst"},
    )

    data_buf = io.BytesIO()
    exec_names = {"VisionStudio.Api", "VisionStudio.OfflineTool", "VisionStudio.SqliteSnapshot"}
    with tarfile.open(fileobj=data_buf, mode="w:gz", format=tarfile.GNU_FORMAT) as tf:
        for path in sorted(staging_dir.rglob("*")):
            if path == debian_dir or debian_dir in path.parents:
                continue
            rel = path.relative_to(staging_dir).as_posix()
            arcname = f"./{rel}"
            info = tarfile.TarInfo(name=arcname)
            info.mtime = mtime
            info.uid = 0
            info.gid = 0
            info.uname = "root"
            info.gname = "root"
            if path.is_dir():
                info.type = tarfile.DIRTYPE
                info.mode = 0o755
                tf.addfile(info)
            elif path.is_file():
                data = path.read_bytes()
                info.size = len(data)
                is_exec = (
                    path.name in exec_names
                    or path.suffix == ".sh"
                    or (os.name != "nt" and bool(path.stat().st_mode & stat.S_IXUSR))
                )
                info.mode = 0o755 if is_exec else 0o644
                tf.addfile(info, io.BytesIO(data))
    data_tar = data_buf.getvalue()

    output_deb.parent.mkdir(parents=True, exist_ok=True)
    with output_deb.open("wb") as f:
        f.write(AR_MAGIC)
        f.write(_ar_entry("debian-binary", b"2.0\n", mtime))
        f.write(_ar_entry("control.tar.gz", control_tar, mtime))
        f.write(_ar_entry("data.tar.gz", data_tar, mtime))


def main() -> int:
    parser = argparse.ArgumentParser(description="Build a .deb package from a staging directory.")
    parser.add_argument("staging_dir", type=pathlib.Path)
    parser.add_argument("output_deb", type=pathlib.Path)
    args = parser.parse_args()
    build_deb(args.staging_dir.resolve(), args.output_deb.resolve())
    print(f"Created Debian package: {args.output_deb}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
