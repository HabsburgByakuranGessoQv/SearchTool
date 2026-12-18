"""Reject local build paths before accepting a SearchTool release archive."""
import hashlib
import json
import lzma
import os
from pathlib import Path
import re
import sys
import tarfile
from zipfile import ZipFile


def path_markers():
    roots = {Path(__file__).resolve().parents[2], Path.home()}
    for name in ("CARGO_HOME", "CARGO_TARGET_DIR", "RUSTC", "DOTNET_ROOT",
                 "NUGET_PACKAGES", "USERPROFILE", "TEMP"):
        if os.environ.get(name):
            roots.add(Path(os.environ[name]).resolve())
    forms = set()
    for root in roots:
        if root.parent != root:
            forms.update((str(root), root.as_posix(), str(root).replace("\\", "\\\\")))
    return tuple(s.lower().encode(enc) for s in forms for enc in ("utf-8", "utf-16le"))


def verify(archive):
    markers = path_markers()
    bad = set()

    def check(name, data):
        # Check binary strings without printing a private path into build logs.
        lower = data.lower()
        if any(m in lower for m in markers):
            bad.add(name)
        # Also catch paths from another builder when reusing frozen assets.
        leaf = name.rsplit("/", 1)[-1].lower()
        managed = leaf.startswith("search.") and leaf.endswith(".dll")
        if managed or leaf in ("searchtool.exe", "preview.exe", "desktop.xz",
                               "search.cli.exe", "search.mcp.exe"):
            if any(marker in lower for marker in (b"/users/", b"\\users\\",
                    "/users/".encode("utf-16le"), "\\users\\".encode("utf-16le"))):
                bad.add(name)
            # Keep string boundaries. A URL scheme followed by // is not a drive.
            extensions = rb"(?:rs|cs|pdb)" if managed else rb"(?:rs|cs)"
            path = re.compile(rb"[a-z]:[\\/](?![\\/])[^\x00-\x1f:*?<>|]+\." + extensions + rb"\b")
            if path.search(lower):
                bad.add(name)
            # Decode only possible UTF-16 paths. Removing NULs joins unrelated strings.
            for drive in re.finditer(rb"[a-z]\0:\0[\\/]\0", lower):
                text = lower[drive.start():drive.start() + 920].decode("utf-16le", "replace")
                if path.match(text.encode("utf-8")):
                    bad.add(name)
                    break

    with ZipFile(archive) as z:
        portable = "Resources/layout.json" in z.namelist()
        base = "Resources/" if portable else ""
        rows = json.loads(z.read(base + "layout.json"))
        pending = {r["sha256"].lower(): r["path"] for r in rows}
        for item in z.infolist():
            name = item.filename
            check(name, name.encode() + item.comment + item.extra)
            if name == base + "program.tar.xz":
                with tarfile.open(fileobj=z.open(item), mode="r|xz") as image:
                    for member in image:
                        if not member.isfile() or member.name not in pending:
                            raise ValueError("Unexpected runtime entry")
                        data = image.extractfile(member).read()
                        if hashlib.sha256(data).hexdigest() != member.name:
                            raise ValueError("Runtime digest mismatch")
                        check(pending.pop(member.name), data)
            elif name == "Resources/desktop.xz":
                check(name, lzma.decompress(z.read(item)))
            else:
                check(name, z.read(item))
        if pending or (base + "desktop.xz" if portable else "preview.exe") not in z.namelist():
            raise ValueError("Incomplete package")
    if bad:
        raise SystemExit("Local build path detected in: " + ", ".join(sorted(bad)))


if __name__ == "__main__":
    verify(sys.argv[1])
