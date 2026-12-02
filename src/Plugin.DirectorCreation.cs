using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static GullSync.DirectorToolBridge;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private const float CreationDeadline = 45f;
        private string creationGrant, creationClient;
        private float nextCreationPermission;
        private int creationSequence;
        private byte? creationIsland;
        private CreationUpload creationUpload;
        private readonly Dictionary<ulong, CreationInbox> creationInboxes = new Dictionary<ulong, CreationInbox>();

        private sealed class CreationUpload
        {
            internal string Kind;
            internal byte[] Bytes;
            internal int Sequence, Offset;
            internal float Deadline, SendAt;
            internal Action<JObject> Completed;
        }

        private sealed class CreationInbox
        {
            internal string Kind, Client;
            internal byte[] Bytes;
            internal int Sequence, Offset, LastSequence;
            internal float Deadline, AcceptAt;
            internal JObject LastResult;
        }

        private bool GuestCanCreate => creationGrant != null && !DirectorHost && DirectorWorldCurrent() &&
            directorLink?.IsReadyPeer(directorHost) == true && !IslandManager.IsLoading;

        private void DrawDirectorCreation()
        {
            if (!DirectorWorldCurrent() || directorLink?.Ready != true) return;
            if (DirectorHost)
            {
                bool allowed = creationGrant != null;
                if (GUILayout.Button(allowed ? I18n.T("关闭好友共创", "Disable Friend Co-Create") : I18n.T("允许好友共创", "Allow Friend Co-Create"))) Run(() => SetDirectorCreation(!allowed));
            }
            else
            {
                GUILayout.Label(GuestCanCreate
                    ? I18n.T("好友共创 · 已开启，F10 / F11 可创作", "Co-Create · Enabled (Use F10 / F11)")
                    : I18n.T("好友共创 · 等待房主开启", "Co-Create · Waiting for host"));
                if (GuestCanCreate && (!AcceptingRoomCatches || !sceneSubscribed) &&
                    GUILayout.Button(I18n.T("接收共创的场景和道具", "Accept Co-Created Scenes & Props"))) Run(() =>
                {
                    if (!AcceptingRoomCatches) SetCatchConsent(true);
                    if (!sceneSubscribed) AllowDirectorScenes(true);
                });
            }
        }

        private void SetDirectorCreation(bool allow)
        {
            if (!DirectorHost || !DirectorWorldCurrent() || directorLink?.Ready != true) return;
            creationGrant = allow ? Guid.NewGuid().ToString("N") : null;
            creationInboxes.Clear();
            if (!allow) ResetGuestProps();
            nextCreationPermission = 0f;
            Notify(allow ? "本房间已允许好友使用自己的账号创作。" : "本房间已关闭好友共创。");
        }

        private void ResetDirectorCreation()
        {
            creationGrant = null;
            creationClient = null;
            creationUpload = null;
            creationSequence = 0;
            creationIsland = null;
            nextCreationPermission = 0f;
            creationInboxes.Clear();
            ResetGuestProps();
        }

        private string SubmitGuestCreation(string kind, JObject data, byte[] model = null, Action<JObject> completed = null)
        {
            if (!GuestCanCreate) return "请让房主在 F8 开启好友共创。";
            if (creationUpload != null) return "上一项共创还在发送，请稍候。";
            byte[] payload = DirectorCreationPayload.Pack(data, model);
            if (payload == null) return "这项创作太大，无法提交。";
            creationUpload = new CreationUpload
            {
                Kind = kind, Bytes = payload, Sequence = ++creationSequence, Deadline = Time.unscaledTime + CreationDeadline,
                Completed = completed
            };
            Notify("正在提交共创给房主…");
            return null;
        }

        private void FinishCreationUpload(JObject result)
        {
            var upload = creationUpload;
            creationUpload = null;
            if (upload == null) return;
            if (upload.Completed != null) upload.Completed(result);
            else if (result["message"]?.Type == JTokenType.String) Notify((string)result["message"]);
        }

        private void TickDirectorCreation()
        {
            if (directorLink?.Ready != true) return;
            byte island = OnlineIslandManager.CurIsland;
            if (creationIsland.HasValue && creationIsland.Value != island)
            {
                foreach (var inbox in creationInboxes.Values) inbox.Bytes = null;
                ResetGuestProps();
                FinishCreationUpload(Outcome(false, "岛屿已切换，请重新提交共创。"));
            }
            creationIsland = island;
            float now = Time.unscaledTime;
            if (DirectorHost)
            {
                if (now < nextCreationPermission) return;
                nextCreationPermission = now + 1.5f;
                var peers = DirectorSteamMembers();
                foreach (var pair in creationInboxes.ToArray())
                {
                    if (Array.IndexOf(peers, pair.Key) < 0)
                    {
                        creationInboxes.Remove(pair.Key);
                        ResetGuestProps(pair.Key);
                    }
                    else if (now >= pair.Value.Deadline) pair.Value.Bytes = null;
                }
                foreach (ulong peer in peers)
                {
                    if (peer != local && directorLink.IsReadyPeer(peer))
                        SendDirector(peer, "create_permission", ("grant", creationGrant ?? ""));
                }
                return;
            }

            var upload = creationUpload;
            if (upload == null) return;
            if (now >= upload.Deadline)
            {
                FinishCreationUpload(Outcome(false, "未收到房主的确认。请先查看房间再重试。"));
                return;
            }
            if (IslandManager.IsLoading || now < upload.SendAt) return;
            if (upload.Offset == upload.Bytes.Length)
            {
                SendDirector(directorHost, "create_check", ("grant", creationGrant), ("client", creationClient),
                    ("island", island), ("sequence", upload.Sequence));
                upload.SendAt = now + 3f;
                return;
            }
            upload.SendAt = now + 0.10f;
            for (int i = 0; i < 4 && upload.Offset < upload.Bytes.Length; ++i)
            {
                int offset = upload.Offset;
                if (!SendDirector(directorHost, "create_chunk", ("grant", creationGrant), ("client", creationClient), ("island", island),
                    ("sequence", upload.Sequence), ("creation", upload.Kind), ("size", upload.Bytes.Length), ("offset", offset),
                    ("data", DirectorSceneTransfer.Chunk(upload.Bytes, offset)))) break;
                upload.Offset += Math.Min(DirectorSceneTransfer.ChunkBytes, upload.Bytes.Length - offset);
            }
            if (upload.Offset == upload.Bytes.Length) upload.SendAt = now + 3f;
        }

        private bool ReceiveDirectorCreation(ulong peer, string kind, JObject message)
        {
            if (!kind.StartsWith("create_", StringComparison.Ordinal)) return false;
            if (DirectorHost)
            {
                if (creationGrant != null && message["grant"]?.Type == JTokenType.String &&
                    (string)message["grant"] == creationGrant && !IslandManager.IsLoading &&
                    ReadSceneInteger(message, "island", out int island) && island == OnlineIslandManager.CurIsland &&
                    ReadSceneInteger(message, "sequence", out int requested) && requested > 0 &&
                    message["client"]?.Type == JTokenType.String && (string)message["client"] is string client &&
                    client.Length == 32 && Guid.TryParseExact(client, "N", out _))
                {
                    if (kind == "create_chunk") ReceiveCreationChunk(peer, client, requested, message);
                    if (kind == "create_check") ReceiveCreationCheck(peer, client, requested);
                }
                return true;
            }
            if (peer != directorHost || message["grant"]?.Type != JTokenType.String) return true;
            string grant = (string)message["grant"];
            if (kind == "create_permission" && (grant.Length == 0 || (grant.Length == 32 && Guid.TryParseExact(grant, "N", out _))))
            {
                string current = grant.Length == 0 ? null : grant;
                if (creationGrant != current)
                {
                    creationGrant = current;
                    creationClient = current == null ? null : Guid.NewGuid().ToString("N");
                    creationSequence = 0;
                    FinishCreationUpload(Outcome(false, "房主更改了共创权限，请重新提交。"));
                    Notify(current != null ? "房主已开启共创，可按 F10 或 F11 创作。" : "房主已关闭好友共创。");
                }
            }
            else if (grant == creationGrant && creationUpload != null &&
                message["client"]?.Type == JTokenType.String && (string)message["client"] == creationClient &&
                ReadSceneInteger(message, "sequence", out int sequence) && sequence == creationUpload.Sequence)
            {
                if (kind == "create_result" && message["result"] is JObject result &&
                    result["ok"]?.Type == JTokenType.Boolean && result["message"]?.Type == JTokenType.String)
                    FinishCreationUpload(result);
                else if (kind == "create_retry" && creationUpload.Offset == creationUpload.Bytes.Length)
                {
                    creationUpload.Offset = 0;
                    creationUpload.SendAt = Time.unscaledTime + 1f;
                }
            }
            return true;
        }

        private void ReceiveCreationCheck(ulong peer, string client, int sequence)
        {
            if (creationInboxes.TryGetValue(peer, out var inbox) && inbox.Client == client && sequence <= inbox.LastSequence)
            {
                if (sequence == inbox.LastSequence) SendCreationResult(peer, inbox, sequence);
                return;
            }
            SendDirector(peer, "create_retry", ("grant", creationGrant), ("client", client), ("sequence", sequence));
        }

        private void ReceiveCreationChunk(ulong peer, string client, int sequence, JObject message)
        {
            if (!ReadSceneInteger(message, "size", out int size) || size < 6 || size > DirectorCreationPayload.MaxBytes ||
                !ReadSceneInteger(message, "offset", out int offset) || offset >= size || offset % DirectorSceneTransfer.ChunkBytes != 0 ||
                message["creation"]?.Type != JTokenType.String || message["data"]?.Type != JTokenType.String) return;
            string kind = (string)message["creation"];
            if (kind is not ("scene" or "prop")) return;
            int count = Math.Min(DirectorSceneTransfer.ChunkBytes, size - offset);
            string encoded = (string)message["data"];
            if (encoded.Length != 4 * ((count + 2) / 3)) return;

            float now = Time.unscaledTime;
            if (!creationInboxes.TryGetValue(peer, out var inbox)) creationInboxes[peer] = inbox = new CreationInbox();
            if (inbox.Client != client)
            {
                if (offset != 0 || now < inbox.AcceptAt) return;
                inbox = new CreationInbox { Client = client };
                creationInboxes[peer] = inbox;
            }
            if (sequence <= inbox.LastSequence)
            {
                if (offset == 0 && sequence == inbox.LastSequence) SendCreationResult(peer, inbox, sequence);
                return;
            }
            if (offset == 0)
            {
                if (now < inbox.AcceptAt || (inbox.Bytes != null && sequence < inbox.Sequence)) return;
                inbox.Bytes = new byte[size];
                inbox.Sequence = sequence;
                inbox.Offset = 0;
                inbox.Kind = kind;
                inbox.Deadline = now + CreationDeadline;
                inbox.AcceptAt = now + 1f;
            }
            if (inbox.Bytes == null || inbox.Kind != kind || inbox.Sequence != sequence || size != inbox.Bytes.Length ||
                inbox.Offset != offset || now >= inbox.Deadline ||
                !Convert.TryFromBase64String(encoded, inbox.Bytes.AsSpan(offset, count), out int written) || written != count) return;
            inbox.Offset += count;
            if (inbox.Offset != size) return;

            var payload = inbox.Bytes;
            inbox.Bytes = null;
            inbox.LastSequence = sequence;
            inbox.AcceptAt = now + 1f;
            JObject result;
            try
            {
                var requester = DirectorPlayers().FirstOrDefault(player => player.SteamID == peer);
                if (!requester || !requester.IsServerInitialized) result = Outcome(false, "房主尚未找到你的房间角色。");
                else if (directorDuel.Active) result = Outcome(false, "请先结束当前单挑。");
                else if (!DirectorCreationPayload.TryDecode(payload, kind == "prop", out var data, out var model))
                    result = Outcome(false, "收到的共创数据无效。");
                else result = kind == "scene" ? ApplyGuestScene(requester, data) : ApplyGuestProp(requester, data, model);
            }
            catch (Exception error)
            {
                ReportDirectorError(error);
                result = Outcome(false, "房主端未能完成这项创作。");
            }
            inbox.LastResult = Outcome((bool?)result?["ok"] == true,
                CleanDirectorNotice((string)result?["message"] ?? "房主端没有返回结果。", 120));
            SendCreationResult(peer, inbox, sequence);
        }

        private void SendCreationResult(ulong peer, CreationInbox inbox, int sequence) => SendDirector(peer, "create_result",
            ("grant", creationGrant), ("client", inbox.Client), ("sequence", sequence), ("result", inbox.LastResult));
    }
}
