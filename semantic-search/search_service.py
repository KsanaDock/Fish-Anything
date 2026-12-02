"""Build and serve a local text index for the GullSync F10 asset library."""

import argparse
import base64
from datetime import datetime
import hashlib
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
import re
import stat
import struct
import sys
from time import perf_counter
import unicodedata


ROOT = Path(__file__).resolve().parent
SERVICE = "gullsync-semantic"
VERSION = 1
PORT = 18747
DIMENSIONS = 384
MAX_QUERY_CHARS = 256
MAX_BODY_BYTES = 4096
TOP_RESULTS = 3
MAX_ARCHIVE_METADATA_BYTES = 8192
MAX_MODEL_BYTES = 2 * 1024 * 1024
# Mixed-language descriptions give the model different baseline scores for
# Chinese and English. Calibrated against the bundled object and non-object queries.
MIN_CHINESE_SCORE = 0.882
MIN_ENGLISH_SCORE = 0.82
CANDIDATE_MARGIN = 0.035
LEXICAL_WEIGHT = 0.025
ARCHIVE_SCORE_ALLOWANCE = 0.025
ARCHIVE_RANK_BONUS = 0.012
ASSET_ID = re.compile(r"[a-z0-9_-]{1,48}")
CCORE_ID = re.compile(r"ccore-(\d{6})")
GENERATED_ID = re.compile(r"gen-[a-f0-9]{32}")
INVALID_ARCHIVE_NAME = re.compile(r"[\x00-\x1f\x7f-\x9f<>\u2028\u2029\ufffd]")
ARCHIVE_BEHAVIORS = {"prop", "food", "explosion", "dash", "bite", "fly"}
COMMAND_PREFIX = re.compile(
    r"^(?:(?:请|麻烦|帮我|给我|召唤|生成|来|弄|找|要|(?:give me|spawn|summon|create|find|show me)\b)\s*)+",
    re.I,
)
QUANTITY_PREFIX = re.compile(r"^(?:一[个件瓶只艘棵把台]|an?\s+)", re.I)
EMPTY_QUERY = re.compile(r"(?:[\W_]+|哈{2,}|嘿{2,}|测试|你好|谢谢|随便|任意|hello|hi|test|anything)[啊呀吧哦吗]*", re.I)
REPEATED_KEYBOARD_TEXT = re.compile(r"([a-z]{1,6})\1+", re.I)
CHINESE_CHAR = re.compile(r"[\u3400-\u9fff]")
LEXICAL_RUN = re.compile(r"[\u3400-\u9fff]+|[a-z0-9]+")


def canonical_query(query):
    query = unicodedata.normalize("NFKC", query).strip()
    query = QUANTITY_PREFIX.sub("", COMMAND_PREFIX.sub("", query)).strip("，。！？、,.?! ")
    return query


def lexical_terms(text):
    terms = set()
    for word in LEXICAL_RUN.findall(unicodedata.normalize("NFKC", text).casefold()):
        if CHINESE_CHAR.match(word):
            terms.update(word[pos:pos + 2] for pos in range(len(word) - 1))
        else:
            terms.add(word)
    return terms


class Encoder:
    def __init__(self, directory):
        import numpy as np
        import onnxruntime as ort
        from tokenizers import Tokenizer

        self.np = np
        self.tokenizer = Tokenizer.from_file(str(directory / "tokenizer.json"))
        self.tokenizer.enable_truncation(max_length=192)
        self.tokenizer.enable_padding(pad_id=1, pad_token="<pad>")
        settings = ort.SessionOptions()
        settings.intra_op_num_threads = min(4, os.cpu_count() or 1)
        settings.inter_op_num_threads = 1
        settings.log_severity_level = 3
        self.model = ort.InferenceSession(str(directory / "model_int8.onnx"), settings, providers=["CPUExecutionProvider"])
        self.inputs = {item.name for item in self.model.get_inputs()}

    def encode(self, texts, prefix):
        np = self.np
        tokens = self.tokenizer.encode_batch([prefix + text for text in texts])
        attention = np.asarray([encoded.attention_mask for encoded in tokens], dtype=np.int64)
        feed = {
            "input_ids": np.asarray([encoded.ids for encoded in tokens], dtype=np.int64),
            "attention_mask": attention,
        }
        if "token_type_ids" in self.inputs:
            feed["token_type_ids"] = np.asarray([encoded.type_ids for encoded in tokens], dtype=np.int64)
        output = self.model.run(None, feed)[0]
        pooled = (output * attention[..., None].astype(np.float32)).sum(axis=1) / attention.sum(axis=1, keepdims=True)
        vectors = pooled / np.linalg.norm(pooled, axis=1, keepdims=True).clip(min=1e-12)
        return vectors.astype(np.float32)


