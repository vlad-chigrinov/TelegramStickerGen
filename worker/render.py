"""Rendering and Telegram format constraints; independent of the ML framework."""
from __future__ import annotations

import io
import json
import os
from pathlib import Path
import subprocess

from PIL import Image, ImageChops, ImageDraw, ImageFilter, ImageFont, ImageOps, UnidentifiedImageError

CANVAS = 512
PHOTO_LIMIT = 512_000
VIDEO_LIMIT = 256_000
FFMPEG = os.getenv("FFMPEG", "ffmpeg")
FFPROBE = os.getenv("FFPROBE", "ffprobe")
RESAMPLE = Image.Resampling.LANCZOS
Image.MAX_IMAGE_PIXELS = 32_000_000


class StickerError(Exception):
    """An error that can safely be displayed to the user."""


def command(args: list[str], timeout: int = 50) -> bytes:
    try:
        result = subprocess.run(args, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                stderr=subprocess.PIPE, timeout=timeout, check=False)
    except FileNotFoundError as e:
        raise RuntimeError("FFmpeg/ffprobe missing from PATH") from e
    except subprocess.TimeoutExpired as e:
        raise StickerError("Не удалось обработать файл за отведённое время.") from e
    if result.returncode:
        # Keep technical diagnostics out of chat and avoid logging input contents.
        raise StickerError("Не удалось прочитать или закодировать медиафайл.")
    return result.stdout


def probe(path: Path, input_file: bool = False) -> dict:
    options = ["-protocol_whitelist", "file,pipe"]
    if input_file:
        # Disallow playlists/network protocols and unrelated demuxers.
        options += ["-format_whitelist", "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,gif,avi"]
    data = command([FFPROBE, "-v", "error", *options, "-show_streams", "-show_format",
                    "-of", "json", str(path)], timeout=15)
    return json.loads(data)


def decode_video(source: Path, frame_dir: Path, fps: int, max_side: int, first_only: bool = False) -> list[Path]:
    info = probe(source, input_file=True)
    stream = next((s for s in info.get("streams", []) if s.get("codec_type") == "video"), None)
    if not stream:
        raise StickerError("В файле нет видеодорожки.")
    if not 1 <= int(stream.get("width", 0)) <= 4096 or not 1 <= int(stream.get("height", 0)) <= 4096:
        raise StickerError("Слишком большое разрешение видео (максимум 4096 пикселей по стороне).")
    frame_dir.mkdir(parents=True, exist_ok=True)
    command([FFMPEG, "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
             "-protocol_whitelist", "file,pipe",
             "-format_whitelist", "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,gif,avi",
             "-threads", "2", "-i", str(source), "-map", "0:v:0", "-an", "-sn", "-dn",
             "-t", "3", "-vf",
             f"fps={fps}:start_time=0,scale={max_side}:{max_side}:force_original_aspect_ratio=decrease:force_divisible_by=2,setsar=1",
             "-frames:v", str(1 if first_only else 3 * fps), "-threads", "2", "-start_number", "0",
             str(frame_dir / "%05d.png")], timeout=45)
    frames = sorted(frame_dir.glob("*.png"))
    if not frames:
        raise StickerError("В видео нет кадров для стикера.")
    return frames


def load_photo(path: Path) -> Image.Image:
    try:
        with Image.open(path) as original:
            if original.format not in {"JPEG", "PNG", "WEBP", "BMP"}:
                raise StickerError("Поддерживаются фотографии JPG, PNG, WEBP и BMP.")
            if getattr(original, "is_animated", False):
                raise StickerError("Для анимаций используйте GIF или MP4.")
            if original.width * original.height > Image.MAX_IMAGE_PIXELS:
                raise StickerError("Слишком большое фото (максимум 32 мегапикселя).")
            photo = ImageOps.exif_transpose(original).convert("RGBA")
            photo.thumbnail((2048, 2048), RESAMPLE)
            return photo
    except (UnidentifiedImageError, OSError, Image.DecompressionBombError) as e:
        raise StickerError("Не удалось открыть изображение.") from e


