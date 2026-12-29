using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
namespace SprocketTogether.Core
{
    public enum Mode : byte
    {
        Battle = 1, Editor = 2
    }

    public enum Msg : byte
    {
        Hello = 1, Welcome, Reject, Players, SetPlayer, Tank, Start, Chat, Leave,
        // everything from here on is relayed by the host to the other players
        State = 32, Shot, Health, Spawns, Loaded,
        // editor messages: handled by the host, which owns the shared document
        EditFull = 64, EditPatch, EditNack
    }

    public sealed class PlayerInfo
    {
        public int Id;
        public string Name = "";
        public byte Team;
        public bool Ready;
        public string Tank = "";
        public byte[] Blueprint; // gzip, filled in by Tank messages
    }

    public readonly struct Packet
    {
        public readonly Msg Type;
        public readonly int Sender;
        public readonly byte[] Data;
        public Packet(Msg t, int s, byte[] d)
        {
            Type = t;
            Sender = s;
            Data = d;
        }

        public BinaryReader Read() => new BinaryReader(new MemoryStream(Data, false), Encoding.UTF8);
    }

    public static class Wire
    {
        public const string ProtocolVersion = "0.1";
        public const int MaxFrame = 16 * 1024 * 1024, MaxUnpacked = 64 * 1024 * 1024, DefaultPort = 27886, MaxPlayers = 8;
        public static byte[] Pack(Action<BinaryWriter> write)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            write(w);
            w.Flush();
            return ms.ToArray();
        }

        public static void WriteBlob(this BinaryWriter w, byte[] b)
        {
            w.Write(b?.Length ?? 0);
            if (b != null)
                w.Write(b);
        }

