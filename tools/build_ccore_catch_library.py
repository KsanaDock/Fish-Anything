"""Convert curated CCORE Parquet assets into static GullSync catch models."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile

import pyarrow.parquet as pq


ROOT = Path(__file__).resolve().parents[1]
CONVERTER = ROOT / "local-service" / "GlbModel.cs"
SOURCE = "https://huggingface.co/datasets/ccore/ThreeJS-3D-GLB-Assets"
REVISION = "276821245d5714b95571465569ed5b844ac6adc7"
ORIGINALS = {
    "apple": ("红色多面苹果，带细果梗和一片绿叶。", "Red faceted apple with a stalk and a single green leaf, fresh fruit."),
    "burger": ("芝麻面包夹生菜、番茄和肉饼的汉堡。", "Sesame bun cheeseburger with lettuce, tomato and a patty, sandwich fast food."),
    "kettle": ("橘红色圆壶身，深青色提手和倾斜壶嘴。", "Orange red stove-top teapot, dark teal handle and inclined spout."),
    "tire": ("有黑色胎纹和金属轮毂的汽车轮胎。", "Black car tire with visible tread and a silver metal wheel rim."),
    "ufo": ("蓝灰色圆盘飞碟，顶部是青绿色圆顶舱。", "UFO flying saucer with a blue-gray disk and turquoise bubble canopy."),
    "blue-fish": ("身体深蓝、长着侧鳍和大眼睛的小鱼。", "Little blue cartoon fish with a side fin and large eyes."),
    "bomb-fish": ("黑色圆球形的炸弹鱼，长着黄色鱼尾和弯引信。", "Round black bomb-shaped fish with a yellow tail and curved fuse."),
    "health-potion": ("塞着木塞的小玻璃瓶，装着浅蓝色生命药水。", "装补血药的小瓶子，治疗药水、回血药、生命恢复药。 Small corked glass bottle of blue health potion for healing and restoring HP."),
    "oak-tree": ("枝干粗壮、绿色树冠蓬松的橡树。", "Oak tree with a thick brown trunk and broad, leafy crown."),
}
ORIGINAL_CCORE = {"health-potion": "asset-000006", "oak-tree": "asset-000008"}
SELECTION = """000068|棕榈树|海岛风格的棕榈树，长叶集中在高树干顶端。
000084|金币|一枚金色钱币。
000108|宝箱|带盖的宝藏箱。
000118|木制宝箱|带盖的木质藏宝箱。
000184|水晶|一块多面晶石。
000202|浣熊|一只带面罩花纹的浣熊。
000264|手提灯笼|可手提的灯笼。
000304|蜡烛|立式蜡烛。
000362|松鼠|一只尾巴蓬松的小松鼠。
000456|仙人掌|一棵仙人掌。
000515|篝火|木柴堆和火焰组成的篝火。
000522|乌龟|一只带龟壳的乌龟。
000564|鱼竿|用于钓鱼的鱼竿模型。
000602|鸭子|一只鸭子。
000612|小鸭子|一只小鸭子。
000664|煮锅|用于煮东西的锅。
000673|古式圆盾|一面古式圆形盾牌。
000680|幽灵|漂浮的幽灵造型。
000696|水晶簇|多块尖晶石组成的晶簇。
000784|面包|整块面包。
000785|木箱|木板拼成的运输箱。
000794|魔法面包|带魔法风格的面包。
000801|企鹅|一只企鹅。
000804|废旧木箱|旧木箱。
000813|木桶|圆筒形木桶。
000821|圆苹果|圆形苹果。
000830|魔法苹果|幻想风格的苹果。
000836|老鼠|一只老鼠。
000848|魔法胡萝卜|幻想风格的胡萝卜。
000856|蘑菇|一朵带菌盖和菌柄的蘑菇。
000867|冰晶|冰冻风格的尖晶石。
000908|小龙|幻想世界的小龙造型。
000928|墨水瓶|用于盛墨水的小瓶子。
001156|收音机|收音机造型。
001179|手电筒|便携式手电筒。
001215|太空头盔|宇航员用的头盔。
001333|船锚|停船时使用的锚。
001345|救生圈|浮在水面上的环形救生圈。
001404|邮箱|投递信件用的邮箱。
001494|小渔船|开放式小船，用于钓鱼。
001914|救援快艇|水上救援用的快艇。
002642|木吉他|浅木色琴身，圆形音孔，深色指板和琴弦。
002673|绿色营地提灯|绿金属底座和外壳，透明圆筒灯罩与黑顶盖。
002680|橙色救援快艇|橙色船体，开放操控台，船尾装着救援梯。
002697|农用机器人|绿色箱形机身，四个大轮子，前方短采样机械臂。
002702|手持对讲机|黑色方形机身，顶部有短天线和两个旋钮。
002786|宝箱怪|棕色木箱和铁箍，张开的盖子里露出一排短牙齿。
002791|小提琴|红棕色提琴，黑指板，两侧有 f 形音孔。
002801|便携水泥搅拌机|橙色搅拌滚筒，黑色支架和两个运输轮。
002805|红色咖啡机|红色意式咖啡机，有双冲煮头和宽大的接水盘。
002835|披萨烤炉|赤陶圆顶，方形石底座和小烟囱。
002836|天文望远镜|白色长镜筒，蓝色支架配银色三脚架。
002848|白蓝电水壶|白色圆壶身，带蓝色把手和短宽壶嘴。
002849|萨克斯|金色弯管，大喇叭口和黑色吹嘴。
002851|三脚架吊锅|黑铁三脚架用链条吊起圆形带盖锅。
002856|电动滑板车|深灰色踏板、直立转向杆和车把下方的小灯。
002874|玩具骑士机器人|蓝色装甲，银色关节，左手持小圆盾。
002879|木壳收音机|棕色木壳，米白织物扬声器网，两个黄铜旋钮。
002893|冰淇淋推车|浅蓝色带轮推车，顶有蓝白条纹遮阳伞。
002905|橙色章鱼|圆形头部，橙色身体，八只末端卷曲的触须和奶油色吸盘。
003133|银黑电水壶|银色圆筒形壶身，黑色后把手，扁圆形底座。
003443|橙色布篷渔船|橙色船壳，开敞小船，四根柱子支起小布篷。
003867|奶油色掀盖电水壶|奶油色壶身，顶部壶盖打开，把手下有小红开关。
"""


def records(folder, fields):
    for filename in sorted(folder.glob("*.parquet")):
        for batch in pq.ParquetFile(filename).iter_batches(batch_size=32, columns=fields):
            yield from batch.to_pylist()


def source_metadata(dataset, asset_ids):
    metadata = {}
    for row in records(dataset / "data", ["id", "title", "domain", "messages"]):
        if row["id"] in asset_ids:
            request = " ".join(
                " ".join(message["content"].split())
                for message in row["messages"]
                if message["role"] == "user" and message["content"]
            )
            metadata[row["id"]] = (row["title"], row["domain"], request)
    if asset_ids - metadata.keys():
        raise ValueError(f"Missing upstream conversations: {sorted(asset_ids - metadata.keys())}")
    return metadata


def prepare_glb(data):
    if len(data) < 20 or not data.startswith(b"glTF"):
        raise ValueError("Expected GLB binary")
    size, chunk = struct.unpack_from("<I4s", data, 12)
    if chunk != b"JSON" or size > len(data) - 20:
        raise ValueError("Missing GLB JSON")
    parsed = json.loads(data[20 : 20 + size])
    if any("uri" in part for part in (*parsed.get("buffers", []), *parsed.get("images", []))):
        raise ValueError("GLB refers to external assets")
    skipped = 0
    for mesh in parsed.get("meshes", []):
        original = mesh["primitives"]
        mesh["primitives"] = [primitive for primitive in original if primitive.get("mode", 4) == 4]
        skipped += len(original) - len(mesh["primitives"])
    if not skipped:
        return data, 0
    if not any(mesh["primitives"] for mesh in parsed["meshes"]):
        raise ValueError("GLB only contains lines or points")
    content = json.dumps(parsed, separators=(",", ":")).encode("utf-8")
    content += b" " * (-len(content) % 4)
    tail = data[20 + size :]
    return (
        struct.pack("<4sIII4s", b"glTF", 2, 20 + len(content) + len(tail), len(content), b"JSON") + content + tail,
        skipped,
    )


def convert_assets(stage, converted):
    # Compile and invoke the same converter used by the FishDesk upload API.
    # No generated HTML, JavaScript, or GLB extensions run.
    program = r"""
