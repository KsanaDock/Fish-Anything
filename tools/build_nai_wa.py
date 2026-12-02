"""Build the yellow laughing Nai Wa head from parametric surfaces.

Requires NumPy and SciPy. No downloaded assets or rig data are needed.
"""

import argparse
import hashlib
import math
from pathlib import Path
import struct

import numpy as np
from scipy.interpolate import PchipInterpolator

ROOT = Path(__file__).resolve().parents[1]
GOLD = "#ffcf52"
vertices, colors, triangles = [], [], []
vertex_index = {}


def add_vertex(position, color):
    point = tuple(np.around(position, 7))
    key = (point, color)
    if key not in vertex_index:
        vertex_index[key] = len(vertices)
        vertices.append(point)
        colors.append([int(color[i : i + 2], 16) for i in (1, 3, 5)] + [255])
    return vertex_index[key]


def triangle(p, q, r, color, reverse=False):
    if np.linalg.norm(np.cross(q - p, r - p)) < 1e-9:
        return
    indices = [add_vertex(v, color) for v in (p, q, r)]
    triangles.append(indices[::-1] if reverse else indices)


def quad(a, b, c, d, color, reverse=False):
    triangle(a, b, c, color, reverse)
    triangle(a, c, d, color, reverse)


# Interpolate squared radii for rounded ends. The back slopes into the wearer's neck.
sections = np.array(
    [
        (0, 0.190, 0.187, -0.04),
        (0.018, 0.251, 0.226, -0.046),
        (0.060, 0.301, 0.265, -0.054),
        (0.130, 0.331, 0.294, -0.058),
        (0.230, 0.356, 0.315, -0.054),
        (0.360, 0.384, 0.344, -0.038),
        (0.500, 0.407, 0.367, -0.020),
        (0.660, 0.422, 0.382, -0.004),
        (0.760, 0.416, 0.378, -0.001),
        (0.850, 0.383, 0.350, -0.005),
        (0.915, 0.324, 0.295, -0.014),
        (0.958, 0.251, 0.227, -0.018),
        (0.982, 0.175, 0.157, -0.022),
        (1, 0, 0, -0.027),
    ]
)
x_radius = PchipInterpolator(sections[:, 0], sections[:, 1] ** 2)
z_radius = PchipInterpolator(sections[:, 0], sections[:, 2] ** 2)
axis_depth = PchipInterpolator(sections[:, 0], sections[:, 3])
mouth_angle = 0.825


def mouth_limits(angle):
    t = min(abs(angle / mouth_angle), 1)
    span = max(0, 1 - t * t)
    # A high, nearly level upper gumline curves down at the corners.
    corner = 0.559 + 0.013 * math.sin(2 * angle) * math.exp(
        -(((abs(angle) - 0.65) / 0.6) ** 2)
    )
    top = corner + 0.061 * span**0.63
    bottom = corner - 0.356 * span**0.82
    return top, bottom


def shell(angle, y):
    x = math.sqrt(max(0, float(x_radius(y)))) * math.sin(angle)
    z = float(axis_depth(y)) + math.sqrt(max(0, float(z_radius(y)))) * math.cos(angle)
    top, bot = mouth_limits(angle)
    # The muzzle and chin push forward together. Keep the cheek corners pinched.
    front = max(0, math.cos(angle)) ** 4
    muzzle = 0.038 * math.exp(-(((y - 0.61) / 0.13) ** 2))
    chin = 0.041 * math.exp(-(((y - 0.21) / 0.13) ** 2))
    lip = 0.019 * max(
        math.exp(-(((y - top) / 0.041) ** 2)), math.exp(-(((y - bot) / 0.035) ** 2))
    )
    if abs(angle) > mouth_angle:
        lip *= math.exp(-(((abs(angle) - mouth_angle) / 0.2) ** 2))
    z += front * (muzzle + chin + lip)
    return np.array([x, y, z])


