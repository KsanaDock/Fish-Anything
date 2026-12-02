using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace GullSync
{
    // BCL only, .NET Framework 4.5+ / Unity Mono. No game API runs on a worker.
    // The invitation is a bearer capability. Deliver it via a trusted channel.
    public sealed class PeerLink : IDisposable
    {
        public const int MaxModelBytes = 2 * 1024 * 1024;
        public const int OfferMinutes = 10;
        private const int DeadlineMs = 20000;
        private const int NonceSize = 32;
        private const int TagSize = 32;
        private const string Prefix = "gull1";
        private readonly object gate = new object();
        private Session session;
        private bool disposed;

        public static IPAddress[] LocalAddresses()
        {
            var preferred = new List<IPAddress>();
            var other = new List<IPAddress>();
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                var properties = nic.GetIPProperties();
                bool hasGateway;
                try
                {
                    hasGateway = properties.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                }
                catch (NetworkInformationException) { hasGateway = false; }
                catch (NotImplementedException) { hasGateway = false; }
                foreach (UnicastIPAddressInformation item in properties.UnicastAddresses)
                {
                    var ip = item.Address;
                    if (!IsPrivate(ip) || IPAddress.IsLoopback(ip)) continue;
                    (hasGateway && ip.GetAddressBytes()[0] != 169 ? preferred : other).Add(ip);
                }
            }
            return preferred.Concat(other).Distinct().Concat(new[] { IPAddress.Loopback }).ToArray();
        }

        private static bool IsPrivate(IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = address.GetAddressBytes();
            return b[0] == 127 || b[0] == 10 || (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 169 && b[1] == 254);
        }

        public string Share(IPAddress bind, ulong steamOwner, ulong lobby, byte[] validatedModel)
        {
            if (Array.IndexOf(LocalAddresses(), bind) < 0)
                throw new ArgumentException("Select a private local IPv4 interface.", "bind");
            if (lobby == 0 || steamOwner == 0) throw new ArgumentException("A Steam lobby and owner are required.");
            byte[] snapshot = CopyModel(validatedModel);
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("PeerLink");
                var next = new Session(bind, snapshot, steamOwner, lobby);
                if (session != null) session.Stop();
                session = next;
                return string.Join("/", new[] { Prefix, bind.ToString(), Number((ulong)next.Port),
                    Number(lobby), Number(steamOwner), Convert.ToBase64String(next.Key).TrimEnd('=')
                        .Replace('+', '-').Replace('/', '_') });
            }
        }

        public void UpdateModel(byte[] validatedModel)
        {
            byte[] snapshot = CopyModel(validatedModel);
            lock (gate)
            {
                if (session == null) throw new InvalidOperationException("Start sharing first.");
                session.UpdateModel(snapshot);
            }
        }

        private static byte[] CopyModel(byte[] model)
        {
            if (model == null || model.Length == 0 || model.Length > MaxModelBytes)
                throw new ArgumentException("The model must be between 1 byte and 2 MiB.");
            return (byte[])model.Clone();
        }

        public void Stop()
        {
            lock (gate)
            {
                if (session != null) session.Stop();
                session = null;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                Stop();
            }
        }

        private static string Number(ulong value) { return value.ToString(CultureInfo.InvariantCulture); }

        private sealed class Invite
        {
            internal IPAddress Address;
            internal int Port;
            internal ulong Lobby, Owner;
            internal byte[] Key;

            internal static Invite Parse(string text)
            {
                if (text == null || text.Length > 200) throw new FormatException("Invalid gull invitation.");
                string[] fields = text.Trim().Split('/');
                var invite = new Invite();
                if (fields.Length != 6 || fields[0] != Prefix ||
                    !IPAddress.TryParse(fields[1], out invite.Address) || !IsPrivate(invite.Address) ||
                    fields[1] != invite.Address.ToString() ||
                    !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out invite.Port) ||
                    invite.Port < 1 || invite.Port > 65535 ||
                    !ulong.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out invite.Lobby) ||
                    !ulong.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out invite.Owner) ||
                    invite.Lobby == 0 || invite.Owner == 0 || fields[5].Length != 43)
                    throw new FormatException("Invalid gull invitation.");
                invite.Key = Convert.FromBase64String(fields[5].Replace('-', '+').Replace('_', '/') + "=");
                if (invite.Key.Length != NonceSize) throw new FormatException("Invalid invitation key.");
                return invite;
            }
        }

        public static ulong InviteOwner(string invite) { return Invite.Parse(invite).Owner; }

        public static async Task<byte[]> PullAsync(string invite, ulong expectedLobby, ulong expectedOwner, CancellationToken cancel)
        {
            Invite target = Invite.Parse(invite);
            if (target.Lobby != expectedLobby || target.Owner != expectedOwner)
                throw new InvalidDataException("Invitation does not match the selected lobby and owner.");
            cancel.ThrowIfCancellationRequested();
            using (var client = new TcpClient(AddressFamily.InterNetwork))
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            using (limit.Token.Register(client.Close))
            {
                limit.CancelAfter(DeadlineMs);
                try
                {
                    await client.ConnectAsync(target.Address, target.Port).ConfigureAwait(false);
                    NetworkStream stream = client.GetStream();
                    byte[] challenge = await ReadAsync(stream, NonceSize, limit.Token).ConfigureAwait(false);
                    byte[] nonce = RandomBytes();
                    byte[] proof = Proof(target.Key, target.Owner, target.Lobby, 1, challenge, nonce, null);
                    await stream.WriteAsync(nonce, 0, nonce.Length, limit.Token).ConfigureAwait(false);
                    await stream.WriteAsync(proof, 0, proof.Length, limit.Token).ConfigureAwait(false);
                    byte[] header = await ReadAsync(stream, 4, limit.Token).ConfigureAwait(false);
                    int length = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(header, 0));
                    if (length < 1 || length > MaxModelBytes) throw new InvalidDataException("Invalid model length.");
                    byte[] tag = await ReadAsync(stream, TagSize, limit.Token).ConfigureAwait(false);
                    byte[] model = await ReadAsync(stream, length, limit.Token).ConfigureAwait(false);
                    if (!Same(tag, Proof(target.Key, target.Owner, target.Lobby, 2, challenge, nonce, model)))
                        throw new InvalidDataException("Model authentication failed.");
                    limit.Token.ThrowIfCancellationRequested();
                    return model;
                }
                catch (Exception)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (limit.IsCancellationRequested) throw new TimeoutException("Peer transfer timed out.");
                    throw;
                }
            }
        }

        private static async Task<byte[]> ReadAsync(NetworkStream stream, int count, CancellationToken cancel)
        {
            byte[] data = new byte[count];
            for (int pos = 0; pos < count;)
            {
                int n = await stream.ReadAsync(data, pos, count - pos, cancel).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException("Peer disconnected.");
                pos += n;
            }
            return data;
        }

        private static byte[] RandomBytes()
        {
            var value = new byte[NonceSize];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(value);
            return value;
        }

        // Authenticate request and response separately. A fresh challenge from each
        // side prevents an earlier transfer being replayed as the latest snapshot.
        private static byte[] Proof(byte[] key, ulong owner, ulong lobby, byte purpose, byte[] challenge, byte[] nonce, byte[] model)
        {
            const int prefixSize = 17;
            byte[] transcript = new byte[prefixSize + 2 * NonceSize + (model == null ? 0 : TagSize)];
            transcript[0] = purpose;
            for (int i = 0; i < 8; i++)
            {
                transcript[1 + i] = (byte)(owner >> (8 * i));
                transcript[9 + i] = (byte)(lobby >> (8 * i));
            }
            Buffer.BlockCopy(challenge, 0, transcript, prefixSize, NonceSize);
            Buffer.BlockCopy(nonce, 0, transcript, prefixSize + NonceSize, NonceSize);
            if (model != null)
                using (var hash = SHA256.Create())
                    Buffer.BlockCopy(hash.ComputeHash(model), 0, transcript, prefixSize + 2 * NonceSize, TagSize);
            using (var mac = new HMACSHA256(key)) return mac.ComputeHash(transcript);
        }

        private static bool Same(byte[] a, byte[] b)
        {
            int diff = 0;
            for (int i = 0; i < TagSize; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private sealed class Session
        {
            internal readonly byte[] Key = RandomBytes();
            internal readonly int Port;
            private readonly TcpListener listener;
            private readonly ulong owner, lobby;
            private readonly object gate = new object();
            private readonly HashSet<TcpClient> readers = new HashSet<TcpClient>();
            private readonly Timer expires;
            private byte[] model;
            private bool stopped;

            internal Session(IPAddress bind, byte[] snapshot, ulong owner, ulong lobby)
            {
                model = snapshot;
                this.owner = owner;
                this.lobby = lobby;
                listener = new TcpListener(bind, 0);
                try
                {
                    listener.Start(4);
                    Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    expires = new Timer(delegate { Stop(); }, null, OfferMinutes * 60000, Timeout.Infinite);
                    var thread = new Thread(AcceptLoop) { IsBackground = true, Name = "GullSync share" };
                    thread.Start();
                }
                catch
                {
                    Stop();
                    throw;
                }
            }

            internal void UpdateModel(byte[] snapshot)
            {
                lock (gate)
                {
                    if (stopped) throw new InvalidOperationException("This invitation has expired.");
                    model = snapshot;
                }
            }

            private void AcceptLoop()
            {
                try
                {
                    while (true)
                    {
                        TcpClient client = listener.AcceptTcpClient();
                        lock (gate)
                        {
                            if (stopped || readers.Count >= 4 ||
                                !IsPrivate(((IPEndPoint)client.Client.RemoteEndPoint).Address))
                            {
                                client.Close();
                                if (stopped) return;
                                continue;
                            }
                            readers.Add(client);
                        }
                        ThreadPool.QueueUserWorkItem(Serve, client);
                    }
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
                finally { Stop(); }
            }

            private void Serve(object state)
            {
                var client = (TcpClient)state;
                try
                {
                    using (new Timer(delegate { client.Close(); }, null, DeadlineMs, Timeout.Infinite))
                    using (var stream = client.GetStream())
                    using (var reader = new BinaryReader(stream))
                    {
                        byte[] challenge = RandomBytes();
                        stream.Write(challenge, 0, challenge.Length);
                        byte[] nonce = reader.ReadBytes(NonceSize);
                        byte[] tag = reader.ReadBytes(TagSize);
                        if (nonce.Length != NonceSize || tag.Length != TagSize ||
                            !Same(tag, Proof(Key, owner, lobby, 1, challenge, nonce, null))) return;
                        byte[] snapshot;
                        lock (gate)
                        {
                            if (stopped) return;
                            snapshot = model;
                        }
                        byte[] length = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(snapshot.Length));
                        byte[] seal = Proof(Key, owner, lobby, 2, challenge, nonce, snapshot);
                        stream.Write(length, 0, length.Length);
                        stream.Write(seal, 0, seal.Length);
                        stream.Write(snapshot, 0, snapshot.Length);
                    }
                }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
                finally
                {
                    lock (gate) readers.Remove(client);
                    client.Close();
                }
            }

            internal void Stop()
            {
                lock (gate)
                {
                    if (stopped) return;
                    stopped = true;
                    if (expires != null) expires.Dispose();
                    listener.Stop();
                    foreach (TcpClient reader in readers) reader.Close();
                    model = null;
                }
            }
        }
    }
}
