"""Verify the compact runtime against its layout and copy selected blobs for Authenticode."""

import hashlib
import json
import lzma
from pathlib import Path
import re
import sys
import tarfile


def verify(layout, image, output, paths):
    rows = json.loads(layout.read_text(encoding="utf-8-sig"))
    by_path = {}
    expected = {}
    for row in rows:
        path, size, digest = row["path"], row["bytes"], row["sha256"]
        if (not path or "\\" in path or any(p in {"", ".", ".."} or ":" in p for p in path.split("/"))
                or path.casefold() in by_path or type(size) is not int or size < 0
                or not re.fullmatch(r"[A-F0-9]{64}", digest)):
            raise ValueError(f"Invalid runtime layout member: {path}")
        key = digest.lower()
        if expected.setdefault(key, size) != size:
            raise ValueError(f"Runtime digest has multiple sizes: {key}")
        by_path[path.casefold()] = (path, key)

    selected = {}
    for path in paths:
        if path.casefold() not in by_path or by_path[path.casefold()][0] != path:
            raise ValueError(f"Publisher executable is missing from the runtime layout: {path}")
        selected[path] = by_path[path.casefold()][1]
    saved = set(selected.values())

    with lzma.open(image, "rb") as decoded:
        with tarfile.open(fileobj=decoded, mode="r|", bufsize=512) as archive:
            for member in archive:
                size = expected.pop(member.name, None)
                if size is None or not member.isfile() or member.size != size:
                    raise ValueError(f"Unexpected compact runtime blob: {member.name}")
                with archive.extractfile(member) as content:
                    if member.name in saved:
                        digest = hashlib.sha256()
                        with (output / (member.name + ".exe")).open("xb") as file:
                            for chunk in iter(lambda: content.read(1024 * 1024), b""):
                                digest.update(chunk)
                                file.write(chunk)
                        actual = digest.hexdigest()
                    else:
                        actual = hashlib.file_digest(content, "sha256").hexdigest()
                if actual != member.name:
                    raise ValueError(f"Compact runtime blob differs: {member.name}")
        tail = decoded.read(10241)
        if len(tail) > 10240 or any(tail) or decoded.read(1):
            raise ValueError("Unexpected compact runtime tail")
    if expected:
        raise ValueError("The compact runtime is incomplete")
    return {"files": len(by_path), "publisherFiles": selected}


if __name__ == "__main__":
    layout, image, output = map(Path, sys.argv[1:4])
    print(json.dumps(verify(layout, image, output, sys.argv[4:])))
