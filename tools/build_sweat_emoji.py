"""Convert Jeremy Edelblut's 3moji Grinning Face with Sweat to a GullSync head.

Pass the pinned GLB listed in assets/sweat-emoji.SOURCE.md. Requires trimesh,
NumPy, SciPy and Pillow. Optional preview rendering also requires ModernGL.
"""

import argparse
import hashlib
from pathlib import Path

import numpy as np
import trimesh

from head_export import render, write

ROOT = Path(__file__).resolve().parents[1]
SOURCE_SHA256 = "2e75e9a3f4de815f3f370aef42b9f690f133438fc4369e35544e2074a0652187"
VERTEX = np.dtype([("position", "<f4", 3), ("rgba", "u1", 4)])


def expression_details(radius):
    """Round worried brows and a curved lower tooth plate, following the globe."""
    unit = trimesh.creation.uv_sphere(radius=1, count=[20, 32])
    u, v, depth = unit.vertices.T
    parts = []
    for side in (-1, 1):
        x = side * (.36 + .17 * u)
        y = .35 + .14 * ((1 - u) / 2) ** 2 + .035 * v
        z = np.sqrt(radius**2 - x*x - y*y) + .014 + .031 * depth
        faces = unit.faces if side == 1 else unit.faces[:, ::-1]
        parts.append((np.column_stack((x, y, z)), faces, [63, 43, 30]))
    x = .405 * u
    y = -.36 + .18 * u**2 + .092 * v
    z = np.sqrt(radius**2 - x*x - y*y) - .049 + .024 * depth
    parts.append((np.column_stack((x, y, z)), unit.faces, [248, 236, 215]))
    return parts


def convert(source):
    if hashlib.sha256(source.read_bytes()).hexdigest() != SOURCE_SHA256:
        raise ValueError("Expected the pinned 3moji GLB (see sweat-emoji.SOURCE.md).")
    model = trimesh.load(source, force="mesh", process=False)
    points = np.array(model.vertices)
    faces = np.asarray(model.faces)
    center_uv = model.visual.uv[faces].mean(axis=1)
    colors = model.visual.material.to_color(center_uv)[:, :3].copy()
    radius = model.vertices[:, 0].max()
    normal_groups = np.asarray(model.vertex_normals)

    # The blue swatch belongs solely to the separate drop in the source atlas.
    drop_faces = colors[:, 2] > colors[:, 0]
    drop_vertices = np.unique(faces[drop_faces])
    drop = points[drop_vertices]
    pivot = (drop.min(0) + drop.max(0)) / 2
    points[drop_vertices] = (drop - pivot) * 1.20 + pivot + [.04, 0, -.07]
    colors[drop_faces] = [65, 189, 249]
    dark = (colors == 0).all(axis=1)
    eye_vertices = np.unique(faces[dark & (points[faces].mean(axis=1)[:, 1] > 0)])
    eyes = points[eye_vertices]
    eye_y = .10 + .49 * (eyes[:, 1] - .10)
    points[eye_vertices, 2] = np.sqrt(eyes[:, 2]**2 + eyes[:, 1]**2 - eye_y**2)
    points[eye_vertices, 1] = eye_y
    colors[dark] = [45, 29, 28]
    # Replace the baked gold gradient with one gold swatch. The game shades
    # the curved cheek itself; discrete atlas colors produce jagged bands.
    gold = (colors[:, 0] > 220) & (colors[:, 2] < 80)
    colors[gold] = [255, 196, 35]
    for vertices, triangles, color in expression_details(radius):
        faces = np.vstack((faces, triangles + len(points)))
        points = np.vstack((points, vertices))
        colors = np.vstack((colors, np.tile(np.uint8(color), (len(triangles), 1))))
        # These added surfaces are smooth; only source geometry needs normal splits.
        normal_groups = np.vstack((normal_groups, np.zeros_like(vertices)))

    # Shorten the grin, raise the V-shaped middle of its top edge, and keep
    # the shell, tooth line and interior on their respective curved surfaces.
    x, y, z = points.T
    mouth = np.exp(-((y + .25) / .43) ** 4 - (x / .65) ** 4)
    front = np.clip((z - .22) / .22, 0, 1)
    center_lip = .12 * np.exp(-(x / .235) ** 2 - ((y + .155) / .18) ** 2)
    raised_y = y + (center_lip - .32 * (y + .22) * mouth) * front
    points[:, 2] = np.where(front > 0, np.sqrt(np.maximum(0, z*z + y*y - raised_y**2)), z)
    points[:, 1] = raised_y

    # Original globe diameter defines the anatomical scale; +Z faces forward.
    points *= [-1 / (2 * radius), 1 / (2 * radius), 1 / (2 * radius)]
    points[:, 1] += .5
    corner_indices = faces[:, [0, 2, 1]].ravel()
    corners = np.empty(faces.size, dtype=VERTEX)
    corners["position"] = points[corner_indices]
    # One atlas texel per triangle avoids interpolating unrelated RGB555 cells.
    corners["rgba"][:, :3] = np.repeat((colors & 248) | 4, 3, axis=0)
    corners["rgba"][:, 3] = 255
    # GUL1 recalculates normals in the game. Preserve the artist's splits at
    # the edges of the open mouth; welding those creates dark cheek triangles.
    normals = np.round(normal_groups[corner_indices], decimals=5)
    weld_key = np.column_stack((corners["position"], corners["rgba"], normals))
    _, first, indices = np.unique(weld_key, axis=0, return_index=True, return_inverse=True)
    mesh = corners[first]
    # Fit the globe around the neck joint, independently of its asymmetric drop.
    markers = np.zeros(2, dtype=VERTEX)
    markers["position"] = [[-.42, .04, -.42], [.42, .96, .42]]
    markers["rgba"] = np.frombuffer(b"GFITGEND", dtype="u1").reshape(2, 4)
    mesh = np.concatenate([mesh, markers])
    return mesh["position"], mesh["rgba"], indices.reshape(-1, 3)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("--output", type=Path, default=ROOT / "assets/sweat-emoji.gull")
    parser.add_argument("--preview-dir", type=Path)
    args = parser.parse_args()
    vertices, colors, faces = convert(args.source)
    write(args.output, vertices, colors, faces)
    print(f"{len(vertices):,} vertices, {len(faces):,} triangles, {args.output.stat().st_size:,} bytes")
    if args.preview_dir:
        args.preview_dir.mkdir(parents=True, exist_ok=True)
        render(args.preview_dir / "sweat-emoji-front.png", vertices, colors, faces)
        rear = vertices * np.array([-1, 1, -1], dtype=np.float32)
        render(args.preview_dir / "sweat-emoji-rear.png", rear, colors, faces)


if __name__ == "__main__":
    main()
