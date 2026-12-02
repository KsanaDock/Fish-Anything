using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Web.Script.Serialization;
using JsonObject = System.Collections.Generic.Dictionary<string, object>;

namespace FishDesk
{
    // Read only the static, embedded geometry in the selected glTF scene.
    // No URI resolution, script execution, temporary images or native importers.
    internal sealed class GlbModel : IDisposable
    {
        const int MaxInputVertices = 1200000;
        const int MaxInputIndices = 3600000;
        readonly byte[] file;
        readonly int bin, binLength;
        readonly JsonObject doc;
        readonly List<Vector3> points = new List<Vector3>();
        readonly List<Color> colors = new List<Color>();
        readonly List<int> indices = new List<int>();
        readonly Dictionary<int, Bitmap> images = new Dictionary<int, Bitmap>();
        int nodeVisits;

        static void Require(bool ok, string error) { if (!ok) throw new InvalidDataException(error); }
        static int Int(JsonObject d, string key, int fallback = -1) { return d.ContainsKey(key) ? Convert.ToInt32(d[key]) : fallback; }
        static object[] ArrayOf(JsonObject d, string key) { return (object[])d[key]; }
        JsonObject At(string key, int index) { return (JsonObject)ArrayOf(doc, key)[index]; }
        static float[] Numbers(JsonObject d, string key, params float[] defaults)
        {
            if (!d.ContainsKey(key)) return defaults;
            float[] values = Array.ConvertAll(ArrayOf(d, key), Convert.ToSingle);
            Require(values.Length == defaults.Length && values.All(Finite), "GLB 数值无效");
            return values;
        }
        static bool Finite(float v) { return !float.IsInfinity(v) && !float.IsNaN(v); }

        GlbModel(byte[] data)
        {
            file = data;
            Require(file.Length >= 28 && BitConverter.ToUInt32(file,0) == 0x46546c67 && BitConverter.ToUInt32(file,4) == 2
                && BitConverter.ToUInt32(file,8) == file.Length, "请选择完整的 glTF 2.0 二进制 .glb 文件");
            int jsonLength = BitConverter.ToInt32(file,12);
            Require(jsonLength > 0 && jsonLength <= 8 * 1024 * 1024 && jsonLength <= file.Length - 28 &&
                BitConverter.ToUInt32(file,16) == 0x4e4f534a, "GLB 缺少 JSON 场景");
            var json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
            doc = (JsonObject)json.DeserializeObject(System.Text.Encoding.UTF8.GetString(file,20,jsonLength).TrimEnd(' ', '\0'));
            bin = 28 + jsonLength;
            binLength = BitConverter.ToInt32(file, bin - 8);
            Require(BitConverter.ToUInt32(file, bin - 4) == 0x004e4942 && binLength >= 0 && binLength == file.Length - bin,
                "请将所有模型和图片嵌入一个 GLB 文件");
            Require(ArrayOf(doc,"buffers").Length == 1 && !At("buffers",0).ContainsKey("uri"), "仅支持内嵌二进制 GLB");
            if (doc.ContainsKey("extensionsRequired"))
                foreach (var ext in ArrayOf(doc,"extensionsRequired"))
                    Require((string)ext == "KHR_materials_unlit", "暂不支持此 GLB 必需扩展，请导出普通 GLB：" + ext);
        }

        internal static byte[] ConvertModel(byte[] source)
        {
            using (var model = new GlbModel(source))
            {
                var active = new HashSet<int>();
                var scene = model.At("scenes", Int(model.doc,"scene",0));
                foreach (var n in ArrayOf(scene,"nodes")) model.Visit(Convert.ToInt32(n), Matrix4x4.Identity, active);
                return model.Encode();
            }
        }

