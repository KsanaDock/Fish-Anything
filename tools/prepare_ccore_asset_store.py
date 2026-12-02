"""Build a compact local map from CCORE IDs to Parquet shard and row."""

import argparse
import json
from pathlib import Path
import re

import pyarrow.parquet as pq


ROOT = Path(__file__).resolve().parents[1]
DATASET = "ccore/ThreeJS-3D-GLB-Assets"
REVISION = "276821245d5714b95571465569ed5b844ac6adc7"
ASSET_ID = re.compile(r"asset-([0-9]{6})")


def locations(directory):
    entries = {}
    for path in sorted(directory.glob("*.parquet")):
        with pq.ParquetFile(path, memory_map=True) as document:
            for group in range(document.num_row_groups):
                ids = document.read_row_group(group, columns=["id"])["id"].to_pylist()
                for row, value in enumerate(ids):
                    match = ASSET_ID.fullmatch(value)
                    if not match or value in entries:
                        raise ValueError(f"Invalid or duplicate CCORE ID: {value}")
                    entries[value] = [path.name, group, row]
    return entries


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dataset", type=Path, default=ROOT / "datasets" / "ccore")
    parser.add_argument("--output", type=Path, default=ROOT / "semantic-search" / "asset-map.json")
    args = parser.parse_args()
    manifest = json.loads((args.dataset / "download-manifest.json").read_text(encoding="utf-8"))
    if manifest["dataset"] != DATASET or manifest["revision"] != REVISION:
        raise ValueError("Unexpected CCORE dataset version")
    models = locations(args.dataset / "meshes")
    previews = locations(args.dataset / "previews")
    if len(models) != 3918 or models.keys() != previews.keys():
        raise ValueError("Dataset is incomplete or models and previews do not align")
    entries = {
        "ccore-" + asset_id[6:]: {"meshes": models[asset_id], "previews": previews[asset_id]}
        for asset_id in sorted(models)
    }
    result = {"dataset": DATASET, "revision": REVISION, "entries": entries}
    args.output.write_text(json.dumps(result, separators=(",", ":")) + "\n", encoding="utf-8")
    print(f"Mapped {len(entries):,} CCORE meshes and previews in {args.output}")


if __name__ == "__main__":
    main()
