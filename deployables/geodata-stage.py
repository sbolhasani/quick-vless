#!/usr/bin/env python3
"""Stage immutable, verified upstream datasets. Never change the active generation."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import tempfile
import time
import urllib.request
from urllib.parse import urlparse

ROOT = Path(__file__).resolve().parent
DEST = ROOT / "data" / "geodata"
MAX = 128 * 1024 * 1024
HOSTS = {"api.github.com", "raw.githubusercontent.com", "github.com",
         "release-assets.githubusercontent.com", "objects.githubusercontent.com"}

class Redirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        validate_url(newurl)
        return super().redirect_request(req, fp, code, msg, headers, newurl)

def validate_url(url):
    p = urlparse(url)
    if p.scheme != "https" or p.hostname not in HOSTS or p.username or p.password or p.port not in (None, 443):
        raise ValueError("Unapproved GeoData URL")

OPENER = urllib.request.build_opener(Redirect())

def fetch(url, out, limit):
    validate_url(url)
    for attempt in range(3):
        try:
            digest = hashlib.sha256()
            size = 0
            request = urllib.request.Request(url, headers={"User-Agent": "easy-xray-geodata"})
            with OPENER.open(request, timeout=30) as response, out.open("wb") as f:
                validate_url(response.geturl())
                deadline = time.monotonic() + 180
                while chunk := response.read(65536):
                    size += len(chunk)
                    if size > limit or time.monotonic() > deadline:
                        raise ValueError("GeoData size/time limit exceeded")
                    digest.update(chunk)
                    f.write(chunk)
                f.flush()
                os.fsync(f.fileno())
            if not size:
                raise ValueError("Empty download")
            return digest.hexdigest(), size
        except (OSError, ValueError):
            if attempt == 2:
                raise
            time.sleep(2 ** attempt)

def metadata(url, tmp):
    fetch(url, tmp, 4 * 1024 * 1024)
    return json.loads(tmp.read_text())

def varint(f):
    value = 0
    for shift in range(0, 70, 7):
        b = f.read(1)
        if not b:
            raise ValueError("Truncated protobuf")
        if shift == 63 and b[0] > 1:
            raise ValueError("Invalid protobuf varint")
        value |= (b[0] & 127) << shift
        if b[0] < 128:
            return value
    raise ValueError("Invalid protobuf varint")

def fields(f, end):
    while f.tell() < end:
        key = varint(f)
        number, wire = key >> 3, key & 7
        if not number:
            raise ValueError("Invalid protobuf field")
        if wire == 2:
            n = varint(f)
            stop = f.tell() + n
            if stop > end:
                raise ValueError("Invalid protobuf length")
            yield number, wire, stop
            f.seek(stop)
        elif wire == 0:
            varint(f)
        elif wire in (1, 5):
            f.seek(8 if wire == 1 else 4, 1)
        else:
            raise ValueError("Unsupported protobuf wire type")
        if f.tell() > end:
            raise ValueError("Truncated protobuf")

def tags(path):
    result = set()
    with path.open("rb") as f:
        for num, wire, stop in fields(f, path.stat().st_size):
            if num != 1 or wire != 2:
                continue
            code = None
            entries = 0
            for field, kind, boundary in fields(f, stop):
                if field == 1 and kind == 2:
                    if boundary - f.tell() > 256:
                        raise ValueError("Oversized tag")
                    code = f.read(boundary - f.tell()).decode("ascii").lower()
                elif field == 2 and kind == 2:
                    entries += 1
            if not code or not re.fullmatch(r"[a-z0-9_.-]+", code) or not entries or code in result:
                raise ValueError("Invalid/duplicate/empty DAT entry")
            result.add(code)
            if len(result) > 20000:
                raise ValueError("Too many DAT tags")
    if not result:
        raise ValueError("Empty DAT catalog")
    return sorted(result)

def main():
    sources = json.loads((ROOT / "geodata-sources.json").read_text())
    DEST.mkdir(parents=True, exist_ok=True)
    if (DEST / "ready.json").exists():
        print("A staged generation awaits runtime acceptance; retaining it.")
        return
    with tempfile.TemporaryDirectory(prefix=".stage-", dir=DEST) as td:
        work = Path(td)
        meta = work / "metadata.json"
        commit = metadata(sources["chocolate_commit_api"], meta)["commit"]["sha"]
        if not re.fullmatch(r"[0-9a-f]{40}", commit):
            raise ValueError("Invalid upstream commit")
        release = metadata(sources["xtls_release_api"], meta)
        tag = release["tag_name"]
        if not re.fullmatch(r"[0-9A-Za-z_.-]+", tag):
            raise ValueError("Invalid release tag")
        asset = next(a for a in release["assets"] if a["name"] == "geoip-full.dat")
        xtls_url = "https://github.com/XTLS/Xray-rules-dat/releases/download/" + tag + "/geoip-full.dat"
        files = []
        for name in sources["chocolate_files"] + ["geoip-full.dat"]:
            path = work / name
            is_xtls = name == "geoip-full.dat"
            url = xtls_url if is_xtls else "https://raw.githubusercontent.com/Chocolate4U/Iran-v2ray-rules/" + commit + "/" + name
            digest, size = fetch(url, path, MAX)
            if is_xtls:
                expected = asset.get("digest", "")
                if not expected or expected != "sha256:" + digest or asset["size"] != size:
                    raise ValueError("XTLS asset digest/size mismatch")
            else:
                checksum = work / "checksum"
                fetch(url + ".sha256sum", checksum, 4096)
                expected = checksum.read_text().split()[0].lower()
                if expected != digest:
                    raise ValueError("Chocolate4U checksum mismatch")
            files.append({"logical": name, "source": "XTLS" if is_xtls else "Chocolate4U",
                          "release": tag if is_xtls else commit, "sha256": digest, "size": size,
                          "tags": tags(path)})
        generation = hashlib.sha256("".join(x["sha256"] for x in files).encode()).hexdigest()
        for entry in files:
            entry["physical"] = entry["logical"].removesuffix(".dat") + "." + generation + ".dat"
        active = DEST / "active.json"
        if active.exists() and json.loads(active.read_text()).get("generation") == generation:
            print("No content change")
            return
        for entry in files:
            target = DEST / entry["physical"]
            if target.exists():
                if hashlib.file_digest(target.open("rb"), "sha256").hexdigest() != entry["sha256"]:
                    raise ValueError("Existing immutable generation is corrupted")
            else:
                os.replace(work / entry["logical"], target)
                target.chmod(0o644)
        manifest = {"schema_version": 1, "generation": generation, "files": files,
                    "staged_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}
        marker = work / "ready.json"
        with marker.open("w") as f:
            json.dump(manifest, f, indent=2)
            f.flush()
            os.fsync(f.fileno())
        marker.chmod(0o644)
        os.replace(marker, DEST / "ready.json")
        print("Staged generation", generation)

if __name__ == "__main__":
    main()
