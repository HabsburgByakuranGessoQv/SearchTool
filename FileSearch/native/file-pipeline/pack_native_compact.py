"""Build and verify the private runtime image for the Rust launcher."""
import hashlib
import json
import lzma
from pathlib import Path
import shutil
import sys
import tarfile
import zipfile

def install_decoder(destination):
    # Official Windows x64 release; no runtime download or system xz/tar dependency.
    asset = Path(__file__).resolve().parents[4] / "_local/SearchTool/tools/xz-5.8.4/xz-5.8.4-windows.zip"
    with asset.open("rb") as source:
        if hashlib.file_digest(source, "sha256").hexdigest() != "f31af7638391ecf286d48bc8555ce6e131691a1c52a9e44303bce57069e9de56":
            raise ValueError("XZ Utils 5.8.4 official Windows asset digest differs.")
        source.seek(0)
        with zipfile.ZipFile(source) as package:
            decoder = destination / "bootstrap/xzdec.exe"
            decoder.parent.mkdir()
            decoder.write_bytes(package.read("bin_x86-64/xzdec.exe"))
            notices = destination / "XZ-Notices"
            notices.mkdir()
            for name in ("COPYING.txt", "COPYING.0BSD.txt", "COPYING.MinGW-w64-runtime.txt", "README-Windows.txt", "AUTHORS.txt"):
                (notices / name).write_bytes(package.read("doc/" + name))
    return digest(decoder)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest().upper()


def records(root, rows, manifest):
    expected = {}
    for row in rows:
        name = row["path"]
        if not name or name.startswith("/") or "\\" in name or any(
            p in {"", ".", ".."} or ":" in p for p in name.split("/")
        ):
            raise ValueError("Unsafe layout path")
        path = root / name
        if name.casefold() in expected or not path.is_file() or path.is_symlink():
            raise ValueError("Unexpected layout member")
        if path.stat().st_size != row["bytes"] or digest(path) != row["sha256"].upper():
            raise ValueError(f"Layout asset differs: {name}")
        expected[name.casefold()] = (name, row["bytes"], row["sha256"].lower())
    actual = {p.relative_to(root).as_posix().casefold() for p in root.rglob("*") if p.is_file()}
    if actual != set(expected) | {manifest.casefold()}:
        raise ValueError("Layout file set differs")
    return expected


def stage_image(source, package, expected_manifest):
    original = source / "file-manifest.json"
    if digest(original) != expected_manifest:
        raise ValueError("Direct candidate manifest differs")
    rows = json.loads(original.read_text(encoding="utf-8-sig"))
    expected = records(source, rows, original.name)
    package.mkdir()
    decoder = install_decoder(package).upper()
    shutil.copyfile(original, package / "layout.json")
    members = {}
    for name, size, sha in expected.values():
        if sha in members and members[sha][0] != size:
            raise ValueError("Digest size differs")
        members.setdefault(sha, (size, source / name))
    image = package / "program.tar.xz"
    filters = [{"id": lzma.FILTER_X86}, {"id": lzma.FILTER_LZMA2, "preset": 7, "dict_size": 32 << 20}]
    with lzma.open(image, "wb", filters=filters) as compressed:
        with tarfile.open(fileobj=compressed, mode="w|", format=tarfile.USTAR_FORMAT) as archive:
            for sha, (size, path) in sorted(members.items(), key=lambda p: (p[1][1].name.lower(), str(p[1][1].parent).lower())):
                info = tarfile.TarInfo(sha)
                info.size = size
                with path.open("rb") as data:
                    archive.addfile(info, data)
    # Independent decompression and digest check on the actual image bytes.
    pending = dict(members)
    with lzma.open(image, "rb") as compressed:
        with tarfile.open(fileobj=compressed, mode="r|") as archive:
            for member in archive:
                size, _ = pending.pop(member.name)
                if not member.isfile() or member.size != size:
                    raise ValueError("Image member differs")
                stream = archive.extractfile(member)
                if hashlib.file_digest(stream, "sha256").hexdigest() != member.name:
                    raise ValueError("Image content differs")
        tail = compressed.read(10241)
        if len(tail) > 10240 or any(tail) or compressed.read(1):
            raise ValueError("Unexpected decoded image tail")
    if pending:
        raise ValueError("Image is incomplete")
    return {
        "packageManifestSha256": expected_manifest, "compactImageSha256": digest(image),
        "compactDecoderSha256": decoder, "imageBytes": image.stat().st_size,
        "layoutFiles": len(rows), "layoutBytes": sum(r["bytes"] for r in rows),
        "uniqueMembers": len(members), "uniqueBytes": sum(size for size, _ in members.values()),
        "archiveVerified": True, "compressionProfile": "solid32", "profileEvidence": None,
    }


if __name__ == "__main__":
    if len(sys.argv) != 5 or sys.argv[1] != "--runtime-only":
        raise SystemExit("Expected --runtime-only <source> <destination> <manifest-sha256>")
    source, candidate, manifest = sys.argv[2:]
    proof = stage_image(Path(source).resolve(strict=True), Path(candidate).resolve(), manifest)
    print(json.dumps(proof, indent=2))
