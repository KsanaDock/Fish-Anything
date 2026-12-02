"""Export the original low-poly catch props as GLB for FishDesk's converter."""
import argparse
from math import cos, pi, sin
from pathlib import Path

import numpy as np
import trimesh


def piece(mesh, color, facets=False):
    # glTF vertex colors are linear. Pick the palette here in display RGB.
    rgb = np.asarray(color, dtype=float) / 255
    linear = np.round(255 * np.where(rgb <= .04045, rgb / 12.92, ((rgb + .055) / 1.055) ** 2.4))
    if facets:
        mesh = trimesh.Trimesh(vertices=mesh.vertices[mesh.faces].reshape(-1, 3),
                               faces=np.arange(len(mesh.faces) * 3).reshape(-1, 3), process=False)
    mesh.visual.vertex_colors = np.array([*linear, 255], dtype=np.uint8)
    return mesh


def sphere(center, scale, color, facets=True, divisions=1):
    mesh = trimesh.creation.icosphere(subdivisions=divisions)
    mesh.vertices *= scale
    mesh.apply_translation(center)
    return piece(mesh, color, facets)


def block(center, size, color, angle=0):
    mesh = trimesh.creation.box(extents=size)
    mesh.apply_transform(trimesh.transformations.rotation_matrix(angle, (0, 0, 1)))
    mesh.apply_translation(center)
    return piece(mesh, color, True)


def lathe(profile, color, segments=14, ribs=0, center=(0, 0, 0)):
    # Trimesh's profile uses (radial distance, height) and rotates around Z.
    mesh = trimesh.creation.revolve(profile, sections=segments)
    if ribs:
        x, y = mesh.vertices[:, 0], mesh.vertices[:, 1]
        angles = np.arctan2(y, x)
        factor = 1 + ribs * np.cos(5 * angles)
        mesh.vertices[:, :2] *= factor[:, None]
    mesh.apply_translation(center)
    return piece(mesh, color, True)


def tube(points, radii, color, sides=7):
    path = np.asarray(points, dtype=float)
    vertices = []
    for index, point in enumerate(path):
        direction = path[min(len(path)-1, index+1)] - path[max(0, index-1)]
        direction /= np.linalg.norm(direction)
        reference = (0, 1, 0) if abs(direction[1]) < .85 else (1, 0, 0)
        first = np.cross(direction, reference)
        first /= np.linalg.norm(first)
        second = np.cross(direction, first)
        vertices.extend(point + radii[index] * (cos(2*pi*i/sides) * first + sin(2*pi*i/sides) * second)
                        for i in range(sides))
    faces = []
    for ring in range(len(path)-1):
        for i in range(sides):
            a = ring*sides+i
            b = ring*sides+(i+1) % sides
            faces.extend(((a, b, b+sides), (a, b+sides, a+sides)))
    last = len(vertices)-sides
    for i in range(1, sides-1):
        faces.extend(((0, i+1, i), (last, last+i, last+i+1)))
    mesh = trimesh.Trimesh(vertices=vertices, faces=faces, process=False)
    mesh.fix_normals()
    return piece(mesh, color)


def fin(points, color, thickness=.026):
    outline = [(x, z) for x, z in points]
    polygon = (outline[0], outline[1], outline[2])
    verts = [(x, side, z) for side in (-thickness, thickness) for x, z in polygon]
    faces = [(0, 1, 2), (3, 5, 4), (0, 3, 4), (0, 4, 1), (1, 4, 5), (1, 5, 2), (2, 5, 3), (2, 3, 0)]
    mesh = trimesh.Trimesh(vertices=verts, faces=faces, process=False)
    mesh.fix_normals()
    return piece(mesh, color, True)


def apple():
    return [
        lathe([(0,-.39),(.23,-.423),(.45,-.29),(.54,-.04),(.51,.22),(.39,.39),(.20,.40),(0,.30)],
              (220,39,49), 15, .038),
        tube([(0,0,.30),(.015,0,.44),(.082,.01,.54)], [.043,.04,.025], (109,64,45)),
        fin([(.042,.47),(.15,.62),(.36,.56)], (58,147,71), .015),
        fin([(.062,.477),(.34,.565),(.20,.496)], (90,174,60), .018),
    ]


def burger():
    parts = [
        lathe([(0,-.37),(.38,-.37),(.53,-.31),(.57,-.20),(.53,-.15),(0,-.15)], (195,113,54), 15),
        lathe([(0,-.182),(.51,-.182),(.558,-.14),(.58,-.063),(.55,-.02),(0,-.02)], (105,53,40), 15),
        block((0,0,.004),(.83,.83,.038),(247,175,30), pi/4),
        lathe([(0,.0),(.555,.004),(.58,.016),(.575,.057),(.50,.07),(0,.07)], (73,161,57), 18, .078),
        lathe([(0,.04),(.50,.04),(.542,.064),(.53,.13),(.46,.145),(0,.145)], (221,64,55), 15),
        lathe([(0,.11),(.48,.11),(.555,.14),(.55,.23),(.477,.37),(.34,.44),(.14,.47),(0,.472)], (227,150,64), 15),
    ]
    for x,y,z in [(-.28,-.15,.413),(-.18,.15,.442),(0,-.28,.436),(.13,.16,.462),
                  (.32,.05,.419),(.21,-.18,.441),(-.09,-.064,.476),(.02,.32,.429),(-.31,.03,.422)]:
        parts.append(sphere((x,y,z),(.034,.016,.009),(248,220,160),divisions=0))
    return parts


