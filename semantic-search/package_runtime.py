"""Bundle the local semantic-search worker and prebuilt catalog for Windows."""

from pathlib import Path
from zipfile import ZIP_DEFLATED, ZIP_STORED, ZipFile
import argparse
import hashlib


ROOT = Path(__file__).resolve().parent
PACKAGE = "HowToFish-GullSync-SemanticSearch-Windows.zip"
FULL_INDEX = ROOT.parent / "bin" / "full-semantic-index" / "index.npz"


def bundle(destination, full_index):
    if not destination.is_dir():
        destination.mkdir(parents=True)
    package_path = destination / PACKAGE
    temporary = package_path.with_suffix(".zip.part")
    staged_names = {
        "search_service.py", "index.npz", "Start-SemanticSearch.cmd", "README-zh.md",
        "model/model_int8.onnx", "model/tokenizer.json", "model/E5-LICENSE.txt",
        "asset_store.py", "asset-map.json", "converter/GullAssetConvert.exe",
    }
    runtime_files = {
        path.relative_to(ROOT).as_posix() for path in (ROOT / "runtime").rglob("*")
        if path.is_file() and path.suffix != ".pyc" and "__pycache__" not in path.parts
    }
    if not {"runtime/python.exe", "runtime/pythonw.exe", "runtime/python312._pth"} <= runtime_files:
        raise ValueError("Prepare the embedded Python runtime first.")
    files = {name: ROOT / name for name in staged_names | runtime_files}
    files["full-index.npz"] = full_index
    with ZipFile(temporary, "w", compression=ZIP_DEFLATED, compresslevel=3) as archive:
        checksums = []
        for name, file in sorted(files.items()):
            with file.open("rb") as payload:
                checksums.append(hashlib.file_digest(payload, "sha256").hexdigest() + "\t" + name + "\n")
            archive.write(file, name, compress_type=ZIP_STORED if name.endswith(".onnx") else ZIP_DEFLATED)
        archive.writestr("payload-sha256.tsv", "".join(checksums))
        for name in ("Install-SemanticSearch.ps1", "启用语义搜索.cmd"):
            archive.write(ROOT / name, name)
    with ZipFile(temporary) as archive:
        if archive.testzip() is not None:
            raise ValueError("Could not validate the newly built archive.")
    temporary.replace(package_path)
    print(f"{package_path} ({package_path.stat().st_size:,} bytes)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output-dir", type=Path, default=ROOT.parent)
    parser.add_argument("--full-index", type=Path, default=FULL_INDEX)
    args = parser.parse_args()
    bundle(args.output_dir, args.full_index)
