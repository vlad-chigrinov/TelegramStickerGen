"""Local CPU/CUDA model adapters. Model weights stay resident; temporal state never does."""
from contextlib import nullcontext
import os
import numpy as np
from PIL import Image, ImageChops

from render import RESAMPLE, StickerError, clean_alpha, removal_alpha

MAT_MODEL = os.getenv("MATANYONE_MODEL", "PeiqingYang/MatAnyone")


class StickerModels:
    def __init__(self):
        # Defer imports so renderer tests can run without CUDA/PyTorch.
        import torch
        from torchvision import transforms
        from transformers import AutoModelForImageSegmentation
        from matanyone import InferenceCore

        requested = os.getenv("WORKER_DEVICE", "auto").lower()
        if requested not in {"auto", "cpu", "cuda"}:
            raise ValueError("WORKER_DEVICE must be auto, cpu or cuda")
        cuda_available = torch.cuda.is_available()
        if requested == "cuda" and not cuda_available:
            raise RuntimeError("CUDA unavailable. Install CUDA-enabled PyTorch or set WORKER_DEVICE=cpu.")
        self.is_cuda = requested != "cpu" and cuda_available
        self.torch = torch
        self.device = torch.device("cuda:0" if self.is_cuda else "cpu")
        self.photo_dtype = torch.float16 if self.is_cuda else torch.float32
        self.core_class = InferenceCore
        self.warmup = int(os.getenv("MAT_WARMUP", "5" if self.is_cuda else "3"))
        if not 1 <= self.warmup <= 15:
            raise ValueError("MAT_WARMUP must be between 1 and 15")
        self.use_amp = self.is_cuda and os.getenv("MAT_FP16", "1") != "0"
        if self.is_cuda:
            torch.set_float32_matmul_precision("high")
            torch.backends.cudnn.allow_tf32 = True
            torch.backends.cudnn.benchmark = False
        else:
            threads = int(os.getenv("CPU_THREADS", str(min(os.cpu_count() or 1, 8))))
            if threads < 1:
                raise ValueError("CPU_THREADS must be a positive integer")
            torch.set_num_threads(threads)
        default_model = "ZhengPeng7/BiRefNet" if self.is_cuda else "ZhengPeng7/BiRefNet_lite"
        photo_model = os.getenv("BIREFNET_MODEL", default_model)
        photo_side = int(os.getenv("BIREFNET_SIDE", "1024" if self.is_cuda else "512"))
        if photo_side < 256 or photo_side > 1024 or photo_side % 32:
            raise ValueError("BIREFNET_SIDE must be a multiple of 32 between 256 and 1024")
        self.preprocess = transforms.Compose([
            transforms.Resize((photo_side, photo_side)),
            transforms.ToTensor(),
            transforms.Normalize((0.485, 0.456, 0.406), (0.229, 0.224, 0.225)),
        ])
        # HF implementation contains its own model class (trust_remote_code).
        options = {"trust_remote_code": True}
        revision = os.getenv("BIREFNET_REVISION")
        if revision:
            options["revision"] = revision
        print(f"Loading {photo_model} on {self.device} ({photo_side}px)", flush=True)
        self.photo_model = AutoModelForImageSegmentation.from_pretrained(photo_model, **options)
        self.photo_model.eval().to(device=self.device, dtype=self.photo_dtype)
        prototype = InferenceCore(MAT_MODEL, device=self.device)
        self.video_model = prototype.network
        del prototype
        # Run one real inference so the first photo has no model-loading penalty.
        self.photo_alpha(Image.new("RGB", (512, 512), (128, 128, 128)))
        name = torch.cuda.get_device_name(0) if self.is_cuda else "CPU"
        print(f"Worker ready: {name}", flush=True)

    def photo_alpha(self, photo: Image.Image) -> Image.Image:
        torch = self.torch
        with torch.inference_mode():
            inp = self.preprocess(photo.convert("RGB")).unsqueeze(0).to(self.device, dtype=self.photo_dtype)
            logits = self.photo_model(inp)[-1]
            alpha = logits.sigmoid()[0, 0].float().cpu().numpy()
        alpha = np.nan_to_num(alpha, nan=0.0, posinf=1.0, neginf=0.0)
        mask = Image.fromarray(np.uint8(np.clip(alpha * 255, 0, 255))).resize(photo.size, RESAMPLE)
        if photo.mode == "RGBA":
            mask = ImageChops.multiply(mask, photo.getchannel("A"))
        return clean_alpha(mask)

    def video_alphas(self, frames: list[Image.Image], variant: int = 1) -> list[Image.Image]:
        torch = self.torch
        first = removal_alpha(self.photo_alpha(frames[0]), variant)
        seed = np.asarray(first)
        binary = (seed >= 128).astype(np.uint8) * 255
        if np.count_nonzero(binary) < 16:
            raise StickerError("Не удалось выделить объект на первом кадре видео.")
        # New inference state per clip, reused weights. No frame-by-frame BiRefNet.
        core = self.core_class(self.video_model, device=self.device)
        def tensor(frame):
            rgb = np.array(frame.convert("RGB"), copy=True)
            return torch.from_numpy(rgb).permute(2, 0, 1).to(self.device, dtype=torch.float32) / 255.0
        def matte(prob, size):
            mask = core.output_prob_to_mask(prob).float().cpu().numpy()
            mask = np.nan_to_num(mask, nan=0.0, posinf=1.0, neginf=0.0)
            img = Image.fromarray(np.uint8(np.clip(mask * 255, 0, 255)))
            return clean_alpha(img.resize(size, RESAMPLE))
        result = []
        autocast = torch.autocast("cuda", dtype=torch.float16) if self.use_amp else nullcontext()
        with torch.inference_mode(), autocast:
            initial = tensor(frames[0])
            mask = torch.from_numpy(binary).float().to(self.device)
            # MatAnyone API expects the initial mask in the 0–255 range.
            core.step(initial, mask, objects=[1])
            for _ in range(self.warmup):
                prediction = core.step(initial, first_frame_pred=True)
            result.append(matte(prediction, frames[0].size))
            for frame in frames[1:]:
                prediction = core.step(tensor(frame))
                result.append(matte(prediction, frame.size))
        return result

    def recover(self):
        # On OOM or unexpected inference errors, release unused cached allocations.
        if self.is_cuda:
            self.torch.cuda.empty_cache()
