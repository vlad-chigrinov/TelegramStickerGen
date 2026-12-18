"""Install the official MatAnyone inference package without GUI/training dependencies."""
import json
from pathlib import Path
import re
import subprocess
import sys

REPOSITORY = "https://github.com/pq-yang/MatAnyone.git"
REVISION = "e5ddc534c1fff9bb9e54cf476095d29071b7cb4f"
DEPENDENCIES = [
    "torch", "torchvision", "numpy>=1.21", "Pillow>=9.5", "opencv-python>=4.8",
    "tqdm>=4.66.1", "einops>=0.6", "omegaconf>=2.3,<3", "imageio==2.25.0",
    "huggingface_hub", "safetensors",
]


def run(*args, cwd=None):
    subprocess.run(args, cwd=cwd, check=True)


def main():
    source = Path(sys.prefix) / "matanyone-source"
    source.mkdir(exist_ok=True)
    if not (source / ".git").exists():
        run("git", "init", cwd=source)
    head = subprocess.run(["git", "rev-parse", "--verify", "HEAD"], cwd=source,
                          capture_output=True, text=True)
    if head.returncode != 0:
        run("git", "fetch", "--depth", "1", REPOSITORY, REVISION, cwd=source)
        run("git", "checkout", "--detach", "FETCH_HEAD", cwd=source)
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=source, text=True).strip()
    if revision != REVISION:
        raise RuntimeError(f"Unexpected MatAnyone revision: {revision}")

    # The upstream package includes unrelated desktop, visualization and training tools.
    # Keep its source intact and replace only packaging metadata for this inference worker.
    manifest = source / "pyproject.toml"
    contents = manifest.read_text(encoding="utf-8")
    dependencies = "dependencies = " + json.dumps(DEPENDENCIES)
    if dependencies not in contents:
        contents, count = re.subn(r"(?ms)^dependencies = \[.*?^\]", dependencies, contents, count=1)
        if count != 1:
            raise RuntimeError("Unexpected MatAnyone dependency metadata")
        manifest.write_text(contents, encoding="utf-8")

    run(sys.executable, "-m", "pip", "install", "--prefer-binary", str(source))


if __name__ == "__main__":
    main()