        void Visit(int index, Matrix4x4 parent, HashSet<int> active)
        {
            Require(active.Count < 100 && ++nodeVisits <= 20000 && active.Add(index), "GLB 场景节点过多或循环");
            var n = At("nodes",index);
            Matrix4x4 m;
            if (n.ContainsKey("matrix"))
            {
                var a = Numbers(n, "matrix", new float[16]);
                m = new Matrix4x4(a[0],a[1],a[2],a[3],a[4],a[5],a[6],a[7],a[8],a[9],a[10],a[11],a[12],a[13],a[14],a[15]);
            }
            else
            {
                var s = Numbers(n,"scale",1,1,1); var q = Numbers(n,"rotation",0,0,0,1); var t = Numbers(n,"translation",0,0,0);
                m = Matrix4x4.CreateScale(s[0],s[1],s[2]) * Matrix4x4.CreateFromQuaternion(new Quaternion(q[0],q[1],q[2],q[3])) *
                    Matrix4x4.CreateTranslation(t[0],t[1],t[2]);
            }
            m *= parent;
            if (n.ContainsKey("mesh"))
                foreach (JsonObject prim in ArrayOf(At("meshes",Int(n,"mesh")),"primitives")) ReadPrimitive(prim,m);
            if (n.ContainsKey("children"))
                foreach (var child in ArrayOf(n,"children")) Visit(Convert.ToInt32(child),m,active);
            active.Remove(index);
        }

        void View(int id, out int start, out int length, out int stride)
        {
            var v = At("bufferViews",id);
            int offset = Int(v,"byteOffset",0);
            length = Int(v,"byteLength"); stride = Int(v,"byteStride",0);
            Require(Int(v,"buffer") == 0 && offset >= 0 && length >= 0 && (long)offset + length <= binLength, "GLB 数据区越界");
            start = bin + offset;
        }

        sealed class Accessor
        {
            readonly byte[] data;
            readonly int offset,stride,component,bytes;
            readonly bool normalized;
            internal readonly int Count,Width;
            internal Accessor(GlbModel model, int id)
            {
                var a = model.At("accessors",id);
                Require(!a.ContainsKey("sparse"), "请导出不使用 sparse 属性的 GLB");
                Count = Int(a,"count"); component = Int(a,"componentType");
                string type = (string)a["type"];
                Width = type == "SCALAR" ? 1 : type == "VEC2" ? 2 : type == "VEC3" ? 3 : type == "VEC4" ? 4 : 0;
                bytes = component == 5121 ? 1 : component == 5123 ? 2 : component == 5125 || component == 5126 ? 4 : 0;
                int start, length, step; model.View(Int(a,"bufferView"),out start,out length,out step);
                int skip = Int(a,"byteOffset",0);
                stride = step == 0 ? bytes * Width : step;
                Require(Count > 0 && Width > 0 && bytes > 0 && skip >= 0 && stride >= Width * bytes &&
                    skip + (long)(Count-1)*stride + Width * bytes <= length, "GLB 属性或索引缓冲无效");
                data = model.file; offset = start + skip;
                normalized = a.ContainsKey("normalized") && (bool)a["normalized"];
            }
            internal float Read(int v, int field)
            {
                int i = offset + v * stride + field * bytes;
                if (component == 5126) return BitConverter.ToSingle(data,i);
                if (component == 5125) return BitConverter.ToUInt32(data,i);
                if (component == 5123) return BitConverter.ToUInt16(data,i) / (normalized ? 65535f : 1f);
                return data[i] / (normalized ? 255f : 1f);
            }
            internal int Index(int i)
            {
                Require(Width == 1 && component != 5126 && !normalized, "三角形索引类型无效");
                return checked((int)Read(i,0));
            }
        }

        Bitmap GetImage(int texture)
        {
            int image = Int(At("textures",texture),"source");
            Bitmap cached;
            if (images.TryGetValue(image,out cached)) return cached;
            var info = At("images",image);
            Require(info.ContainsKey("bufferView"), "颜色贴图必须嵌入 GLB");
            string mime = (string)info["mimeType"];
            Require(mime == "image/png" || mime == "image/jpeg", "贴图请使用内嵌 PNG 或 JPEG");
            int start,length,stride; View(Int(info,"bufferView"),out start,out length,out stride);
            using (var stream = new MemoryStream(file,start,length,false))
            using (var source = Image.FromStream(stream,false,false))
            {
                Require((long)source.Width * source.Height <= 67108864 && images.Count < 32, "贴图尺寸或数量过大");
                float factor = Math.Min(1f,2048f/Math.Max(source.Width,source.Height));
                var bmp = new Bitmap(source,Math.Max(1,(int)(source.Width*factor)),Math.Max(1,(int)(source.Height*factor)));
                images.Add(image,bmp);
                return bmp;
            }
        }
        static int Texel(float value, int size)
        {
            Require(Finite(value), "贴图坐标无效");
            return Math.Min(size - 1, (int)((value - Math.Floor(value)) * size));
        }
        static int Channel(float multiplier, byte sampled)
        {
            Require(Finite(multiplier), "颜色值无效");
            return (int)Math.Round(Math.Max(0,Math.Min(1,Math.Pow(Math.Max(0,multiplier),1 / 2.2))) * sampled);
        }

