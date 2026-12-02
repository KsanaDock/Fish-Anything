"""Fetch the pinned multilingual E5 model and assemble its x64 Windows runtime."""

import hashlib
from pathlib import Path
import subprocess
import sys
from urllib.request import Request, urlopen
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parent
MODEL_BASE = "https://huggingface.co/Xenova/multilingual-e5-small/resolve/761b726dd34fb83930e26aab4e9ac3899aa1fa78"
PYTHON_EMBED = "https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip"
MODEL_FILES = {
    "onnx/model_int8.onnx": "4d24e2bc01a447951524466ef533e52944bf48509e6552810bcee1a2711cb02c",
    "tokenizer.json": "0b44a9d7b51c3c62626640cda0e2c2f70fdacdc25bbbd68038369d14ebdf4c39",
}


def sha256(path):
    with path.open("rb") as data:
        return hashlib.file_digest(data, "sha256").hexdigest()


def fetch(url, target, expected=None):
    if target.is_file() and (expected is None or sha256(target) == expected):
        return
    target.parent.mkdir(parents=True, exist_ok=True)
    partial = target.with_suffix(target.suffix + ".part")
    try:
        request = Request(url, headers={"User-Agent": "GullSync-Semantic-Search/1"})
        with urlopen(request, timeout=120) as source, partial.open("wb") as dest:
            while chunk := source.read(1024 * 1024):
                dest.write(chunk)
        if expected and sha256(partial) != expected:
            raise ValueError(f"Downloaded file hash does not match the pinned release: {target.name}")
        partial.replace(target)
    finally:
        partial.unlink(missing_ok=True)


def prepare_model():
    from concurrent.futures import ThreadPoolExecutor

    with ThreadPoolExecutor(max_workers=2) as executor:
        futures = (
            executor.submit(fetch, MODEL_BASE + "/" + relative, ROOT / "model" / Path(relative).name, signature)
            for relative, signature in MODEL_FILES.items()
        )
        for future in list(futures):
            future.result()
    fetch("https://raw.githubusercontent.com/microsoft/unilm/master/LICENSE", ROOT / "model" / "E5-LICENSE.txt")


def prepare_runtime():
    runtime = ROOT / "runtime"
    runtime.mkdir(exist_ok=True)
    py_archive = ROOT / ".downloads" / "python-3.12.10-embed-amd64.zip"
    fetch(PYTHON_EMBED, py_archive)
    with ZipFile(py_archive) as archive:
        if archive.testzip() is not None:
            raise ValueError("The embedded Python archive is damaged.")
        archive.extractall(runtime)
    (runtime / "python312._pth").write_text("python312.zip\n.\nsite-packages\n", encoding="ascii")
    packages = runtime / "site-packages"
    subprocess.run([
        sys.executable, "-m", "pip", "install", "--disable-pip-version-check", "--only-binary=:all:",
        "--index-url", "https://pypi.org/simple",
        "--no-compile", "--target", str(packages), "-r", str(ROOT / "requirements-runtime.txt"),
    ], check=True)
    subprocess.run([str(runtime / "python.exe"), "-c", "import onnxruntime, numpy, pyarrow.parquet, tokenizers"], check=True)


if __name__ == "__main__":
    import argparse

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model-only", action="store_true")
    parser.add_argument("--runtime-only", action="store_true")
    options = parser.parse_args()
    if not options.runtime_only:
        prepare_model()
    if not options.model_only:
        prepare_runtime()
