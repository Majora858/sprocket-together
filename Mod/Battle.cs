using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Sprocket;
using Sprocket.CustomBattles;
using Sprocket.DamageModelling;
using Sprocket.GameControl;
using Sprocket.SceneManagement;
using Sprocket.VehicleControl;
using Sprocket.Vehicles;
using Sprocket.Vehicles.Cannons;
using Sprocket.Vehicles.CrewSystems;
using SprocketTogether.Core;
using UnityEngine;
namespace SprocketTogether
{
    /// <summary>
    /// A battle between players. Every game runs the whole map; each player's own game decides where that player's tank is,
    /// when it fires and what damage it takes, and tells the others.
    /// </summary>
    public static class Battle
    {
        public static readonly string[] Maps = { "Dunes", "Fields", "Taiga", "No Tank's Land", "Railway", "Defence" };
        public sealed class Slot
        {
            public int Player;
            public byte Team;
            public int Index;
            public string Name;
        }

        private struct State
        {
            public Vector3 Pos, Vel, Ang, Aim;
            public Quaternion Rot;
            public float Throttle, Steer;
            public bool Crewed;
        }

        public sealed class Tank
        {
            public Slot Slot;
            public bool Mine;
            public VehicleBehaviour V;
            public Rigidbody Body;
            public VehicleCrewWorkspaceModule Crew;
            public Driver Driver;
            public List<GunLayer> Layers = new List<GunLayer>();
            public List<Cannon> Guns = new List<Cannon>();
            public List<HealthPool> Pools = new List<HealthPool>();
            public float[] Sent;
            public bool Abandoned;
            public int Shots, Snaps;
            public float Error;
        }

        public static bool Active
        {
            get;
            private set;
        }

        public static bool Running
        {
            get;
            private set;
        }

        public static string Map = Maps[0];
        public static readonly List<Tank> Tanks = new List<Tank>();
        public static List<Slot> Slots = new List<Slot>();
        private static Session _s;
        private static readonly Dictionary<int, (State S, float T)> _states = new Dictionary<int, (State, float)>();
        private static readonly Dictionary<int, float[]> _health = new Dictionary<int, float[]>();
        private static readonly HashSet<int> _loaded = new HashSet<int>();
        private static readonly HashSet<IntPtr> _foreign = new HashSet<IntPtr>();
        private static bool _applying;
        private static ProjectileLaunchState? _replay;
        private static DeathmatchGameMode _mode;
        private static VehicleControlPlayerState _control;
        private static float _waitSince, _nextFind, _nextState, _nextHealth, _started;
        public static void Attach(Session s)
        {
            _s = s;
            s.Received += On;
            s.PlayerLeft += Left;
        }

        public static void Stop()
        {
            if (_s != null)
            {
                _s.Received -= On;
                _s.PlayerLeft -= Left;
            }
            _s = null;
            Reset();
        }

        private static void Reset()
        {
            Active = Running = false;
            Tanks.Clear();
            Slots.Clear();
            _states.Clear();
            _health.Clear();
            _loaded.Clear();
            _foreign.Clear();
            _mode = null;
            _control = null;
            _replay = null;
            _waitSince = 0;
        }

        // Start and end
        public static string WhyNotReady(Session s) => s.Players.Any(p => p.Blueprint == null)
            ? "Everyone needs to choose a tank" : s.Players.Any(p => !p.Ready) ? "Waiting until everyone is ready"
            : s.Players.All(p => p.Team == 0) || s.Players.All(p => p.Team == 1) ? "Both teams need at least one player" : null;
        public static void HostStart()
        {
            if (_s == null || !_s.IsHost || WhyNotReady(_s) != null)
                return;
            var count = new int[2];
            _s.AcceptJoins = false;
            var d = Wire.Pack(w =>
            {
                w.Write(Map);
                w.Write(_s.Players.Count);
                foreach (var p in _s.Players)
                {
                    w.Write(p.Id);
                    w.Write(p.Team);
                    w.Write(count[p.Team]++);
                }
            });
            _s.Send(Msg.Start, d);
            Begin(new Packet(Msg.Start, _s.MyId, d));
        }