        void ReadPrimitive(JsonObject primitive, Matrix4x4 transform)
        {
            Require(Int(primitive,"mode",4) == 4, "请用三角形网格导出 GLB");
            var attr = (JsonObject)primitive["attributes"];
            var xyz = new Accessor(this,Int(attr,"POSITION"));
            var rgba = attr.ContainsKey("COLOR_0") ? new Accessor(this,Int(attr,"COLOR_0")) : null;
            int first = points.Count;
            Require(xyz.Width == 3 && xyz.Count <= MaxInputVertices - first &&
                (rgba == null || (rgba.Count == xyz.Count && rgba.Width >= 3)), "模型顶点过多或颜色数据无效");
            Bitmap map = null; Accessor uv = null; float[] tint = {1,1,1,1};
            if (primitive.ContainsKey("material"))
            {
                var mat = At("materials",Int(primitive,"material"));
                if (mat.ContainsKey("pbrMetallicRoughness"))
                {
                    var pbr = (JsonObject)mat["pbrMetallicRoughness"];
                    tint = Numbers(pbr,"baseColorFactor",1,1,1,1);
                    if (pbr.ContainsKey("baseColorTexture"))
                    {
                        var texture = (JsonObject)pbr["baseColorTexture"];
                        map = GetImage(Int(texture,"index"));
                        uv = new Accessor(this,Int(attr,"TEXCOORD_" + Int(texture,"texCoord",0)));
                        Require(uv.Width == 2 && uv.Count == xyz.Count, "贴图坐标数据无效");
                    }
                }
            }
            for (int i=0;i<xyz.Count;i++)
            {
                Vector3 p = Vector3.Transform(new Vector3(xyz.Read(i,0),xyz.Read(i,1),xyz.Read(i,2)),transform);
                Require(Finite(p.X) && Finite(p.Y) && Finite(p.Z), "顶点坐标无效");
                p.X = -p.X; points.Add(p);
                var sample = map == null ? Color.White : map.GetPixel(Texel(uv.Read(i,0),map.Width),Texel(uv.Read(i,1),map.Height));
                colors.Add(Color.FromArgb(Channel(tint[0]*(rgba == null ? 1 : rgba.Read(i,0)),sample.R),
                    Channel(tint[1]*(rgba == null ? 1 : rgba.Read(i,1)),sample.G), Channel(tint[2]*(rgba == null ? 1 : rgba.Read(i,2)),sample.B)));
            }
            var tris = primitive.ContainsKey("indices") ? new Accessor(this,Int(primitive,"indices")) : null;
            int total = tris == null ? xyz.Count : tris.Count;
            Require(total % 3 == 0 && total <= MaxInputIndices - indices.Count,"三角形数量过多或索引无效");
            bool reverse = transform.GetDeterminant() >= 0;
            for (int i=0;i<total;i+=3)
            {
                int a = tris == null ? i : tris.Index(i), b = tris == null ? i+1 : tris.Index(i+1), c = tris == null ? i+2 : tris.Index(i+2);
                Require(a >= 0 && b >= 0 && c >= 0 && Math.Max(a,Math.Max(b,c)) < xyz.Count,"三角形索引越界");
                indices.Add(first+a); indices.Add(first+(reverse?c:b)); indices.Add(first+(reverse?b:c));
            }
        }

