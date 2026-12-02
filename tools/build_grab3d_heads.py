"""Convert Grab3D's Barrel Cactus and Burger GLBs into textured-color heads."""
import argparse
from pathlib import Path

import numpy as np
from scipy.sparse import coo_matrix
from scipy.sparse.csgraph import connected_components
import trimesh

from head_export import write
from build_rice_cooker import bake_colors


ASSETS = Path(__file__).resolve().parents[1] / "assets"
VERTEX = np.dtype([("position", "<f4", 3), ("rgba", "u1", 4)])


def cactus_faces(points, faces):
    # Weld the UV seams for component identification. The mound and the two
    # pebbles end below 0.065 m. Keep the entire plant, including its low ribs.
    vertices, remap = np.unique(points.round(6), axis=0, return_inverse=True)
    welded = remap.ravel()[faces]
    edges = (welded.ravel(), np.roll(welded, 1, axis=1).ravel())
    graph = coo_matrix((np.ones(welded.size, dtype=bool), edges),
                       shape=(len(vertices), len(vertices)))
    count, labels = connected_components(graph, directed=False)
    tops = np.full(count, -np.inf)
    np.maximum.at(tops, labels, vertices[:, 1])
    return faces[tops[labels[welded[:, 0]]] > 0.065]


def build(source, kind):
    model = trimesh.load(source, force="mesh", process=False)
    points = np.asarray(model.vertices)
    faces = np.asarray(model.faces)
    if kind == "barrel-cactus":
        faces = cactus_faces(points, faces)

    uv = model.visual.uv[faces].copy()
    # trimesh exposes bottom-origin UVs. The shared baker reads top-origin UVs.
    uv[:, :, 1] = 1 - uv[:, :, 1]
    albedo = np.asarray(model.visual.material.baseColorTexture.convert("RGB"))
    colors = bake_colors(uv, albedo)

    corners = np.empty(faces.size, dtype=VERTEX)
    # Mirror from glTF into Unity and reverse the winding to match the game.
    positions = points[faces[:, [0, 2, 1]].ravel()] * [-1, 1, 1]
    low, high = positions.min(axis=0), positions.max(axis=0)
    center = (low + high) * 0.5
    center[1] = low[1]
    corners["position"] = (positions - center) / (high[1] - low[1])
    corners["rgba"][:, :3] = np.repeat(colors, 3, axis=0)
    corners["rgba"][:, 3] = 255
    vertices, indices = np.unique(corners, return_inverse=True)
    return vertices["position"], vertices["rgba"], indices.reshape(-1, 3)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("kind", choices=("barrel-cactus", "burger"))
    parser.add_argument("source", type=Path)
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    output = args.output or ASSETS / f"{args.kind}.gull"
    vertices, colors, faces = build(args.source, args.kind)
    write(output, vertices, colors, faces)
    print(f"{output}: {len(vertices):,} vertices, {len(faces):,} triangles, {output.stat().st_size:,} bytes")


if __name__ == "__main__":
    main()
