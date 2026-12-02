"""Convert the user's textured Tripo clown to a GullSync head."""
import argparse
import hashlib
from pathlib import Path

import numpy as np
import trimesh

from build_alien_cat import VERTEX
from head_export import write


ROOT = Path(__file__).resolve().parents[1]
SOURCE_HASH = "cbf1d9da86ad31810f612a8508f0246d2e081fa45ac86699f7e3286ac40539ee"


def bake_makeup(triangles, image):
    # The face print crosses the original triangle boundaries at the eyes,
    # cheeks and hairline. Subdivide those boundaries in the original UVs.
    # Five swatches represent the flat paint in the source atlas without
    # introducing hard normals for small changes in its JPEG colors.
    palette = np.array([[252,252,252], [228,4,4], [236,44,60],
                        [60,44,108], [52,28,60]], dtype="i2")
    weights = [[1/3,1/3,1/3], [.94,.03,.03], [.03,.94,.03], [.03,.03,.94],
               [.48,.48,.04], [.04,.48,.48], [.48,.04,.48]]
    positions, colors = [], []
    for depth in range(4):
        sample_uv = np.einsum("sk,nkd->nsd", weights, triangles[:, :, 3:])
        h, w = image.shape[:2]
        pixel = np.floor(sample_uv * [w, h]).astype(int)
        samples = image[pixel[:, :, 1] % h, pixel[:, :, 0] % w].astype("f4")
        delta = samples[:, :, None, :] - palette
        swatches = (delta * delta).sum(axis=-1).argmin(axis=-1)
        # Refine only substantial color changes. The ivory face next to a
        # red curl gets fine triangles while each solid red curl stays smooth.
        span = np.ptp(palette[swatches], axis=1).max(axis=1)
        split = (span > 65) & (depth < 3)
        rgb = np.median(samples[~split], axis=1)
        closest = ((rgb[:, None, :] - palette)**2).sum(axis=-1).argmin(axis=-1)
        positions.append(triangles[~split, :, :3])
        colors.append(palette[closest].astype("u1"))
        if not np.any(split):
            break
        a, b, c = triangles[split].transpose(1, 0, 2)
        ab, bc, ca = (a + b) / 2, (b + c) / 2, (c + a) / 2
        triangles = np.concatenate([np.stack(t, axis=1) for t in
                                    [(a, ab, ca), (ab, b, bc), (ca, bc, c), (ab, bc, ca)]])
    return np.concatenate(positions), np.concatenate(colors)


def build(source):
    if hashlib.sha256(source.read_bytes()).hexdigest() != SOURCE_HASH:
        raise ValueError("Expected the original Tripo clown GLB (see clown.SOURCE.md).")
    model = trimesh.load(source, force="mesh", process=False)
    points = np.asarray(model.vertices).copy()
    faces = np.asarray(model.faces)
    uv = model.visual.uv.copy()
    uv[:, 1] = 1 - uv[:, 1]  # trimesh uses lower-left texture coordinates.
    image = np.asarray(model.visual.material.baseColorTexture.convert("RGB"))

    # Collapse the white display peg into a short, closed collar insert.
    # Keep the original chin, hair and expression exactly where they join.
    chin = .089
    points[:, 1] = np.where(points[:, 1] < chin, chin + (points[:, 1] - chin) * .16,
                            points[:, 1])
    # The GLB faces +X. Its short white neck is centered at X = -0.084.
    height = points[:, 1].max() - points[:, 1].min()
    origin = [-.084, points[:, 1].min(), 0]
    def to_game(p):
        return ((p - origin) / height)[:, [2, 1, 0]]

    triangles, colors = bake_makeup(np.column_stack([to_game(points), uv])[faces], image)
    corners = np.zeros(len(triangles) * 3, dtype=VERTEX)
    corners["position"] = triangles[:, [0, 2, 1]].reshape(-1, 3)
    corners["rgba"][:, :3] = np.repeat(colors, 3, axis=0)
    corners["rgba"][:, 3] = 255
    mesh, indices = np.unique(corners, return_inverse=True)
    anchors = np.zeros(2, dtype=VERTEX)
    anchors["position"] = to_game(np.array([[-.325, chin, -.25], [.157, .755, .25]]))
    anchors["rgba"] = np.frombuffer(b"GFITGEND", "u1").reshape(2, 4)
    mesh = np.concatenate([mesh, anchors])
    return mesh["position"], mesh["rgba"], indices.reshape(-1, 3).astype("<i4")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("--output", type=Path, default=ROOT / "assets" / "clown.gull")
    args = parser.parse_args()
    vertices, colors, faces = build(args.source)
    write(args.output, vertices, colors, faces)
    print(f"{args.output}: {len(vertices):,} vertices, {len(faces):,} triangles, {args.output.stat().st_size:,} bytes")
