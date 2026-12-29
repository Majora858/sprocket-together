using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SprocketTogether.Core;
using Steamworks;
namespace SprocketTogether
{
    /// <summary>
    /// Blocking byte stream over one Steam connection, so a session does not care whether a player came by address or
    /// by invite.
    /// </summary>
    internal sealed unsafe class SteamStream : Stream
    {
        private const int Chunk = 128 * 1024, ReliableNoDelay = 8 | 1;
        private readonly HSteamNetConnection _c;
        private readonly IntPtr[] _in = new IntPtr[32];
        private int _n, _i, _off, _closed;
        private byte[] _cur = Array.Empty<byte>();
        public SteamStream(HSteamNetConnection c)
        {
            _c = c;
        }

        public static bool Open(HSteamNetConnection c, out SteamNetConnectionInfo_t info) =>
            SteamNetworkingSockets.GetConnectionInfo(c, out info) &&
            info.m_eState is ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting or ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_FindingRoute or ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected;
        public override int Read(byte[] b, int o, int n)
        {
            for (int idle = 0; _off >= _cur.Length;)
            {
                if (_i >= _n)
                {
                    _i = 0;
                    _n = _closed != 0 ? -1 : SteamNetworkingSockets.ReceiveMessagesOnConnection(_c, _in, _in.Length);
                    // look at the state only now and then, and fetch once more afterwards: what arrived just before the end still
                    // counts
                    if (_n == 0 && ++idle % 20 == 0 && !Open(_c, out _))
                    {
                        _n = SteamNetworkingSockets.ReceiveMessagesOnConnection(_c, _in, _in.Length);
                        if (_n == 0)
                            return 0;
                    }
                    if (_n < 0)
                    {
                        _n = 0;
                        return 0;
                    }
                    if (_n == 0)
                    {
                        Thread.Sleep(2);
                        continue;
                    }
                }
                var p = _in[_i++];
                var m = SteamNetworkingMessage_t.FromIntPtr(p);
                _cur = new byte[m.m_cbSize];
                if (_cur.Length > 0)
                    Marshal.Copy(m.m_pData, _cur, 0, _cur.Length);
                _off = 0;
                SteamNetworkingMessage_t.Release(p);
            }
            int k = Math.Min(n, _cur.Length - _off);
            Buffer.BlockCopy(_cur, _off, b, o, k);
            _off += k;
            return k;
        }

        public override void Write(byte[] b, int o, int n)
        {
            for (long full = 0; n > 0;)
            {
                if (_closed != 0)
                    throw new IOException("closed");
                int k = Math.Min(n, Chunk);
                EResult r;
                fixed (byte* p = &b[o])
                    r = SteamNetworkingSockets.SendMessageToConnection(_c, (IntPtr)p, (uint)k, ReliableNoDelay, out _);
                if (r == EResult.k_EResultOK)
                {
                    o += k;
                    n -= k;
                    full = 0;
                    continue;
                }
                if (r != EResult.k_EResultLimitExceeded)
                    throw new IOException(r.ToString());
                if (full == 0)
                    full = Environment.TickCount64;
                else if (Environment.TickCount64 - full > 15000)
                    throw new IOException("the other side is not receiving");
                Thread.Sleep(5);
            }
        }

        protected override void Dispose(bool d)
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
                SteamNetworkingSockets.CloseConnection(_c, 0, "", true);
            base.Dispose(d);
        }

        public override void Flush()
        {
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override long Seek(long a, SeekOrigin b) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
    }

    public readonly struct Friend
    {
        public readonly ulong Id;
        public readonly string Name;
        public readonly int Rank;
        public Friend(ulong i, string n, int r)
        {
            Id = i;
            Name = n;
            Rank = r;
        }

        public string State => Rank == 0 ? "in Sprocket" : Rank == 1 ? "online" : "offline";
    }

    /// <summary>
    /// Steam side of a session: a private lobby carries the invites, a Steam connection carries the data. Everything
    /// here runs on the game thread except Connect and the streams.
    /// </summary>
    public static class Steam
    {
        public const uint AppId = 1674170;
        public static bool Ready
        {
            get;
            private set;
        }

        public static string Problem { get; private set; } = "";
        public static ulong Lobby
        {
            get;
            private set;
        }

