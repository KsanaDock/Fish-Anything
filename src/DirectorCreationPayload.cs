using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GullSync
{
    internal static class DirectorCreationPayload
    {
        private const int MaxMetadata = 64 * 1024;
        internal const int MaxBytes = sizeof(int) + MaxMetadata + PeerLink.MaxModelBytes;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        internal static byte[] Pack(JObject data, byte[] model)
        {
            if (data == null || model?.Length > PeerLink.MaxModelBytes) return null;
            byte[] metadata = Utf8.GetBytes(data.ToString(Formatting.None));
            if (metadata.Length > MaxMetadata) return null;
            byte[] payload = new byte[sizeof(int) + metadata.Length + (model?.Length ?? 0)];
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(), metadata.Length);
            metadata.CopyTo(payload, sizeof(int));
            model?.CopyTo(payload, sizeof(int) + metadata.Length);
            return payload;
        }

        internal static bool TryDecode(byte[] payload, bool expectsModel, out JObject data, out byte[] model)
        {
            data = null;
            model = null;
            if (payload.Length <= sizeof(int) || payload.Length > MaxBytes) return false;
            int metadata = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan());
            if (metadata < 2 || metadata > MaxMetadata || metadata > payload.Length - sizeof(int)) return false;
            int modelLength = payload.Length - sizeof(int) - metadata;
            if (expectsModel ? modelLength < 16 || modelLength > PeerLink.MaxModelBytes : modelLength != 0) return false;
            try
            {
                using var reader = new JsonTextReader(new StringReader(Utf8.GetString(payload, sizeof(int), metadata)))
                {
                    MaxDepth = 12,
                    DateParseHandling = DateParseHandling.None
                };
                data = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) return false;
            }
            catch (Exception error) when (error is JsonException or DecoderFallbackException) { return false; }
            if (expectsModel) model = payload.AsSpan(sizeof(int) + metadata, modelLength).ToArray();
            return true;
        }
    }
}
