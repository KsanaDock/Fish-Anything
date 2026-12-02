using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Steamworks;

namespace GullSync
{
    internal sealed class DirectorLink : IDisposable
    {
        private const int Channel = 0x47445231;
        private const int MaxBytes = 1600;
        private const int MaxWorldFrameBytes = 4 * ((DirectorSceneTransfer.ChunkBytes + 2) / 3) + 512;
        private const string ReadyKey = "ksana_director_v1";
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly IntPtr[] frames = new IntPtr[8];
        private readonly Action<ulong, JObject> receive;
        private readonly Func<bool> acceptCreation;
        private Callback<SteamNetworkingMessagesSessionRequest_t> sessionRequests;
        private ulong room, local, host;
        private string epoch;
        private bool advertised;

        internal DirectorLink(Action<ulong, JObject> receive, Func<bool> acceptCreation)
        {
            this.receive = receive;
            this.acceptCreation = acceptCreation;
        }

        internal bool Ready => room != 0 && local != 0 && host != 0 && epoch != null;

        internal bool IsReadyPeer(ulong peer) => Ready && peer != 0 && peer != local &&
            SteamManager.IsCurrentLobbyMember(new CSteamID(peer)) &&
            SteamMatchmaking.GetLobbyMemberData(new CSteamID(room), new CSteamID(peer), ReadyKey) == epoch;

        internal void SetRoom(ulong currentRoom, ulong currentLocal, ulong currentHost, string currentEpoch)
        {
            if (room == currentRoom && local == currentLocal && host == currentHost && epoch == currentEpoch) return;
            ClearAdvertisement();
            room = currentRoom;
            local = currentLocal;
            host = currentHost;
            epoch = currentEpoch;
        }

        private void ClearAdvertisement()
        {
            if (advertised && room != 0 && SteamManager.CurrentLobbyID.m_SteamID == room)
                SteamMatchmaking.SetLobbyMemberData(new CSteamID(room), ReadyKey, "");
            advertised = false;
        }

        private bool AllowedPeer(ulong peer) => (local == host || peer == host) && IsReadyPeer(peer);

        private void Accept(SteamNetworkingMessagesSessionRequest_t request)
        {
            if (AllowedPeer(request.m_identityRemote.GetSteamID64()))
                SteamNetworkingMessages.AcceptSessionWithUser(ref request.m_identityRemote);
        }

        internal void Tick()
        {
            if (!Ready) return;
            if (sessionRequests == null)
            {
                SteamNetworkingUtils.InitRelayNetworkAccess();
                sessionRequests = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(Accept);
            }
            if (!advertised)
            {
                SteamMatchmaking.SetLobbyMemberData(new CSteamID(room), ReadyKey, epoch);
                advertised = true;
            }
            int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(Channel, frames, frames.Length);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var message = SteamNetworkingMessage_t.FromIntPtr(frames[i]);
                    ulong peer = message.m_identityPeer.GetSteamID64();
                    if (!AllowedPeer(peer) || message.m_cbSize < 2 || message.m_cbSize > MaxWorldFrameBytes ||
                        (message.m_cbSize > MaxBytes && peer != host && !acceptCreation())) continue;
                    var bytes = new byte[message.m_cbSize];
                    Marshal.Copy(message.m_pData, bytes, 0, bytes.Length);
                    JObject body;
                    try
                    {
                        using var reader = new JsonTextReader(new StringReader(Utf8.GetString(bytes))) { MaxDepth = 12 };
                        body = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                        if (reader.Read()) continue;
                    }
                    catch (JsonException) { continue; }
                    catch (DecoderFallbackException) { continue; }
                    if (message.m_cbSize > MaxBytes && !IsLargePayload(body, peer == host)) continue;
                    if (body["epoch"]?.Type == JTokenType.String && (string)body["epoch"] == epoch)
                        receive(peer, body);
                }
            }
            finally
            {
                for (int i = 0; i < count; i++) SteamNetworkingMessage_t.Release(frames[i]);
            }
        }

        internal bool Send(ulong peer, JObject body, bool reliable = true)
        {
            if (!AllowedPeer(peer)) return false;
            body["epoch"] = epoch;
            byte[] bytes = Utf8.GetBytes(body.ToString(Formatting.None));
            int limit = IsLargePayload(body, local == host) ? MaxWorldFrameBytes : MaxBytes;
            if (bytes.Length > limit) return false;
            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID64(peer);
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                int flags = reliable ? Constants.k_nSteamNetworkingSend_Reliable | Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession
                    : Constants.k_nSteamNetworkingSend_UnreliableNoDelay;
                return SteamNetworkingMessages.SendMessageToUser(ref identity, pin.AddrOfPinnedObject(),
                    (uint)bytes.Length, flags, Channel) == EResult.k_EResultOK;
            }
            finally { pin.Free(); }
        }

        private static bool IsLargePayload(JObject body, bool fromHost) => body["kind"]?.Type == JTokenType.String &&
            (fromHost ? (string)body["kind"] is "world_state" or "world_chunk" : (string)body["kind"] == "create_chunk");

        public void Dispose()
        {
            ClearAdvertisement();
            sessionRequests?.Dispose();
            sessionRequests = null;
            room = local = host = 0;
            epoch = null;
        }
    }
}
