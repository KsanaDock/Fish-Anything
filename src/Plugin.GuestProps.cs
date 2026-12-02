using System;
using System.Globalization;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static GullSync.DirectorToolBridge;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private string SubmitGuestProp(string name, byte[] bytes, float sizeMeters, CatchBehavior behavior, CatchDelivery delivery)
        {
            var metadata = new JObject
            {
                ["name"] = name,
                ["sizeMeters"] = sizeMeters,
                ["behavior"] = behavior.ToString(),
                ["delivery"] = delivery.ToString()
            };
            return SubmitGuestCreation("prop", metadata, bytes, result =>
            {
                string message = (string)result?["message"] ?? "房主没有确认这次投放。";
                if ((bool?)result?["ok"] == true && !AcceptingRoomCatches)
                    message += " 按 F8 接收共创道具后可看到新外观。";
                Notify(message);
            });
        }

        private JObject ApplyGuestProp(Player requester, JObject data, byte[] model)
        {
            if (!CatchSpawn.IsHost || !IsCatchRoomHost || !requester || !requester.IsServerInitialized ||
                !requester.Dying || requester.Dying.IsDead || IslandManager.IsLoading)
                return Outcome(false, "请等角色和岛屿加载完成后再召唤。");
            if (directorDuel.Active) return Outcome(false, "请先结束当前单挑。");
            if (data?["mode"]?.Type == JTokenType.String && (string)data["mode"] == "native_skin")
                return ApplyGuestNativeSkin(requester, data, model);
            string name = data?["name"]?.Type == JTokenType.String ? (string)data["name"] : null;
            string behaviorName = data?["behavior"]?.Type == JTokenType.String ? (string)data["behavior"] : null;
            string deliveryName = data?["delivery"]?.Type == JTokenType.String ? (string)data["delivery"] : null;
            var size = data?["sizeMeters"];
            if (!CatchLibrary.ValidName(name) || !CatchBehaviorInfo.TryParse(behaviorName, out var behavior) ||
                !Enum.TryParse(deliveryName, out CatchDelivery delivery) || !Enum.IsDefined(typeof(CatchDelivery), delivery) ||
                (behavior == CatchBehavior.Fly) != (delivery == CatchDelivery.Flight) ||
                size?.Type is not (JTokenType.Float or JTokenType.Integer) ||
                !float.TryParse(size.ToString(Newtonsoft.Json.Formatting.None), NumberStyles.Float, CultureInfo.InvariantCulture,
                    out float sizeMeters) || !CatchAppearance.IsValidSize(sizeMeters) || !IsCatchModel(model))
                return Outcome(false, "共创道具的名称、尺寸、行为或模型无效。");
            try
            {
                SpawnRoomProp(requester, name, model, sizeMeters, behavior, delivery);
                string action = delivery switch
                {
                    CatchDelivery.NextCatch => "已加入你的钓获队列",
                    CatchDelivery.Flight => "已在你附近起飞",
                    _ => "已从你前方上空投放"
                };
                return Outcome(true, action + " · " + name);
            }
            catch (InvalidOperationException error) { return Outcome(false, error.Message); }
            catch (InvalidDataException error)
            {
                Logger.LogWarning("Guest prop model rejected: " + error.Message);
                return Outcome(false, "房主无法读取这个道具模型。");
            }
        }

        private void SpawnRoomProp(Player requester, string name, byte[] bytes, float sizeMeters, CatchBehavior behavior,
            CatchDelivery delivery)
        {
            bool isLocal = requester == Player.LocalPlayer;
            if (delivery == CatchDelivery.NextCatch)
            {
                string itemKey = behavior == CatchBehavior.Explosion ? "bomb" : "item:" + CatchBehaviorInfo.ItemKey(behavior);
                if (isLocal)
                {
                    catchQueue.Enqueue(itemKey, name, sizeMeters, bytes);
                    nextCatchPoll = 0f;
                    // The durable local job is available to retry on the next poll.
                    try { catchQueue.Poll(); }
                    catch (Exception error) { Logger.LogWarning("FishDesk: " + error.GetBaseException().Message); }
                }
                else FishingCatchHook.EnqueueGuestCatch(requester, itemKey, name, sizeMeters, bytes, GetCatchMaterial());
                Logger.LogInfo($"GullSync queued catch: {itemKey}, {sizeMeters:F2} m.");
                return;
            }

            bool flying = delivery == CatchDelivery.Flight;
            var item = flying ? CatchFlight.Create(bytes, name, GetCatchMaterial(), sizeMeters, requester)
                : CatchSpawn.Create(bytes, name, GetCatchMaterial(), sizeMeters, behavior, requester);
            if (isLocal) nextCommandSpawn = Time.unscaledTime + 1f;
            Logger.LogInfo($"GullSync {(flying ? "flight" : "sky drop")}: {CatchBehaviorInfo.ItemKey(behavior)}, {sizeMeters:F2} m at {item.transform.position}.");
            try { PublishCatchAppearance(item, bytes, name, "normal", sizeMeters, solid: !flying); }
            catch (Exception error) { Logger.LogWarning("GullSync catch room: " + error.GetBaseException().Message); }
        }

        private void ResetGuestProps(ulong peer = 0) => FishingCatchHook.ClearGuestCatches(peer);
    }
}
