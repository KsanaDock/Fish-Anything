"""Read CCORE meshes and thumbnails from a pinned local dataset, with an on-demand cache."""

import hashlib
import json
import logging
import os
from pathlib import Path
import re
import struct
import subprocess
import tempfile
import time


ROOT = Path(__file__).resolve().parent
CONVERTER = ROOT / "converter" / "GullAssetConvert.exe"
ASSET_ID = re.compile(r"ccore-[0-9]{6}")
SHARD_NAME = re.compile(r"(?:train|validation)-[0-9]{5}\.parquet")
MAX_SOURCE_BYTES = 64 * 1024 * 1024
MAX_PREVIEW_BYTES = 192 * 1024
MAX_MODEL_BYTES = 2 * 1024 * 1024
PACKING_FORMAT = {"model": ("meshes", "mesh", ".gull"), "preview": ("previews", "image", ".jpg")}
LOG = logging.getLogger(__name__)


def prepare_glb(data):
    """Strip lines and points that the static game importer cannot represent."""
    if len(data) < 28 or not data.startswith(b"glTF"):
        raise ValueError("源文件缺少 GLB 几何。")
    size, chunk = struct.unpack_from("<I4s", data, 12)
    if chunk != b"JSON" or size > len(data) - 28:
        raise ValueError("模型缺少 GLB 场景。")
    parsed = json.loads(data[20 : 20 + size])
    if any("uri" in part for part in (*parsed.get("buffers", []), *parsed.get("images", []))):
        raise ValueError("模型引用了外部文件。")
    skipped = 0
    for mesh in parsed.get("meshes", []):
        original = mesh["primitives"]
        mesh["primitives"] = [primitive for primitive in original if primitive.get("mode", 4) == 4]
        skipped += len(original) - len(mesh["primitives"])
    if not skipped:
        return data, 0
    if not any(mesh["primitives"] for mesh in parsed["meshes"]):
        raise ValueError("模型只有线条或点，缺少可召唤的三角形网格。")
    content = json.dumps(parsed, separators=(",", ":")).encode("utf-8")
    content += b" " * (-len(content) % 4)
    tail = data[20 + size :]
    glb_header = struct.pack("<4sIII4s", b"glTF", 2, 20 + len(content) + len(tail), len(content), b"JSON")
    return glb_header + content + tail, skipped


def valid_model(data):
    if not 12 <= len(data) <= MAX_MODEL_BYTES:
        return False
    magic, vertices, indices = struct.unpack_from("<4sii", data)
    return (
        magic == b"GUL1"
        and 3 <= vertices <= 65_000
        and 3 <= indices <= 300_000
        and indices % 3 == 0
        and len(data) == 12 + vertices * 16 + indices * 4
    )


def valid_preview(data):
    return 4 <= len(data) <= MAX_PREVIEW_BYTES and data.startswith(b"\xff\xd8\xff") and data.endswith(b"\xff\xd9")


class AssetStore:
    def __init__(self, dataset_path, cache_path, mapping_path, converter_path=CONVERTER):
        self.dataset = Path(dataset_path).resolve()
        self.converter = Path(converter_path).resolve()
        manifest_bytes = Path(mapping_path).read_bytes()
        document = json.loads(manifest_bytes)
        self.entries = document["entries"]
        if document["dataset"] != "ccore/ThreeJS-3D-GLB-Assets" or not 1 <= len(self.entries) <= 50_000:
            raise ValueError("CCORE 资产索引无效。")
        if not self.converter.is_file():
            raise FileNotFoundError("缺少本机 CCORE 模型转换器。")
        digest = hashlib.sha256(manifest_bytes + self.converter.read_bytes()).hexdigest()[:16]
        self.cache = Path(cache_path).resolve() / digest

    def get_model(self, asset_id):
        return self._get(asset_id, "model", MAX_MODEL_BYTES, valid_model)

    def get_preview(self, asset_id):
        return self._get(asset_id, "preview", MAX_PREVIEW_BYTES, valid_preview)

    def _get(self, asset_id, variant, limit, validate):
        if not ASSET_ID.fullmatch(asset_id) or asset_id not in self.entries:
            raise KeyError(asset_id)
        folder, column, suffix = PACKING_FORMAT[variant]
        target = self.cache / (asset_id + suffix)
        try:
            if target.stat().st_size <= limit:
                cached = target.read_bytes()
                if validate(cached):
                    return cached
        except FileNotFoundError:
            pass
        started = time.monotonic()
        raw = self._source(asset_id, folder, column)
        if variant == "model":
            raw, _ = prepare_glb(raw)
        self.cache.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(prefix=".convert-", dir=self.cache) as temporary:
            path = Path(temporary)
            initial = path / "input"
            initial.write_bytes(raw)
            staged = path / ("output" + suffix)
            try:
                result = subprocess.run(
                    [str(self.converter), variant, str(initial), str(staged)],
                    cwd=path,
                    capture_output=True,
                    check=False,
                    timeout=30,
                    creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
                )
            except subprocess.TimeoutExpired as error:
                raise ValueError("处理这件 CCORE 资产超时。") from error
            if result.returncode:
                message = result.stderr.decode("utf-8", errors="replace").strip()[:256]
                raise ValueError("这件 CCORE 资产无法转换。" + (" " + message if message else ""))
            if not staged.is_file() or staged.stat().st_size > limit:
                raise ValueError("转换后的 CCORE 文件过大或未生成。")
            data = staged.read_bytes()
            if not validate(data):
                raise ValueError("转换后的 CCORE 文件格式无效。")
            os.replace(staged, target)
            LOG.debug("Converted %s %s: %d bytes in %.0f ms", asset_id, variant, len(data), (time.monotonic() - started) * 1000)
            return data

    def _source(self, asset_id, folder, column):
        try:
            from pyarrow import parquet
        except ImportError as error:
            raise RuntimeError("缺少 CCORE 数据集读取运行时。") from error
        filename, group, row = self.entries[asset_id][folder]
        if not SHARD_NAME.fullmatch(filename) or min(group, row) < 0:
            raise ValueError("CCORE 资产索引位置无效。")
        source = self.dataset / folder / filename
        if not source.is_file():
            raise FileNotFoundError("本机缺少 CCORE 数据分片，请检查数据集目录。")
        with parquet.ParquetFile(source, memory_map=True) as shard:
            records = shard.read_row_group(group, columns=["id", column]).slice(row, 1)
        if len(records) != 1 or records["id"][0].as_py() != "asset-" + asset_id[6:]:
            raise ValueError("CCORE 数据集版本和资产索引不一致。")
        asset = records[column][0].as_py()
        data = asset.get("bytes") if asset else None
        if not data or len(data) > MAX_SOURCE_BYTES:
            raise ValueError("源资产为空或超过 64 MiB。")
        return data
