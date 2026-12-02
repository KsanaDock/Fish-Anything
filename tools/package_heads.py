"""Package the Windows full and frog-only releases from a single Release build."""

import argparse
import hashlib
import json
import re
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


ROOT = Path(__file__).resolve().parents[1]
ASSETS = ROOT / "assets"
CATCH_LIBRARY = ASSETS / "catch-library"
WINDOWS = ROOT / "tools" / "windows"
VENDOR = WINDOWS / "vendor"
PLUGIN = "GullSync/BepInEx/plugins/GullSync/"
LOADER_ARCHIVE = VENDOR / "BepInEx_win_x64_5.4.23.5.zip"
LOADER_SHA256 = "82f9878551030f54657792c0740d9d51a09500eeae1fba21106b0c441e6732c4"
DIRECTOR_FILES = (
    "director_tools.mjs", "director_codex.mjs", "director_gemini.mjs", "director_account.mjs",
    "director_scene_program.mjs", "director_asset.mjs", "director_mesh.mjs", "prototype_hydrogen.mjs",
    "three_script_export.mjs", "three_script_runtime.mjs",
)
DIRECTOR_PREFIX = PLUGIN + "director/"
NPM_NAME = r"[a-z0-9][a-z0-9._-]*"
NPM_PACKAGE_PATH = rf"node_modules/(?:@{NPM_NAME}/)?{NPM_NAME}"
THREE_RUNTIME_FILES = (
    "package.json", "LICENSE", "build/three.cjs", "build/three.core.js", "build/three.module.js",
    "examples/jsm/exporters/GLTFExporter.js",
)


def launcher_files():
    if hashlib.sha256(LOADER_ARCHIVE.read_bytes()).hexdigest() != LOADER_SHA256:
        raise ValueError("Bundled loader differs from the BepInEx 5.4.23.5 Windows x64 release")
    batch = (WINDOWS / "install.cmd").read_text("ascii").replace("\n", "\r\n")
    # Windows PowerShell 5.1 requires a BOM for Chinese text in a script.
    entries = {
        "一键安装换头.cmd": batch.encode("ascii"),
    }
    name = "GullSyncLauncher.ps1"
    entries["GullSync/" + name] = (WINDOWS / name).read_text("utf-8-sig").encode("utf-8-sig")
    with ZipFile(LOADER_ARCHIVE) as loader:
        for name in loader.namelist():
            if name == "winhttp.dll" or (
                name.startswith("BepInEx/core/") and name.endswith(".dll")
            ):
                entries["GullSync/runtime/" + name] = loader.read(name)
    for notice in sorted(VENDOR.glob("*.txt")):
        entries["GullSync/licenses/" + notice.name] = notice.read_bytes()
    return entries


def read_catalog():
    heads = {}
    for number, line in enumerate((ASSETS / "heads.tsv").read_text("utf-8-sig").splitlines(), 1):
        if not line.strip():
            continue
        parts = line.split("\t")
        if len(parts) != 2:
            raise ValueError(f"heads.tsv:{number}: expected an ID, a tab and a name")
        slug, label = parts
        if (not re.fullmatch(r"[a-z0-9_-]{1,64}", slug) or slug == "original"
                or slug.startswith("peer-") or slug in heads):
            raise ValueError(f"heads.tsv:{number}: duplicate, reserved or invalid ID {slug!r}")
        if (not 1 <= len(label) <= 24 or label != label.strip()
                or any(not (ord(c) <= 0xFFFF and (c.isalpha() or c.isdecimal() or c in " -_()（）·")) for c in label)):
            raise ValueError(f"heads.tsv:{number}: display name cannot be shown intact by the picker: {label!r}")
        heads[slug] = label
    if "nai-wa" not in heads:
        raise ValueError("Missing nai-wa in heads.tsv")
    return heads


def write_package(destination, heads, common):
    entries = dict(common)
    entries[PLUGIN + "heads.tsv"] = "".join(f"{slug}\t{label}\n" for slug, label in heads.items()).encode("utf-8")
    for slug in heads:
        mesh = ASSETS / (slug + ".gull")
        data = mesh.read_bytes()
        if not data.startswith(b"GUL1") or not 12 <= len(data) <= 2 * 1024 * 1024 - 4:
            raise ValueError(f"{mesh.name}: expected a GUL1 mesh within the head transfer size limit")
        entries[PLUGIN + mesh.name] = data
        source = ASSETS / (slug + ".SOURCE.md")
        if source.is_file():
            entries[PLUGIN + source.name] = source.read_bytes()
        credit = ASSETS / (slug + ".CREDIT.txt")
        if credit.is_file():
            entries[PLUGIN + credit.name] = credit.read_bytes()
    prefix = "GullSync/"
    checksums = "".join(
        f"{hashlib.sha256(data).hexdigest()}\t{name[len(prefix):]}\n"
        for name, data in sorted(entries.items()) if name.startswith(prefix)
    )
    entries[prefix + "payload-sha256.tsv"] = checksums.encode("utf-8")
    with ZipFile(destination, "w") as archive:
        for name, data in sorted(entries.items()):
            # ZipInfo gives every entry the same date, independent of checkout timestamps.
            entry = ZipInfo(name)
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            archive.writestr(entry, data, compress_type=ZIP_DEFLATED, compresslevel=9)