        public static byte[] ReadBlob(this BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > MaxFrame)
                throw new InvalidDataException("bad blob size");
            var b = r.ReadBytes(n);
            if (b.Length != n)
                throw new EndOfStreamException();
            return b;
        }

        public static byte[] Zip(string s)
        {
            using var ms = new MemoryStream();
            using (var z = new GZipStream(ms, CompressionLevel.Fastest, true))
            {
                var b = Encoding.UTF8.GetBytes(s);
                z.Write(b, 0, b.Length);
            }
            return ms.ToArray();
        }

        public static string Unzip(byte[] data)
        {
            using var z = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
            using var o = new MemoryStream();
            var buf = new byte[65536];
            int n;
            while ((n = z.Read(buf, 0, buf.Length)) > 0)
            {
                if (o.Length + n > MaxUnpacked)
                    throw new InvalidDataException("data too large");
                o.Write(buf, 0, n);
            }
            return Encoding.UTF8.GetString(o.GetBuffer(), 0, (int)o.Length);
        }

        /// <summary>Names from other players end up in the UI and in tank names, so keep them short and printable.</summary>
        public static string CleanName(string s, int max = 24, string empty = "Player")
        {
            var c = new string((s ?? "").Where(ch => !char.IsControl(ch) && "<>[]\"\\/".IndexOf(ch) < 0).ToArray()).Trim();
            return c.Length == 0 ? empty : c.Length > max ? c.Substring(0, max) : c;
        }
    }

    internal sealed class Peer
    {
        public int Id;
        public bool Joined;
        private readonly Stream _s;
        private readonly BlockingCollection<byte[]> _out = new BlockingCollection<byte[]>(4096);
        private int _closed;
        public static Stream Open(TcpClient c)
        {
            c.NoDelay = true;
            c.SendTimeout = 10000;
            return c.GetStream();
        }

        public Peer(Stream s)
        {
            _s = s;
            new Thread(Writer) { IsBackground = true, Name = "ST-send" }.Start();
        }

        public bool Closed => _closed != 0;
        public void Send(byte[] frame)
        {
            if (!Closed && !_out.IsAddingCompleted)
            {
                try
                {
                    if (!_out.TryAdd(frame))
                        Close();
                }
                catch (InvalidOperationException) { }
            }
        }

        private void Writer()
        {
            try
            {
                foreach (var f in _out.GetConsumingEnumerable())
                    _s.Write(f, 0, f.Length);
            }
            catch { }
            try
            {
                _s.Close();
            }
            catch { }
        }

        /// <summary>Queued frames are still flushed so that a Reject reason reaches the other side.</summary>
        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                try
                {
                    _out.CompleteAdding();
                }
                catch { }
            }
        }

        public static byte[] Frame(Msg t, int sender, byte[] d)
        {
            var f = new byte[9 + d.Length];
            BitConverter.TryWriteBytes(new Span<byte>(f, 0, 4), 5 + d.Length);
            f[4] = (byte)t;
            BitConverter.TryWriteBytes(new Span<byte>(f, 5, 4), sender);
            Buffer.BlockCopy(d, 0, f, 9, d.Length);
            return f;
        }

        public void ReadLoop(Action<Packet> on)
        {
            var h = new byte[9];
            while (true)
            {
                Fill(h, 9);
                int len = BitConverter.ToInt32(h, 0) - 5;
                if (len < 0 || len > Wire.MaxFrame)
                    throw new InvalidDataException("bad frame");
                var d = new byte[len];
                Fill(d, len);
                on(new Packet((Msg)h[4], BitConverter.ToInt32(h, 5), d));
            }
        }

        private void Fill(byte[] b, int n)
        {
            int o = 0;
            while (o < n)
            {
                int k = _s.Read(b, o, n - o);
                if (k <= 0)
                    throw new EndOfStreamException();
                o += k;
            }
        }
    }

    /// <summary>
    /// Host or client of one session. Network threads only queue packets; everything else runs in Poll() on the game
    /// thread.
    /// </summary>
    public sealed class Session : IDisposable
    {
        public readonly bool IsHost;
        public readonly Mode Mode;
        public int MyId
        {
            get;
            private set;
        }

        public bool Connected
        {
            get;
            private set;
        }

        public string Error
        {
            get;
            private set;
        }

        public readonly List<PlayerInfo> Players = new List<PlayerInfo>();
        public event Action<Packet> Received;
        public event Action PlayersChanged;
        public event Action<int> PlayerLeft;
        public event Action<string> Closed;
        public Action<string> Log = _ => { };
        /// <summary>While false (battle running) nobody new can join.</summary>
        public bool AcceptJoins = true;
        private readonly string _gameVersion, _name;
        private TcpListener _listener;
        private readonly List<Peer> _peers = new List<Peer>();
        private Peer _server;
        private readonly ConcurrentQueue<Action> _queue = new ConcurrentQueue<Action>();
        private int _nextId = 2;
        private volatile bool _disposed;
        private Session(bool host, Mode mode, string name, string gameVersion)
        {
            IsHost = host;
            Mode = mode;
            _name = Wire.CleanName(name);
            _gameVersion = gameVersion;
        }

        /// <summary>port 0: nobody can join by address, only through Accept.</summary>
        public static Session Host(Mode mode, string name, string gameVersion, int port, bool loopbackOnly = false)
        {
            var s = new Session(true, mode, name, gameVersion) { MyId = 1, Connected = true };
            s.Players.Add(new PlayerInfo { Id = 1, Name = s._name, Team = 0 });
            if (port == 0)
                return s;
            s._listener = new TcpListener(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port);
            s._listener.Start();
            new Thread(s.AcceptLoop) { IsBackground = true, Name = "ST-accept" }.Start();
            return s;
        }

        public static Session Join(Mode mode, string name, string gameVersion, string address, int port) =>
            Join(mode, name, gameVersion, () =>
        {
            var c = new TcpClient();
            try
            {
                if (!c.ConnectAsync(address, port).Wait(8000))
                    throw new TimeoutException("No answer from " + address);
                return Peer.Open(c);
            }
            catch
            {
                c.Close();
                throw;
            }
        });
        /// <summary>connect runs on a network thread and may block.</summary>
        public static Session Join(Mode mode, string name, string gameVersion, Func<Stream> connect)
        {
            var s = new Session(false, mode, name, gameVersion);
            new Thread(() =>
            {
                try
                {
                    var c = connect();
                    var p = s._server = new Peer(c);
                    if (s._disposed)
                    {
                        p.Close();
                        return;
                    }
                    p.Send(Peer.Frame(Msg.Hello, 0, Wire.Pack(w =>
                    {
                        w.Write(Wire.ProtocolVersion);
                        w.Write(gameVersion);
                        w.Write((byte)mode);
                        w.Write(s._name);
                    })));
                    p.ReadLoop(pk => s._queue.Enqueue(() => s.OnClientPacket(pk)));
                }
                catch (Exception e)
                {
                    var m = (e as AggregateException)?.InnerException?.Message ?? e.Message;
                    s._queue.Enqueue(() => s.Fail(e is EndOfStreamException || e is IOException ? "Connection closed" : m));
                }
            })
            {
                IsBackground = true,
                Name = "ST-client"
            }.Start();
            return s;
        }

        private void AcceptLoop()
        {
            while (!_disposed)
            {
                TcpClient c;
                try
                {
                    c = _listener.AcceptTcpClient();
                }
                catch
                {
                    if (_disposed)
                        return;
                    Thread.Sleep(50);
                    continue;
                }
                try
                {
                    Accept(Peer.Open(c));
                }
                catch
                {
                    try
                    {
                        c.Close();
                    }
                    catch { }
                }
            }
        }

        /// <summary>Host: a new player on any kind of connection. They still have to introduce themselves with Hello.</summary>
        public void Accept(Stream c)
        {
            var p = new Peer(c);
            if (_disposed)
            {
                p.Close();
                return;
            }
            new Thread(() =>
            {
                try
                {
                    p.ReadLoop(pk => _queue.Enqueue(() => OnHostPacket(p, pk)));
                }
                catch { }
                _queue.Enqueue(() => Drop(p));
            })
            {
                IsBackground = true,
                Name = "ST-peer"
            }.Start();
        }

        public void Poll()
        {
            int n = _queue.Count;
            while (n-- > 0 && _queue.TryDequeue(out var a))
            {
                try
                {
                    a();
                }
                catch (Exception e)
                {
                    Log("packet error: " + e);
                }
            }
        }

        /// <summary>Client: to the host (which relays battle packets). Host: to everybody else.</summary>
        public void Send(Msg t, byte[] d)
        {
            var f = Peer.Frame(t, MyId, d);
            if (IsHost)
                foreach (var p in _peers)
                {
                    if (p.Joined)
                        p.Send(f);
                }
            else
                _server?.Send(f);
        }

        public void SendTo(int id, Msg t, byte[] d)
        {
            if (IsHost)
                _peers.FirstOrDefault(p => p.Id == id && p.Joined)?.Send(Peer.Frame(t, MyId, d));
        }

        public PlayerInfo Me => Players.FirstOrDefault(p => p.Id == MyId);
        public PlayerInfo Find(int id) => Players.FirstOrDefault(p => p.Id == id);
        /// <summary>Announce my team, ready state and (optionally) a new tank.</summary>
        public void SetMe(byte team, bool ready, string tank, byte[] blueprint)
        {
            var d = PackPlayer(team, ready, tank, blueprint);
            if (IsHost)
                ApplyPlayer(MyId, d);
            else
                Send(Msg.SetPlayer, d);
        }

        private static byte[] PackPlayer(byte team, bool ready, string tank, byte[] bp) => Wire.Pack(w =>
        {
            w.Write(team);
            w.Write(ready);
            w.Write(tank ?? "");
            w.WriteBlob(bp);
        });
        private void ApplyPlayer(int id, byte[] d)
        {
            var p = Find(id);
            if (p == null)
                return;
            using var r = new Packet(Msg.SetPlayer, id, d).Read();
            p.Team = (byte)(r.ReadByte() & 1);
            p.Ready = r.ReadBoolean();
            p.Tank = Wire.CleanName(r.ReadString(), 48, "");
            var bp = r.ReadBlob();
            if (bp.Length > 0)
            {
                var js = Wire.Unzip(bp);
                BlueprintDoc.CheckSafe(js);
                BlueprintDoc.Parse(js);
                p.Blueprint = bp;
                Send(Msg.Tank, TankPacket(p));
            }
            if (p.Blueprint == null)
                p.Ready = false;
            SyncPlayers();
        }

        private static byte[] TankPacket(PlayerInfo p) => Wire.Pack(w =>
        {
            w.Write(p.Id);
            w.WriteBlob(p.Blueprint);
        });
        private void SyncPlayers()
        {
            Send(Msg.Players, Wire.Pack(w =>
            {
                w.Write(Players.Count);
                foreach (var p in Players)
                {
                    w.Write(p.Id);
                    w.Write(p.Name);
                    w.Write(p.Team);
                    w.Write(p.Ready);
                    w.Write(p.Tank);
                }
            }));
            PlayersChanged?.Invoke();
        }

        private void OnHostPacket(Peer from, Packet pk)
        {
            if (from.Closed)
                return;
            if (!from.Joined)
            {
                if (pk.Type != Msg.Hello)
                {
                    Drop(from);
                    return;
                }
                using var r = pk.Read();
                string proto = r.ReadString(), gv = r.ReadString();
                var mode = (Mode)r.ReadByte();
                var name = Wire.CleanName(r.ReadString());
                string no = proto != Wire.ProtocolVersion ? "Different mod version (host: " + Wire.ProtocolVersion + ")"
                    : gv != _gameVersion ? "Different game version (host: " + _gameVersion + ")"
                    : mode != Mode ? "Host is running: " + Mode : !AcceptJoins ? "The battle is already running"
                        : Players.Count >= Wire.MaxPlayers ? "Session is full" : null;
                if (no != null)
                {
                    from.Send(Peer.Frame(Msg.Reject, MyId, Wire.Pack(w => w.Write(no))));
                    from.Close();
                    return;
                }
                var unique = name;
                for (int i = 2; Players.Any(p => p.Name.Equals(unique, StringComparison.OrdinalIgnoreCase)); i++)
                    unique = name + " " + i;
                from.Id = _nextId++;
                from.Joined = true;
                _peers.Add(from);
                Players.Add(new PlayerInfo
                {
                    Id = from.Id,
                    Name = unique,
                    Team = (byte)(Players.Count(p => p.Team == 0) > Players.Count(p => p.Team == 1) ? 1 : 0)
                });
                from.Send(Peer.Frame(Msg.Welcome, MyId, Wire.Pack(w => w.Write(from.Id))));
                foreach (var p in Players.Where(p => p.Blueprint != null))
                    from.Send(Peer.Frame(Msg.Tank, MyId, TankPacket(p)));
                SyncPlayers();
                Received?.Invoke(new Packet(Msg.Hello, from.Id, Array.Empty<byte>()));
                return;
            }
            var safe = new Packet(pk.Type, from.Id, pk.Data); // never trust the sender id on the wire
            if (pk.Type == Msg.SetPlayer)
            {
                ApplyPlayer(from.Id, pk.Data);
                return;
            }
            if (pk.Type == Msg.Chat || (pk.Type >= Msg.State && pk.Type < Msg.EditFull && pk.Type != Msg.Spawns))
            {
                var f = Peer.Frame(pk.Type, from.Id, pk.Data);
                foreach (var p in _peers)
                    if (p != from && p.Joined)
                        p.Send(f);
            }
            else if (pk.Type != Msg.EditPatch)
                return; // host-only message types are ignored when a client sends them
            Received?.Invoke(safe);
        }

        private void OnClientPacket(Packet pk)
        {
            switch (pk.Type)
            {
                case Msg.Welcome:
                    using (var r = pk.Read())
                        MyId = r.ReadInt32();
                    Connected = true;
                    break;
                case Msg.Reject:
                    using (var r = pk.Read())
                        Fail(r.ReadString());
                    break;
                case Msg.Players:
                    using (var r = pk.Read())
                    {
                        var old = Players.ToDictionary(p => p.Id, p => p.Blueprint);
                        Players.Clear();
                        int n = r.ReadInt32();
                        for (int i = 0; i < n; i++)
                        {
                            var p = new PlayerInfo
                            {
                                Id = r.ReadInt32(),
                                Name = r.ReadString(),
                                Team = r.ReadByte(),
                                Ready = r.ReadBoolean(),
                                Tank = r.ReadString()
                            };
                            p.Blueprint = _tanks.TryGetValue(p.Id, out var b) ? b : null;
                            Players.Add(p);
                        }
                        PlayersChanged?.Invoke();
                        foreach (var id in old.Keys.Where(id => Find(id) == null))
                        {
                            _tanks.Remove(id);
                            PlayerLeft?.Invoke(id);
                        }
                    }
                    break;
                case Msg.Tank:
                    using (var r = pk.Read())
                    {
                        int id = r.ReadInt32();
                        var b = r.ReadBlob();
                        _tanks[id] = b;
                        var p = Find(id);
                        if (p != null)
                            p.Blueprint = b;
                    }
                    break;
                default:
                    Received?.Invoke(pk);
                    break;
            }
        }

        private readonly Dictionary<int, byte[]> _tanks = new Dictionary<int, byte[]>();
        private void Drop(Peer p)
        {
            p.Close();
            if (!_peers.Remove(p))
                return;
            Players.RemoveAll(x => x.Id == p.Id);
            PlayerLeft?.Invoke(p.Id);
            SyncPlayers();
        }

        private void Fail(string why)
        {
            if (_disposed || Error != null)
                return;
            Error = why;
            Connected = false;
            Closed?.Invoke(why);
        }

        public void Dispose()
        {
            _disposed = true;
            Connected = false;
            try
            {
                _listener?.Stop();
            }
            catch { }
            foreach (var p in _peers)
                p.Close();
            _server?.Close();
        }
    }
}
