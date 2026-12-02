"""Build the F10 table of default visible longest dimensions in in-game meters."""

import argparse
from collections import Counter
from decimal import Decimal
import json
from pathlib import Path
import re


PROJECT = Path(__file__).resolve().parents[1]
ASSET_ID = re.compile(r"[a-z0-9_-]{1,48}")


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"), parse_float=Decimal)


def valid_size(value):
    meters = Decimal(str(value))
    if not Decimal("0.05") <= meters <= Decimal("50"):
        raise ValueError(f"Unusable catch size: {value}")
    return meters


def prepare_rules(data):
    by_id = {asset_id: valid_size(size) for asset_id, size in data["byId"].items()}
    categories = {
        name: (
            valid_size(rule["default"]),
            [(re.compile(r"\b(?:" + pattern + r")\b", re.IGNORECASE), valid_size(size))
             for pattern, size in rule.get("titles", [])],
        )
        for name, rule in data["categories"].items()
    }
    return by_id, categories, valid_size(data["default"])


def model_size(row, by_id, categories, fallback):
    asset_id = row["id"]
    if asset_id in by_id:
        return by_id[asset_id], "asset"
    source = row.get("source", {})
    category = source.get("domain", "")
    if category not in categories:
        return fallback, "global default"
    default, rules = categories[category]
    title = source.get("title", "").split(" that can ", 1)[0]
    for pattern, size in rules:
        if pattern.search(title):
            return size, "title"
    return default, "category default"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--catalog", type=Path, default=PROJECT / "bin" / "full-semantic-index" / "semantic-catalog.json")
    parser.add_argument("--rules", type=Path, default=Path(__file__).with_name("catch-size-rules.json"))
    parser.add_argument("--output", type=Path, default=PROJECT / "assets" / "catch-library" / "semantic-sizes.tsv")
    args = parser.parse_args()

    rules = prepare_rules(read_json(args.rules))
    sizes = {}
    matches = Counter()
    for row in read_json(args.catalog):
        asset_id = row["id"]
        if not ASSET_ID.fullmatch(asset_id) or asset_id in sizes:
            raise ValueError(f"Invalid or duplicate asset ID: {asset_id}")
        sizes[asset_id], method = model_size(row, *rules)
        matches[method] += 1
    with args.output.open("w", encoding="ascii", newline="\n") as output:
        for asset_id, meters in sorted(sizes.items()):
            output.write(f"{asset_id}\t{meters.normalize():f}\n")
    print(f"Wrote {len(sizes)} model sizes to {args.output}: {dict(matches)}")


if __name__ == "__main__":
    main()