def is_link(info):
    return stat.S_ISLNK(info.st_mode) or bool(
        getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
    )


def archived_models(directory):
    def model_directories():
        try:
            with os.scandir(directory) as entries:
                for entry in entries:
                    if not GENERATED_ID.fullmatch(entry.name):
                        continue
                    try:
                        info = entry.stat(follow_symlinks=False)
                    except OSError:
                        continue
                    if stat.S_ISDIR(info.st_mode) and not is_link(info):
                        yield info.st_mtime_ns, entry.name
        except OSError:
            return

    for _, asset_id in sorted(model_directories(), reverse=True):
        record_path = directory / asset_id / "record.json"
        model_path = directory / asset_id / "asset.gull"
        try:
            metadata = record_path.lstat()
            model_info = model_path.lstat()
            if (is_link(metadata) or not stat.S_ISREG(metadata.st_mode) or
                    not 2 <= metadata.st_size <= MAX_ARCHIVE_METADATA_BYTES or
                    is_link(model_info) or not stat.S_ISREG(model_info.st_mode) or
                    not 12 <= model_info.st_size <= MAX_MODEL_BYTES):
                continue
            with record_path.open("rb") as record:
                raw = record.read(MAX_ARCHIVE_METADATA_BYTES + 1)
            if len(raw) > MAX_ARCHIVE_METADATA_BYTES:
                continue
            row = json.loads(raw.decode("utf-8"))
            name, prompt = row["name"], row["prompt"]
            if (row.get("version") != 1 or not isinstance(name, str) or not name.strip() or
                    len(name.encode("utf-16-le")) > 64 or INVALID_ARCHIVE_NAME.search(name) or
                    not isinstance(prompt, str) or not prompt.strip() or
                    row.get("behavior") not in ARCHIVE_BEHAVIORS or not 0.05 <= row["sizeMeters"] <= 50):
                continue
            created = datetime.fromisoformat(row["createdUtc"].replace("Z", "+00:00"))
            if created.tzinfo is None:
                continue
            # JSON escape sequences can yield isolated UTF-16 surrogates.
            prompt.encode("utf-8")
            with model_path.open("rb") as model:
                magic, vertices, indices = struct.unpack("<4sii", model.read(12))
            if (magic != b"GUL1" or not 3 <= vertices <= 65000 or
                    not 3 <= indices <= 300000 or indices % 3 or
                    model_info.st_size != 12 + 16 * vertices + 4 * indices):
                continue
            yield asset_id, name, prompt.strip()[:MAX_QUERY_CHARS]
        except (OSError, KeyError, AttributeError, TypeError, ValueError, RecursionError, struct.error):
            continue


class GeneratedIndex:
    def __init__(self, directory):
        self.directory = directory
        self.stamp = None
        self.rows = []
        self.encoded = {}
        self.vectors = None

    def refresh(self, encoder):
        try:
            info = self.directory.lstat()
            if not stat.S_ISDIR(info.st_mode) or is_link(info):
                raise OSError("Invalid generated-model directory")
            stamp = (info.st_ino, info.st_mtime_ns)
        except OSError:
            stamp = None
        if stamp == self.stamp:
            return

        items = list(archived_models(self.directory)) if stamp is not None else []
        passages = [f"{name}. {prompt}" for _, name, prompt in items]
        new = [text for text in dict.fromkeys(passages) if text not in self.encoded]
        for offset in range(0, len(new), 16):
            batch = new[offset:offset + 16]
            self.encoded.update(zip(batch, encoder.encode(batch, "passage: ")))
        self.encoded = {text: self.encoded[text] for text in passages}
        self.vectors = encoder.np.stack([self.encoded[text] for text in passages]) if passages else None
        self.rows = [
            (asset_id, name, prompt, lexical_terms(passage),
             {canonical_query(name).casefold(), canonical_query(prompt).casefold()})
            for (asset_id, name, prompt), passage in zip(items, passages)
        ]
        self.stamp = stamp

    def candidates(self, query, terms, vector, minimum, encoder):
        self.refresh(encoder)
        if self.vectors is None:
            return
        scores = encoder.np.einsum("ij,j->i", self.vectors, vector)
        canonical = query.casefold()
        for (asset_id, name, prompt, item_terms, aliases), score in zip(self.rows, scores):
            matches = len(terms & item_terms)
            overlap = matches / max(1, len(terms))
            if canonical == asset_id or canonical in aliases:
                score = rank = 1.0
            elif score >= minimum - ARCHIVE_SCORE_ALLOWANCE or (matches >= 2 and overlap >= 0.6):
                rank = float(score) + LEXICAL_WEIGHT * overlap + ARCHIVE_RANK_BONUS
            else:
                continue
            yield rank, asset_id, {
                "id": asset_id, "name": name, "description": prompt, "score": round(float(score), 5),
            }


