using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Steamworks;

namespace GullSync
{
    internal sealed class SteamAvatarLink : IDisposable
    {
        private const int HeadChannel = 0x47534831;
        private const uint Magic = 0x31534847; // GHS1
        private const byte Request = 1, Chunk = 2;
        private const int RequestSize = 4 + 1 + 8 + 16 + 32;
        private const int ChunkHeaderSize = RequestSize + 8;
        private const int ChunkSize = 64 * 1024;
        private const int DefaultTimeoutSeconds = 45;
        private const int MaxUploads = 8;

        private readonly Func<ulong, string, byte[]> getOffer;
        private readonly Func<ulong, string, bool> canServe;
        private readonly Func<ulong, bool> authorizePeer;
        private readonly int channel;
        private readonly int timeoutSeconds;
        private readonly string transferName;
        private readonly Dictionary<ulong, Upload> uploads = new Dictionary<ulong, Upload>();
        private readonly Dictionary<ulong, (string Hash, long Time)> lastRequest =
            new Dictionary<ulong, (string, long)>();
        private readonly List<ulong> finished = new List<ulong>();
        private readonly IntPtr[] frames = new IntPtr[8];
        private Callback<SteamNetworkingMessagesSessionRequest_t> sessions;
        private ulong lobby, local;
        private Download download;

        private sealed class Download
        {
            internal ulong Peer;
            internal byte[] Request;
            internal byte[] Bytes;
            internal int Offset;
            internal string Hash;
            internal long Deadline;
            internal CancellationToken Token;
            internal readonly TaskCompletionSource<byte[]> Result =
                new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class Upload
        {
            internal byte[] Request, Bytes, Frame;
            internal string Hash;
            internal int Offset;
            internal long Deadline;
        }

        internal SteamAvatarLink(Func<ulong, string, byte[]> getOffer, Func<ulong, string, bool> canServe = null,
            int channel = HeadChannel, Func<ulong, bool> authorizePeer = null, string transferName = "头像",
            int timeoutSeconds = DefaultTimeoutSeconds)
        {
            this.getOffer = getOffer;
            this.canServe = canServe;
            this.channel = channel;
            this.authorizePeer = authorizePeer;
            this.transferName = transferName;
            this.timeoutSeconds = timeoutSeconds;
        }

        internal static bool IsHash(string hash)
        {
            if (hash == null || hash.Length != 64) return false;
            foreach (char c in hash)
                if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
            return true;
        }

        private bool IsPeer(ulong peer)
        {
            if (lobby == 0 || local == 0 || peer == 0 || peer == local) return false;
            var id = new CSteamID(lobby);
            int count = SteamMatchmaking.GetNumLobbyMembers(id);
            for (int i = 0; i < count; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(id, i).m_SteamID == peer) return true;
            return false;
        }

        private void Accept(SteamNetworkingMessagesSessionRequest_t session)
        {
            ulong peer = session.m_identityRemote.GetSteamID64();
            if (IsPeer(peer) && (download?.Peer == peer ||
                (CanReceiveRequest(peer) && (canServe?.Invoke(lobby, null) ?? getOffer(lobby, null) != null))))
                SteamNetworkingMessages.AcceptSessionWithUser(ref session.m_identityRemote);
        }

        private bool CanReceiveRequest(ulong peer) => authorizePeer?.Invoke(peer) ?? true;

        internal void Tick(ulong currentLobby, ulong currentPlayer)
        {
            if (currentLobby != lobby || currentPlayer != local)
            {
                Cancel();
                uploads.Clear();
                lastRequest.Clear();
                lobby = currentLobby;
                local = currentPlayer;
            }
            if (lobby == 0 || local == 0) return;

            long now = Stopwatch.GetTimestamp();
            if (download != null)
            {
                if (download.Token.IsCancellationRequested || !IsPeer(download.Peer)) Cancel();
                else if (now >= download.Deadline)
                {
                    download.Result.TrySetException(new TimeoutException("Steam " + transferName + "同步超时。"));
                    download = null;
                }
            }
            if (sessions == null)
            {
                SteamNetworkingUtils.InitRelayNetworkAccess();
                sessions = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(Accept);
            }
            int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(channel, frames, frames.Length);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var message = SteamNetworkingMessage_t.FromIntPtr(frames[i]);
                    int size = message.m_cbSize;
                    if (size < RequestSize || size > ChunkHeaderSize + ChunkSize) continue;
                    ulong peer = message.m_identityPeer.GetSteamID64();
                    if (!IsPeer(peer)) continue;
                    var bytes = new byte[size];
                    Marshal.Copy(message.m_pData, bytes, 0, size);
                    Receive(peer, bytes, now);
                }
            }
            finally
            {
                for (int i = 0; i < count; i++) SteamNetworkingMessage_t.Release(frames[i]);
            }
            PumpUploads(now);
            // Limit bookkeeping to members who can still use this room.
            if (lastRequest.Count > MaxUploads * 2)
            {
                finished.Clear();
                foreach (ulong peer in lastRequest.Keys) if (!IsPeer(peer)) finished.Add(peer);
                foreach (ulong peer in finished) lastRequest.Remove(peer);
            }
        }

