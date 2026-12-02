"""Prepare the full local CCORE F10 catalog and embedding index."""

import argparse
import json
from pathlib import Path
import re

from search_service import ROOT, build_index, catalog_rows


PROJECT = ROOT.parent
DATASET = "ccore/ThreeJS-3D-GLB-Assets"
REVISION = "276821245d5714b95571465569ed5b844ac6adc7"
SOURCE = f"https://huggingface.co/datasets/{DATASET}"
SOURCE_ID = re.compile(r"asset-(\d{6})")
EXPECTED_SOURCE_COUNT = 3918
GENERIC_PROMPT = re.compile(
    r"\s+(?=Make the main structure|Use a plain presentation|Keep it static|Provide a seamless repeating)",
    re.I,
)
PROMPT_PREFIX = re.compile(r"^(?:please create|create|make|build|design|i need|i want)\s+", re.I)
DETAIL_SENTENCE = re.compile(r"(?<=\.)\s+(?=Include\b|Use\b|Give\b|Place\b|Add\b)", re.I)
CJK = re.compile(r"[\u3400-\u9fff]")
LABEL_SUFFIX = re.compile(r"(?<=[\u3400-\u9fff])(?:语)?(?:Name|Comment|Description)$")
TITLE_GLOSSARY = {
    "astronomical telescope": "天文望远镜",
    "cobbler": "鞋匠",
    "courier motorcycle": "快递摩托车",
    "fishing mini submarine": "钓鱼用小潜艇",
    "goblin": "哥布林",
}


def single_line(text):
    return " ".join((text or "").split())


def shortened(text, limit):
    if len(text) <= limit:
        return text
    cut = text[:limit - 1].rsplit(" ", 1)[0]
    return (cut if len(cut) >= limit * 2 // 3 else text[:limit - 1]).rstrip(". ,;:") + "…"


def source_inputs(dataset):
    # Load ONNX Runtime first so Windows resolves its native libraries before Arrow's.
    import onnxruntime
    import pyarrow.parquet as parquet

    manifest = json.loads((dataset / "download-manifest.json").read_text(encoding="utf-8-sig"))
    if manifest["dataset"] != DATASET or manifest["revision"] != REVISION:
        raise ValueError("The CCORE dataset revision does not match the index builder.")
    shards = [entry["path"] for entry in manifest["files"] if re.fullmatch(r"data/(?:train|validation)-\d+\.parquet", entry["path"])]
    if len(shards) != 8:
        raise ValueError(f"Expected eight CCORE metadata shards, received {len(shards)}.")
    for shard in shards:
        source = parquet.ParquetFile(dataset / shard)
        for batch in source.iter_batches(batch_size=32, columns=["id", "title", "domain", "messages"]):
            yield from batch.to_pylist()


def localized(value, translations):
    label = LABEL_SUFFIX.sub("", single_line(translations.get(value, "")))
    if not label:
        return ""
    source = value.casefold()
    if source in TITLE_GLOSSARY:
        return TITLE_GLOSSARY[source]
    if "fishing mini submarine" in source and "潜艇" not in label:
        label = label.replace("小型渔船", "钓鱼用小潜艇").replace("渔船", "钓鱼潜艇")
    if "windmill" in source and "blades" in source:
        label = label.replace("刀片", "叶片")
    return label if CJK.search(label) and len(label) <= max(64, len(value) * 2) else ""


def raw_metadata(row, translations):
    title = single_line(row["title"])
    domain = single_line(row["domain"])
    candidates = [single_line(message["content"]) for message in row["messages"] if message["role"] == "user"]
    prompts = [PROMPT_PREFIX.sub("", GENERIC_PROMPT.split(prompt, 1)[0]) for prompt in candidates if prompt]
    details = " ".join(prompts)
    sentences = DETAIL_SENTENCE.split(details)
    specific_details = next((sentence for sentence in sentences if sentence.startswith(("Use ", "Give "))), "")
    description = specific_details or next(iter(sentences[1:]), sentences[0]) or domain.replace("_", " ").capitalize()
    if not title or not domain:
        raise ValueError(f"Missing title or category for {row['id']}.")
    category = domain.replace("_", " ")
    brief = shortened(description, 128)
    title_zh = localized(title, translations)
    brief_zh = localized(brief, translations)
    return {
        "name": shortened(title_zh or title, 32),
        "description": shortened(brief_zh or brief, 128),
        "searchText": " ".join(part for part in (title_zh, brief_zh, title + ".", specific_details, shortened(details, 320), f"Category: {category}.") if part),
        "source": {
            "dataset": SOURCE,
            "revision": REVISION,
            "assetId": row["id"],
            "title": title,
            "domain": domain,
        },
    }


def make_catalog(dataset, curated, translations):
    curated_items = catalog_rows(curated)
    curated_ccore = {row["source"]["assetId"]: row for row in curated_items if row["id"].startswith("ccore-")}
    local_items = [row for row in curated_items if not row["id"].startswith("ccore-")]
    local_aliases = {row["source"]["assetId"]: row for row in local_items if row.get("source", {}).get("dataset") == SOURCE}
    found = set()
    full = local_items.copy()
    for source_row in source_inputs(dataset):
        source_id = source_row["id"]
        match = SOURCE_ID.fullmatch(source_id)
        if not match or source_id in found:
            raise ValueError(f"Invalid or repeated CCORE source ID: {source_id!r}")
        found.add(source_id)
        asset_id = "ccore-" + match[1]
        if source_id in curated_ccore:
            cooked = curated_ccore[source_id]
            if cooked["id"] != asset_id:
                raise ValueError(f"Curated ID conflicts with source ID: {source_id}")
        else:
            alias = local_aliases.get(source_id)
            cooked = raw_metadata(source_row, translations) if alias is None else {
                **alias,
                "logicalId": alias["id"],
            }
            cooked = {**cooked, "id": asset_id, "lazy": True}
        full.append(cooked)
    if len(found) != EXPECTED_SOURCE_COUNT or not (curated_ccore.keys() | local_aliases.keys()) <= found:
        raise ValueError(f"Expected {EXPECTED_SOURCE_COUNT} matching CCORE items, received {len(found)}.")
    return full


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dataset", type=Path, default=PROJECT / "datasets" / "ccore")
    parser.add_argument("--curated", type=Path, default=PROJECT / "assets" / "catch-library" / "semantic-catalog.json")
    parser.add_argument("--output", type=Path, default=PROJECT / "bin" / "full-semantic-index")
    parser.add_argument("--model-dir", type=Path, default=ROOT / "model")
    parser.add_argument("--translations", type=Path, help="Optional precomputed local Simplified Chinese metadata cache")
    args = parser.parse_args()
    translations = json.loads(args.translations.read_text(encoding="utf-8")) if args.translations else {}
    catalog = make_catalog(args.dataset, args.curated, translations)
    args.output.mkdir(parents=True, exist_ok=True)
    catalog_path = args.output / "semantic-catalog.json"
    catalog_tmp = catalog_path.with_suffix(".json.part")
    catalog_tmp.write_text(json.dumps(catalog, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    build_index(catalog_tmp, args.output / "index.npz", args.model_dir, model_assets=args.curated.parent)
    catalog_tmp.replace(catalog_path)


if __name__ == "__main__":
    main()
