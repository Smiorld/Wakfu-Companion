"""Stage the browser site and content-addressed Helper assets for either mirror."""

import gzip
import hashlib
import json
import shutil
import subprocess
import sys
from html.parser import HTMLParser
from pathlib import Path
from urllib.parse import unquote, urlsplit


ROOT = Path(__file__).resolve().parents[1]
PUBLIC = ROOT / "public"


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT, text=True).strip()


def release_metadata():
    version = int(git("show", "-s", "--format=%ct", "HEAD")) * 100000 + int(
        git("rev-list", "--first-parent", "--count", "HEAD")
    )
    return {"version": version, "revision": git("rev-parse", "HEAD"), "protocol": 2}


class StartupAssets(HTMLParser):
    def __init__(self):
        super().__init__()
        self.paths = {"index.html"}

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if tag == "script":
            url = attrs.get("src")
        elif tag == "link" and attrs.get("rel") == "stylesheet":
            url = attrs.get("href")
        else:
            return
        if url:
            parts = urlsplit(url)
            if not parts.scheme and not parts.netloc:
                self.paths.add(Path(unquote(parts.path).lstrip("/")).as_posix())


def encode(data):
    return json.dumps(data, ensure_ascii=False, separators=(",", ":")).encode("utf-8")


def build(destination):
    if destination == PUBLIC or PUBLIC in destination.parents:
        raise ValueError("Stage outside public/")
    destination.mkdir(parents=True, exist_ok=False)
    shutil.copytree(PUBLIC, destination, dirs_exist_ok=True)
    release = release_metadata()
    startup = StartupAssets()
    startup.feed((PUBLIC / "index.html").read_text(encoding="utf-8"))
    blobs = destination / "frontend-assets"
    blobs.mkdir()
    manifests = destination / "frontend-manifests"
    manifests.mkdir()
    files = {}
    for path in sorted(PUBLIC.rglob("*")):
        if not path.is_file():
            continue
        data = path.read_bytes()
        digest = hashlib.sha256(data).hexdigest()
        blob = blobs / digest[:2] / digest[2:]
        blob.parent.mkdir(exist_ok=True)
        if not blob.exists():
            blob.write_bytes(data)
        files[path.relative_to(PUBLIC).as_posix()] = {"sha256": digest, "size": len(data)}
    missing = startup.paths - files.keys()
    if missing:
        raise ValueError(f"Missing startup assets: {sorted(missing)}")
    manifest = encode({**release, "startup": sorted(startup.paths), "files": files})
    digest = hashlib.sha256(manifest).hexdigest()
    (manifests / f"{digest}.json").write_bytes(manifest)
    (manifests / f"{digest}.json.gz").write_bytes(gzip.compress(manifest, mtime=0))
    (destination / "frontend-latest.json").write_bytes(encode({**release, "sha256": digest, "manifestGzip": True}))


if __name__ == "__main__":
    build(Path(sys.argv[1]).resolve())