def build_shell():
    angles = np.concatenate(
        [
            np.linspace(-math.pi, -mouth_angle, 37)[:-1],
            np.linspace(-mouth_angle, mouth_angle, 49)[:-1],
            np.linspace(mouth_angle, math.pi, 37),
        ]
    )
    for roof in (False, True):
        count = 27 if roof else 21
        columns = []
        for a in angles:
            top, bottom = mouth_limits(a)
            y0, y1 = (top, 1) if roof else (0, bottom)
            columns.append(
                [
                    shell(
                        a, y0 + (y1 - y0) * (math.sin(t * math.pi / 2) if roof else t)
                    )
                    for t in np.linspace(0, 1, count + 1)
                ]
            )
        for l, r in zip(columns[:-1], columns[1:]):
            for k in range(count):
                quad(l[k], r[k], r[k + 1], l[k + 1], GOLD)
    # Solid underside, curved cheeks and a smooth occiput when viewed from behind.
    bottom_center = np.array([0, 0, float(axis_depth(0))])
    for a, b in zip(angles[:-1], angles[1:]):
        triangle(bottom_center, shell(b, 0), shell(a, 0), GOLD)


def build_mouth():
    angles = np.linspace(-mouth_angle, mouth_angle, 49)
    edge = np.array(
        [shell(a, mouth_limits(a)[0]) for a in angles]
        + [shell(a, mouth_limits(a)[1]) for a in angles[-2:0:-1]]
    )
    # Traverse the rim like an actual opening and recede towards a deep throat.
    # The lip and inner gum are separate surfaces, visible from 3/4 view.
    center = np.array([0, 0.443, 0])
    rings = [edge]
    bands = [
        (0.998, 0.999, 0.007, "#efb13f"),
        (0.990, 0.983, 0.016, "#cd893c"),
        (0.981, 0.969, 0.027, "#975445"),
        (0.961, 0.945, 0.042, "#6e4039"),
        (0.934, 0.916, 0.078, "#452b2b"),
        (0.873, 0.863, 0.130, "#352429"),
        (0.762, 0.731, 0.175, "#2a1d21"),
        (0.583, 0.601, 0.206, "#2a1d21"),
        (0.321, 0.349, 0.223, "#2a1d21"),
    ]
    for xs, ys, depth, color in bands:
        inner = (edge - center) * [xs, ys, 1] + center
        inner[:, 2] -= depth
        for i in range(len(inner)):
            j = (i + 1) % len(inner)
            quad(rings[-1][i], inner[i], inner[j], rings[-1][j], color)
        rings.append(inner)
    floor = np.array([0, 0.417, 0.093])
    for i in range(len(edge)):
        triangle(rings[-1][i], floor, rings[-1][(i + 1) % len(edge)], "#2a1d21")


def oval(center, radius, color, orientation=None, rounding=1, h=15, n=30):
    center = np.array(center)
    rot = np.eye(3) if orientation is None else orientation

    def power(v):
        return math.copysign(abs(v) ** rounding, v)

    grids = []
    for lat in np.linspace(-math.pi / 2, math.pi / 2, h + 1):
        row = []
        for ang in np.arange(n) * 2 * math.pi / n:
            v = (
                np.array(
                    [
                        power(math.cos(lat)) * power(math.sin(ang)),
                        power(math.sin(lat)),
                        power(math.cos(lat)) * power(math.cos(ang)),
                    ]
                )
                * radius
            )
            row.append(center + rot @ v)
        grids.append(row)
    for lower, upper in zip(grids[:-1], grids[1:]):
        for i in range(n):
            j = (i + 1) % n
            quad(lower[i], lower[j], upper[j], upper[i], color)


def eye_basis(angle):
    n = np.array([math.sin(angle) * 0.91, 0.092, math.cos(angle)])
    n /= np.linalg.norm(n)
    u = np.cross([0, 1, 0], n)
    u /= np.linalg.norm(u)
    return np.array([u, np.cross(n, u), n]).T


