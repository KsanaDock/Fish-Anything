"""Convert jinwoobox's original alien-cat-meme.zip to a colored GullSync head.

Usage: python tools/build_alien_cat.py alien-cat-meme.zip --output assets/alien-cat.gull
Dependencies: NumPy, SciPy, Pillow. A preview also requires ModernGL.
"""
import argparse
import io
import json
from pathlib import Path
import struct
from zipfile import ZipFile

import numpy as np
from PIL import Image
from scipy.spatial import cKDTree

VERTEX = np.dtype([("position", "<f4", 3), ("rgba", "u1", 4)])


def read_original(path):
    """This export has one identity node, one indexed surface and embedded JPEGs."""
    with ZipFile(path) as archive:
        data = archive.read("source/model.glb")
    if data[:4] != b"glTF" or struct.unpack_from("<I", data, 4)[0] != 2:
        raise ValueError("Expected the original glTF 2 model.")
    json_length = struct.unpack_from("<I", data, 12)[0]
    gltf = json.loads(data[20:20 + json_length])
    binary = memoryview(data)[28 + json_length:]

    def view(index):
        item = gltf["bufferViews"][index]
        start = item.get("byteOffset", 0)
        return binary[start:start + item["byteLength"]]

    def accessor(index, dtype, width):
        item = gltf["accessors"][index]
        expected = {"<f4": 5126, "<u4": 5125}[dtype]
        if item["componentType"] != expected or item["type"] != {1: "SCALAR", 2: "VEC2", 3: "VEC3"}[width]:
            raise ValueError("Unexpected accessor format.")
        return np.frombuffer(view(item["bufferView"]), dtype, count=item["count"] * width,
                             offset=item.get("byteOffset", 0)).reshape(-1, width)

    primitive = gltf["meshes"][0]["primitives"][0]
    attributes = primitive["attributes"]
    points = accessor(attributes["POSITION"], "<f4", 3)
    texcoords = accessor(attributes["TEXCOORD_0"], "<f4", 2)
    faces = accessor(primitive["indices"], "<u4", 1).reshape(-1, 3)
    material = gltf["materials"][primitive["material"]]["pbrMetallicRoughness"]
    texture = gltf["textures"][material["baseColorTexture"]["index"]]
    image = gltf["images"][texture["source"]]
    with Image.open(io.BytesIO(view(image["bufferView"]))) as packed:
        albedo = np.asarray(packed.convert("RGB"))
    return points, texcoords, faces, albedo


def simplify(points, faces, spacing):
    # Voxel clustering keeps a useful density even on flat, texture-rich cheeks.
    # Allocate finer vertical spacing to the two narrow, dark eyelids.
    grid = points.copy()
    grid[:, 1] += .065 * np.tanh((points[:, 1] + .15) / .09)
    _, labels = np.unique(np.floor(grid / spacing).astype(np.int32), axis=0, return_inverse=True)
    labels = labels.ravel()
    count = np.bincount(labels)
    reduced = np.column_stack([np.bincount(labels, weights=v) / count for v in points.T])
    tris = labels[faces]
    a, b, c = tris.T
    tris = tris[(a != b) & (b != c) & (a != c)]
    _, keep = np.unique(np.sort(tris, axis=1), axis=0, return_index=True)
    return reduced, tris[np.sort(keep)]


class TextureSampler:
    def __init__(self, points, uvs, faces, texture):
        self.tris = points[faces]
        self.uvs = uvs[faces]
        self.tree = cKDTree(self.tris.mean(axis=1))
        self.texture = texture

    def sample(self, xyz):
        # Project each low-resolution sample back onto the high-resolution
        # surface before sampling UVs, so UV islands never blend across seams.
        _, index = self.tree.query(xyz, workers=-1)
        a, b, c = self.tris[index].transpose(1, 0, 2)
        ab, ac, delta = b-a, c-a, xyz-a
        dot = lambda x, y: np.einsum("ij,ij->i", x, y)
        aa, bb, cc = dot(ab,ab), dot(ab,ac), dot(ac,ac)
        du, dv = dot(delta, ab), dot(delta, ac)
        denom = np.maximum(aa*cc-bb*bb, 1e-24)
        u = (cc*du-bb*dv) / denom
        v = (aa*dv-bb*du) / denom
        weights = np.clip(np.column_stack([1-u-v, u, v]), 0, 1)
        weights /= weights.sum(axis=1,keepdims=True)
        uv = np.einsum("ij,ijk->ik", weights, self.uvs[index])
        height, width = self.texture.shape[:2]
        px = np.floor(uv * [width, height]).astype(int)
        return self.texture[px[:, 1] % height, px[:, 0] % width]

    def colors(self, triangles):
        weighted_points = [[1/3,1/3,1/3], [.70,.15,.15], [.15,.70,.15], [.15,.15,.70]]
        samples = [self.sample(np.einsum("i,nij->nj", w, triangles)) for w in weighted_points]
        # GullSync shades the mesh using a point-filtered RGB555 atlas. A single
        # texel for each face avoids unrelated colors along interpolated UVs.
        return (np.mean(samples,axis=0).round().astype(np.uint8) & 248) | 4


def make_head(points, faces, sampler, spacing):
    vertices, faces = simplify(points, faces, spacing)
    colors = sampler.colors(vertices[faces])
    low, high = points.min(axis=0), points.max(axis=0)
    center = (low + high) / 2
    center[1] = low[1]

    def to_game(p):
        # Face +Z, Y up. Mirror X and reverse winding for Unity's handedness.
        return ((p-center) * [-1,1,1]) / (high[1]-low[1])

    corners = np.empty(faces.size, dtype=VERTEX)
    corners["position"] = to_game(vertices)[faces[:, [0,2,1]].ravel()]
    corners["rgba"][:, :3] = np.repeat(colors, 3, axis=0)
    corners["rgba"][:, 3] = 255
    mesh, indices = np.unique(corners, return_inverse=True)
    # Chin-to-crown anatomical fitting box. The antennae extend freely above it.
    anchors = to_game(np.array([[-.58,-.90,-.56],[.58,.47,.56]]))
    markers = np.zeros(2, dtype=VERTEX)
    markers["position"] = [anchors.min(axis=0), anchors.max(axis=0)]
    markers["rgba"] = np.frombuffer(b"GFITGEND", np.uint8).reshape(2, 4)
    return np.concatenate([mesh,markers]), indices.astype("<i4").reshape(-1, 3)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("source", type=Path)
    p.add_argument("--output", type=Path, default=Path(__file__).resolve().parents[1]/"assets/alien-cat.gull")
    p.add_argument("--preview", type=Path)
    args = p.parse_args()
    points, uvs, faces, texture = read_original(args.source)
    sampler = TextureSampler(points, uvs, faces, texture)
    for spacing in (.023, .0245, .026, .028, .030, .033):
        mesh, indices = make_head(points, faces, sampler, spacing)
        packet = struct.pack("<4sii", b"GUL1", len(mesh), indices.size) + mesh.tobytes() + indices.tobytes()
        if len(mesh) <= 65000 and indices.size <= 300000 and len(packet) + 4 <= 2*1024**2:
            break
    else:
        raise RuntimeError("Mesh exceeds game limits.")
    args.output.write_bytes(packet)
    print(f"{len(faces):,} -> {len(indices):,} triangles, {len(mesh):,} vertices, {len(packet):,} bytes")
    if args.preview:
        from head_export import render
        render(args.preview, mesh["position"], mesh["rgba"], indices)


if __name__ == "__main__":
    main()
