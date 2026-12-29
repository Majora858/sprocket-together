using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using SprocketTogether.Core;
using UnityEngine;
namespace SprocketTogether
{
    [BepInPlugin("sprockettogether", "Sprocket Together", "0.2.1")]
    public class Plugin : BasePlugin
    {
        public static ManualLogSource L;
        public static ConfigFile Cfg;
        public static ConfigEntry<string> PlayerName, Address;
        public static ConfigEntry<int> Port;
        public override void Load()
        {
            L = Log;
            Config.SaveOnConfigSet = false;
            Cfg = Config;
            PlayerName = Config.Bind("General", "PlayerName", "Player", "Name shown to the other players");
            Address = Config.Bind("Network", "LastAddress", "", "Address of the last host you joined");
            Port = Config.Bind("Network", "Port", Wire.DefaultPort, "Port used for hosting and joining (TCP)");
            Net.SetUpSteam();
            Patches.Apply(new Harmony("sprockettogether"));
            AddComponent<Runner>();
            Log.LogInfo("ready");
        }
    }

    /// <summary>One network session at a time, shared by the lobby, the battle and the editor.</summary>
    public static class Net
    {
        public static Session S;
        private static string _status = "";
        public static string Status
        {
            get => _status;
            set
            {
                if (_status != value && value.Length > 0)
                    Plugin.L.LogInfo("status: " + value);
                _status = value;
            }
        }

        private static bool _oldBackground;
        public static bool LoopbackOnly; // used by tests
        // false when the port was taken and only Steam works
        public static bool ByAddress
        {
            get;
            private set;
        }
        public static readonly List<(float T, string Text)> Feed = new List<(float, string)>();
        public static void Say(string t)
        {
            Feed.Add((Time.realtimeSinceStartup, t));
            if (Feed.Count > 6)
                Feed.RemoveAt(0);
            Plugin.L.LogInfo(t);
        }

        private static ulong _pending; // lobby of an accepted invite; joined as soon as the main menu is there
        public static void SetUpSteam()
        {
            Steam.Log = t => Plugin.L.LogWarning(t);
            Steam.Invited += n => Say(n + " invited you: open Multiplayer Battle or Shared Editor in the main menu to join");
            Steam.JoinRequested += l =>
            {
                _pending = l;
                if (!Ui.InMainMenu)
                    Say("Invite accepted. You join as soon as you are back in the main menu");
            };
            StartSteam();
            _pending = Steam.FromCommandLine(Environment.GetCommandLineArgs());
        }

        public static void StartSteam()
        {
            if (Steam.Ready)
                return;
            if (Steam.Init(System.IO.Path.GetDirectoryName(typeof(Plugin).Assembly.Location))
                && Plugin.PlayerName.Value == "Player")
                Plugin.PlayerName.Value = Steam.MyName;
        }

        public static void Update()
        {
            Steam.Tick();
            S?.Poll();
            if (_pending != 0 && Ui.InMainMenu)
            {
                var l = _pending;
                _pending = 0;
                JoinSteam(l);
            }
        }

        public static void Host(Mode m)
        {
            Stop();
            try
            {
                Session s;
                bool port = true;
                try
                {
                    s = Session.Host(m, Plugin.PlayerName.Value, Application.version, Plugin.Port.Value, LoopbackOnly);
                }
                catch (System.Net.Sockets.SocketException) when (Steam.Ready)
                {
                    port = false;
                    s = Session.Host(m, Plugin.PlayerName.Value, Application.version, 0);
                }
                Begin(s);
                ByAddress = port;
                Status = port ? "Hosting on port " + Plugin.Port.Value : "Hosting through Steam";
                Steam.Host(m, s.Accept);
            }
            catch (Exception e)
            {
                Status = "Cannot host: " + e.Message;
            }
        }

        public static void JoinSteam(ulong lobby)
        {
            Stop();
            Ui.Open(Ui.IsOpen ? Ui.Page : Mode.Battle);
            Status = "Joining through Steam...";
            Steam.Join(lobby, (mode, connect) =>
            {
                Ui.Open(mode);
                Status = "Connecting through Steam...";
                Begin(Session.Join(mode, Plugin.PlayerName.Value, Application.version, connect));
            }, why => Status = why);
        }

        public static void Join(Mode m, string address)
        {
            Stop();
            address = (address ?? "").Trim();
            int port = Plugin.Port.Value;
            int c = address.LastIndexOf(':');
            if (c > 0 && address.IndexOf(':') == c && int.TryParse(address.Substring(c + 1), out var p))
            {
                port = p;
                address = address.Substring(0, c);
            }
            if (address.Length == 0)
            {
                Status = "Enter the host's address first";
                return;
            }
            Status = "Connecting...";
            Begin(Session.Join(m, Plugin.PlayerName.Value, Application.version, address, port));
        }

        private static void Begin(Session s)
        {
            try
            {
                Plugin.Cfg.Save();
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("settings not saved: " + e.Message);
            }
            S = s;
            s.Log = t => Plugin.L.LogWarning(t);
            _oldBackground = Application.runInBackground;
            Application.runInBackground = true;
            s.Closed += why =>
            {
                Status = why;
                Say("Disconnected: " + why);
                bool inBattle = Battle.Active;
                Battle.Stop();
                if (inBattle)
                    Battle.ToMenu();
                EditorSync.Stop();
                S = null;
                s.Dispose();
                Steam.Leave();
            };
            int known = 1;
            s.PlayersChanged += () =>
            {
                if (s.Players.Count > known)
                    Say(s.Players[s.Players.Count - 1].Name + " joined");
                known = s.Players.Count;
                if (s.Connected && !s.IsHost)
                    Status = "Connected";
            };
            Battle.Attach(s);
            if (s.Mode == Mode.Editor)
                EditorSync.Attach(s);
        }

        public static void Stop()
        {
            if (S == null)
            {
                Steam.Leave();
                Status = "";
                return;
            }
            var s = S;
            S = null;
            Battle.Stop();
            EditorSync.Stop();
            s.Dispose();
            Steam.Leave();
            Application.runInBackground = _oldBackground;
            Status = "";
        }
    }

    public class Runner : MonoBehaviour
    {
        public Runner(IntPtr p) : base(p) { }
        private static readonly HashSet<string> _said = new HashSet<string>();
        public static void Guard(string where, Action a)
        {
            try
            {
                a();
            }
            catch (Exception e)
            {
                if (_said.Add(where + e.GetType() + e.Message))
                    Plugin.L.LogError(where + ": " + e);
            }
        }

        public void Update()
        {
            Guard("net", Net.Update);
            Guard("battle", Battle.Update);
            Guard("editor", EditorSync.Update);
            Guard("menu", Ui.Update);
        }

        public void FixedUpdate()
        {
            Guard("battle physics", Battle.FixedUpdate);
        }

        public void OnGUI()
        {
            Guard("window", Ui.Draw);
        }

        public void OnApplicationQuit()
        {
            Net.Stop();
        }
    }
}