        internal Task<byte[]> PullAsync(ulong room, ulong peer, string hash, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (download != null || room != lobby || !IsPeer(peer))
                throw new InvalidOperationException("Steam 房间或好友已变更，请重试同步。");
            if (!IsHash(hash)) throw new InvalidDataException(transferName + "指纹无效。");
            using var stream = new MemoryStream(RequestSize);
            using var writer = new BinaryWriter(stream);
            writer.Write(Magic);
            writer.Write(Request);
            writer.Write(lobby);
            writer.Write(Guid.NewGuid().ToByteArray());
            for (int i = 0; i < 64; i += 2)
                writer.Write(byte.Parse(hash.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            var frame = stream.ToArray();
            var result = Send(peer, frame);
            if (result != EResult.k_EResultOK) throw new IOException("Steam 好友连接失败：" + result);
            download = new Download { Peer = peer, Request = frame, Hash = hash, Token = token, Deadline = NextDeadline() };
            return download.Result.Task;
        }

        private long NextDeadline() => Stopwatch.GetTimestamp() + timeoutSeconds * Stopwatch.Frequency;

        private void Receive(ulong peer, byte[] frame, long now)
        {
            if (BitConverter.ToUInt32(frame, 0) != Magic || BitConverter.ToUInt64(frame, 5) != lobby) return;
            if (frame[4] == Request && frame.Length == RequestSize)
            {
                if (!CanReceiveRequest(peer)) return;
                if (!uploads.ContainsKey(peer) && uploads.Count >= MaxUploads) return;
                string hash = BitConverter.ToString(frame, RequestSize - 32, 32).Replace("-", "").ToLowerInvariant();
                if (lastRequest.TryGetValue(peer, out var last) && last.Hash == hash &&
                    now - last.Time < Stopwatch.Frequency / 2) return;
                byte[] snapshot = getOffer(lobby, hash);
                if (snapshot == null || snapshot.Length < 16 || snapshot.Length > PeerLink.MaxModelBytes) return;
                lastRequest[peer] = (hash, now);
                uploads[peer] = new Upload { Request = frame, Bytes = snapshot, Hash = hash, Deadline = NextDeadline() };
                return;
            }

            var active = download;
            if (frame[4] != Chunk || frame.Length <= ChunkHeaderSize || active == null || peer != active.Peer ||
                active.Token.IsCancellationRequested ||
                !frame.AsSpan(5, RequestSize - 5).SequenceEqual(active.Request.AsSpan(5))) return;
            int total = BitConverter.ToInt32(frame, RequestSize);
            int offset = BitConverter.ToInt32(frame, RequestSize + 4);
            int length = frame.Length - ChunkHeaderSize;
            if (total < 16 || total > PeerLink.MaxModelBytes || offset != active.Offset ||
                length != Math.Min(ChunkSize, total - offset) ||
                (active.Bytes != null && total != active.Bytes.Length)) return;
            active.Bytes ??= new byte[total];
            Buffer.BlockCopy(frame, ChunkHeaderSize, active.Bytes, offset, length);
            active.Offset += length;
            active.Deadline = NextDeadline();
            if (active.Offset != total) return;
            if (HeadPacket.Hash(active.Bytes) == active.Hash) active.Result.TrySetResult(active.Bytes);
            else active.Result.TrySetException(new InvalidDataException("收到的" + transferName + "与发布内容不一致。"));
            download = null;
        }

        private void PumpUploads(long now)
        {
            finished.Clear();
            foreach (var item in uploads)
            {
                ulong peer = item.Key;
                var upload = item.Value;
                if (now >= upload.Deadline || !IsPeer(peer) || !CanReceiveRequest(peer) ||
                    !(canServe?.Invoke(lobby, upload.Hash) ?? getOffer(lobby, upload.Hash) == upload.Bytes))
                {
                    finished.Add(peer);
                    continue;
                }
                int count = Math.Min(ChunkSize, upload.Bytes.Length - upload.Offset);
                if (upload.Frame == null)
                {
                    var frame = new byte[ChunkHeaderSize + count];
                    Buffer.BlockCopy(upload.Request, 0, frame, 0, RequestSize);
                    frame[4] = Chunk;
                    Buffer.BlockCopy(BitConverter.GetBytes(upload.Bytes.Length), 0, frame, RequestSize, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes(upload.Offset), 0, frame, RequestSize + 4, 4);
                    Buffer.BlockCopy(upload.Bytes, upload.Offset, frame, ChunkHeaderSize, count);
                    upload.Frame = frame;
                }
                var result = Send(peer, upload.Frame);
                if (result == EResult.k_EResultLimitExceeded) continue;
                if (result != EResult.k_EResultOK) { finished.Add(peer); continue; }
                upload.Frame = null;
                upload.Offset += count;
                upload.Deadline = NextDeadline();
                if (upload.Offset == upload.Bytes.Length) finished.Add(peer);
            }
            foreach (ulong peer in finished) uploads.Remove(peer);
        }

        private EResult Send(ulong peer, byte[] frame)
        {
            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID64(peer);
            var pin = GCHandle.Alloc(frame, GCHandleType.Pinned);
            try
            {
                const int flags = Constants.k_nSteamNetworkingSend_Reliable | Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession;
                return SteamNetworkingMessages.SendMessageToUser(ref identity, pin.AddrOfPinnedObject(),
                    (uint)frame.Length, flags, channel);
            }
            finally { pin.Free(); }
        }

        private void Cancel()
        {
            download?.Result.TrySetCanceled();
            download = null;
        }

        public void Dispose()
        {
            Cancel();
            uploads.Clear();
            lastRequest.Clear();
            sessions?.Dispose();
            sessions = null;
        }
    }
}