        private static void Begin(Packet pk)
        {
            Reset();
            using var r = pk.Read();
            var map = r.ReadString();
            if (!Maps.Contains(map))
                throw new InvalidDataException("unknown map");
            int n = r.ReadInt32();
            if (n > Wire.MaxPlayers)
                throw new InvalidDataException("too many players");
            for (int i = 0; i < n; i++)
            {
                var s = new Slot { Player = r.ReadInt32(), Team = (byte)(r.ReadByte() & 1), Index = r.ReadInt32() };
                s.Name = _s.Find(s.Player)?.Name ?? "Player";
                Slots.Add(s);
            }
            var dir = Path.Combine(BepInEx.Paths.CachePath, "SprocketTogether");
            Directory.CreateDirectory(dir);
            var me = Slots.First(s => s.Player == _s.MyId);
            var teams = new JsonArray();
            for (byte t = 0; t < 2; t++)
            {
                var defs = new JsonArray();
                var inst = new JsonArray();
                foreach (var s in Slots.Where(s => s.Team == t).OrderBy(s => s.Index))
                {
                    var js = Wire.Unzip(_s.Find(s.Player).Blueprint);
                    BlueprintDoc.CheckSafe(js);
                    var file =
                        Path.Combine(dir,
                        "player" + s.Player + "_" + System.Diagnostics.Process.GetCurrentProcess().Id + ".blueprint");
                    File.WriteAllText(file, BlueprintDoc.Rename(js, BlueprintDoc.NameOf(js) + " - " + s.Name));
                    defs.Add(new JsonObject { ["path"] = file, ["iconPath"] = "" });
                    inst.Add(new JsonObject { ["Count"] = 1 });
                }
                teams.Add(new JsonObject
                {
                    ["unitDefs"] = defs,
                    ["unitInstances"] = inst,
                    ["flags"] = (t == 0 ? 2 : 4) | (t == me.Team ? 9 : 0),
                    ["paint"] = "",
                    ["condition"] = 0.5,
                    ["dirt"] = 0.1,
                    ["budget"] = new JsonArray(JsonNode.Parse("2000000000"))
                });
            }
            var cfg =
                new JsonObject
                {
                    ["MapName"] = map,
                    ["Environment"] =
                JsonNode.Parse("{\"TimeCycleFraction\":0.3,\"CloudMapR\":0.0,\"CloudMapG\":0.0,\"CloudMapB\":0.0,\"CloudMapA\":0.0,\"FogDistance\":2000.0}"),
                    ["Teams"] = teams
                };
            var bc = Newtonsoft.Json.JsonConvert.DeserializeObject(cfg.ToJsonString(),
                Il2CppType.Of<BattleConfig>()).Cast<BattleConfig>();
            var ctx = new GameSetupContext { Mode = SupportedGameModes.Deathmatch, SetupConfig = bc.Cast<IBattleConfig>() };
            Active = true;
            _started = Time.realtimeSinceStartup;
            Ui.Close();
            _s.SetMe(_s.Me.Team, false, _s.Me.Tank, null); // everyone has to get ready again for the next round
            ISceneManager.Instance.Load(map, new Il2CppReferenceArray<Il2CppSystem.Object>(new Il2CppSystem.Object[] { ctx }),
                SceneLoadOptions.Animations, Il2CppSystem.Threading.CancellationToken.None);
        }

        public static void ToMenu() =>
            ISceneManager.Instance.Load("MainMenu", null, SceneLoadOptions.Animations,
            Il2CppSystem.Threading.CancellationToken.None);
        private static void Finish()
        {
            Reset();
            if (_s == null)
                return;
            _s.Send(Msg.Loaded, new byte[] { 1 });
            if (_s.IsHost)
                _s.AcceptJoins = true;
            var me = _s.Me;
            if (me != null)
                _s.SetMe(me.Team, false, me.Tank, null);
            Ui.Open(Mode.Battle);
        }

        // Every frame
        public static Tank Own => Tanks.FirstOrDefault(t => t.Mine);
        public static void Update()
        {
            if (!Active)
                return;
            float now = Time.realtimeSinceStartup;
            if (now - _started > 5 && Ui.InMainMenu)
            {
                Finish();
                return;
            }
            if (!Running)
            {
                if (now >= _nextFind)
                {
                    _nextFind = now + 0.25f;
                    Bind();
                }
                return;
            }
            if (_mode == null)
            {
                Running = false;
                Tanks.Clear();
                return;
            }
            var own = Own;
            if (own == null || own.V == null)
                return;
            if (_control != null && _control.vehicleController?.controlTarget == null && Alive(own))
                _control.SetControlTarget(own.V.Cast<IVehicleBehaviour>());
            if (now >= _nextState)
            {
                _nextState = now + 0.05f;
                SendState(own);
            }
            if (now >= _nextHealth)
            {
                _nextHealth = now + 0.1f;
                SendHealth(own);
                foreach (var t in Tanks)
                    if (!t.Mine)
                        ApplyHealth(t.Slot.Player);
            }
        }

