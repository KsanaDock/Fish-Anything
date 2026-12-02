"""Bake Grab3D's CC0 rice cooker (light GLB) into a colored GullSync head."""
import argparse
import hashlib
import io
import json
from pathlib import Path
import struct

import numpy as np
from PIL import Image
from scipy.sparse import coo_matrix
from scipy.sparse.csgraph import connected_components

from head_export import write


SOURCE_HASH = "89d20ac7d187fdee678fd0e4e7ec2c0519f4f7758b8730697d7b8ab10684f80f"
ROOT = Path(__file__).resolve().parents[1]
VERTEX = np.dtype([("position", "<f4", 3), ("color", "u1", 4)])


def bake_colors(uv_faces, albedo):
    # The game interpolates atlas UVs. Assign one RGB555 swatch per triangle
    # so it never interpolates through unrelated colors on the atlas.
    weights = [[1/3, 1/3, 1/3], [.7, .15, .15], [.15, .7, .15], [.15, .15, .7]]
    uv = np.einsum("sk,fkd->fsd", weights, uv_faces)
    h, w = albedo.shape[:2]
    pixels = np.floor(uv * [w, h]).astype(int)
    rgb = albedo[pixels[:, :, 1] % h, pixels[:, :, 0] % w].mean(axis=1)
    return (rgb.round().astype("u1") & 248) | 4


def smooth_enamel(points, faces, colors):
    # Baked highlights vary slightly over a single piece of enamel. Baking
    # every JPEG shade into its own swatch would split Unity's vertex normals
    # and give the shell triangular seams. Keep high-contrast markings intact.
    vertices, weld = np.unique(points.round(6), axis=0, return_inverse=True)
    welded = weld.ravel()[faces]
    edges = (welded.ravel(), np.roll(welded, 1, axis=1).ravel())
    graph = coo_matrix((np.ones(welded.size), edges), shape=(len(vertices), len(vertices)))
    count, components = connected_components(graph, directed=False)
    pieces = components[welded[:, 0]]
    for piece in range(count):
        indices = np.flatnonzero(pieces == piece)
        mid = np.median(colors[indices], axis=0)
        near = abs(colors[indices] - mid).max(axis=1) <= 32
        colors[indices[near]] = (mid.astype("u1") & 248) | 4


def build(source):
    data = source.read_bytes()
    if hashlib.sha256(data).hexdigest() != SOURCE_HASH:
        raise ValueError("Expected Grab3D's rice-cooker-light.glb (see rice-cooker.SOURCE.md).")
    json_length, = struct.unpack_from("<I", data, 12)
    gltf = json.loads(data[20:20 + json_length])
    binary = memoryview(data)[28 + json_length:]

    def view(index):
        item = gltf["bufferViews"][index]
        start = item.get("byteOffset", 0)
        return binary[start:start + item["byteLength"]]

    def accessor(index, dtype, width):
        item = gltf["accessors"][index]
        return np.frombuffer(view(item["bufferView"]), dtype).reshape(-1, width)

    surfaces = []
    for node in (n for n in gltf["nodes"] if "mesh" in n):
        primitive, = gltf["meshes"][node["mesh"]]["primitives"]
        attrs = primitive["attributes"]
        points = accessor(attrs["POSITION"], "<f4", 3).astype("f8")
        if node["name"] == "rice-cooker_lid":
            # The shipped GLB shows the lid open 95 degrees. Moving it 50
            # degrees toward the front (+Z) gives a 45-degree opening.
            angle = np.deg2rad(50)
            cs, sn = np.cos(angle), np.sin(angle)
            points = points @ np.array([[1, 0, 0], [0, cs, sn], [0, -sn, cs]])
        points += node["translation"]
        if node["name"] == "rice-cooker_body":
            body_min, body_max = points.min(0), points.max(0)
        uv = accessor(attrs["TEXCOORD_0"], "<f4", 2)
        faces = accessor(primitive["indices"], "<u2", 3)
        material = gltf["materials"][primitive["material"]]["pbrMetallicRoughness"]
        texture = gltf["textures"][material["baseColorTexture"]["index"]]
        image = gltf["images"][texture["source"]]
        with Image.open(io.BytesIO(view(image["bufferView"]))) as packed:
            colors = bake_colors(uv[faces], np.asarray(packed.convert("RGB")))
        smooth_enamel(points, faces, colors)
        corners = np.zeros(faces.size, dtype=VERTEX)
        # Convert the GLB to the same +Z-forward axes as the other heads.
        corners["position"] = points[faces[:, [0, 2, 1]].ravel()] * [-1, 1, 1]
        corners["color"][:, :3] = np.repeat(colors, 3, axis=0)
        corners["color"][:, 3] = 255
        surfaces.append(corners)

    mesh, indices = np.unique(np.concatenate(surfaces), return_inverse=True)
    # Place the neck under the bowl, independent of the hinged lid. A fitting
    # height of one bowl diameter leaves the lid projecting above the crown.
    center = (body_min + body_max) / 2
    center[1] = body_min[1]
    height = mesh["position"][:, 1].max() - center[1]
    mesh["position"] = (mesh["position"] - center) / height
    diameter = body_max[0] - body_min[0]
    anchors = np.zeros(2, dtype=VERTEX)
    anchors["position"] = np.array([[-.06, .005, -.06], [.06, .005 + diameter, .06]]) / height
    anchors["color"] = np.frombuffer(b"GFITGEND", "u1").reshape(2, 4)
    mesh = np.concatenate([mesh, anchors])
    faces = indices.astype("<i4").reshape(-1, 3)
    return mesh["position"], mesh["color"], faces


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("--output", type=Path, default=ROOT / "assets" / "rice-cooker.gull")
    args = parser.parse_args()
    vertices, colors, faces = build(args.source)
    write(args.output, vertices, colors, faces)
    print(f"{args.output}: {len(vertices):,} vertices, {len(faces):,} triangles, {args.output.stat().st_size:,} bytes")
