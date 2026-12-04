"""Stage the same complete frontend and update manifest for either mirror."""

import hashlib
import json
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
PUBLIC = ROOT / "public"


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT, text=True).strip()


def release_metadata():
    version = int(git("show", "-s", "--format=%ct", "HEAD")) * 100000 + int(
        git("rev-list", "--first-parent", "--count", "HEAD")
    )
    return {"version": version, "revision": git("rev-parse", "HEAD"), "protocol": 1}


def build(destination):
    if destination == PUBLIC or PUBLIC in destination.parents:
        raise ValueError("Stage outside public/")
    destination.mkdir(parents=True, exist_ok=False)
    shutil.copytree(PUBLIC, destination, dirs_exist_ok=True)
    release = release_metadata()
    (destination / "frontend-release.json").write_text(json.dumps(release), encoding="utf-8")
    package = destination / f"frontend-{release['version']}.zip"
    entries = sorted(path for path in destination.rglob("*") if path.is_file())
    with zipfile.ZipFile(package, "w", zipfile.ZIP_DEFLATED) as output:
        for path in entries:
            entry = zipfile.ZipInfo(path.relative_to(destination).as_posix())
            entry.compress_type = zipfile.ZIP_DEFLATED
            output.writestr(entry, path.read_bytes())
    with package.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    (destination / "frontend-update.json").write_text(
        json.dumps({**release, "package": package.name, "sha256": digest}),
        encoding="utf-8",
    )


if __name__ == "__main__":
    build(Path(sys.argv[1]).resolve())