        private static void Bind()
        {
            if (_mode == null)
                _mode = UnityEngine.Object.FindObjectOfType<DeathmatchGameMode>();
            if (_mode == null || _mode.gameState != DeathmatchGameMode.ModeState.Running)
                return;
            var all = UnityEngine.Object.FindObjectsOfType<VehicleBehaviour>().Where(v => v.initiated).ToList();
            var found = new List<Tank>();
            foreach (var s in Slots)
            {
                var team = s.Team == 0 ? TeamID.Team1 : TeamID.Team2;
                var v = all.FirstOrDefault(x => x.ID.TeamID == team && x.ID.BuildNumber == s.Index);
                if (v == null)
                {
                    if (_waitSince == 0)
                        _waitSince = Time.realtimeSinceStartup;
                    if (Time.realtimeSinceStartup - _waitSince < 15 || s.Player == _s.MyId)
                        return;
                    Net.Say(s.Name + "'s tank could not be placed");
                    continue;
                }
                var t = new Tank { Slot = s, V = v, Body = v.Rigidbody, Mine = s.Player == _s.MyId };
                Collect(t);
                found.Add(t);
            }
            Tanks.AddRange(found);
            foreach (var t in Tanks.Where(t => !t.Mine))
            {
                foreach (var p in t.Pools)
                    _foreign.Add(p.Pointer);
                _foreign.Add(t.V.healthRegister.Pointer);
                _foreign.Add(t.V.healthRegister.register.Pointer);
            }
            foreach (var gc in UnityEngine.Object.FindObjectsOfType<GameController>())
                gc.timescaleOnPause = 1; // the others keep playing while someone looks at the pause menu
            _control = UnityEngine.Object.FindObjectOfType<VehicleControlPlayerState>();
            var own = Own;
            _control?.SetControlTarget(own.V.Cast<IVehicleBehaviour>());
            Running = true;
            foreach (var h in _health.ToList())
                ApplyHealth(h.Key);
            _loaded.Add(_s.MyId);
            _s.Send(Msg.Loaded, Array.Empty<byte>());
            Plugin.L.LogInfo("battle ready: " + string.Join(", ",
                Tanks.Select(t =>
                $"{t.Slot.Name} guns={t.Guns.Count} pools={t.Pools.Count} layers={t.Layers.Count} driver={t.Driver != null}")));
        }

        private static void Collect(Tank t)
        {
            foreach (var m in t.V.modules)
                if (m.TryCast<VehicleCrewWorkspaceModule>() is { } c)
                    t.Crew = c;
            if (t.Crew != null)
                foreach (var task in t.Crew.tasks)
                {
                    foreach (var x in new Il2CppSystem.Object[] { task.internalTask, task.externalTask })
                    {
                        if (x == null)
                            continue;
                        if (x.TryCast<Driver>() is { } d)
                            t.Driver = d;
                        else if (x.TryCast<GunLayer>() is { } g)
                            t.Layers.Add(g);
                    }
                }
            var items = new List<(int, Cannon)>();
            foreach (var o in t.V.GetComponent<Vehicle>().objects.GetAll((VehicleObjectFlags)0))
                foreach (var b in o.behaviours)
                    if (b.TryCast<Cannon>() is { } c && c.Behaviour != null)
                        items.Add((o.VUID.Value, c));
            t.Guns = items.OrderBy(i => i.Item1).Select(i => i.Item2).ToList();
            // sorted by part number, type and size: the order in which parts report in differs from game to game
            var pools = new List<(int Id, string Type, float Max, HealthPool P)>();
            foreach (var e in t.V.healthRegister.entries)
                if (e.HealthPool.TryCast<HealthPool>() is { } p)
                    pools.Add((e.Owner != null && e.Owner.VehicleObject != null ? e.Owner.VehicleObject.VUID.Value
                        : 0, e.Owner?.GetIl2CppType().Name ?? "", p.max, p));
            t.Pools =
                pools.OrderBy(x => x.Id).ThenBy(x => x.Type, StringComparer.Ordinal).ThenBy(x => x.Max).Select(x => x.P).ToList();
            t.Sent = t.Pools.Select(_ => float.NaN).ToArray();
        }

        // Own tank to the others
        private static bool Alive(Tank t) => (t.V.Flags & VehicleFlags.Crewed) != 0;
        private static void V3(BinaryWriter w, Vector3 v)
        {
            w.Write(v.x);
            w.Write(v.y);
            w.Write(v.z);
        }

