"""Create an offline Simplified Chinese metadata cache for the full CCORE index."""

import argparse
import json
from pathlib import Path
from time import perf_counter

from build_full_catalog import PROJECT


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("model", type=Path, help="Local CTranslate2 English-to-Chinese OPUS-MT model directory")
    parser.add_argument("--catalog", type=Path, default=PROJECT / "bin" / "full-semantic-index" / "semantic-catalog.json")
    parser.add_argument("--output", type=Path, default=PROJECT / "bin" / "full-semantic-index" / "translations-zh.json")
    args = parser.parse_args()

    import ctranslate2
    import sentencepiece

    rows = [row for row in json.loads(args.catalog.read_text(encoding="utf-8-sig")) if row.get("lazy") and not row.get("logicalId")]
    corpus = sorted({value for row in rows for value in (row["source"]["title"], row["description"])}, key=lambda t: (len(t), t))
    source = sentencepiece.SentencePieceProcessor(model_file=str(args.model / "source.spm"))
    target = sentencepiece.SentencePieceProcessor(model_file=str(args.model / "target.spm"))
    decoder = ctranslate2.Translator(str(args.model), device="cpu", compute_type="int8", inter_threads=2, intra_threads=3)
    translations = {}
    started = perf_counter()
    for offset in range(0, len(corpus), 192):
        batch = corpus[offset:offset + 192]
        inputs = [[">>cmn_Hans<<", *source.encode(text, out_type=str), "</s>"] for text in batch]
        result = decoder.translate_batch(inputs, max_batch_size=512, batch_type="tokens", beam_size=1, max_decoding_length=96)
        for text, entry in zip(batch, result, strict=True):
            translations[text] = target.decode(entry.hypotheses[0]).strip()
        if offset == 0 or offset % 960 == 0:
            print(f"Translated {len(translations)} / {len(corpus)} phrases in {perf_counter() - started:.1f} seconds.", flush=True)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    scratch = args.output.with_suffix(args.output.suffix + ".part")
    scratch.write_text(json.dumps(translations, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    scratch.replace(args.output)
    print(f"Translated {len(translations)} phrases in {perf_counter() - started:.1f} seconds.")


if __name__ == "__main__":
    main()