def catalog_rows(path, model_assets=None):
    catalog = json.loads(path.read_text(encoding="utf-8-sig"))
    if not isinstance(catalog, list) or not 1 <= len(catalog) <= 50_000:
        raise ValueError("The search catalog must contain 1–50,000 items.")
    seen = set()
    for row in catalog:
        asset_id = row["id"]
        if not isinstance(asset_id, str) or not ASSET_ID.fullmatch(asset_id) or asset_id in seen:
            raise ValueError(f"Invalid or repeated asset ID: {asset_id!r}")
        seen.add(asset_id)
        models = path.parent if model_assets is None else model_assets
        is_dataset_asset = model_assets is not None and row.get("lazy") is True and CCORE_ID.fullmatch(asset_id)
        if not is_dataset_asset and not (models / (asset_id + ".gull")).is_file():
            raise ValueError(f"Missing model: {asset_id}")
        if not all(isinstance(row[key], str) and row[key].strip() for key in ("name", "description", "searchText")):
            raise ValueError(f"Missing text: {asset_id}")
    return catalog


def build_index(catalog_path, index_path, model_directory, model_assets=None):
    import numpy as np

    items = catalog_rows(catalog_path, model_assets)
    encoder = Encoder(model_directory)
    started = perf_counter()
    texts = [row["searchText"] for row in items]
    # Bucketing lengths minimizes padding when detailed prompts and short titles mix.
    by_length = sorted(range(len(texts)), key=lambda index: len(texts[index]))
    vectors = np.empty((len(texts), DIMENSIONS), dtype=np.float32)
    for offset in range(0, len(texts), 24):
        batch = by_length[offset:offset + 24]
        vectors[batch] = encoder.encode([texts[index] for index in batch], "passage: ")
    index_path.parent.mkdir(parents=True, exist_ok=True)
    with index_path.with_suffix(index_path.suffix + ".part").open("wb") as output:
        np.savez_compressed(
            output,
            vectors=vectors,
            ids=np.asarray([row["id"] for row in items], dtype="U48"),
            names=np.asarray([row["name"] for row in items], dtype="U128"),
            descriptions=np.asarray([row["description"] for row in items], dtype="U512"),
            texts=np.asarray(texts, dtype=str),
            logical_ids=np.asarray([row.get("logicalId", row["id"]) for row in items], dtype="U48"),
            version=np.array(VERSION),
            catalog_sha256=np.array(hashlib.sha256(catalog_path.read_bytes()).hexdigest()),
        )
    index_path.with_suffix(index_path.suffix + ".part").replace(index_path)
    print(f"Indexed {len(items)} assets in {perf_counter() - started:.2f} seconds.")