        public static readonly List<(ulong Lobby, ulong Friend, string Name)> Invites = new List<(ulong, ulong, string)>();
        /// <summary>The player accepted an invite in Steam.</summary>
        public static event Action<ulong> JoinRequested;
        public static event Action<string> Invited;
        public static Action<string> Log = _ => { };
        public static int WaitForMemberMs = 10000;
        private static readonly List<object> _keep = new List<object>();
        private static readonly List<(HSteamNetConnection C, ulong Id, long Since)> _waiting =
            new List<(HSteamNetConnection, ulong, long)>();
        private static HSteamListenSocket _listen = HSteamListenSocket.Invalid;
        private static Action<Stream> _accept;
        private static volatile int _gen;
        private static bool _loaded;
        /// <summary>Safe to call again, for example after the player has started Steam.</summary>
        public static bool Init(string folder)
        {
            if (Ready)
                return true;
            try
            {
                foreach (var v in new[] { "SteamAppId", "SteamGameId" })
                    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(v)))
                        Environment.SetEnvironmentVariable(v, AppId.ToString());
                if (!_loaded)
                {
                    NativeLibrary.Load(Path.Combine(folder, "steam_api64.dll"));
                    _loaded = true;
                }
                var r = SteamAPI.InitEx(out var why);
                if (r != ESteamAPIInitResult.k_ESteamAPIInitResult_OK)
                {
                    Problem = r == ESteamAPIInitResult.k_ESteamAPIInitResult_NoSteamClient ? "Steam is not running"
                        : "Steam: " + why;
                    return false;
                }
                if (_keep.Count == 0)
                {
                    On<SteamNetConnectionStatusChangedCallback_t>(OnStatus);
                    On<GameLobbyJoinRequested_t>(e => JoinRequested?.Invoke(e.m_steamIDLobby.m_SteamID));
                    On<LobbyInvite_t>(OnInvite);
                    On<LobbyKicked_t>(e =>
                    {
                        if (e.m_ulSteamIDLobby != _own || _own == 0)
                            return;
                        _own = 0;
                        if (Lobby == e.m_ulSteamIDLobby)
                            Lobby = 0;
                        _tries = 0;
                        OpenLobby();
                    });
                    On<SteamShutdown_t>(_ =>
                    {
                        Ready = false;
                        Lobby = _own = 0;
                        _creating = false;
                        Problem = "Steam was closed";
                    });
                }
                SetInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendBufferSize, 4 * 1024 * 1024);
                SetInt(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMax, 2 * 1024 * 1024);
                SteamNetworkingUtils.InitRelayNetworkAccess();
                Problem = "";
                Ready = true;
            }
            catch (Exception e)
            {
                Problem = "Steam files are missing";
                Log("steam: " + e);
            }
            return Ready;
        }

        private static void On<T>(Action<T> f) where T : struct => _keep.Add(Callback<T>.Create(e =>
        {
            try
            {
                f(e);
            }
            catch (Exception x)
            {
                Log("steam event: " + x);
            }
        }));
        private static void Result<T>(SteamAPICall_t call, Action<T, bool> f) where T : struct
        {
            CallResult<T> c = null;
            c = CallResult<T>.Create((e, failed) =>
            {
                _keep.Remove(c);
                try
                {
                    f(e, failed);
                }
                catch (Exception x)
                {
                    Log("steam result: " + x);
                }
            });
            _keep.Add(c);
            c.Set(call);
        }

        private static unsafe void SetInt(ESteamNetworkingConfigValue k, int v)
        {
            if (!SteamNetworkingUtils.SetConfigValue(k, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global, IntPtr.Zero,
                ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32, (IntPtr)(&v)))
                Log("steam setting refused: " + k);
        }

        public static string MyName => Ready ? Wire.CleanName(SteamFriends.GetPersonaName()) : "";
        public static void Tick()
        {
            if (!Ready)
                return;
            SteamAPI.RunCallbacks();
            for (int i = _waiting.Count - 1; i >= 0; i--)
            {
                var w = _waiting[i];
                bool member = IsMember(Lobby, w.Id);
                if (!member && Environment.TickCount64 - w.Since < WaitForMemberMs)
                    continue;
                _waiting.RemoveAt(i);
                if (member && _accept != null && SteamNetworkingSockets.AcceptConnection(w.C) == EResult.k_EResultOK)
                    _accept(new SteamStream(w.C));
                else
                    SteamNetworkingSockets.CloseConnection(w.C, 0, "Not invited", false);
            }
        }

        /// <summary>Opens a private lobby. Only people in that lobby, so only invited ones, get a connection.</summary>
        public static void Host(Mode mode, Action<Stream> accept)
        {
            Leave();
            if (!Ready)
                return;
            _accept = accept;
            _mode = mode;
            _tries = 0;
            Problem = "";
            if (_listen == HSteamListenSocket.Invalid)
                _listen = SteamNetworkingSockets.CreateListenSocketP2P(0, 0, null);
            OpenLobby();
        }

        // Steam often does not answer when lobbies are created shortly after each other, so the own lobby is kept and used again
        // for the next session.
        private static ulong _own;
        private static bool _creating;
        private static int _tries;
        private static Mode _mode;
        private static void OpenLobby()
        {
            if (_accept == null || _creating)
                return;
            if (_own != 0 && !IsMember(_own, SteamUser.GetSteamID().m_SteamID))
                _own = 0; // GetLobbyOwner still answers from memory after the lobby is gone
            if (_own != 0)
            {
                Mark((int)_mode);
                Lobby = _own;
                return;
            }
            _creating = true;
            _tries++;
            Result<LobbyCreated_t>(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypePrivate, Wire.MaxPlayers), (r, failed) =>
            {
                _creating = false;
                if (!failed && r.m_eResult == EResult.k_EResultOK)
                {
                    if (Lobby != 0)
                    {
                        SteamMatchmaking.LeaveLobby(new CSteamID(r.m_ulSteamIDLobby));
                        return;
                    }
                    _own = r.m_ulSteamIDLobby;
                    Mark(0);
                    OpenLobby();
                    return;
                }
                bool denied = !failed && r.m_eResult == EResult.k_EResultAccessDenied;
                if (_accept != null && (denied || _tries >= 4))
                    Problem = Refused(failed ? "no connection" : r.m_eResult.ToString().Replace("k_EResult", ""));
                else
                    OpenLobby();
            });
        }

        private static string Refused(string code)
        {
            bool online = SteamUser.BLoggedOn(), owns = SteamApps.BIsSubscribed(),
                borrowed = SteamApps.BIsSubscribedFromFamilySharing();
            Log("steam refused: " + code + ", online " + online + ", has Sprocket " + owns + ", borrowed " + borrowed);
            return Reason(code, online, owns, borrowed);
        }

        /// <summary>
        /// Why Steam says no, in words the player can act on. Valve: "access denied" means the account has no right to
        /// play the game.
        /// </summary>
        internal static string Reason(string code, bool online, bool owns, bool borrowed) => !online
            ? "Steam is offline, go online in Steam first" : !owns
            ? "The Steam account signed in here does not have Sprocket in its library"
            : borrowed ? "Steam refused (" + code + "). Sprocket is borrowed from a Steam Family here"
                : "Steam refused (" + code + ")";
        internal static string EnterProblem(EChatRoomEnterResponse r) => r switch
        {
            EChatRoomEnterResponse.k_EChatRoomEnterResponseDoesntExist => "This invite is no longer valid, ask for a new one",
            EChatRoomEnterResponse.k_EChatRoomEnterResponseFull => "Session is full",
            EChatRoomEnterResponse.k_EChatRoomEnterResponseLimited =>
                "Steam limits this account because nothing was bought with it yet",
            EChatRoomEnterResponse.k_EChatRoomEnterResponseMemberBlockedYou or EChatRoomEnterResponse.k_EChatRoomEnterResponseYouBlockedMember => "One of the players has blocked the other on Steam",
            EChatRoomEnterResponse.k_EChatRoomEnterResponseRatelimitExceeded => "Too many tries, wait a minute",
            _ => Refused(r.ToString().Replace("k_EChatRoomEnterResponse", ""))
        };
        /// <summary>mode 0: nobody is hosting in this lobby right now.</summary>
        private static void Mark(int mode)
        {
            var id = new CSteamID(_own);
            SteamMatchmaking.SetLobbyData(id, "st_mode", mode.ToString());
            SteamMatchmaking.SetLobbyData(id, "st_host", SteamUser.GetSteamID().m_SteamID.ToString());
        }

        /// <summary>
        /// Enters the lobby of an invite. ok gets the mode and a function that connects to the host (blocking, for the
        /// network thread).
        /// </summary>
        public static void Join(ulong lobby, Action<Mode, Func<Stream>> ok, Action<string> fail)
        {
            Leave();
            Invites.RemoveAll(i => i.Lobby == lobby);
            if (!Ready)
            {
                fail(Problem);
                return;
            }
            if (_own != 0)
            {
                SteamMatchmaking.LeaveLobby(new CSteamID(_own));
                _own = 0;
            }
            int g = _gen;
            Result<LobbyEnter_t>(SteamMatchmaking.JoinLobby(new CSteamID(lobby)), (r, failed) =>
            {
                var id = new CSteamID(lobby);
                bool inside = !failed
                    && r.m_EChatRoomEnterResponse == (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess;
                if (g != _gen)
                {
                    if (inside && Lobby != lobby)
                        SteamMatchmaking.LeaveLobby(id);
                    return;
                }
                if (!inside)
                {
                    fail(failed ? "Steam did not answer" : EnterProblem((EChatRoomEnterResponse)r.m_EChatRoomEnterResponse));
                    return;
                }
                Lobby = lobby;
                string no =
                    !ulong.TryParse(SteamMatchmaking.GetLobbyData(id, "st_host"),
                    out var host) | !int.TryParse(SteamMatchmaking.GetLobbyData(id, "st_mode"),
                    out var mode) || mode < 0 || mode > 2 ? "This invite is not from Sprocket Together"
                    : mode == 0 || SteamMatchmaking.GetLobbyOwner(id).m_SteamID != host ? "The host has already left" : null;
                if (no != null)
                {
                    Leave();
                    fail(no);
                    return;
                }
                ok((Mode)mode, () => Connect(host, g));
            });
        }

        internal static Stream Connect(ulong host, int gen = -1)
        {
            var to = new SteamNetworkingIdentity();
            to.SetSteamID64(host);
            var c = SteamNetworkingSockets.ConnectP2P(ref to, 0, 0, null);
            long t0 = Environment.TickCount64;
            string why = "no answer";
            while (Environment.TickCount64 - t0 < 25000 && (gen < 0 || gen == _gen))
            {
                if (!SteamStream.Open(c, out var i))
                {
                    if (!string.IsNullOrEmpty(i.m_szEndDebug))
                        why = i.m_szEndDebug;
                    break;
                }
                if (i.m_eState == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected)
                    return new SteamStream(c);
                Thread.Sleep(20);
            }
            SteamNetworkingSockets.CloseConnection(c, 0, "", false);
            throw new TimeoutException("Could not reach the host through Steam (" + why + ")");
        }

        public static void Leave()
        {
            _gen++;
            _accept = null;
            if (!Ready)
            {
                Lobby = 0;
                _waiting.Clear();
                _listen = HSteamListenSocket.Invalid;
                return;
            }
            foreach (var w in _waiting)
                SteamNetworkingSockets.CloseConnection(w.C, 0, "", false);
            _waiting.Clear();
            // the listen socket stays open: closing it cuts its connections off before the other side hears that the session is
            // over
            if (Lobby != 0 && Lobby == _own)
                Mark(0);
            else if (Lobby != 0)
                SteamMatchmaking.LeaveLobby(new CSteamID(Lobby));
            Lobby = 0;
        }

        private static bool IsMember(ulong lobby, ulong id)
        {
            if (lobby == 0)
                return false;
            var l = new CSteamID(lobby);
            int n = SteamMatchmaking.GetNumLobbyMembers(l);
            for (int i = 0; i < n; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(l, i).m_SteamID == id)
                    return true;
            return false;
        }

        private static void OnStatus(SteamNetConnectionStatusChangedCallback_t e)
        {
            // everything after the start of an incoming connection is noticed by its stream
            if (e.m_info.m_eState != ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting
                || _listen == HSteamListenSocket.Invalid || e.m_info.m_hListenSocket != _listen)
                return;
            if (_accept == null || _waiting.Count >= 32)
                SteamNetworkingSockets.CloseConnection(e.m_hConn, 0, "The host has left", false);
            else
                _waiting.Add((e.m_hConn, e.m_info.m_identityRemote.GetSteamID64(), Environment.TickCount64));
        }

        private static void OnInvite(LobbyInvite_t e)
        {
            if (new CGameID(e.m_ulGameID).AppID().m_AppId != AppId)
                return;
            var name = Wire.CleanName(SteamFriends.GetFriendPersonaName(new CSteamID(e.m_ulSteamIDUser)));
            Invites.RemoveAll(i => i.Friend == e.m_ulSteamIDUser);
            if (Invites.Count >= 4)
                Invites.RemoveAt(0);
            Invites.Add((e.m_ulSteamIDLobby, e.m_ulSteamIDUser, name));
            Invited?.Invoke(name);
        }

        public static bool Invite(ulong friend) => Ready && Lobby != 0
            && SteamMatchmaking.InviteUserToLobby(new CSteamID(Lobby), new CSteamID(friend));
        public static List<Friend> Friends()
        {
            var l = new List<Friend>();
            if (!Ready)
                return l;
            int n = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
            for (int i = 0; i < n; i++)
            {
                var id = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                bool here = SteamFriends.GetFriendGamePlayed(id, out var g) && g.m_gameID.AppID().m_AppId == AppId;
                l.Add(new Friend(id.m_SteamID, Wire.CleanName(SteamFriends.GetFriendPersonaName(id), 26, "?"), here ? 0
                    : SteamFriends.GetFriendPersonaState(id) != EPersonaState.k_EPersonaStateOffline ? 1 : 2));
            }
            return l.OrderBy(f => f.Rank).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Steam starts the game with "+connect_lobby id" when an invite is accepted while the game is closed.</summary>
        public static ulong FromCommandLine(string[] a)
        {
            int i = Array.IndexOf(a, "+connect_lobby");
            return i >= 0 && i + 1 < a.Length && ulong.TryParse(a[i + 1], out var id) ? id : 0;
        }
    }
}