        struct GridVertex
        {
            internal Vector3 Position, Rgb;
            internal int Count;
        }
        byte[] Encode()
        {
            Require(indices.Count >= 3, "场景中没有可用三角形");
            // Some exporters leave unused positions far outside the visible mesh.
            // Remove them before fitting since the runtime checks every stored vertex.
            var usedPositions = new List<Vector3>();
            var usedColors = new List<Color>();
            var usedIndices = Enumerable.Repeat(-1,points.Count).ToArray();
            for(int i=0;i<indices.Count;i++)
            {
                int original=indices[i];
                if(usedIndices[original]<0)
                {
                    usedIndices[original]=usedPositions.Count;
                    usedPositions.Add(points[original]); usedColors.Add(colors[original]);
                }
                indices[i]=usedIndices[original];
            }
            points.Clear(); points.AddRange(usedPositions);
            colors.Clear(); colors.AddRange(usedColors);
            Vector3 low = points[indices[0]], high = low;
            foreach (int idx in indices) { low = Vector3.Min(low,points[idx]); high = Vector3.Max(high,points[idx]); }
            Vector3 span = high-low; float scale = Math.Max(span.X,Math.Max(span.Y,span.Z));
            Require(Finite(scale) && scale > 0, "模型没有可用尺寸，请检查顶点坐标");
            var center = low + span*.5f;
            for (int i=0;i<points.Count;i++) points[i]=(points[i]-center)/scale;
            if (Fits(points.Count,indices.Count)) return Write(points,colors,indices);
            // Spatial clustering preserves the entire object when an AI mesh exceeds the in-game limits.
            for(int resolution=120;resolution>=12;resolution=(int)(resolution*.72))
            {
                var cells = new Dictionary<long,int>();
                var groups = new List<GridVertex>(); var mapped = new List<int>(indices.Count);
                int[] remap = Enumerable.Repeat(-1,points.Count).ToArray();
                foreach (int original in indices)
                {
                    if (remap[original] >= 0) continue;
                    Vector3 p = points[original]; Color c = colors[original];
                    long key = (long)((p.X+.5f)*resolution) + ((long)((p.Y+.5f)*resolution)<<10) + ((long)((p.Z+.5f)*resolution)<<20);
                    int id;
                    if (!cells.TryGetValue(key,out id)) { id=groups.Count; cells.Add(key,id); groups.Add(new GridVertex()); }
                    var v = groups[id]; v.Position+=p; v.Rgb+=new Vector3(c.R,c.G,c.B); v.Count++;
                    groups[id]=v; remap[original]=id;
                }
                if (groups.Count>65000) continue;
                for(int i=0;i<indices.Count;i+=3)
                {
                    int a=remap[indices[i]], b=remap[indices[i+1]], c=remap[indices[i+2]];
                    if (a==b || b==c || a==c) continue;
                    mapped.Add(a); mapped.Add(b); mapped.Add(c);
                }
                if (mapped.Count<3 || !Fits(groups.Count,mapped.Count)) continue;
                var pos = new List<Vector3>(); var col = new List<Color>();
                foreach(var g in groups)
                {
                    pos.Add(g.Position/g.Count); var c = g.Rgb/g.Count;
                    col.Add(Color.FromArgb((int)c.X,(int)c.Y,(int)c.Z));
                }
                return Write(pos,col,mapped);
            }
            throw new InvalidDataException("网格过于复杂，请先简化再上传");
        }
        static bool Fits(int v,int n) { return v <= 65000 && n <= 300000 && 12L+16L*v+4L*n <= 2097152; }
        static byte[] Write(List<Vector3> pts,List<Color> cols,List<int> faces)
        {
            using(var stream = new MemoryStream())
            using(var writer = new BinaryWriter(stream))
            {
                writer.Write(0x314c5547); writer.Write(pts.Count); writer.Write(faces.Count);
                for(int i=0;i<pts.Count;i++)
                {
                    var p=pts[i]; var c=cols[i]; writer.Write(p.X); writer.Write(p.Y); writer.Write(p.Z);
                    writer.Write(c.R); writer.Write(c.G); writer.Write(c.B); writer.Write((byte)255);
                }
                foreach(int f in faces) writer.Write(f);
                writer.Flush(); return stream.ToArray();
            }
        }
        public void Dispose() { foreach (var image in images.Values) image.Dispose(); }
    }
}
