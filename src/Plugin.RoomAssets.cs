using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Steamworks;
using UnityEngine;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private const string AssetListKey = "ksana_room_heads_v1";
        private const string EquippedKey = "ksana_equipped_head_v1";

        private Dictionary<string, RoomAssets.Entry> publishedAssets = new Dictionary<string, RoomAssets.Entry>();
        private readonly Dictionary<ulong, string> peerEquipped = new Dictionary<ulong, string>();
        private readonly Dictionary<ulong, string> peerListHashes = new Dictionary<ulong, string>();
        private readonly Dictionary<ulong, Dictionary<string, RoomAssets.Entry>> peerLists =
            new Dictionary<ulong, Dictionary<string, RoomAssets.Entry>>();
        private readonly Dictionary<(ulong Peer, string List, string Hash), (int Count, float RetryAt)> assetAttempts =
            new Dictionary<(ulong, string, string), (int, float)>();
        private readonly HashSet<string> markedAssets = new HashSet<string>();
        private byte[] listBytes;
        private string listHash, equippedHash = Original;
        private bool assetPicker;
        private AssetDownload assetDownload;

        private sealed class AssetDownload
        {
            internal ulong Peer;
            internal string ListHash;
            // No entry means the response is the asset list itself.
            internal RoomAssets.Entry Entry;
            internal CancellationTokenSource Cancellation;
            internal Task<byte[]> Task;
        }

        private bool InRoom => local != 0 && lobby != 0 && SteamManager.CurrentLobbyID.m_SteamID == lobby;

        private void EquipInRoom()
        {
            if (skin == Original)
            {
                equippedHash = Original;
                Forget(local);
            }
            else
            {
                byte[] bytes = catalog.Load(skin);
                equippedHash = HeadPacket.Hash(bytes);
                ApplyModel(local, bytes, equippedHash);
            }
            SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobby), EquippedKey, equippedHash);
            UpdateLegacyOffer();
        }

        private void PublishAssets(IEnumerable<string> ids)
        {
            if (!InRoom) throw new InvalidOperationException("先进入 Steam 房间，再分享头套资产。");
            var next = new Dictionary<string, RoomAssets.Entry>(publishedAssets);
            foreach (string id in ids)
            {
                if (id == Original) continue;
                var hash = HeadPacket.Hash(catalog.Load(id));
                next[hash] = new RoomAssets.Entry(hash, catalog.Label(id), catalog.ReadCredit(id));
            }
            if (next.Count == 0 && directorHeadAssets.Count == 0)
                throw new InvalidDataException("先选择要分享的头套。");
            UpdatePublishedAssetList(next);
            publishedAssets = next;
            UpdateLegacyOffer();
            assetPicker = false;
            markedAssets.Clear();
            Notify($"本房间正在分享 {publishedAssets.Count} 个头套资产。");
        }

        private void UpdatePublishedAssetList(Dictionary<string, RoomAssets.Entry> selected)
        {
            var combined = new Dictionary<string, RoomAssets.Entry>(selected);
            foreach (var pair in directorHeadAssets) combined.TryAdd(pair.Key, pair.Value);
            byte[] bytes = combined.Count == 0 ? null : RoomAssets.Write(combined);
            string digest = bytes == null ? null : HeadPacket.Hash(bytes);
            SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobby), AssetListKey, digest ?? "");
            listHash = digest;
            listBytes = bytes;
        }

        private bool HasSteamShare(ulong room, string hash) =>
            room == lobby && InRoom && (hash == null ? listBytes != null : hash == listHash ||
                publishedAssets.ContainsKey(hash) || directorHeadAssets.ContainsKey(hash));

        private byte[] GetSteamShare(ulong room, string hash)
        {
            if (!HasSteamShare(room, hash)) return null;
            if (hash == null || hash == listHash) return listBytes;
            if (hash == sharedHash) return sharedBytes;
            return catalog.LoadMatching(hash);
        }

        private void StopDistribution()
        {
            if (InRoom) SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobby), AssetListKey, "");
            publishedAssets.Clear();
            directorHeadAssets.Clear();
            listHash = null;
            listBytes = null;
            StopLegacyOffer();
            status = "已停止分发。好友已经收到的头套可继续使用。";
        }

        private void ReadAssetOffers(CSteamID room)
        {
            var previous = new Dictionary<ulong, string>(peerListHashes);
            peerEquipped.Clear();
            peerListHashes.Clear();
            foreach (var id in peers)
            {
                string worn = SteamMatchmaking.GetLobbyMemberData(room, id, EquippedKey);
                if (worn == Original || SteamAvatarLink.IsHash(worn)) peerEquipped[id.m_SteamID] = worn;
                string digest = SteamMatchmaking.GetLobbyMemberData(room, id, AssetListKey);
                if (SteamAvatarLink.IsHash(digest)) peerListHashes[id.m_SteamID] = digest;
            }
            foreach (var prior in previous)
                if (!peerListHashes.TryGetValue(prior.Key, out string digest) || digest != prior.Value)
                    peerLists.Remove(prior.Key);
            foreach (var key in new List<(ulong Peer, string List, string Hash)>(assetAttempts.Keys))
                if (!peerListHashes.TryGetValue(key.Peer, out string digest) || digest != key.List)
                    assetAttempts.Remove(key);
            if (assetDownload != null && (!peerListHashes.TryGetValue(assetDownload.Peer, out string expected) ||
                expected != assetDownload.ListHash)) assetDownload.Cancellation.Cancel();
        }

        private void UpdateRemoteWear()
        {
            foreach (var item in peerEquipped)
            {
                ulong member = item.Key;
                string hash = item.Value;
                if (versions.TryGetValue(member, out string already) && already == hash) continue;
                Forget(member);
                if (hash == Original) continue;
                byte[] bytes = catalog.LoadMatching(hash);
                if (bytes != null) Run(() => ApplyModel(member, bytes, hash));
            }
        }

        private void SyncAssetLists()
        {
            if (!InRoom || assetDownload != null || request != null) return;
            foreach (var pair in peerListHashes)
                if (!peerLists.ContainsKey(pair.Key) && TryStartAssetDownload(pair.Key, pair.Value, null)) return;

            // Wearable heads arrive first even when several people published a large collection.
            foreach (string hash in peerEquipped.Values)
            {
                if (hash == Original || catalog.HasAsset(hash)) continue;
                foreach (var item in peerLists)
                    if (item.Value.TryGetValue(hash, out var entry) &&
                        TryStartAssetDownload(item.Key, peerListHashes[item.Key], entry)) return;
            }
            foreach (var item in peerLists)
                foreach (var entry in item.Value.Values)
                    if (!catalog.HasAsset(entry.Hash) && TryStartAssetDownload(item.Key, peerListHashes[item.Key], entry))
                        return;
        }

        private bool TryStartAssetDownload(ulong peer, string digest, RoomAssets.Entry entry)
        {
            string hash = entry?.Hash ?? digest;
            var key = (peer, digest, hash);
            float now = Time.unscaledTime;
            if (assetAttempts.TryGetValue(key, out var attempt) &&
                (attempt.Count >= 2 || now < attempt.RetryAt)) return false;
            assetAttempts[key] = (attempt.Count + 1, now + 7f);
            var pending = new AssetDownload
            {
                Peer = peer, ListHash = digest, Entry = entry, Cancellation = new CancellationTokenSource()
            };
            try
            {
                pending.Task = steam.PullAsync(lobby, peer, hash, pending.Cancellation.Token);
                assetDownload = pending;
                return true;
            }
            catch (Exception error)
            {
                pending.Cancellation.Dispose();
                Logger.LogWarning("Batch appearance sync: " + error.Message);
                status = error.Message;
                return false;
            }
        }

        private void CompleteAssetDownload()
        {
            var pending = assetDownload;
            if (pending == null || !pending.Task.IsCompleted) return;
            assetDownload = null;
            try
            {
                byte[] bytes = pending.Task.GetAwaiter().GetResult();
                var peer = new CSteamID(pending.Peer);
                if (!InRoom || !SteamManager.IsCurrentLobbyMember(peer) ||
                    SteamMatchmaking.GetLobbyMemberData(new CSteamID(lobby), peer, AssetListKey) != pending.ListHash) return;
                if (pending.Entry == null)
                {
                    peerLists[pending.Peer] = RoomAssets.Read(bytes);
                    return;
                }
                var entry = pending.Entry;
                var mesh = GullModel.Decode(bytes);
                try
                {
                    if (!AvatarPackage.IsHead(mesh)) throw new InvalidDataException("收到的资产不是头套。");
                    string id = catalog.StoreReceived(bytes, entry.Hash, entry.Label);
                    catalog.SavePeerCredit(id, entry.Credit);
                    status = "已收到「" + catalog.Label(id) + "」，可在 F8 选用。";
                    Logger.LogInfo(status);
                }
                finally { if (mesh) Destroy(mesh); }
                UpdateRemoteWear();
                GameAvatar.Refresh(models, feathers);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                status = "头套接收失败：" + error.GetBaseException().Message;
                Logger.LogWarning(status);
            }
            finally { pending.Cancellation.Dispose(); }
        }

        private void ResetAssetRoom()
        {
            try
            {
                if (InRoom)
                {
                    var room = new CSteamID(lobby);
                    SteamMatchmaking.SetLobbyMemberData(room, AssetListKey, "");
                    SteamMatchmaking.SetLobbyMemberData(room, EquippedKey, Original);
                }
            }
            catch (InvalidOperationException error) { Logger.LogDebug(error.Message); }
            equippedHash = Original;
            publishedAssets.Clear();
            directorHeadAssets.Clear();
            listHash = null;
            listBytes = null;
            peerEquipped.Clear(); peerListHashes.Clear(); peerLists.Clear(); assetAttempts.Clear();
            assetPicker = false;
            markedAssets.Clear();
            if (assetDownload == null) return;
            assetDownload.Cancellation.Cancel();
            assetDownload.Task.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            assetDownload.Cancellation.Dispose();
            assetDownload = null;
        }

        private void DrawAssetPicker()
        {
            GUILayout.Label("分享头套资产");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("返回换头")) assetPicker = false;
            if (GUILayout.Button("全选并分享")) Run(() => PublishAssets(catalog.Ids));
            GUILayout.EndHorizontal();
            foreach (string id in catalog.Ids)
            {
                if (id == Original) continue;
                bool marked = markedAssets.Contains(id);
                if (!GUILayout.Button((marked ? "☑  " : "□  ") + catalog.Label(id), GUILayout.Height(34))) continue;
                if (marked) markedAssets.Remove(id);
                else markedAssets.Add(id);
            }
            GUI.enabled = markedAssets.Count != 0;
            if (GUILayout.Button($"分享所选（{markedAssets.Count}）")) Run(() => PublishAssets(markedAssets));
            GUI.enabled = true;
            GUILayout.Label(status);
            if (GUILayout.Button("关闭（F8）")) SetOpen(false);
        }

        private void DrawPeerAssets(CSteamID id, string name)
        {
            ulong member = id.m_SteamID;
            if (!peerListHashes.ContainsKey(member))
            {
                GUILayout.Label(name + "  ·  " + (versions.ContainsKey(member) ? "外观已同步" : "暂无资产分享"));
                return;
            }
            if (!peerLists.TryGetValue(member, out var list))
            {
                GUILayout.Label(name + "  ·  头像资产清单");
                string digest = peerListHashes[member];
                if (assetDownload?.Peer != member && assetAttempts.ContainsKey((member, digest, digest)) &&
                    GUILayout.Button("重试接收 · " + name)) assetAttempts.Remove((member, digest, digest));
                return;
            }
            int count = 0;
            foreach (var hash in list.Keys) if (catalog.HasAsset(hash)) count++;
            GUILayout.Label($"{name}  ·  头像资产 {count}/{list.Count}");
            if (count < list.Count && GUILayout.Button("重试接收 · " + name))
                foreach (var hash in list.Keys) assetAttempts.Remove((member, peerListHashes[member], hash));
        }
    }
}
