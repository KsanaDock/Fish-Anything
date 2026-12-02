using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace FishDesk
{
    public sealed class FishDeskServer
    {
        static readonly Encoding Utf8 = new UTF8Encoding(false);
        readonly string folder, assets, jobs;
        readonly string[] generatorFolders;
        static readonly string[] GeneratorFiles = {
            "index.html", "run.mjs", "preview.mjs", "input-burger.png", "marching-cubes.js",
            "ort.webgpu.min.mjs", "ort-wasm-simd-threaded.jsep.mjs", "ort-wasm-simd-threaded.jsep.wasm",
            "ort-wasm-simd-threaded.asyncify.mjs", "ort-wasm-simd-threaded.asyncify.wasm",
            "triplane_q8.onnx", "triplane_q8.onnx.data", "decoder.onnx"
        };
        readonly int port;
        readonly Semaphore slots = new Semaphore(4,4);
        readonly object queueLock = new object();
        const int MaxUpload = 64*1024*1024;
        const string ServiceVersion = "GullSync-FishDesk/5";

        public FishDeskServer(string serviceFolder, string spoolFolder, int listenPort)
            : this(serviceFolder, spoolFolder, listenPort, null) {}

        public FishDeskServer(string serviceFolder, string spoolFolder, int listenPort, string generatorFolder)
        {
            assets = Path.GetFullPath(serviceFolder);
            folder = Path.GetFullPath(spoolFolder);
            jobs = Path.Combine(folder,"jobs");
            generatorFolders = string.IsNullOrWhiteSpace(generatorFolder) ? new[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"GullSync","TripoSR","browser"),
                Path.GetFullPath(Path.Combine(assets,"..","generator")),
                Path.GetFullPath(Path.Combine(assets,"..","..","3d-model-comparison","browser"))
            } : new[] {Path.GetFullPath(generatorFolder)};
            port = listenPort;
        }
        void OpenPage(bool show)
        {
            if(show) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("http://127.0.0.1:"+port+"/") { UseShellExecute=true });
        }
        bool IsSameService()
        {
            var request=(HttpWebRequest)WebRequest.Create("http://127.0.0.1:"+port+"/api/health");
            request.Proxy=null; request.Timeout=1200; request.ReadWriteTimeout=1200;
            try
            {
                using(var response=request.GetResponse())
                using(var reader=new StreamReader(response.GetResponseStream(),Utf8))
                {
                    string version = reader.ReadLine();
                    if (version != null && version.StartsWith("GullSync-FishDesk/", StringComparison.Ordinal) && version != ServiceVersion)
                        throw new IOException("旧版钓获工作台仍在运行，请关闭旧服务后重新打开工作台。");
                    return version == ServiceVersion;
                }
            }
            catch(WebException) { return false; }
        }
        public void Run(bool show)
        {
            Directory.CreateDirectory(jobs);
            Directory.CreateDirectory(Path.Combine(folder,"staging"));
            var listener = new TcpListener(IPAddress.Loopback,port);
            try { listener.Start(32); }
            catch(SocketException e)
            {
                if(e.SocketErrorCode!=SocketError.AddressAlreadyInUse) throw;
                if(!IsSameService()) throw new IOException("本机端口 " + port + " 已被其他程序占用。");
                OpenPage(show); return;
            }
            try
            {
                OpenPage(show);
                while(true)
                {
                    var client=listener.AcceptTcpClient();
                    // Let parallel browser module and weight requests wait for a slot.
                    slots.WaitOne();
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try { using(client) Serve(client); }
                        catch(IOException) {} catch(SocketException) {}
                        finally { slots.Release(); }
                    });
                }
            }
            finally { listener.Stop(); }
        }

        sealed class HttpError : Exception
        {
            internal int Code;
            internal HttpError(int code,string message) : base(message) { Code=code; }
        }
        static byte[] Json(object data) { return Utf8.GetBytes(new JavaScriptSerializer().Serialize(data)); }
        static void WriteHeaders(Stream output,int code,string type,long length,bool canFrame)
        {
            string header="HTTP/1.1 "+code+" "+(code>=400?"Error":"OK")+"\r\nContent-Type: "+type+"\r\nContent-Length: "+length+
                "\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer"+
                "\r\nCross-Origin-Opener-Policy: same-origin\r\nCross-Origin-Embedder-Policy: require-corp"+
                "\r\nCross-Origin-Resource-Policy: same-origin\r\nX-Frame-Options: "+(canFrame?"SAMEORIGIN":"DENY")+"\r\n\r\n";
            var fields=Encoding.ASCII.GetBytes(header);
            output.Write(fields,0,fields.Length);
        }
        static void Reply(Stream output,int code,string type,byte[] bytes,bool headOnly=false)
        {
            WriteHeaders(output,code,type,bytes.Length,false);
            if(!headOnly) output.Write(bytes,0,bytes.Length);
        }
        string GeneratorFolder()
        {
            return generatorFolders.FirstOrDefault(dir => GeneratorFiles.All(name => File.Exists(Path.Combine(dir,name))));
        }
        void ServeGenerator(Stream output,string path,bool headOnly)
        {
            string name=path.Substring("/generator/".Length);
            if (name.Length==0) name="index.html";
            // The previous offline bundle still supports image-to-3D without the cutout files.
            if (!GeneratorFiles.Contains(name,StringComparer.Ordinal) && name!="cutout.mjs" && name!="cutout.onnx")
                throw new HttpError(404,"找不到生成器资源");
            string root=GeneratorFolder();
            if(root==null) throw new HttpError(404,"本机尚未安装完整的图片生成器");
            if(!File.Exists(Path.Combine(root,name))) throw new HttpError(404,"此离线包尚未安装该资源");
            string type;
            switch (Path.GetExtension(name))
            {
                case ".html": type="text/html; charset=utf-8"; break;
                case ".js": case ".mjs": type="text/javascript; charset=utf-8"; break;
                case ".wasm": type="application/wasm"; break;
                case ".png": type="image/png"; break;
                default: type="application/octet-stream"; break;
            }
            using(var file=new FileStream(Path.Combine(root,name),FileMode.Open,FileAccess.Read,
                FileShare.Read | FileShare.Delete,65536,FileOptions.SequentialScan))
            {
                WriteHeaders(output,200,type,file.Length,name=="index.html");
                if(!headOnly) file.CopyTo(output,65536);
            }
        }
        static string[] ReadHeaders(Stream stream)
        {
            var bytes = new List<byte>(1024);
            int tail=0;
            while(bytes.Count < 16384)
            {
                int next=stream.ReadByte();
                if(next<0) throw new EndOfStreamException();
                bytes.Add((byte)next); tail=(tail << 8) | next;
                if(tail==0x0d0a0d0a) return Encoding.ASCII.GetString(bytes.ToArray()).Split(new[]{"\r\n"},StringSplitOptions.RemoveEmptyEntries);
            }
            throw new HttpError(431,"请求头过长");
        }
        void Serve(TcpClient client)
        {
            client.ReceiveTimeout=15000; client.SendTimeout=15000;
            using(var stream=client.GetStream())
            using(var reader=new BufferedStream(stream,16384))
            {
                bool headOnly=false;
                try
                {
                    var lines=ReadHeaders(reader);
                    var request=lines[0].Split(' ');
                    headOnly=request[0]=="HEAD";
                    if(request.Length!=3 || !request[1].StartsWith("/") || request[1].StartsWith("//"))
                        throw new HttpError(400,"请求格式错误");
                    var headers=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                    foreach(var line in lines.Skip(1))
                    {
                        int sep=line.IndexOf(':');
                        if(sep<=0 || headers.ContainsKey(line.Substring(0,sep))) throw new HttpError(400,"重复或无效的请求头");
                        headers.Add(line.Substring(0,sep),line.Substring(sep+1).Trim());
                    }
                    string host,origin;
                    if(!headers.TryGetValue("Host",out host) || (host!="127.0.0.1:"+port && host!="localhost:"+port) ||
                        (headers.TryGetValue("Origin",out origin) && origin!="http://"+host)) throw new HttpError(403,"仅接受本机同源请求");
                    var addr=new Uri("http://"+host+request[1]);
                    if(request[0]=="GET" || headOnly)
                    {
                        if(addr.AbsolutePath=="/") Reply(stream,200,"text/html; charset=utf-8",File.ReadAllBytes(Path.Combine(assets,"index.html")),headOnly);
                        else if(addr.AbsolutePath.StartsWith("/generator/",StringComparison.Ordinal)) ServeGenerator(stream,addr.AbsolutePath,headOnly);
                        else if(addr.AbsolutePath=="/api/generator") Reply(stream,200,"application/json; charset=utf-8",Json(new { available=GeneratorFolder()!=null }),headOnly);
                        else if(addr.AbsolutePath=="/api/health") Reply(stream,200,"text/plain; charset=utf-8",Utf8.GetBytes(ServiceVersion),headOnly);
                        else if(addr.AbsolutePath=="/api/items") Reply(stream,200,"application/json; charset=utf-8",Json(Items().Select(p=>new { key=p.Key, name=p.Value }).ToArray()),headOnly);
                        else if(addr.AbsolutePath=="/api/jobs") Reply(stream,200,"application/json; charset=utf-8",Json(ListJobs()),headOnly);
                        else if(addr.AbsolutePath=="/api/example") Reply(stream,200,"model/gltf-binary",File.ReadAllBytes(Path.Combine(assets,"..","examples","bomb-fish.glb")),headOnly);
                        else throw new HttpError(404,"找不到此接口");
                        return;
                    }
                    if(request[0]!="POST" || addr.AbsolutePath!="/api/jobs") throw new HttpError(404,"找不到此接口");
                    string type, lengthStr;
                    if(!headers.TryGetValue("Content-Type",out type) ||
                        !(type=="model/gltf-binary" || type=="application/octet-stream")) throw new HttpError(415,"请直接提交 GLB 二进制，并设置 Content-Type: model/gltf-binary");
                    int length;
                    if(!headers.TryGetValue("Content-Length",out lengthStr) || headers.ContainsKey("Transfer-Encoding") ||
                        !int.TryParse(lengthStr,NumberStyles.None,CultureInfo.InvariantCulture,out length) || length<=0 || length>MaxUpload)
                        throw new HttpError(413,"GLB 必须小于或等于 64 MiB，并提供 Content-Length");
                    var query=System.Web.HttpUtility.ParseQueryString(addr.Query);
                    string item=query["item"] ?? "";
                    if(!Items().ContainsKey(item)) throw new HttpError(400,"请选择有效的原版物品");
                    string displayName = ValidateDisplayName(query["displayName"] ?? "");
                    string flair = query["flair"] ?? "normal";
                    if (flair != "normal" && flair != "rare" && flair != "prized")
                        throw new HttpError(400,"钓获特效只支持 normal、rare 或 prized");
                    decimal? sizeMeters = null;
                    if (query["sizeMeters"] != null)
                    {
                        decimal size;
                        if (!TrySizeMeters(query["sizeMeters"], out size))
                            throw new HttpError(400,"模型最长边须在 0.05 至 50 米之间。");
                        sizeMeters = size;
                    }
                    var body = new byte[length]; int done=0;
                    while(done<length)
                    {
                        int read=reader.Read(body,done,length-done);
                        if(read==0) throw new EndOfStreamException();
                        done+=read;
                    }
                    byte[] model;
                    try { model=GlbModel.ConvertModel(body); }
                    catch(Exception e) { throw new HttpError(422,"模型转换失败：" + e.Message); }
                    var id=Publish(item,query["name"],displayName,flair,sizeMeters,model);
                    Reply(stream,201,"application/json; charset=utf-8",Json(new { id=id, item=item, displayName=displayName, flair=flair, sizeMeters=sizeMeters, state="queued", bytes=model.Length }));
                }
                catch(HttpError e) { Reply(stream,e.Code,"application/json; charset=utf-8",Json(new { error=e.Message }),headOnly); }
                catch(EndOfStreamException) { }
                catch(IOException) { throw; }
                catch(Exception e) { Reply(stream,500,"application/json; charset=utf-8",Json(new { error=e.Message }),headOnly); }
                finally
                {
                    // Deliver the response even when rejecting a large request before its body was consumed.
                    try { client.Client.Shutdown(SocketShutdown.Send); } catch(SocketException) {}
                }
            }
        }

        Dictionary<string,string> Items()
        {
            var items=new Dictionary<string,string>(StringComparer.Ordinal) { {"bomb","炸弹"} };
            string path=Path.Combine(folder,"items.tsv");
            if(File.Exists(path))
            {
                foreach(var line in File.ReadAllLines(path,Utf8))
                {
                    var pair=line.Split(new[]{'\t'},2);
                    if(pair.Length==2 && pair[0].Length>0 && pair[0].Length<=160 && pair[1].Length>0)
                        items[pair[0]]=pair[1];
                }
            }
            return items;
        }
        static string ReadOptional(string directory,string file,string fallback)
        {
            string path=Path.Combine(directory,file);
            return File.Exists(path) ? File.ReadAllText(path,Utf8).Trim() : fallback;
        }
        static string ValidateDisplayName(string name)
        {
            for (int i=0; i<name.Length; i++)
            {
                char c=name[i];
                if (char.IsSurrogatePair(name,i)) { i++; continue; }
                if (char.IsControl(c) || char.IsSurrogate(c) || c=='<' || c=='>' ||
                    c=='\uFFFD' || c=='\u2028' || c=='\u2029')
                    throw new HttpError(400,"钓获名称须为单行纯文本，不能包含标记或无效字符");
            }
            name = name.Trim();
            if (name.Length>32) throw new HttpError(400,"钓获名称最多 32 个字符，部分表情占两个字符");
            return name;
        }
        static bool TrySizeMeters(string text, out decimal size)
        {
            return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out size) && size >= 0.05m && size <= 50m;
        }
        static decimal? ReadSizeMeters(string directory)
        {
            decimal size;
            return TrySizeMeters(ReadOptional(directory,"size-meters.txt",""),out size) ? size : (decimal?)null;
        }
        object ListJobs()
        {
            return Directory.EnumerateDirectories(jobs).OrderByDescending(Path.GetFileName,StringComparer.Ordinal).Take(30)
                .Select(d=> new { id=Path.GetFileName(d),item=ReadOptional(d,"item.txt",""), name=ReadOptional(d,"name.txt",""),
                    displayName=ReadOptional(d,"display-name.txt",""), flair=ReadOptional(d,"flair.txt","normal"),
                    sizeMeters=ReadSizeMeters(d), state=ReadOptional(d,"result.txt","queued") }).ToArray();
        }
        string Publish(string item,string name,string displayName,string flair,decimal? sizeMeters,byte[] model)
        {
            lock(queueLock)
            {
                if(Directory.EnumerateDirectories(jobs).Where(d=>!File.Exists(Path.Combine(d,"result.txt"))).Take(32).Count()>=32)
                    throw new HttpError(409,"已有 32 项等待钓起，请先消耗部分队列");
                string id=DateTime.UtcNow.ToString("yyyyMMddHHmmssfffffff",CultureInfo.InvariantCulture)+"-"+Guid.NewGuid().ToString("N");
                string staging=Path.Combine(folder,"staging",id);
                Directory.CreateDirectory(staging);
                try
                {
                    File.WriteAllBytes(Path.Combine(staging,"model.gull"),model);
                    File.WriteAllText(Path.Combine(staging,"item.txt"),item,Utf8);
                    string title=string.IsNullOrWhiteSpace(name)?"自定义钓获物":new string(name.Where(c=>!char.IsControl(c)).Take(80).ToArray());
                    File.WriteAllText(Path.Combine(staging,"name.txt"),title,Utf8);
                    if(displayName.Length>0) File.WriteAllText(Path.Combine(staging,"display-name.txt"),displayName,Utf8);
                    if(flair!="normal") File.WriteAllText(Path.Combine(staging,"flair.txt"),flair,Utf8);
                    if(sizeMeters.HasValue) File.WriteAllText(Path.Combine(staging,"size-meters.txt"),sizeMeters.Value.ToString(CultureInfo.InvariantCulture),Utf8);
                    Directory.Move(staging,Path.Combine(jobs,id));
                }
                finally { if(Directory.Exists(staging)) Directory.Delete(staging,true); }
                return id;
            }
        }
    }
}
