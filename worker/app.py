"""Single-process GPU service. Start it bound to 127.0.0.1 only."""
from contextlib import asynccontextmanager
import asyncio
import logging
import os
from pathlib import Path
import tempfile
import time
from typing import Literal

from fastapi import FastAPI, HTTPException, Request, Response
from PIL import Image
from starlette.concurrency import run_in_threadpool

from models import GpuModels
from render import (StickerError, decode_video, encode_photo, encode_video, load_photo,
                    render_frame, rgba_frame, shared_crop)

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
log = logging.getLogger("worker")
MAX_INPUT = 20_000_000
FPS = int(os.getenv("VIDEO_FPS", "20"))
VIDEO_SIDE = int(os.getenv("VIDEO_SIDE", "768"))
OUTLINE = int(os.getenv("STICKER_OUTLINE", "3"))
if not (10 <= FPS <= 30 and 384 <= VIDEO_SIDE <= 1024 and 0 <= OUTLINE <= 10):
    raise ValueError("VIDEO_FPS: 10–30, VIDEO_SIDE: 384–1024, STICKER_OUTLINE: 0–10")
models: GpuModels | None = None
gate = asyncio.Lock()


@asynccontextmanager
async def lifespan(app: FastAPI):
    global models
    models = await run_in_threadpool(GpuModels)
    yield
    models = None


app = FastAPI(title="Local Sticker GPU Worker", lifespan=lifespan, docs_url=None, redoc_url=None)


@app.get("/health")
async def health():
    return {"ready": models is not None, "busy": gate.locked(), "video_fps": FPS}


def generate(kind: str, source: Path, work: Path) -> bytes:
    assert models is not None
    if kind == "photo":
        src = load_photo(source)
        alpha = models.photo_alpha(src)
        crop = shared_crop([alpha], src.size)
        return encode_photo(render_frame(rgba_frame(src, alpha), crop, OUTLINE))
    paths = decode_video(source, work / "decoded", FPS, VIDEO_SIDE)
    frames = []
    for path in paths:
        with Image.open(path) as frame:
            frames.append(frame.convert("RGB"))
    alphas = models.video_alphas(frames)
    if len(alphas) != len(frames):
        raise RuntimeError("Model returned wrong number of masks")
    crop = shared_crop(alphas, frames[0].size)
    output = work / "rendered"
    output.mkdir()
    for i, (frame, alpha) in enumerate(zip(frames, alphas)):
        render_frame(rgba_frame(frame, alpha), crop, OUTLINE).save(output / f"{i:05d}.png")
    return encode_video(output, FPS, work)


@app.post("/v1/sticker/{kind}")
async def sticker(kind: Literal["photo", "video"], request: Request):
    if models is None:
        raise HTTPException(503, "Модели ещё загружаются.")
    if gate.locked():
        raise HTTPException(429, "GPU занят.")
    # Single request owns the GPU until it has fully finished, even if the
    # client times out. Temporary inputs are never retained.
    async with gate:
        start = time.perf_counter()
        try:
            with tempfile.TemporaryDirectory(prefix="sticker-") as directory:
                work = Path(directory)
                source = work / "input.bin"
                total = 0
                with source.open("wb") as file:
                    async for chunk in request.stream():
                        total += len(chunk)
                        if total > MAX_INPUT:
                            raise HTTPException(413, "Максимальный размер — 20 МБ.")
                        file.write(chunk)
                if total == 0:
                    raise HTTPException(422, "Файл пуст.")
                data = await run_in_threadpool(generate, kind, source, work)
            log.info("%s: %d bytes -> %d bytes, %.2fs", kind, total, len(data), time.perf_counter() - start)
            return Response(data, media_type="image/webp" if kind == "photo" else "video/webm",
                            headers={"Cache-Control": "no-store"})
        except HTTPException:
            raise
        except StickerError as ex:
            raise HTTPException(422, str(ex)) from ex
        except Exception as ex:
            log.exception("Processing failed")
            models.recover()
            if "out of memory" in str(ex).lower():
                raise HTTPException(422, "Недостаточно видеопамяти. Уменьшите VIDEO_SIDE или закройте другие GPU-программы.") from ex
            raise HTTPException(500, "Ошибка локальной обработки.") from ex