def build_eyes():
    for side in (-1, 1):
        a = side * 0.722
        y = 0.774 + side * 0.003
        center = shell(a, y)
        basis = eye_basis(a)

        def eye_ring(frac, z):
            points = []
            for phi in np.arange(64) * 2 * math.pi / 64:
                tangent = center + basis @ np.array(
                    [frac * 0.106 * math.cos(phi), frac * 0.101 * math.sin(phi), 0]
                )
                # Attach every point of the outer socket to the curved head.
                # A flat rim here would float above the temple on a rear view.
                low, high = -0.16, 0.10
                for _ in range(16):
                    offset = (low + high) / 2
                    x, yy, zz = tangent + offset * basis[:, 2]
                    rx = math.sqrt(max(0, float(x_radius(yy))))
                    if abs(x) >= rx or zz > shell(math.asin(x / rx), yy)[2]:
                        high = offset
                    else:
                        low = offset
                follow = min(1, max(0, (frac - 0.45) / 0.55))
                points.append(
                    tangent + (z * 0.82 + (low + high) / 2 * follow) * basis[:, 2]
                )
            return points

        # Reference eyes have an olive-green periphery, a lime/sage iris and a
        # large round black pupil. No exposed white sclera or raised eye stalk.
        spec = [
            (1.16, -0.021, GOLD),
            (1.075, 0.000, GOLD),
            (1.005, 0.012, "#ecd05b"),
            (0.967, 0.019, "#b1bc53"),
            (0.922, 0.024, "#93aa4e"),
            (0.86, 0.032, "#98b957"),
            (0.78, 0.041, "#9dc363"),
            (0.70, 0.048, "#9dc363"),
            (0.60, 0.0535, "#9dc363"),
            (0.515, 0.0578, "#9dc363"),
            (0.490, 0.0588, "#577844"),
            (0.460, 0.0598, "#18271d"),
            (0.41, 0.061, "#101a13"),
            (0.27, 0.063, "#101a13"),
            (0.0, 0.064, "#101a13"),
        ]
        prev = eye_ring(*spec[0][:2])
        for frac, z, color in spec[1:]:
            curr = eye_ring(frac, z)
            for i in range(64):
                j = (i + 1) % 64
                quad(prev[i], prev[j], curr[j], curr[i], color)
            prev = curr
        # A barely visible catchlight preserves the reference's deadpan round gaze.
        oval(
            center + basis @ [-0.013, 0.020, 0.0516],
            [0.006, 0.005, 0.0018],
            "#52614a",
            basis,
            h=8,
            n=14,
        )


def build_teeth():
    # The characteristic human-looking upper teeth follow the roof, high inside
    # the opening. Expose only a short line of enamel and round the incisors.
    for a in np.linspace(-0.64, 0.64, 9):
        top, _ = mouth_limits(a)
        p = shell(a, top)
        basis = eye_basis(a)
        w = 0.035 * (1 - 0.13 * abs(a))
        oval(
            p + [0, 0.0009 + 0.003 * math.sin(12 * a), -0.051],
            [w, 0.035 + 0.004 * math.cos(5 * a), 0.026],
            "#efdfc6",
            basis,
            0.76,
        )
    for a in np.linspace(-0.34, 0.34, 5):
        _, bottom = mouth_limits(a)
        p = shell(a, bottom)
        oval(
            p + [0, 0.002, -0.047], [0.028, 0.025, 0.021], "#e2c5ab", eye_basis(a), 0.83
        )
    # The tongue sits below the throat; the upper gum can be seen from below.
    oval([0, 0.233, 0.219], [0.144, 0.035, 0.058], "#9e6460", rounding=0.93)


def write_mesh(path):
    points = np.asarray(vertices, dtype=float)
    # Normalize in every axis with the same scale. The center of the bounds is
    # the attachment axis; the base is y=0 and faces point toward +Z.
    lo, hi = points.min(axis=0), points.max(axis=0)
    points = (points - [(lo[0] + hi[0]) / 2, lo[1], (lo[2] + hi[2]) / 2]) / (
        hi[1] - lo[1]
    )
    faces = np.asarray(triangles, dtype="<i4")
    data = np.empty(len(points), dtype=[("p", "<f4", 3), ("c", "u1", 4)])
    data["p"] = points
    data["c"] = colors
    assert len(points) < 65000 and faces.size <= 300000
    assert np.isfinite(points).all()
    tris = data["c"][faces]
    assert np.all(tris[:, 0] == tris[:, 1]) and np.all(tris[:, 1] == tris[:, 2])
    blob = (
        struct.pack("<4sii", b"GUL1", len(points), faces.size)
        + data.tobytes()
        + faces.tobytes()
    )
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(blob)
    print(
        f"{path.name}  {len(points)} vertices, {len(faces)} triangles, {len(blob)} bytes"
    )
    print(hashlib.sha256(blob).hexdigest())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=ROOT / "assets" / "nai-wa.gull")
    args = parser.parse_args()
    build_shell()
    build_mouth()
    build_eyes()
    build_teeth()
    write_mesh(args.output)
