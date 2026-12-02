using System;
using System.IO;
using Newtonsoft.Json.Linq;

namespace GullSync
{
    internal sealed class DirectorAsset
    {
        internal readonly string Name;
        internal readonly byte[] Model;
        internal readonly CatchBehavior Behavior;
        internal readonly float? SizeMeters;
        internal readonly CatchDelivery? Delivery;

        private DirectorAsset(string name, byte[] model, CatchBehavior behavior, float? sizeMeters, CatchDelivery? delivery)
        {
            Name = name;
            Model = model;
            Behavior = behavior;
            SizeMeters = sizeMeters;
            Delivery = delivery;
        }

        internal static DirectorAsset Read(JObject result)
        {
            const int maxEncoded = (GullModel.MaxBytes + 2) / 3 * 4;
            string encoded = result["modelBase64"]?.Type == JTokenType.String ? (string)result["modelBase64"] : null;
            if (encoded == null || encoded.Length > maxEncoded || encoded.Length < 16)
                throw new InvalidDataException("游戏助手没有返回可用的 3D 模型。");
            byte[] model;
            try { model = Convert.FromBase64String(encoded); }
            catch (FormatException) { throw new InvalidDataException("游戏助手返回的模型编码无效。"); }
            if (model.Length < 12 || model.Length > GullModel.MaxBytes || BitConverter.ToUInt32(model, 0) != HeadPacket.MeshMagic)
                throw new InvalidDataException("游戏助手返回的模型格式无效。");

            int vertices = BitConverter.ToInt32(model, 4), indices = BitConverter.ToInt32(model, 8);
            if (vertices < 3 || vertices > 65000 || indices < 3 || indices > 300000 || indices % 3 != 0 ||
                12L + 16L * vertices + 4L * indices != model.Length)
                throw new InvalidDataException("游戏助手返回的网格尺寸无效。");

            var size = result["sizeMeters"];
            float meters = size?.Type is JTokenType.Integer or JTokenType.Float ? (float)size : 0f;
            var behaviorToken = result["behavior"];
            CatchBehavior behavior = behaviorToken?.Type == JTokenType.String && CatchBehaviorInfo.TryParse((string)behaviorToken, out var value)
                ? value : CatchBehavior.Prop;
            CatchDelivery? delivery = result["delivery"]?.Type == JTokenType.String ? (string)result["delivery"] switch
            {
                "front" => CatchDelivery.Front,
                "nextcatch" => CatchDelivery.NextCatch,
                "flight" => CatchDelivery.Flight,
                _ => null
            } : null;
            return new DirectorAsset(result["name"]?.Type == JTokenType.String ? (string)result["name"] : null,
                model, behavior, CatchAppearance.IsValidSize(meters) ? meters : null, delivery);
        }
    }
}