$ErrorActionPreference = 'Stop'
$compiler = New-Object System.CodeDom.Compiler.CompilerParameters
$compiler.GenerateInMemory = $true
$compiler.CompilerOptions = '/optimize+ /codepage:65001'
$compiler.ReferencedAssemblies.AddRange(@(
  'System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Numerics.dll',
  'System.Numerics.Vectors.dll', 'System.Web.Extensions.dll'
))
$type = (Add-Type -LiteralPath $env:CATCH_CONVERTER -CompilerParameters $compiler -PassThru) |
  Where-Object FullName -eq 'FishDesk.GlbModel'
$method = $type.GetMethod('ConvertModel', [Reflection.BindingFlags]'NonPublic,Static')
foreach ($model in Get-ChildItem -LiteralPath $env:CATCH_INPUT -Filter '*.glb') {
  try {
    $gull = $method.Invoke($null, (, [IO.File]::ReadAllBytes($model.FullName)))
  } catch {
    throw ($model.Name + ': ' + $_.Exception.GetBaseException().Message)
  }
  $target = Join-Path $env:CATCH_OUTPUT ($model.BaseName + '.gull')
  [IO.File]::WriteAllBytes($target, $gull)
}
"""
    env = {
        **os.environ,
        "CATCH_CONVERTER": str(CONVERTER),
        "CATCH_INPUT": str(stage),
        "CATCH_OUTPUT": str(converted),
    }
    script = stage.parent / "convert.ps1"
    script.write_text(program, encoding="utf-8-sig")
    subprocess.run(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-File", str(script)],
        check=True, env=env,
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dataset", type=Path, default=ROOT / "datasets" / "ccore")
    parser.add_argument("--library", type=Path, default=ROOT / "assets" / "catch-library")
    args = parser.parse_args()
    library = args.library.resolve()
    originals = [line.split("\t") for line in (library / "catalog.tsv").read_text(encoding="utf-8-sig").splitlines()]
    originals = [row for row in originals if row[0] in ORIGINALS]
    if {row[0] for row in originals} != ORIGINALS.keys():
        raise ValueError("Original catch library entries are missing")
    selected = [line.split("|") for line in SELECTION.splitlines()]
    by_id = {"asset-" + number: ("ccore-" + number, name, description) for number, name, description in selected}
    expected_assets = set(by_id) | set(ORIGINAL_CCORE.values())
    metadata = source_metadata(args.dataset, expected_assets)

    manifest = []
    for item_id, name, aliases in originals:
        description, english = ORIGINALS[item_id]
        entry = {"id": item_id, "name": name, "description": description}
        full_text = f"{name}。{description} 关键词：{'，'.join(aliases.split('|'))}。 {english}"
        if item_id in ORIGINAL_CCORE:
            asset_id = ORIGINAL_CCORE[item_id]
            title, domain, request = metadata[asset_id]
            full_text += f" {title}. {request}"
            entry["source"] = {"dataset": SOURCE, "revision": REVISION, "assetId": asset_id, "title": title, "domain": domain}
        entry["searchText"] = full_text
        manifest.append(entry)

    with tempfile.TemporaryDirectory(prefix="gull-ccore-catch-library-") as temporary:
        staging = Path(temporary) / "glb"
        converted = Path(temporary) / "gull"
        staging.mkdir()
        converted.mkdir()
        hashes = {}
        omitted_primitives = {}
        pending = set(by_id)
        for row in records(args.dataset / "meshes", ["id", "mesh"]):
            asset_id = row["id"]
            if asset_id in pending:
                data = row["mesh"]["bytes"]
                hashes[asset_id] = hashlib.sha256(data).hexdigest()
                try:
                    prepared, skipped = prepare_glb(data)
                except ValueError as error:
                    raise ValueError(f"{asset_id}: {error}") from error
                if skipped:
                    omitted_primitives[asset_id] = skipped
                (staging / (by_id[asset_id][0] + ".glb")).write_bytes(prepared)
                pending.remove(asset_id)
            if not pending:
                break
        if pending:
            raise ValueError(f"Missing upstream meshes: {sorted(pending)}")
        convert_assets(staging, converted)
        total_model_bytes = 0
        for asset_id, (item_id, name, description) in by_id.items():
            title, domain, request = metadata[asset_id]
            model = converted / (item_id + ".gull")
            content = model.read_bytes()
            if not content.startswith(b"GUL1") or not 12 <= len(content) <= 2 * 1024 * 1024:
                raise ValueError(f"Converted mesh is invalid: {item_id}")
            total_model_bytes += len(content)
            manifest.append({
                "id": item_id,
                "name": name,
                "description": description,
                "searchText": f"{name}。{description} {title}. {request}",
                "source": {
                    "dataset": SOURCE,
                    "revision": REVISION,
                    "assetId": asset_id,
                    "title": title,
                    "domain": domain,
                    "sha256": hashes[asset_id],
                    "omittedNonTrianglePrimitives": omitted_primitives.get(asset_id, 0),
                },
            })
        for model in converted.glob("*.gull"):
            shutil.copyfile(model, library / model.name)

    rows = originals + [[item_id, name, ""] for item_id, name, _ in by_id.values()]
    (library / "catalog.tsv").write_text("\n".join("\t".join(row) for row in rows) + "\n", encoding="utf-8")
    (library / "semantic-catalog.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"{len(manifest)} semantic entries, {len(by_id)} imported meshes, {total_model_bytes:,} bytes")


if __name__ == "__main__":
    main()
