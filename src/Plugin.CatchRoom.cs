using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FishNet;
using Steamworks;
using UnityEngine;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private const string CatchRoomKey = "ksana_catch_room_v1";
        private const string CatchManifestKey = "ksana_catch_manifest_v1";
        private const string CatchPhysicsManifestKey = "ksana_catch_manifest_v2";
        private const string CatchLargeManifestKey = "ksana_catch_manifest_v3";
        private const string CatchConsentKey = "ksana_catch_consent_v1";
        private const int CatchChannel = 0x47534331;
        private const int CatchRoomBudget = 16 * 1024 * 1024;

        private sealed class PublishedCatch
        {
            internal Item Item;
            internal CatchRoomCatalog.Entry Entry;
            internal byte[] Bytes;
        }

        private sealed class CatchTransfer
        {
            internal string Hash;
            internal bool IsManifest;
            internal CancellationTokenSource Cancellation;
            internal Task<byte[]> Task;
        }

        private SteamAvatarLink catchSteam;
        private ulong catchHost;
        private string catchEpoch, catchAcceptedScope, catchNotifiedScope;
        private string catchManifestHash, wantedCatchManifest, receivedCatchManifest;
        private string catchPhysicsManifestHash, catchLargeManifestHash;
        private byte[] catchManifestBytes;
        private byte[] catchPhysicsManifestBytes;
        private byte[] catchLargeManifestBytes;
        private readonly List<PublishedCatch> publishedCatches = new List<PublishedCatch>();
        private readonly Dictionary<string, byte[]> receivedCatchModels = new Dictionary<string, byte[]>();
        private readonly Dictionary<int, Item> appliedCatches = new Dictionary<int, Item>();
        private readonly HashSet<(int ObjectId, string Hash)> rejectedCatches =
            new HashSet<(int, string)>();
        private Dictionary<int, CatchRoomCatalog.Entry> receivedCatches = new Dictionary<int, CatchRoomCatalog.Entry>();
        private readonly Dictionary<string, float> catchRetryAt = new Dictionary<string, float>();
        private CatchTransfer catchTransfer;
        private float catchLogAfter;

        private string CatchScope => catchEpoch == null ? null :
            catchHost.ToString(CultureInfo.InvariantCulture) + ":" + catchEpoch;
        private bool AcceptingRoomCatches => CatchScope != null && catchAcceptedScope == CatchScope;
        private bool IsCatchRoomHost => InRoom && SteamMatchmaking.GetLobbyOwner(new CSteamID(lobby)).m_SteamID == local &&
            InstanceFinder.IsServerStarted;

        private void TickCatchRoom(bool poll)
        {
            try
            {
                if (!InRoom || !InstanceFinder.IsClientStarted)
                {
                    if (catchHost != 0 || catchAcceptedScope != null) ResetCatchRoom();
                    catchSteam?.Tick(0, 0);
                    return;
                }
                catchSteam ??= new SteamAvatarLink(GetCatchShare, CanServeCatchShare, CatchChannel,
                    CanServeCatchPeer, "房间模型", timeoutSeconds: 9);
                if (poll) CheckCatchRoom();
                catchSteam.Tick(lobby, local);
                CompleteCatchTransfer();
                if (poll && AcceptingRoomCatches) SyncRoomCatches();
            }
            catch (Exception error)
            {
                if (Time.unscaledTime >= catchLogAfter)
                {
                    catchLogAfter = Time.unscaledTime + 4f;
                    Logger.LogWarning("Catch room: " + error.GetBaseException().Message);
                }
            }
        }

        private void CheckCatchRoom()
        {
            var room = new CSteamID(lobby);
            ulong host = SteamMatchmaking.GetLobbyOwner(room).m_SteamID;
            string epoch = null;
            if (host == local)
            {
                if (InstanceFinder.IsServerStarted)
                    epoch = catchHost == host ? catchEpoch ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
            }
            else if (host != 0) epoch = SteamMatchmaking.GetLobbyMemberData(room, new CSteamID(host), CatchRoomKey);
            if (!Guid.TryParseExact(epoch, "N", out _)) epoch = null;
            if (host != catchHost || epoch != catchEpoch)
            {
                ResetCatchRoom();
                catchHost = host;
                catchEpoch = epoch;
                if (host == local && epoch != null) SteamMatchmaking.SetLobbyMemberData(room, CatchRoomKey, epoch);
            }
            if (epoch == null) return;
            if (host == local)
            {
                if (publishedCatches.RemoveAll(p => !p.Item || !p.Item.IsServerInitialized ||
                    p.Item.ObjectId != p.Entry.ObjectId) != 0) UpdateCatchManifest();
                return;
            }
            if (catchNotifiedScope != CatchScope)
            {
                catchNotifiedScope = CatchScope;
                Notify("房主支持同步道具。按 F8 可在本房间开启自动接收。");
            }
            if (!AcceptingRoomCatches) return;
            var owner = new CSteamID(host);
            string digest = SteamMatchmaking.GetLobbyMemberData(room, owner, CatchLargeManifestKey);
            if (!SteamAvatarLink.IsHash(digest)) digest = SteamMatchmaking.GetLobbyMemberData(room, owner, CatchPhysicsManifestKey);
            if (!SteamAvatarLink.IsHash(digest)) digest = SteamMatchmaking.GetLobbyMemberData(room, owner, CatchManifestKey);
            string next = SteamAvatarLink.IsHash(digest) ? digest : null;
            if (wantedCatchManifest == next) return;
            wantedCatchManifest = next;
            catchRetryAt.Clear();
            // The prior snapshot may no longer be served once a new catch is published.
            // Keep the current display until the replacement manifest has arrived.
            catchTransfer?.Cancellation.Cancel();
            if (next == null) SetReceivedCatches(new Dictionary<int, CatchRoomCatalog.Entry>(), null);
        }

        private void DrawCatchRoomConsent()
        {
            if (catchEpoch == null) return;
            if (catchHost == local)
            {
                GUILayout.Label(I18n.T("自定义道具会同步给本房间已同意接收的玩家。", "Custom props sync to friends who opt in."));
                return;
            }
            if (AcceptingRoomCatches)
            {
                if (GUILayout.Button(I18n.T("停止自动接收道具", "Stop Receiving Props"))) Run(() => SetCatchConsent(false));
                return;
            }
            if (GUILayout.Button(I18n.T("允许本房间自动接收房主道具", "Receive Host Props in This Lobby"))) Run(() => SetCatchConsent(true));
        }

        private void SetCatchConsent(bool value)
        {
            if (!InRoom || catchHost == local || CatchScope == null ||
                SteamMatchmaking.GetLobbyOwner(new CSteamID(lobby)).m_SteamID != catchHost)
                throw new InvalidOperationException("房间或房主已变更，请重新确认。");
            catchAcceptedScope = value ? CatchScope : null;
            SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobby), CatchConsentKey, catchAcceptedScope ?? "");
            if (!value) ClearReceivedCatches();
            Notify(value ? "本房间已开启自动接收道具，离开房间后失效。" : "已停止接收本房间的自定义道具。");
        }

        private void PublishCatchAppearance(Item item, CatchJob job, float sizeMeters) =>
            PublishCatchAppearance(item, job.ModelBytes, job.DisplayName, job.Flair, sizeMeters);

        private void PublishCatchAppearance(Item item, byte[] bytes, string name, string flair, float sizeMeters,
            bool solid = true)
        {
            if (!IsCatchRoomHost || !item || !item.IsServerInitialized || !IsCatchModel(bytes)) return;
            if (catchHost != local || catchEpoch == null) CheckCatchRoom();
            if (catchHost != local || catchEpoch == null) return;
            string hash = HeadPacket.Hash(bytes);
            var record = new PublishedCatch
            {
                Item = item,
                Entry = new CatchRoomCatalog.Entry(item.ObjectId, item.ID, hash, name ?? "", flair, sizeMeters, solid),
                Bytes = publishedCatches.Find(c => c.Entry.Hash == hash)?.Bytes ?? bytes
            };
            CatchRoomCatalog.Write(new[] { record.Entry });
            publishedCatches.RemoveAll(c => !c.Item || !c.Item.IsServerInitialized || c.Entry.ObjectId == item.ObjectId);
            publishedCatches.Add(record);
            while (publishedCatches.Count > CatchRoomCatalog.MaxEntries ||
                publishedCatches.Select(c => c.Bytes).Distinct().Sum(b => b.Length) > CatchRoomBudget)
                publishedCatches.RemoveAt(0);
            UpdateCatchManifest();
        }

        private void UpdateCatchManifest()
        {
            var entries = publishedCatches.Select(p => p.Entry).ToArray();
            var legacy = entries.Where(entry => entry.SizeMeters <= CatchRoomCatalog.LegacyMaxSizeMeters).ToArray();
            catchManifestBytes = legacy.Length == 0 ? null : CatchRoomCatalog.Write(legacy);
            catchManifestHash = catchManifestBytes == null ? null : HeadPacket.Hash(catchManifestBytes);
            catchPhysicsManifestBytes = legacy.Length == 0 ? null : CatchRoomCatalog.WritePhysics(legacy);
            catchPhysicsManifestHash = catchPhysicsManifestBytes == null ? null : HeadPacket.Hash(catchPhysicsManifestBytes);
            // Older clients reject a whole manifest if it contains a model larger than 30 m.
            // Advertise the full set separately using the same GRC2 packet layout.
            catchLargeManifestBytes = legacy.Length == entries.Length ? null : CatchRoomCatalog.WritePhysics(entries);
            catchLargeManifestHash = catchLargeManifestBytes == null ? null : HeadPacket.Hash(catchLargeManifestBytes);
            var room = new CSteamID(lobby);
            SteamMatchmaking.SetLobbyMemberData(room, CatchManifestKey, catchManifestHash ?? "");
            SteamMatchmaking.SetLobbyMemberData(room, CatchPhysicsManifestKey, catchPhysicsManifestHash ?? "");
            SteamMatchmaking.SetLobbyMemberData(room, CatchLargeManifestKey, catchLargeManifestHash ?? "");
        }

        private bool CanServeCatchPeer(ulong peer)
        {
            if (catchHost != local || catchEpoch == null || !InRoom) return false;
            var room = new CSteamID(lobby);
            return SteamMatchmaking.GetLobbyMemberData(room, new CSteamID(peer), CatchConsentKey) == CatchScope;
        }

        private bool CanServeCatchShare(ulong room, string hash) => GetCatchShare(room, hash) != null;

        private byte[] GetCatchShare(ulong room, string hash)
        {
            if (room != lobby || catchHost != local || !IsCatchRoomHost) return null;
            if (hash == null || hash == catchManifestHash) return catchManifestBytes;
            if (hash == catchPhysicsManifestHash) return catchPhysicsManifestBytes;
            if (hash == catchLargeManifestHash) return catchLargeManifestBytes;
            return publishedCatches.Find(p => p.Entry.Hash == hash && p.Item &&
                p.Item.IsServerInitialized && p.Item.ObjectId == p.Entry.ObjectId)?.Bytes;
        }

        private static bool IsCatchModel(byte[] bytes) => bytes != null && bytes.Length >= 16 &&
            bytes.Length <= GullModel.MaxBytes && BitConverter.ToUInt32(bytes, 0) == HeadPacket.MeshMagic;

        private void SyncRoomCatches()
        {
            if (catchTransfer != null) return;
            if (wantedCatchManifest != receivedCatchManifest)
            {
                StartCatchTransfer(wantedCatchManifest, true);
                return;
            }
            var spawned = InstanceFinder.ClientManager?.Objects?.Spawned;
            foreach (var entry in receivedCatches.Values)
            {
                if (rejectedCatches.Contains((entry.ObjectId, entry.Hash)) ||
                    spawned == null || !spawned.TryGetValue(entry.ObjectId, out var networkObject) ||
                    !networkObject || !networkObject.IsClientInitialized) continue;
                var item = networkObject.GetComponent<Item>();
                if (!item || !item.IsClientInitialized || item.ID != entry.ItemId) continue;
                if (item.GetComponent<CatchAppearance>() || item.GetComponent<CatchFlight>()) continue;
                if (!receivedCatchModels.TryGetValue(entry.Hash, out var bytes))
                {
                    if (StartCatchTransfer(entry.Hash, false)) return;
                    continue;
                }
                ApplyRoomCatch(item, entry, bytes);
            }
        }

        private bool StartCatchTransfer(string hash, bool manifest)
        {
            if (hash == null || (catchRetryAt.TryGetValue(hash, out float retry) && Time.unscaledTime < retry)) return false;
            catchRetryAt[hash] = Time.unscaledTime + 4f;
            var download = new CatchTransfer { Hash = hash, IsManifest = manifest, Cancellation = new CancellationTokenSource() };
            try
            {
                download.Task = catchSteam.PullAsync(lobby, catchHost, hash, download.Cancellation.Token);
                catchTransfer = download;
                return true;
            }
            catch
            {
                download.Cancellation.Dispose();
                return false;
            }
        }

        private void CompleteCatchTransfer()
        {
            var transfer = catchTransfer;
            if (transfer == null || !transfer.Task.IsCompleted) return;
            catchTransfer = null;
            try
            {
                byte[] bytes = transfer.Task.GetAwaiter().GetResult();
                if (!AcceptingRoomCatches) return;
                if (transfer.IsManifest)
                {
                    if (transfer.Hash == wantedCatchManifest)
                        SetReceivedCatches(CatchRoomCatalog.Read(bytes), transfer.Hash);
                    return;
                }
                if (!IsCatchModel(bytes))
                {
                    foreach (var entry in receivedCatches.Values.Where(e => e.Hash == transfer.Hash))
                        rejectedCatches.Add((entry.ObjectId, entry.Hash));
                    return;
                }
                if (receivedCatches.Values.Any(e => e.Hash == transfer.Hash) &&
                    receivedCatchModels.Values.Sum(b => b.Length) + bytes.Length <= CatchRoomBudget)
                    receivedCatchModels[transfer.Hash] = bytes;
            }
            catch (OperationCanceledException) { }
            finally { transfer.Cancellation.Dispose(); }
        }

        private void SetReceivedCatches(Dictionary<int, CatchRoomCatalog.Entry> next, string digest)
        {
            foreach (var entry in appliedCatches.ToArray())
            {
                if (next.TryGetValue(entry.Key, out var incoming) && receivedCatches.TryGetValue(entry.Key, out var previous) &&
                    incoming.SameAppearance(previous)) continue;
                RemoveRoomCatch(entry.Value);
                appliedCatches.Remove(entry.Key);
            }
            var hashes = new HashSet<string>(next.Values.Select(e => e.Hash));
            foreach (string hash in receivedCatchModels.Keys.ToArray())
                if (!hashes.Contains(hash)) receivedCatchModels.Remove(hash);
            rejectedCatches.RemoveWhere(e => !next.TryGetValue(e.ObjectId, out var current) ||
                !receivedCatches.TryGetValue(e.ObjectId, out var previous) || !current.SameAppearance(previous));
            receivedCatches = next;
            receivedCatchManifest = digest;
        }

        // An explicit GRC2 false flag on a bird selects the flight lifecycle, which
        // manages the fitted collider itself. GRC1 still uses the generic appearance.
        private static Bird RoomFlight(Item item, CatchRoomCatalog.Entry entry) =>
            entry.HasSolidFlag && !entry.Solid ? item as Bird : null;

        private void ApplyRoomCatch(Item item, CatchRoomCatalog.Entry entry, byte[] bytes)
        {
            var flight = RoomFlight(item, entry);
            Mesh mesh = null;
            Material material = null;
            bool attached = false;
            try
            {
                if (!feathers) feathers = GullModel.CreateMaterial(out palette);
                mesh = GullModel.DecodeCatch(bytes, feathers, out material);
                bool cosmetic = !entry.Solid && entry.SizeMeters == 0f && entry.Name.Length == 0;
                attached = flight
                    ? CatchFlight.Apply(flight, mesh, material, entry.SizeMeters, bytes, entry.Hash)
                    : cosmetic ? CatchAppearance.ApplyCosmetic(item, mesh, material)
                    : CatchAppearance.Apply(item.gameObject, mesh, material, entry.SizeMeters);
                if (!attached)
                    throw new InvalidDataException("房间模型无法显示在此道具上。");
                if (entry.Solid) CatchAppearance.AddSolid(item, bytes, entry.Hash);
                CatchFlair.Apply(item, entry.Flair);
                CatchName.Apply(item, entry.Name, entry.Flair, announce: false);
                appliedCatches[entry.ObjectId] = item;
            }
            catch (Exception error)
            {
                if (attached) RemoveRoomCatch(item);
                else
                {
                    if (mesh) Destroy(mesh);
                    CatchColors.DestroyMaterial(material);
                }
                rejectedCatches.Add((entry.ObjectId, entry.Hash));
                Logger.LogWarning("Catch room model: " + error.GetBaseException().Message);
            }
        }

        private static void RemoveRoomCatch(Item item)
        {
            if (!item) return;
            CatchName.Remove(item);
            if (item is Bird bird) CatchFlight.Remove(bird);
            CatchAppearance.Remove(item.gameObject);
        }

        private void ClearReceivedCatches()
        {
            if (catchTransfer != null)
            {
                catchTransfer.Cancellation.Cancel();
                catchTransfer.Task.ContinueWith(t => { var error = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                catchTransfer.Cancellation.Dispose();
                catchTransfer = null;
            }
            foreach (var item in appliedCatches.Values) RemoveRoomCatch(item);
            appliedCatches.Clear();
            receivedCatches.Clear();
            receivedCatchModels.Clear(); rejectedCatches.Clear(); catchRetryAt.Clear();
            wantedCatchManifest = receivedCatchManifest = null;
        }

        private void ResetCatchRoom()
        {
            try
            {
                if (catchHost != 0 && InRoom)
                {
                    var room = new CSteamID(lobby);
                    if (catchHost == local && catchEpoch != null)
                    {
                        SteamMatchmaking.SetLobbyMemberData(room, CatchManifestKey, "");
                        SteamMatchmaking.SetLobbyMemberData(room, CatchPhysicsManifestKey, "");
                        SteamMatchmaking.SetLobbyMemberData(room, CatchLargeManifestKey, "");
                        SteamMatchmaking.SetLobbyMemberData(room, CatchRoomKey, "");
                    }
                    if (catchAcceptedScope != null) SteamMatchmaking.SetLobbyMemberData(room, CatchConsentKey, "");
                }
            }
            catch (InvalidOperationException error) { Logger.LogDebug(error.Message); }
            catchHost = 0;
            catchEpoch = catchAcceptedScope = catchNotifiedScope = null;
            catchManifestBytes = catchPhysicsManifestBytes = catchLargeManifestBytes = null;
            catchManifestHash = catchPhysicsManifestHash = catchLargeManifestHash = null;
            publishedCatches.Clear();
            ClearReceivedCatches();
        }

        private void DisposeCatchRoom() => catchSteam?.Dispose();
    }
}
