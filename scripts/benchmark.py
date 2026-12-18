"""Measure full local processing (upload, model, rendering, encoding), no Telegram."""
import argparse
from pathlib import Path
import time
from urllib.request import Request, urlopen

parser = argparse.ArgumentParser()
parser.add_argument("kind", choices=["photo", "video"])
parser.add_argument("source", type=Path)
parser.add_argument("--repeat", type=int, default=3)
parser.add_argument("--output", type=Path)
args = parser.parse_args()
data = args.source.read_bytes()
output = args.output or Path("benchmark.webp" if args.kind == "photo" else "benchmark.webm")
if not 1 <= args.repeat <= 20:
    parser.error("--repeat must be 1..20")
for i in range(args.repeat):
    start = time.perf_counter()
    request = Request(f"http://127.0.0.1:8765/v1/sticker/{args.kind}", data=data,
                      headers={"Content-Type": "application/octet-stream"}, method="POST")
    with urlopen(request, timeout=480) as result:
        sticker = result.read()
    output.write_bytes(sticker)
    print(f"{i + 1}: {time.perf_counter() - start:.3f}s | {len(sticker)} bytes | {output}")