        private static Vector3 V3(BinaryReader r) => new Vector3(F(r), F(r), F(r));
        private static float F(BinaryReader r)
        {
            float f = r.ReadSingle();
            if (float.IsNaN(f) || Math.Abs(f) > 1e6f)
                throw new InvalidDataException("bad number");
            return f;
        }

        private static void SendState(Tank t)
        {
            var sol = t.Driver?.Solution ?? default;
            var aim = _control?.vehicleController != null ? _control.vehicleController.targetPoint
                : t.Body.position + t.V.transform.forward * 100;
            _s.Send(Msg.State, Wire.Pack(w =>
            {
                V3(w, t.Body.position);
                var q = t.Body.rotation;
                w.Write(q.x);
                w.Write(q.y);
                w.Write(q.z);
                w.Write(q.w);
                V3(w, t.Body.linearVelocity);
                V3(w, t.Body.angularVelocity);
                V3(w, aim);
                w.Write(sol.Throttle);
                w.Write(sol.Steer);
                w.Write(Alive(t));
            }));
        }

        private static void SendHealth(Tank t)
        {
            var ch = new List<(ushort I, float V)>();
            for (int i = 0; i < t.Pools.Count; i++)
            {
                float c = t.Pools[i].current;
                if (c != t.Sent[i])
                {
                    ch.Add(((ushort)i, c));
                    t.Sent[i] = c;
                }
            }
            if (ch.Count > 0)
                _s.Send(Msg.Health, Wire.Pack(w =>
                {
                    w.Write((ushort)t.Pools.Count);
                    w.Write((ushort)ch.Count);
                    foreach (var c in ch)
                    {
                        w.Write(c.I);
                        w.Write(c.V);
                    }
                }));
        }

        /// <summary>Called for every shell the game launches. Returns false to stop it.</summary>
        public static bool OnLaunch(ref ProjectileLaunchState st, ProjectileTypeID type)
        {
            if (_replay.HasValue)
            {
                st = _replay.Value;
                _replay = null;
                return true;
            }
            if (!Running)
                return true;
            Tank tank = null;
            int gun = -1;
            float best = 9f;
            foreach (var t in Tanks)
                for (int i = 0; i < t.Guns.Count; i++)
                {
                    if (t.V == null)
                        continue;
                    float d = (t.Guns[i].Behaviour.ShellSpawnPosition - st.Position).sqrMagnitude;
                    if (d < best)
                    {
                        best = d;
                        tank = t;
                        gun = i;
                    }
                }
            if (tank == null)
                return true;
            if (!tank.Mine)
                return false; // other players' guns only fire when their own game says so
            var s = st;
            tank.Shots++;
            _s.Send(Msg.Shot, Wire.Pack(w =>
            {
                w.Write((byte)gun);
                w.Write(type.Value);
                V3(w, s.Position);
                V3(w, s.Direction);
                V3(w, s.InitialVelocity);
            }));
            return true;
        }

        // The others' tanks here
        private static void On(Packet pk)
        {
            if (pk.Type == Msg.Start)
            {
                if (pk.Sender == 1)
                    Begin(pk);
                return;
            }
            if (!Active)
                return;
            using var r = pk.Read();
            var tank = Tanks.FirstOrDefault(t => t.Slot.Player == pk.Sender && !t.Mine);
            switch (pk.Type)
            {
                case Msg.Loaded:
                    _loaded.Add(pk.Sender);
                    if (pk.Data.Length > 0)
                        Left(pk.Sender);
                    break; // with content: back in the lobby
                case Msg.State:
                    var s = new State
                    {
                        Pos = V3(r),
                        Rot = new Quaternion(F(r), F(r), F(r), F(r)),
                        Vel = V3(r),
                        Ang = V3(r),
                        Aim = V3(r),
                        Throttle = F(r),
                        Steer = F(r),
                        Crewed = r.ReadBoolean()
                    };
                    s.Rot = Quaternion.Normalize(s.Rot);
                    _states[pk.Sender] = (s, Time.realtimeSinceStartup);
                    break;
                case Msg.Health:
                    int total = r.ReadUInt16(), n = r.ReadUInt16();
                    if (!_health.TryGetValue(pk.Sender, out var h) || h.Length != total)
                    {
                        h = new float[total];
                        Array.Fill(h, float.NaN);
                        _health[pk.Sender] = h;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        int k = r.ReadUInt16();
                        float v = F(r);
                        if (k < total)
                            h[k] = v;
                    }
                    if (Running)
                        ApplyHealth(pk.Sender);
                    break;
                case Msg.Shot:
                    int gun = r.ReadByte();
                    var type = new ProjectileTypeID(r.ReadInt32());
                    var st = new ProjectileLaunchState(V3(r), V3(r), V3(r));
                    if (tank == null || tank.V == null || gun >= tank.Guns.Count)
                        return;
                    var b = tank.Guns[gun].Behaviour;
                    tank.Shots++;
                    _replay = st;
                    try
                    {
                        b.LoadedProjectileTypeID = type;
                        if (b.CanFire)
                            b.Fire();
                        if (_replay.HasValue)
                            b.FireInternal(type);
                    }
                    finally
                    {
                        _replay = null;
                    }
                    break;
            }
        }