def kettle():
    rust = (202,92,46)
    teal = (44,102,105)
    return [
        lathe([(0,-.38),(.34,-.38),(.43,-.29),(.45,-.13),(.39,.15),(.26,.33),(0,.33)], rust, 13),
        lathe([(0,.325),(.29,.325),(.293,.36),(.218,.41),(0,.43)], (237,142,68), 13),
        sphere((0,0,.461),(.067,.066,.065),teal),
        tube([(-.33,0,.151),(-.44,0,.281),(-.53,0,.330),(-.59,0,.355)], [.135,.103,.069,.051], rust, 8),
        tube([(.31,0,.20),(.49,0,.365),(.66,0,.27),(.70,0,.06),(.55,0,-.16),(.39,0,-.15)],
             [.055]*6, teal, 8),
        lathe([(0,-.39),(.345,-.39),(.375,-.375),(.40,-.328),(0,-.328)], (118,69,51), 13),
    ]


def tire():
    parts = [
        lathe([(.28,-.18),(.42,-.18),(.49,-.114),(.50,.10),(.432,.18),(.28,.18),
               (.248,.114),(.248,-.12),(.28,-.18)], (57,60,71), 20),
        lathe([(.11,-.135),(.25,-.135),(.289,-.111),(.288,.129),(.254,.151),(.11,.151),
               (.107,-.135)], (135,150,161), 15),
        lathe([(0,-.147),(.122,-.147),(.145,-.11),(.145,.12),(.122,.159),(0,.159)], (162,184,198), 12),
    ]
    for i in range(10):
        a = 2*pi*i/10
        parts.append(block((.205*cos(a),.205*sin(a),.156),(.105,.044,.022),(69,92,113),a))
        for z in (-.073,.073):
            b = a + (.09 if z > 0 else -.06)
            parts.append(block((.491*cos(b),.491*sin(b),z),
                               (.036,.14,.066),(76,81,94),b))
    transform = trimesh.transformations.rotation_matrix(pi/2,(1,0,0))
    for mesh in parts:
        mesh.apply_transform(transform)
    return parts


def ufo():
    parts = [
        lathe([(0,-.18),(.29,-.18),(.44,-.096),(.65,.03),(.61,.102),(.385,.192),(.22,.219),(0,.216)],
              (112,143,180), 15),
        lathe([(0,.168),(.27,.172),(.26,.252),(.20,.34),(.11,.385),(0,.394)], (91,222,191), 15),
        lathe([(0,-.185),(.17,-.203),(.198,-.183),(.21,-.145),(0,-.14)], (183,224,124), 12),
    ]
    for i in range(10):
        a = 2*pi*i/10
        parts.append(sphere((.55*cos(a),.55*sin(a),.035),(.065,.065,.045),
                            (255,198,72) if i%2==0 else (124,232,230),divisions=0))
    return parts


def fish_details(parts, eye_x, eye_y, eye_z):
    for side in (-1,1):
        parts.append(sphere((eye_x,side*eye_y,eye_z),(.087,.046,.076),(248,232,176)))
        parts.append(sphere((eye_x-.019,side*(eye_y+.032),eye_z+.005),(.037,.022,.041),(31,42,62)))


def blue_fish():
    parts = [
        sphere((-.08,0,0),(.55,.29,.326),(49,142,197)),
        sphere((-.092,0,-.112),(.439,.229,.242),(134,196,219)),
        fin([(.29,0),(.68,.31),(.582,-.017)], (36,103,172), .036),
        fin([(.32,0),(.585,.018),(.664,-.27)], (53,116,181), .033),
        fin([(-.249,.206),(.13,.449),(.282,.176)], (61,116,174), .053),
    ]
    fish_details(parts,-.416,.19,.086)
    return parts


def bomb_fish():
    parts = [
        sphere((-.07,0,0),(.43,.333,.369),(78,85,104)),
        sphere((-.13,0,-.111),(.333,.273,.255),(105,120,146)),
        fin([(.26,.045),(.592,.293),(.57,-.12)], (241,147,55), .046),
        lathe([(0,.294),(.14,.288),(.145,.406),(.124,.457),(0,.459)], (214,151,69), 10),
        tube([(-.04,0,.43),(-.047,0,.56),(-.164,0,.629),(-.263,-.013,.596)], [.042,.043,.035,.031], (185,114,57)),
        sphere((-.27,-.019,.597),(.071,.055,.052),(255,184,55),divisions=0),
    ]
    fish_details(parts,-.305,.223,.052)
    return parts


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    models = {"apple":apple, "burger":burger, "kettle":kettle, "tire":tire,
              "ufo":ufo, "blue-fish":blue_fish, "bomb-fish":bomb_fish}
    to_gltf = trimesh.transformations.rotation_matrix(-pi/2,(1,0,0))
    for name, create in models.items():
        parts = create()
        for mesh in parts:
            mesh.apply_transform(to_gltf)
        destination = args.output / (name + ".glb")
        destination.write_bytes(trimesh.Scene(parts).export(file_type="glb"))
        print(f"{name}: {sum(len(mesh.faces) for mesh in parts)} triangles")


if __name__ == "__main__":
    main()
