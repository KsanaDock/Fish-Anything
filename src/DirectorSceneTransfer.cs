using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GullSync
{
    internal sealed class DirectorSceneTransfer
    {
        internal const int ChunkBytes = 24 * 1024;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private MemoryStream incoming;
        private int incomingRevision = -1, incomingSize;

        internal static byte[] Encode(JObject snapshot) => Encoding.UTF8.GetBytes(snapshot.ToString(Formatting.None));

        internal static string Chunk(byte[] snapshot, int offset) =>
            Convert.ToBase64String(snapshot, offset, Math.Min(ChunkBytes, snapshot.Length - offset));

        // Only contiguous chunks from one scene revision are assembled. Do not allocate the
        // advertised snapshot size up front: a room can have any number of chunks.
        internal bool TryAppend(int revision, int offset, int size, string payload, out JObject snapshot)
        {
            snapshot = null;
            if (size <= 0 || offset < 0 || offset >= size || offset % ChunkBytes != 0 || payload == null ||
                revision < incomingRevision || (offset != 0 &&
                    (incoming == null || incomingRevision != revision || incomingSize != size || incoming.Length != offset)))
                return false;

            int count = Math.Min(ChunkBytes, size - offset);
            if (payload.Length != 4 * ((count + 2) / 3)) return false;
            var bytes = new byte[count];
            if (!Convert.TryFromBase64String(payload, bytes, out int written) || written != count) return false;

            if (offset == 0)
            {
                Reset();
                incoming = new MemoryStream();
                incomingRevision = revision;
                incomingSize = size;
            }
            incoming.Write(bytes, 0, written);
            if (incoming.Length != size) return true;

            try
            {
                incoming.Position = 0;
                using var text = new StreamReader(incoming, Utf8, false, 4096, true);
                using var reader = new JsonTextReader(text) { MaxDepth = 12 };
                var decoded = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) return false;
                snapshot = decoded;
                return true;
            }
            catch (JsonException) { return false; }
            catch (DecoderFallbackException) { return false; }
            finally { Reset(); }
        }

        internal void Reset()
        {
            incoming?.Dispose();
            incoming = null;
            incomingRevision = -1;
            incomingSize = 0;
        }
    }
}
