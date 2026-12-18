"""Offline regression tests; fake masks are deliberately used ONLY in tests."""
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

from PIL import Image, ImageChops, ImageDraw, ImageFilter
from fastapi.testclient import TestClient

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "worker"))
import app as service
from render import (PHOTO_LIMIT, VIDEO_LIMIT, FFMPEG, StickerError, decode_video, encode_photo,
                    encode_video, probe, removal_alpha, render_frame, rgba_frame, shared_crop)


class FakeModel:
    is_cuda = False
    device = "cpu"

    def __init__(self):
        pass

    def photo_alpha(self, photo):
        img = Image.new("L", photo.size)
        ImageDraw.Draw(img).ellipse((photo.width // 4, photo.height // 4,
                                     3 * photo.width // 4, 3 * photo.height // 4), fill=255)
        return img

    def video_alphas(self, frames, variant=1):
        return [self.photo_alpha(frame) for frame in frames]

    def recover(self):
        pass


class PipelineTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.work = Path(self.temp.name)

    def tearDown(self):
        self.temp.cleanup()

    def test_static_sticker(self):
        src = Image.new("RGB", (700, 400), "red")
        alpha = FakeModel().photo_alpha(src)
        crop = shared_crop([alpha], src.size)
        canvas = render_frame(rgba_frame(src, alpha), crop, 3)
        data = encode_photo(canvas)
        self.assertLessEqual(len(data), PHOTO_LIMIT)
        with Image.open(io.BytesIO(data)) as sticker:
            self.assertEqual(sticker.format, "WEBP")
            self.assertEqual(sticker.size, (512, 512))
            self.assertEqual(sticker.getpixel((0, 0))[3], 0)
            self.assertEqual(sticker.getpixel((256, 256))[3], 255)

    def test_fixed_crop_and_motion(self):
        size = (200, 150)
        a, b = Image.new("L", size), Image.new("L", size)
        ImageDraw.Draw(a).rectangle((10, 40, 50, 80), fill=255)
        ImageDraw.Draw(b).rectangle((120, 40, 160, 80), fill=255)
        crop = shared_crop([a, b], size)
        rgb = Image.new("RGB", size, "blue")
        first = render_frame(rgba_frame(rgb, a), crop, 0)
        second = render_frame(rgba_frame(rgb, b), crop, 0)
        box1 = first.getchannel("A").getbbox()
        box2 = second.getchannel("A").getbbox()
        self.assertLess(box1[2], box2[0])
        self.assertAlmostEqual(box1[2] - box1[0], box2[2] - box2[0], delta=2)

    def test_empty_mask(self):
        with self.assertRaises(StickerError):
            shared_crop([Image.new("L", (200, 200))], (200, 200))

    def test_removal_aggressiveness(self):
        alpha = Image.new("L", (320, 240))
        ImageDraw.Draw(alpha).ellipse((40, 40, 280, 200), fill=255)
        alpha = alpha.filter(ImageFilter.GaussianBlur(8))
        masks = [removal_alpha(alpha, level) for level in range(1, 5)]
        for weaker, stronger in zip(masks, masks[1:]):
            self.assertIsNone(ImageChops.subtract(stronger, weaker).getbbox())
            self.assertIsNotNone(ImageChops.subtract(weaker, stronger).getbbox())

    def test_device_video_defaults(self):
        with patch.object(service, "FPS", None), patch.object(service, "VIDEO_SIDE", None):
            with patch.object(service, "models", FakeModel()):
                self.assertEqual(service.video_settings(), (10, 384))
            cuda_model = FakeModel()
            cuda_model.is_cuda = True
            with patch.object(service, "models", cuda_model):
                self.assertEqual(service.video_settings(), (20, 768))

    def test_video_alpha_and_limits(self):
        rendered = self.work / "rendered"
        rendered.mkdir()
        for i in range(12):
            canvas = Image.new("RGBA", (512, 512))
            ImageDraw.Draw(canvas).ellipse((120 + i * 5, 120, 310 + i * 5, 310), fill=(240, 40, 20, 255))
            canvas.save(rendered / f"{i:05d}.png")
        data = encode_video(rendered, 12, self.work)
        self.assertLessEqual(len(data), VIDEO_LIMIT)
        path = self.work / "sticker.webm"
        info = probe(path)
        v = info["streams"][0]
        self.assertEqual(v["codec_name"], "vp9")
        self.assertEqual(v["tags"]["alpha_mode"], "1")
        self.assertLessEqual(float(info["format"]["duration"]), 3)
        self.assertEqual(len(info["streams"]), 1)
        # Decode alpha using libvpx-vp9, not the native VP9 decoder.
        raw = subprocess.check_output([FFMPEG, "-v", "error", "-c:v", "libvpx-vp9",
            "-i", str(path), "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgba", "-"])
        pixels = Image.frombytes("RGBA", (512, 512), raw)
        self.assertLess(pixels.getpixel((0, 0))[3], 5)
        self.assertGreater(pixels.getpixel((220, 220))[3], 245)

    def test_video_trim_and_api(self):
        input_video = self.work / "input.mp4"
        subprocess.run([FFMPEG, "-y", "-v", "error", "-f", "lavfi", "-i",
                        "color=c=red:s=320x240:r=20:d=4", "-c:v", "libx264",
                        "-pix_fmt", "yuv420p", str(input_video)], check=True)
        frames = decode_video(input_video, self.work / "decoded", 20, 384)
        self.assertEqual(len(frames), 60)
        with patch.object(service, "StickerModels", FakeModel), patch.object(service, "FPS", 10), patch.object(service, "VIDEO_SIDE", 384):
            with TestClient(service.app) as client:
                health = client.get("/health").json()
                self.assertTrue(health["ready"])
                self.assertEqual(health["device"], "cpu")
                self.assertEqual(health["video_fps"], 10)
                self.assertEqual(health["video_side"], 384)
                preview = client.post("/v1/preview/video?fps=30", content=input_video.read_bytes())
                self.assertEqual(preview.status_code, 200)
                self.assertEqual(preview.headers["content-type"], "image/jpeg")
                response = client.post("/v1/sticker/video", content=input_video.read_bytes())
                self.assertEqual(response.status_code, 200, response.text[:100] if response.status_code != 200 else "")
                self.assertEqual(response.headers["content-type"], "video/webm")
                self.assertLessEqual(len(response.content), VIDEO_LIMIT)
                saved = self.work / "api.webm"
                saved.write_bytes(response.content)
                self.assertLessEqual(float(probe(saved)["format"]["duration"]), 3)
                self.assertEqual(probe(saved)["streams"][0]["avg_frame_rate"], "10/1")
                response = client.post("/v1/sticker/video?fps=30&variant=3", content=input_video.read_bytes())
                self.assertEqual(response.status_code, 200)
                saved.write_bytes(response.content)
                self.assertEqual(probe(saved)["streams"][0]["avg_frame_rate"], "30/1")
                self.assertEqual(client.get("/health").json()["video_fps"], 10)
                for invalid in (0, 31, "abc"):
                    self.assertEqual(client.post(f"/v1/sticker/video?fps={invalid}", content=b"").status_code, 422)

    def test_http_photo_and_errors(self):
        with patch.object(service, "StickerModels", FakeModel):
            with TestClient(service.app) as client:
                buffer = io.BytesIO()
                Image.new("RGB", (320, 240), "green").save(buffer, "JPEG")
                preview = client.post("/v1/preview/photo", content=buffer.getvalue())
                self.assertEqual(preview.status_code, 200)
                with Image.open(io.BytesIO(preview.content)) as grid:
                    self.assertEqual(grid.format, "JPEG")
                    self.assertEqual(grid.size, (640, 716))
                variants = [client.post(f"/v1/sticker/photo?variant={n}", content=buffer.getvalue()) for n in range(1, 5)]
                self.assertTrue(all(result.status_code == 200 for result in variants))
                self.assertGreater(len(set(result.content for result in variants)), 1)
                self.assertEqual(client.post("/v1/sticker/photo?variant=5", content=buffer.getvalue()).status_code, 422)
                r = client.post("/v1/sticker/photo", content=buffer.getvalue())
                self.assertEqual(r.status_code, 200)
                self.assertEqual(r.headers["content-type"], "image/webp")
                self.assertEqual(client.post("/v1/sticker/photo", content=b"").status_code, 422)
                self.assertEqual(client.post("/v1/sticker/photo", content=b"invalid").status_code, 422)
                with patch.object(service, "MAX_INPUT", 8):
                    self.assertEqual(client.post("/v1/sticker/photo", content=b"x" * 9).status_code, 413)


if __name__ == "__main__":
    unittest.main(verbosity=2)