        private static void ApplyHealth(int player)
        {
            var t = Tanks.FirstOrDefault(x => x.Slot.Player == player && !x.Mine);
            if (t == null || t.V == null || !_health.TryGetValue(player, out var h))
                return;
            if (h.Length != t.Pools.Count)
            {
                Plugin.L.LogWarning($"{t.Slot.Name}: {h.Length} parts there, {t.Pools.Count} here");
                return;
            }
            _applying = true;
            try
            {
                for (int i = 0; i < h.Length; i++)
                    if (!float.IsNaN(h[i]) && t.Pools[i].current != h[i])
                    {
                        t.Pools[i].HealthDelta(h[i] - t.Pools[i].current, DamageModifiers.Default);
                        t.Pools[i].current = h[i];
                    }
            }
            finally
            {
                _applying = false;
            }
        }

        public static bool BlocksDamage(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase p) => Running && !_applying
            && _foreign.Contains(p.Pointer);
        public static bool MayControl(IVehicleBehaviour v)
        {
            if (v == null || !Running)
                return true;
            var own = Own;
            return own != null && own.V != null && v.Pointer == own.V.Pointer;
        }

        public static void FixedUpdate()
        {
            if (!Running)
                return;
            float now = Time.realtimeSinceStartup;
            foreach (var t in Tanks)
            {
                if (t.Mine || t.V == null || !_states.TryGetValue(t.Slot.Player, out var e))
                    continue;
                var s = e.S;
                float age = Mathf.Min(now - e.T, 0.25f);
                var body = t.Body;
                if (!s.Crewed && !t.Abandoned)
                {
                    t.Abandoned = true;
                    if (t.Crew != null && Alive(t))
                        t.Crew.Abandon();
                }
                var pos = s.Pos + s.Vel * age;
                var spin = s.Ang * (age * Mathf.Rad2Deg);
                var rot = Quaternion.Euler(spin.x, spin.y, spin.z) * s.Rot;
                var err = pos - body.position;
                t.Error = err.magnitude;
                (rot * Quaternion.Inverse(body.rotation)).ToAngleAxis(out float ang, out var axis);
                if (ang > 180)
                    ang -= 360;
                if (t.Error > 6 || Mathf.Abs(ang) > 45)
                {
                    t.Snaps++;
                    body.position = pos;
                    body.rotation = rot;
                    body.linearVelocity = s.Vel;
                    body.angularVelocity = s.Ang;
                }
                else
                {
                    body.linearVelocity = s.Vel + err * 5;
                    if (!float.IsInfinity(axis.x))
                        body.angularVelocity = s.Ang + axis * (ang * Mathf.Deg2Rad * 5);
                }
                if (t.Driver != null)
                    t.Driver.Solution = new DriveSolution(s.Steer, s.Throttle);
                foreach (var g in t.Layers)
                    g.AimAtPosition(s.Aim, GunLayerAimFlags.None);
            }
        }

        private static void Left(int id)
        {
            if (!Active)
                return;
            var t = Tanks.FirstOrDefault(x => x.Slot.Player == id);
            if (t != null && !t.Abandoned)
            {
                Net.Say(t.Slot.Name + " left the battle");
                if (_states.TryGetValue(id, out var e))
                {
                    e.S.Crewed = false;
                    e.S.Vel = e.S.Ang = Vector3.zero;
                    e.S.Throttle = e.S.Steer = 0;
                    _states[id] = e;
                }
            }
        }

        public static string Waiting => !Active || !Running
            || Slots.All(s => _loaded.Contains(s.Player) || _s.Find(s.Player) == null) ? null
            : "Waiting for " + string.Join(", ", Slots.Where(s => !_loaded.Contains(s.Player)).Select(s => s.Name));
    }
}
