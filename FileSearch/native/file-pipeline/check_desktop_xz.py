"""Freeze the original desktop with the pinned XZ tools, or inspect its framing."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import threading
from zlib import crc32

LIMIT = 64 << 20
ENCODER = "855AADC2FE3EBC1ECB3B1E38E99DC517DBD12AF948CE515CB3749F1B4D5604CF"
DECODER = "CC9572A86A980945AEEBFF43BEE7BE1721DFE8C617C052CAA54CCA632632DC4C"


def require(ok, message):
    if not ok:
        raise ValueError(message)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest().upper()


def little(data):
    return int.from_bytes(data, "little")


def variable(data, offset):
    value = 0
    for shift in range(0, 28, 7):
        require(offset < len(data), "Truncated XZ index")
        b = data[offset]
        offset += 1
        value |= (b & 127) << shift
        if b < 128:
            require(not shift or b, "Noncanonical XZ length")
            return value, offset
    raise ValueError("Oversized XZ length")


def inspect(path, expected):
    # The single-thread encoder emits one block. The Index must span the
    # entire file, including both stream boundaries, with no second stream.
    size = path.stat().st_size
    require(48 <= size <= LIMIT and size % 4 == 0, "Unexpected XZ length")
    with path.open("rb") as src:
        head, block = src.read(12), src.read(12)
        require(head[:8] == b"\xfd7zXZ\x00\x00\x04" and
                crc32(head[6:8]) == little(head[8:]), "Expected XZ with CRC64")
        # Two filters: x86 without options, LZMA2 with a 32 MiB dictionary.
        require(block[:8] == bytes.fromhex("02 01 04 00 21 01 1A 00") and
                crc32(block[:8]) == little(block[8:]), "Wrong desktop filters")
        src.seek(-12, 2)
        footer = src.read(12)
        require(footer[8:] == b"\x00\x04YZ" and
                crc32(footer[4:10]) == little(footer[:4]), "Invalid XZ footer")
        length = (little(footer[4:8]) + 1) * 4
        require(8 <= length <= 16, "Invalid desktop index length")
        src.seek(-12 - length, 2)
        index = src.read(length)
        require(index[:2] == b"\x00\x01" and crc32(index[:-4]) == little(index[-4:]),
                "Expected one indexed block")
        unpadded, pos = variable(index[:-4], 2)
        decoded, pos = variable(index[:-4], pos)
        require(index[pos:-4] == bytes(-pos % 4) and unpadded > 20 and
                24 + length + unpadded + (-unpadded % 4) == size, "Extra XZ input")
        require(0 < decoded <= LIMIT and decoded == expected, "Unexpected decoded length")


def run(tool, args, limit, output=None):
    env = {k: os.environ[k] for k in ("SystemRoot", "WINDIR") if k in os.environ}
    total, sha = 0, hashlib.sha256()
    with subprocess.Popen([tool, *args], cwd=tool.parent, env=env, stdin=subprocess.DEVNULL,
                          stdout=subprocess.PIPE, creationflags=subprocess.CREATE_NO_WINDOW) as proc:
        timer = threading.Timer(120, proc.kill)
        timer.start()
        try:
            while chunk := proc.stdout.read(min(1 << 20, limit - total + 1)):
                total += len(chunk)
                require(total <= limit, "XZ output exceeded its bound")
                sha.update(chunk)
                if output is not None:
                    output.write(chunk)
            require(proc.wait() == 0, "XZ tool failed or timed out")
        finally:
            timer.cancel()
            if proc.poll() is None:
                proc.kill()
                proc.wait()
    return total, sha.hexdigest().upper()


def freeze(receipt, trusted, out):
    require(digest(receipt) == trusted, "Untrusted source receipt")
    source = json.loads(receipt.read_text(encoding="utf-8-sig"))
    pe = receipt.parent / "compact/preview.exe"
    tools = Path(__file__).resolve().parents[4] / "_local/SearchTool/tools/xz-5.8.4/payload/bin_x86-64"
    encoder, decoder = tools / "xz.exe", tools / "xzdec.exe"
    require(digest(encoder) == ENCODER and digest(decoder) == DECODER == source["decoderSha256"],
            "Unexpected XZ tool")
    size = pe.stat().st_size
    require(0 < size <= LIMIT and digest(pe) == source["previewSha256"], "Unexpected PE")
    out.mkdir()
    resource = out / "desktop.xz"
    with resource.open("xb") as target:
        length, sha = run(encoder, ["--format=xz", "--threads=1", "--check=crc64", "--no-adjust",
                                   "--x86", "--lzma2=preset=7,dict=32MiB", "--stdout", "--", pe],
                          LIMIT, target)
    inspect(resource, size)
    require(run(decoder, ["--", resource], size) == (size, source["previewSha256"]),
            "Decoded desktop differs")
    require(digest(resource) == sha, "Frozen XZ changed")
    record = dict(kind="DesktopXzV2", portableLayout=2, desktopXzSha256=sha,
                  desktopXzBytes=length, desktopPeBytes=size, previewSha256=source["previewSha256"],
                  decoderSha256=DECODER, encoderSha256=ENCODER, decodedVerified=True,
                  sourceReceiptSha256=trusted)
    result = out / "desktop-receipt.json"
    with result.open("x", encoding="utf-8") as dst:
        json.dump(record, dst, indent=2)
    print(json.dumps(record), digest(result))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("resource", type=Path, help="XZ file to check or fresh output directory")
    parser.add_argument("expected", help="PE length or trusted source receipt SHA256 for --freeze")
    parser.add_argument("--freeze", type=Path, metavar="SOURCE_RECEIPT")
    opts = parser.parse_args()
    if opts.freeze:
        freeze(opts.freeze.resolve(), opts.expected, opts.resource.resolve())
    else:
        inspect(opts.resource, int(opts.expected))
