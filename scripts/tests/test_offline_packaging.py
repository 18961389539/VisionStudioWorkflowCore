from __future__ import annotations

import importlib.util
import io
import pathlib
import tarfile
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]


def _load_build_deb():
    spec = importlib.util.spec_from_file_location("build_deb", ROOT / "scripts" / "build-deb.py")
    assert spec and spec.loader
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def _parse_ar_entries(data: bytes) -> dict[str, bytes]:
    assert data.startswith(b"!<arch>\n")
    pos = 8
    entries: dict[str, bytes] = {}
    while pos < len(data):
        header = data[pos : pos + 60]
        pos += 60
        name = header[:16].decode("ascii").strip().rstrip("/")
        size = int(header[48:58].decode("ascii").strip())
        payload = data[pos : pos + size]
        pos += size
        if pos % 2 == 1:
            pos += 1
        entries[name] = payload
    return entries


class OfflinePackagingTests(unittest.TestCase):
    def test_systemd_unit_has_graceful_shutdown_and_data_separation(self) -> None:
        unit = (ROOT / "deploy" / "systemd" / "visionstudio-api.service").read_text(encoding="utf-8")
        for token in (
            "ExecStart=/opt/visionstudio/app/VisionStudio.Api",
            "EnvironmentFile=-/etc/visionstudio/visionstudio.env",
            "KillSignal=SIGTERM",
            "TimeoutStopSec=90",
            "Restart=on-failure",
            "ReadWritePaths=/var/lib/visionstudio",
        ):
            self.assertIn(token, unit)

    def test_build_deb_produces_valid_debian_ar_archive(self) -> None:
        mod = _load_build_deb()
        with tempfile.TemporaryDirectory() as tmp:
            stage = pathlib.Path(tmp) / "stage"
            (stage / "DEBIAN").mkdir(parents=True)
            (stage / "opt" / "visionstudio" / "app").mkdir(parents=True)
            (stage / "lib" / "systemd" / "system").mkdir(parents=True)

            (stage / "DEBIAN" / "control").write_text("Package: visionstudio-workflowcore\nVersion: 0.63.0\nArchitecture: amd64\n", encoding="utf-8")
            (stage / "DEBIAN" / "postinst").write_text("#!/usr/bin/env bash\nexit 0\n", encoding="utf-8")
            (stage / "opt" / "visionstudio" / "app" / "VisionStudio.Api").write_bytes(b"ELF")
            (stage / "lib" / "systemd" / "system" / "visionstudio-api.service").write_text("[Unit]\n", encoding="utf-8")

            deb_path = pathlib.Path(tmp) / "out.deb"
            mod.build_deb(stage, deb_path)

            entries = _parse_ar_entries(deb_path.read_bytes())
            self.assertEqual(entries.get("debian-binary"), b"2.0\n")
            self.assertIn("control.tar.gz", entries)
            self.assertIn("data.tar.gz", entries)

            with tarfile.open(fileobj=io.BytesIO(entries["control.tar.gz"]), mode="r:gz") as ctf:
                postinst = ctf.getmember("./postinst")
                self.assertEqual(postinst.mode & 0o777, 0o755)

            with tarfile.open(fileobj=io.BytesIO(entries["data.tar.gz"]), mode="r:gz") as dtf:
                api_member = dtf.getmember("./opt/visionstudio/app/VisionStudio.Api")
                self.assertEqual(api_member.mode & 0o777, 0o755)
                self.assertIsNotNone(dtf.getmember("./lib/systemd/system/visionstudio-api.service"))

    def test_shell_scripts_in_deploy_use_lf_line_endings(self) -> None:
        for path in (ROOT / "deploy").rglob("*.sh"):
            self.assertNotIn(b"\r\n", path.read_bytes(), f"{path} must use LF")
        for hook in ("postinst", "prerm", "postrm"):
            path = ROOT / "deploy" / "linux" / "debian" / hook
            self.assertNotIn(b"\r\n", path.read_bytes(), f"{path} must use LF")


if __name__ == "__main__":
    unittest.main()