class SearchEngine:
    def __init__(self, index_path, model_directory, archive_directory=None):
        import numpy as np

        with np.load(index_path, allow_pickle=False) as index:
            self.ids = index["ids"]
            self.names = index["names"]
            self.descriptions = index["descriptions"]
            texts = index["texts"]
            self.logical_ids = index["logical_ids"] if "logical_ids" in index.files else self.ids
            self.vectors = index["vectors"]
            version = int(index["version"])
        if (
            version != VERSION or len(self.ids) == 0 or
            self.vectors.shape != (len(self.ids), DIMENSIONS) or self.vectors.dtype != np.float32 or
            len(self.names) != len(self.ids) or len(self.descriptions) != len(self.ids) or
            len(texts) != len(self.ids) or len(self.logical_ids) != len(self.ids) or
            not all(ASSET_ID.fullmatch(asset_id) for asset_id in self.ids) or
            not np.isfinite(self.vectors).all()
        ):
            raise ValueError("The search index is invalid or incompatible.")
        self.positions = {asset_id: i for i, asset_id in enumerate(self.ids)}
        if len(self.positions) != len(self.ids):
            raise ValueError("The search index contains repeated asset IDs.")
        self.lexical = [lexical_terms(text) for text in texts]
        self.encoder = Encoder(model_directory)
        self.archive = GeneratedIndex(archive_directory) if archive_directory is not None else None
        self.encoder.encode(["苹果"], "query: ")

    def search(self, text):
        text = canonical_query(text)
        folded = text.casefold()
        exact_index = self.positions.get(folded)
        if exact_index is not None:
            return [self.result(exact_index, 1.0)]
        if CCORE_ID.fullmatch(folded):
            return []
        if not text or EMPTY_QUERY.fullmatch(text) or (len(text) >= 8 and REPEATED_KEYBOARD_TEXT.fullmatch(text)):
            return []
        vector = self.encoder.encode([text], "query: ")[0]
        minimum = MIN_CHINESE_SCORE if CHINESE_CHAR.search(text) else MIN_ENGLISH_SCORE
        terms = lexical_terms(text)
        if GENERATED_ID.fullmatch(folded):
            candidates = [] if self.archive is None else self.archive.candidates(text, terms, vector, minimum, self.encoder)
            return [result for _, asset_id, result in candidates if asset_id == folded]
        scores = self.encoder.np.einsum("ij,j->i", self.vectors, vector)
        best = float(scores.max())
        candidates = []
        if best >= minimum:
            for index, score in enumerate(scores):
                if score >= best - CANDIDATE_MARGIN:
                    overlap = len(terms & self.lexical[index]) / max(1, len(terms))
                    candidates.append((float(score) + LEXICAL_WEIGHT * overlap,
                                       self.logical_ids[index], self.result(index, score)))
        if self.archive is not None:
            candidates.extend(self.archive.candidates(text, terms, vector, minimum, self.encoder))
        ranked = sorted(candidates, key=lambda candidate: candidate[0], reverse=True)
        seen = set()
        results = []
        for _, logical_id, result in ranked:
            if logical_id not in seen:
                seen.add(logical_id)
                results.append(result)
                if len(results) == TOP_RESULTS:
                    break
        return results

    def result(self, index, score):
        return {
            "id": str(self.ids[index]),
            "name": str(self.names[index]),
            "description": str(self.descriptions[index]),
            "score": round(float(score), 5),
        }


