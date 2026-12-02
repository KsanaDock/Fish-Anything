"""Shared GUL1 head mesh writer and offscreen preview renderer for head build scripts."""
import struct
import numpy as np


def write(path, v, c, f):
    packed = np.zeros(len(v), dtype=[("pos", "<f4", 3), ("color", "u1", 4)])
    packed["pos"], packed["color"] = v, c
    path.write_bytes(struct.pack("<4sii", b"GUL1", len(v), f.size) + packed.tobytes() + f.astype("<i4").tobytes())


def render(path, v, c, f):
    """Render the actual mesh through an offscreen depth buffer, for art review."""
    import moderngl
    from PIL import Image
    ctx = moderngl.create_standalone_context()
    prog = ctx.program(vertex_shader='''#version 330
    uniform mat3 view; in vec3 pos; in vec3 normal; in vec3 color;
    out vec3 N;out vec3 base;
    void main(){
        vec3 p=view*(pos-vec3(0,.5,0)); gl_Position=vec4(-1.78*p.x,1.78*p.y,-.8*p.z,1);
        N=view*normal;base=color;
    }''', fragment_shader='''#version 330
    in vec3 N;in vec3 base;out vec4 frag;
    void main(){
        vec3 n=normalize(N);vec3 k=normalize(vec3(.45,.76,.81));
        float key=dot(k,n);float fill=dot(normalize(vec3(-.55,.14,.77)),n);
        float value=.70+.29*max(key,0)+.13*max(fill,0);
        float spec=pow(max(0,dot(n,normalize(k+vec3(0,0,1)))),24);
        frag=vec4(base*value+vec3(.09)*spec,1);
    }''')
    prog['view'].write(np.eye(3, dtype='f4').tobytes())
    normals = np.zeros_like(v)
    tri = v[f]
    cross = np.cross(tri[:, 1] - tri[:, 0], tri[:, 2] - tri[:, 0])
    for col in (0, 1, 2):
        np.add.at(normals, f[:, col], cross)
    normals /= np.maximum(1e-9, np.linalg.norm(normals, axis=1, keepdims=True))
    data = np.column_stack((v, normals, c[:, :3] / 255)).astype('f4')
    vao = ctx.vertex_array(prog, [(ctx.buffer(data.tobytes()), '3f 3f 3f', 'pos', 'normal', 'color')],
                           ctx.buffer(f.astype('i4').tobytes()), index_element_size=4)
    target = ctx.simple_framebuffer((900, 900), components=3)
    target.use()
    target.clear(.804, .876, .933)
    ctx.enable(moderngl.DEPTH_TEST)
    vao.render()
    img = Image.frombytes('RGB', (900, 900), target.read(components=3, alignment=1)).transpose(Image.Transpose.FLIP_TOP_BOTTOM)
    img.resize((600, 600), Image.Resampling.LANCZOS).save(path)