def catch_library_files():
    manifest = CATCH_LIBRARY / "catalog.tsv"
    entries = {}
    ids = set()
    for number, line in enumerate(manifest.read_text("utf-8-sig").splitlines(), 1):
        if not line.strip() or line.startswith("#"):
            continue
        fields = line.split("\t")
        if len(fields) != 3 or not re.fullmatch(r"[a-z0-9_-]{1,64}", fields[0]) or fields[0] in ids:
            raise ValueError(f"catch-library/catalog.tsv:{number}: invalid or repeated model ID")
        slug = fields[0]
        ids.add(slug)
        model = (CATCH_LIBRARY / (slug + ".gull")).read_bytes()
        if not model.startswith(b"GUL1") or not 12 <= len(model) <= 2 * 1024 * 1024:
            raise ValueError(f"{slug}.gull: invalid catch model")
        entries[PLUGIN + f"catch-library/{slug}.gull"] = model
        preview = CATCH_LIBRARY / (slug + ".jpg")
        if preview.is_file():
            entries[PLUGIN + f"catch-library/{slug}.jpg"] = preview.read_bytes()
    if not ids:
        raise ValueError("Missing catch library models.")
    size_table = CATCH_LIBRARY / "semantic-sizes.tsv"
    entries[PLUGIN + "catch-library/" + size_table.name] = size_table.read_bytes()
    for file in sorted(CATCH_LIBRARY.iterdir()):
        if file.is_file() and (file.name in ("catalog.tsv", "semantic-catalog.json") or file.suffix.lower() in (".md", ".txt")):
            entries[PLUGIN + "catch-library/" + file.name] = file.read_bytes()
    return entries


def director_files():
    tools = ROOT / "tools"
    manifest = tools / "director-runtime.package.json"
    lockfile = tools / "director-runtime.lock.json"
    compiler = ROOT / "semantic-search" / "Build-AssetConverter.ps1"
    converter = compiler.parent / "converter" / "GullAssetConvert.exe"
    if not converter.is_file() or any(path.stat().st_mtime > converter.stat().st_mtime for path in (
        compiler, compiler.parent / "AssetConverter.cs", ROOT / "local-service" / "GlbModel.cs",
    )):
        subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                        "-File", str(compiler)], check=True)
    npm = shutil.which("npm.cmd") or shutil.which("npm")
    if not npm:
        raise RuntimeError("The release builder needs Node.js and npm to stage Director dependencies.")
    entries = {DIRECTOR_PREFIX + name: (tools / name).read_bytes() for name in DIRECTOR_FILES}
    entries[DIRECTOR_PREFIX + "AssetConverter.exe"] = converter.read_bytes()
    entries[DIRECTOR_PREFIX + "package.json"] = manifest.read_bytes()
    entries[DIRECTOR_PREFIX + "package-lock.json"] = lockfile.read_bytes()
    package_dirs = json.loads(lockfile.read_bytes())["packages"]
    with tempfile.TemporaryDirectory(prefix="gullsync-director-runtime-") as temporary:
        stage = Path(temporary)
        shutil.copyfile(manifest, stage / "package.json")
        shutil.copyfile(lockfile, stage / "package-lock.json")
        subprocess.run([npm, "ci", "--omit=dev", "--ignore-scripts", "--no-audit", "--no-fund", "--prefer-offline"],
                       cwd=stage, check=True)
        for name in sorted(package_dirs):
            if not name:
                continue
            if not re.fullmatch(rf"{NPM_PACKAGE_PATH}(?:/{NPM_PACKAGE_PATH})*", name):
                raise ValueError(f"Unexpected Director dependency path: {name}")
            directory = stage / name
            files = [directory / file for file in THREE_RUNTIME_FILES] if name == "node_modules/three" else sorted(directory.rglob("*"))
            for file in files:
                if file.is_symlink():
                    raise ValueError(f"Unexpected Director dependency link: {file.name}")
                relative = file.relative_to(directory)
                if file.is_file() and "node_modules" not in relative.parts and not any(part.startswith(".") for part in relative.parts):
                    entries[DIRECTOR_PREFIX + file.relative_to(stage).as_posix()] = file.read_bytes()
    return entries


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output-dir", type=Path, default=ROOT)
    args = parser.parse_args()
    build = ROOT / "bin" / "Release" / "netstandard2.1"
    version = ET.parse(ROOT / "GullSync.csproj").findtext(".//Version")
    metadata = json.loads((build / "GullSync.deps.json").read_text("utf-8-sig"))
    if f"GullSync/{version}" not in metadata["libraries"]:
        raise ValueError(f"Expected a Release build of GullSync {version}. Run dotnet build first.")
    heads = read_catalog()
    common = {
        **launcher_files(),
        **catch_library_files(),
        **director_files(),
        PLUGIN + "GullSync.dll": (build / "GullSync.dll").read_bytes(),
        PLUGIN + "examples/bomb-fish.glb": (ROOT / "examples" / "bomb-fish.glb").read_bytes(),
        "README.md": (ROOT / "README.md").read_bytes(),
        "README-zh.md": (ROOT / "README.zh-CN.md").read_bytes(),
    }
    for name in ("Start-FishDesk.cmd", "Start-FishDesk.ps1", "FishDeskServer.cs", "GlbModel.cs", "index.html"):
        common[PLUGIN + "local-service/" + name] = (ROOT / "local-service" / name).read_bytes()
    variants = {"Full": heads, "FrogOnly": {"nai-wa": heads["nai-wa"]}}
    args.output_dir.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.output_dir) as temp:
        for variant, selection in variants.items():
            filename = f"FishAnything-{variant}-Windows.zip"
            write_package(Path(temp) / filename, selection, common)
        for package in sorted(Path(temp).glob("*.zip")):
            path = package.replace(args.output_dir / package.name)
            print(f"{path} ({path.stat().st_size:,} bytes)")


if __name__ == "__main__":
    main()