class RequestHandler(BaseHTTPRequestHandler):
    def setup(self):
        self.request.settimeout(3)
        super().setup()

    def log_message(self, format, *args):
        pass

    def reply(self, status, value):
        body = json.dumps(value, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        self.send_body(status, body, "application/json; charset=utf-8")

    def send_body(self, status, body, content_type):
        try:
            self.send_response(status)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.send_header("X-Content-Type-Options", "nosniff")
            self.end_headers()
            self.wfile.write(body)
        except (ConnectionError, TimeoutError):
            pass  # The game canceled its request or closed the panel.

    def local_request(self):
        expected = f"127.0.0.1:{self.server.server_port}"
        if self.headers.get_all("Host") != [expected] or self.headers.get("Origin") or self.headers.get("Transfer-Encoding"):
            self.reply(403, {"error": "只接受本机游戏的直接请求。"})
            return False
        return True

    def do_GET(self):
        if not self.local_request():
            return
        if self.path == "/health":
            self.reply(200, {"service": SERVICE, "version": VERSION, "ready": True,
                             "assets": len(self.server.engine.ids), "fullCatalog": self.server.assets is not None})
            return
        model = re.fullmatch(r"/model/(ccore-[0-9]{6})", self.path)
        if model and self.server.assets is not None:
            try:
                converted = self.server.assets.get_model(model[1])
                if not 12 <= len(converted) <= MAX_MODEL_BYTES or converted[:4] != b"GUL1":
                    raise ValueError("Invalid converted model.")
            except KeyError:
                self.reply(404, {"error": "本地 CCORE 数据集中没有这个模型。"})
            except (OSError, RuntimeError, ValueError):
                self.reply(422, {"error": "这个模型暂时无法转换成游戏可用的外观，请试试其他候选。"})
            else:
                self.send_body(200, converted, "application/octet-stream")
            return
        self.reply(404, {"error": "未找到接口或尚未配置本地 CCORE 数据集。"})

    def do_POST(self):
        if not self.local_request():
            return
        if self.path != "/search":
            self.reply(404, {"error": "未找到接口。"})
            return
        if self.headers.get_content_type() != "application/json":
            self.reply(415, {"error": "需要 JSON 请求。"})
            return
        try:
            lengths = self.headers.get_all("Content-Length", [])
            if len(lengths) != 1 or not 0 < int(lengths[0]) <= MAX_BODY_BYTES:
                raise ValueError("Invalid body length.")
            request = json.loads(self.rfile.read(int(lengths[0])).decode("utf-8"))
            query = request["query"]
            previews = request.get("previews") is True
            if not isinstance(query, str) or not 0 < len(query.strip()) <= MAX_QUERY_CHARS:
                raise ValueError("Invalid query.")
        except (ValueError, TypeError, KeyError, UnicodeError):
            self.reply(400, {"error": "口令长度须在 1 至 256 字符之间。"})
            return
        results = self.server.engine.search(query)
        if previews and self.server.assets is not None:
            for result in results:
                asset_id = result["id"]
                if not asset_id.startswith("ccore-"):
                    continue
                try:
                    preview = self.server.assets.get_preview(asset_id)
                    if preview and len(preview) <= 192 * 1024:
                        result["preview"] = base64.b64encode(preview).decode("ascii")
                except (KeyError, OSError, RuntimeError, ValueError):
                    continue  # Keep a valid text result if only the thumbnail is unavailable.
        self.reply(200, {"results": results})


def serve(index_path, model_directory, port, dataset, cache, full_index, asset_map, archive_directory):
    configured_dataset = ROOT / "dataset-path.txt"
    if dataset is None and configured_dataset.is_file():
        path = configured_dataset.read_text(encoding="utf-8-sig").strip()
        if path and all((Path(path) / view).is_dir() for view in ("meshes", "previews")):
            dataset = Path(path)
    engine = SearchEngine(full_index if dataset is not None else index_path, model_directory, archive_directory)
    assets = None
    if dataset is not None:
        # Embedded Python's ._pth restricts imports to the runtime, not the script folder.
        sys.path.append(str(ROOT))
        from asset_store import AssetStore

        assets = AssetStore(dataset, cache, asset_map)
    with HTTPServer(("127.0.0.1", port), RequestHandler) as listener:
        listener.engine = engine
        listener.assets = assets
        listener.serve_forever()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    build = sub.add_parser("build")
    build.add_argument("catalog", type=Path)
    server = sub.add_parser("serve")
    server.add_argument("--port", type=int, default=PORT)
    server.add_argument("--dataset", type=Path)
    server.add_argument("--cache", type=Path, default=ROOT.parent / "SemanticAssetCache")
    server.add_argument("--full-index", type=Path, default=ROOT / "full-index.npz")
    server.add_argument("--asset-map", type=Path, default=ROOT / "asset-map.json")
    query = sub.add_parser("query")
    query.add_argument("text")
    for command in (server, query):
        command.add_argument("--archive-dir", type=Path, default=ROOT.parent / "GeneratedModels")
    for command in (build, server, query):
        command.add_argument("--index", type=Path, default=ROOT / "index.npz")
        command.add_argument("--model-dir", type=Path, default=ROOT / "model")
    args = parser.parse_args()
    if args.command == "build":
        build_index(args.catalog, args.index, args.model_dir)
    elif args.command == "serve":
        serve(args.index, args.model_dir, args.port, args.dataset, args.cache, args.full_index, args.asset_map,
              args.archive_dir)
    else:
        engine = SearchEngine(args.index, args.model_dir, args.archive_dir)
        print(json.dumps(engine.search(args.text), ensure_ascii=False, indent=2))


if __name__ == "__main__":
    try:
        main()
    except (OSError, RuntimeError, ValueError):
        if sys.stderr is not None:
            raise
        import traceback

        with (ROOT / "startup-error.log").open("a", encoding="utf-8") as log:
            traceback.print_exc(file=log)