def clean_alpha(alpha: Image.Image) -> Image.Image:
    # Remove tiny numerical residuals without making semi-transparent edges binary.
    return alpha.convert("L").point(lambda x: 0 if x < 8 else 255 if x > 247 else x)


def removal_alpha(alpha: Image.Image, variant: int, original: Image.Image | None = None) -> Image.Image:
    """Increasing levels remove progressively less confident foreground pixels."""
    radius = max(1, round(max(alpha.size) / 256))
    cutoff, erosion = [(0, 0), (40, 0), (85, radius), (140, 2 * radius)][variant - 1]
    if erosion:
        alpha = alpha.filter(ImageFilter.MinFilter(2 * erosion + 1))
    if cutoff:
        alpha = alpha.point(lambda x: max(0, round((x - cutoff) * 255 / (255 - cutoff))))
    if original is not None and original.mode == "RGBA":
        alpha = ImageChops.darker(alpha, original.getchannel("A"))
    return clean_alpha(alpha)


def preview_grid(src: Image.Image, alpha: Image.Image, outline: int) -> bytes:
    size = 320
    header = 38
    grid = Image.new("RGB", (size * 2, (size + header) * 2), "#252c35")
    checker = Image.new("RGBA", (size, size), "#d8dce2")
    draw = ImageDraw.Draw(checker)
    for y in range(0, size, 20):
        for x in range(0, size, 20):
            if (x // 20 + y // 20) % 2:
                draw.rectangle((x, y, x + 19, y + 19), fill="#aeb6c1")
    labels = ImageDraw.Draw(grid)
    font = ImageFont.load_default(size=25)
    masks = [removal_alpha(alpha, variant, src) for variant in range(1, 5)]
    # Keep the object at the same scale in all tiles to make edge differences visible.
    crop = shared_crop([masks[0]], src.size)
    for variant in range(1, 5):
        x = ((variant - 1) % 2) * size
        y = ((variant - 1) // 2) * (size + header)
        mask = masks[variant - 1]
        try:
            shared_crop([mask], src.size)
            tile = render_frame(rgba_frame(src, mask), crop, outline)
            tile = tile.resize((size, size), RESAMPLE)
            panel = Image.alpha_composite(checker, tile)
        except StickerError:
            panel = checker
        grid.paste(panel.convert("RGB"), (x, y + header))
        label = f"{variant}" if panel is not checker else f"{variant} (X)"
        labels.text((x + size // 2, y + header // 2), label, font=font, anchor="mm", fill="white")
    buffer = io.BytesIO()
    grid.save(buffer, "JPEG", quality=92)
    return buffer.getvalue()


def rgba_frame(rgb: Image.Image, alpha: Image.Image) -> Image.Image:
    result = rgb.convert("RGB").convert("RGBA")
    if alpha.size != result.size:
        alpha = alpha.resize(result.size, RESAMPLE)
    result.putalpha(clean_alpha(alpha))
    return result


def shared_crop(mattes: list[Image.Image], size: tuple[int, int]) -> tuple[int, int, int, int]:
    if not mattes:
        raise StickerError("Не удалось найти объект.")
    width, height = size
    bounds = []
    for alpha in mattes:
        if alpha.size != size:
            raise RuntimeError("Mismatched frame/matte dimensions")
        box = alpha.point(lambda value: 255 if value >= 24 else 0).getbbox()
        if box:
            bounds.append(box)
    if not bounds:
        raise StickerError("Не удалось найти объект. Попробуйте фото или видео с заметным главным объектом.")
    box = (min(b[0] for b in bounds), min(b[1] for b in bounds),
           max(b[2] for b in bounds), max(b[3] for b in bounds))
    if (box[2] - box[0]) * (box[3] - box[1]) < 16:
        raise StickerError("Выделенный объект слишком мал.")
    pad = max(2, round(max(box[2] - box[0], box[3] - box[1]) * 0.02))
    return (max(0, box[0] - pad), max(0, box[1] - pad),
            min(width, box[2] + pad), min(height, box[3] + pad))


def render_frame(rgba: Image.Image, crop: tuple[int, int, int, int], outline: int) -> Image.Image:
    patch = rgba.crop(crop)
    # Same crop, scale and position for ALL video frames prevents auto-crop jitter.
    available = CANVAS - 2 * (8 + outline)
    factor = min(available / patch.width, available / patch.height)
    target = (max(1, round(patch.width * factor)), max(1, round(patch.height * factor)))
    patch = patch.resize(target, RESAMPLE)
    canvas = Image.new("RGBA", (CANVAS, CANVAS))
    xy = ((CANVAS - patch.width) // 2, (CANVAS - patch.height) // 2)
    canvas.paste(patch, xy)
    if outline:
        alpha = canvas.getchannel("A")
        # A soft white outline behind the foreground, including transparent edges.
        dilated = alpha.filter(ImageFilter.MaxFilter(2 * outline + 1))
        white = Image.new("RGBA", canvas.size, "white")
        white.putalpha(dilated)
        canvas = Image.alpha_composite(white, canvas)
    return canvas


def encode_photo(canvas: Image.Image) -> bytes:
    for lossless, quality in [(True, 100), (False, 95), (False, 85), (False, 70), (False, 50)]:
        buffer = io.BytesIO()
        canvas.save(buffer, format="WEBP", lossless=lossless, quality=quality, method=4)
        data = buffer.getvalue()
        if len(data) <= PHOTO_LIMIT:
            return data
    raise StickerError("Не удалось сжать стикер до 512 КБ.")


def encode_video(rendered_dir: Path, fps: int, work: Path, preserve_fps: bool = False) -> bytes:
    output = work / "sticker.webm"
    # Start with quality-focused constant-quality encoding; lower quality and FPS
    # only if needed. All attempts preserve dimensions and alpha.
    # A final conservative bitrate attempt targets the limit with a safety margin.
    rates = [fps] if preserve_fps else list(dict.fromkeys([fps, min(fps, 15), min(fps, 12)]))
    source = str(rendered_dir / "%05d.png")
    def base(rate: int) -> list[str]:
        return [FFMPEG, "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                "-framerate", str(fps), "-start_number", "0", "-i", source,
                "-vf", f"fps={rate}", "-an", "-t", "3", "-c:v", "libvpx-vp9",
                "-pix_fmt", "yuva420p", "-auto-alt-ref", "0", "-row-mt", "1",
                "-threads", "4", "-deadline", "good", "-cpu-used", "4"]
    for rate in rates:
        for crf in ((29, 40, 50, 60) if rate == fps else (42, 52, 60)):
            command(base(rate) + ["-b:v", "0", "-crf", str(crf), str(output)], timeout=35)
            if output.stat().st_size <= VIDEO_LIMIT:
                return validate_video(output)
    # VP9 alpha consumes bandwidth too, so be deliberately conservative.
    rate = rates[-1]
    command(base(rate) + ["-b:v", "250k", "-crf", "63", str(output)], timeout=35)
    if output.stat().st_size <= VIDEO_LIMIT:
        return validate_video(output)
    if preserve_fps:
        raise StickerError(f"Не удалось сжать видео при {fps} FPS до 256 КБ. Укажите меньше FPS или пришлите более короткий фрагмент.")
    raise StickerError("Видео слишком сложное для лимита 256 КБ. Попробуйте более короткий фрагмент.")


def validate_video(path: Path) -> bytes:
    info = probe(path)
    streams = info.get("streams", [])
    if len(streams) != 1:
        raise RuntimeError("Unexpected streams in final sticker")
    video = streams[0]
    duration = float(info["format"]["duration"])
    if (video.get("codec_name") != "vp9" or video.get("codec_type") != "video"
            or (video.get("width"), video.get("height")) != (512, 512)
            or video.get("tags", {}).get("alpha_mode") != "1" or not 0 < duration <= 3.001):
        raise RuntimeError("Unexpected VP9 sticker format")
    data = path.read_bytes()
    if not 0 < len(data) <= VIDEO_LIMIT:
        raise RuntimeError("Invalid video sticker size")
    return data
