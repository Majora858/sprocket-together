using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Sprocket;
using SprocketTogether.Core;
using UnityEngine;
using UnityEngine.InputSystem;
namespace SprocketTogether
{
    /// <summary>The window behind both main menu entries and the small overlay during play.</summary>
    public static class Ui
    {
        public static MainMenu Menu;
        public static bool IsOpen;
        public static Mode Page;
        private static GUIStyle _title, _text, _small, _button, _field, _box;
        private static Texture2D _dark;
        private static List<(string Name, string Path)> _tanks = new List<(string, string)>();
        private static int _tankPage;
        private static string _address, _myAddresses = "";
        private static bool _hidden;
        public static bool InMainMenu => Menu != null;
        public static void Open(Mode m)
        {
            IsOpen = true;
            Page = m;
            Net.StartSteam();
            if (Net.S != null && Net.S.Mode != m)
                Net.Stop();
            _address = Plugin.Address.Value;
            _myAddresses = MyAddresses();
            if (m == Mode.Battle)
            {
                _tanks = FindTanks();
                _tankPage = 0;
            }
        }

        public static void Close()
        {
            IsOpen = false;
            ShowGameMenu();
        }

        private static void ShowGameMenu()
        {
            if (_hidden && Menu != null)
                Menu.panel.Visible = true;
            _hidden = false;
        }

        public static void Update()
        {
            if (!InMainMenu)
            {
                IsOpen = false;
                _hidden = false;
                return;
            }
            if (IsOpen)
                ReadInput();
            if (IsOpen && !_hidden)
            {
                Menu.panel.Visible = false;
                _hidden = true;
            }
        }

        private static List<(string, string)> FindTanks()
        {
            var l = new List<(string, string)>();
            var own =
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Sprocket",
                "Factions");
            if (Directory.Exists(own))
                foreach (var f in Directory.GetDirectories(own))
                {
                    var v = Path.Combine(f, "Blueprints", "Vehicles");
                    if (Directory.Exists(v))
                        l.AddRange(Directory.GetFiles(v, "*.blueprint").OrderByDescending(File.GetLastWriteTime)
                            .Select(x => (Path.GetFileNameWithoutExtension(x), x)));
                }
            var game = Path.Combine(Application.streamingAssetsPath, "Blueprints", "Vehicles");
            if (Directory.Exists(game))
                l.AddRange(Directory.GetFiles(game, "*.blueprint").Where(x => !Path.GetFileName(x).StartsWith("SandboxTarget"))
                    .OrderBy(x => x).Select(x => (Path.GetFileNameWithoutExtension(x) + "  (game)", x)));
            return l;
        }

        /// <summary>Shown to the host only, so they can tell their friends where to connect.</summary>
        private static string MyAddresses()
        {
            try
            {
                return string.Join("   ",
                    NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType != NetworkInterfaceType.Loopback).SelectMany(n =>
                    n.GetIPProperties().UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork
                    && !a.Address.ToString().StartsWith("169.254")).Select(a => a.Address + " (" + n.Name + ")")).Take(4));
            }
            catch
            {
                return "";
            }
        }

        public static void ChooseTank(string name, string path)
        {
            try
            {
                var js = File.ReadAllText(path);
                BlueprintDoc.Parse(js);
                var me = Net.S.Me;
                Net.S.SetMe(me.Team, false, name.Replace("  (game)", ""), Wire.Zip(js));
            }
            catch (Exception e)
            {
                Net.Status = "Cannot use this tank: " + e.Message;
            }
        }

        private static Texture2D Plain(float r, float g, float b, float a)
        {
            var t = new Texture2D(1, 1);
            t.SetPixel(0, 0, new Color(r, g, b, a));
            t.Apply();
            t.hideFlags = HideFlags.HideAndDontSave;
            return t;
        }

        private static void Styles()
        {
            if (_dark != null)
                return;
            _dark = Plain(0.07f, 0.08f, 0.08f, 0.94f);
            var white = new Color(0.92f, 0.92f, 0.88f);
            GUIStyle S(GUIStyle from, int size)
            {
                var s = new GUIStyle(from);
                s.fontSize = size;
                s.normal.textColor = white;
                return s;
            }
            _title = S(GUI.skin.label, 30);
            _text = S(GUI.skin.label, 19);
            _small = S(GUI.skin.label, 15);
            _button = S(GUI.skin.button, 19);
            _field = S(GUI.skin.textField, 19);
            _box = new GUIStyle(GUI.skin.box);
            _box.normal.background = _dark;
        }

        // The game has Unity's old input switched off, so GUI.Button and GUI.TextField never see a click or a key. The window
        // therefore reads the mouse and keyboard itself.
        private static Vector2 _mouse;
        private static bool _click, _listening;
        private static readonly System.Text.StringBuilder _typed = new System.Text.StringBuilder();
        private static float _backspace;
        private static int _focus;
        private static void ReadInput()
        {
            var m = Mouse.current;
            var kb = Keyboard.current;
            float k = Screen.height / 1000f;
            if (kb != null && !_listening)
            {
                _listening = true;
                kb.add_onTextInput((Il2CppSystem.Action<char>)(Action<char>)(c =>
                {
                    if (_focus != 0 && IsOpen && !char.IsControl(c) && c < '\uE000')
                        _typed.Append(c);
                }));
            }
            if (m != null)
            {
                var p = m.position.ReadValue();
                _mouse = new Vector2(p.x / k, (Screen.height - p.y) / k);
                if (m.leftButton.wasPressedThisFrame)
                {
                    _click = true;
                    _focus = 0;
                }
            }
            if (kb == null || _focus == 0)
                return;
            float now = Time.realtimeSinceStartup;
            if (kb.backspaceKey.wasPressedThisFrame)
            {
                _typed.Append('\b');
                _backspace = now + 0.45f;
            }
            else if (kb.backspaceKey.isPressed && now > _backspace)
            {
                _typed.Append('\b');
                _backspace = now + 0.04f;
            }
            if ((kb.leftCtrlKey.isPressed || kb.rightCtrlKey.isPressed) && kb.vKey.wasPressedThisFrame)
                foreach (var c in (GUIUtility.systemCopyBuffer ?? "").Trim())
                    if (!char.IsControl(c))
                        _typed.Append(c);
            if (kb.enterKey.wasPressedThisFrame || kb.escapeKey.wasPressedThisFrame || kb.tabKey.wasPressedThisFrame)
                _focus = 0;
        }

        private static bool Clicked(Rect r)
        {
            if (!_click || !r.Contains(_mouse))
                return false;
            _click = false;
            return true;
        }

        private static bool Btn(float x, float y, float w, string t, bool on = true)
        {
            var r = new Rect(x, y, w, 38);
            GUI.color = !on ? new Color(1, 1, 1, 0.45f) : r.Contains(_mouse) ? new Color(1f, 0.82f, 0.55f) : Color.white;
            GUI.Label(r, t, _button);
            GUI.color = Color.white;
            return on && Clicked(r);
        }

        private static string Field(int id, float x, float y, float w, string v, int max)
        {
            v ??= "";
            var r = new Rect(x, y, w, 36);
            if (Clicked(r))
            {
                _focus = id;
                _typed.Clear();
            }
            if (_focus == id && _typed.Length > 0)
            {
                foreach (var c in _typed.ToString())
                    if (c != '\b')
                    {
                        if (v.Length < max)
                            v += c;
                    }
                    else if (v.Length > 0)
                        v = v.Substring(0, v.Length - 1);
                _typed.Clear();
            }
            GUI.color = _focus == id ? new Color(1f, 0.9f, 0.7f) : Color.white;
            GUI.Label(r, v + (_focus == id && (int)(Time.realtimeSinceStartup * 2) % 2 == 0 ? "|" : ""), _field);
            GUI.color = Color.white;
            return v;
        }

        public static void Draw()
        {
            if (Event.current.type != EventType.Repaint)
                return;
            if (!IsOpen && Net.S == null && Net.Feed.Count == 0)
            {
                _click = false;
                return;
            }
            Styles();
            float k = Screen.height / 1000f;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(k, k, 1));
            float sw = Screen.width / k;
            if (IsOpen && InMainMenu)
                Window(sw);
            else
                Overlay(sw);
            _click = false;
        }

        private static void Window(float sw)
        {
            float w = 1040, h = 800, x = (sw - w) / 2, y = 100;
            GUI.Box(new Rect(x, y, w, h), "", _box);
            x += 30;
            w -= 60;
            y += 22;
            GUI.Label(new Rect(x, y, w, 42), Page == Mode.Battle ? "Multiplayer Battle" : "Shared Editor", _title);
            if (Btn(x + w - 130, y, 130, "Close"))
            {
                Net.Stop();
                Close();
                return;
            }
            y += 62;
            var s = Net.S;
            if (s == null || Steam.Lobby == 0)
                _inviting = false;
            if (s == null)
            {
                GUI.Label(new Rect(x, y, 160, 34), "Your name", _text);
                var n = Field(1, x + 170, y, 330, Plugin.PlayerName.Value, 24);
                if (n != Plugin.PlayerName.Value)
                    Plugin.PlayerName.Value = n;
                y += 66;
                if (Btn(x, y, 500, Page == Mode.Battle ? "Host a battle" : "Host: share a tank from my editor"))
                {
                    Net.Host(Page);
                    return;
                }
                y += 46;
                GUI.Label(new Rect(x, y, w, 60),
                    "Without Steam, friends join with one of your addresses:\n" + _myAddresses, _small);
                y += 76;
                GUI.Label(new Rect(x, y, 160, 34), "Host address", _text);
                _address = Field(2, x + 170, y, 330, _address, 60);
                y += 46;
                if (Btn(x, y, 500, "Join"))
                {
                    Plugin.Address.Value = _address;
                    Net.Join(Page, _address);
                    return;
                }
                y += 62;
                GUI.Label(new Rect(x, y, w, 60), Net.Status, _text);
                y += 70;
                GUI.Label(new Rect(x, y, w, 30), !Steam.Ready ? "No Steam invites: " + Steam.Problem : Steam.Invites.Count > 0
                    ? "Steam invites" : "Steam: click Host, then you can invite your friends.", _small);
                y += 34;
                foreach (var i in Steam.Invites.ToArray())
                {
                    if (Btn(x, y, 500, "Join " + i.Name))
                    {
                        Net.JoinSteam(i.Lobby);
                        return;
                    }
                    y += 44;
                }
                return;
            }
            GUI.Label(new Rect(x, y, w, 30), Net.Status, _text);
            if (s.IsHost && Net.ByAddress)
                GUI.Label(new Rect(x + 250, y + 3, w - 250, 30), "Join by address:  " + _myAddresses, _small);
            y += 40;
            if (!s.Connected)
            {
                if (Btn(x, y, 200, "Cancel"))
                    Net.Stop();
                return;
            }
            if (_inviting)
            {
                InviteList(x, y, w);
                return;
            }
            if (Steam.Lobby != 0)
            {
                if (Btn(x, 740, 470, "Invite Steam friends"))
                {
                    _inviting = true;
                    _friendPage = 0;
                    _friendsAt = -99;
                    _invited.Clear();
                    return;
                }
            }
            else if (s.IsHost)
                GUI.Label(new Rect(x, 745, 470, 50), Steam.Ready && Steam.Problem.Length == 0 ? "Opening the Steam lobby..."
                    : "No Steam invites: " + Steam.Problem, _small);
            GUI.Label(new Rect(x, y, 440, 30), "Players", _text);
            float py = y + 34;
            foreach (var p in s.Players)
            {
                GUI.Label(new Rect(x, py, 470, 28),
                    p.Name + (p.Id == s.MyId ? " (you)" : "") + (Page == Mode.Battle
                    ? "   Team " + (p.Team + 1) + "   " + (p.Tank.Length > 0 ? p.Tank : "no tank") + (p.Ready ? "   READY" : "")
                    : ""), _small);
                py += 28;
            }
            var me = s.Me;
            if (me == null)
                return;
            if (Page == Mode.Editor)
            {
                py += 20;
                GUI.Label(new Rect(x, py, w, 90),
                    "Everyone opens the editor and works on the host's tank.\nChanges show up for the others when you finish them. Save the tank as usual in the editor.", _small);
                py += 70;
                if (Btn(x, py, 400, "Open the editor"))
                {
                    Close();
                    EditorSync.Enter();
                }
                return;
            }
            float rx = x + 500, ry = y;
            GUI.Label(new Rect(rx, ry, 400, 30), "Choose your tank", _text);
            ry += 34;
            const int per = 12;
            foreach (var t in _tanks.Skip(_tankPage * per).Take(per))
            {
                if (Btn(rx, ry, 480, (me.Tank.Length > 0 && t.Name.Replace("  (game)", "") == me.Tank ? "> " : "") + t.Name))
                    ChooseTank(t.Name, t.Path);
                ry += 41;
            }
            if (Btn(rx, y + 34 + per * 41 + 6, 235, "Previous", _tankPage > 0))
                _tankPage--;
            if (Btn(rx + 245, y + 34 + per * 41 + 6, 235, "Next", (_tankPage + 1) * per < _tanks.Count))
                _tankPage++;
            float by = y + 34 + 8 * 28 + 20;
            if (Btn(x, by, 230, "Change team"))
                s.SetMe((byte)(1 - me.Team), false, me.Tank, null);
            if (Btn(x + 240, by, 230, me.Ready ? "Not ready" : "Ready", me.Blueprint != null))
                s.SetMe(me.Team, !me.Ready, me.Tank, null);
            by += 56;
            if (!s.IsHost)
            {
                GUI.Label(new Rect(x, by, 470, 30), "The host starts the battle.", _small);
                return;
            }
            if (Btn(x, by, 470, "Map: " + Battle.Map))
                Battle.Map = Battle.Maps[(Array.IndexOf(Battle.Maps, Battle.Map) + 1) % Battle.Maps.Length];
            by += 46;
            var why = Battle.WhyNotReady(s);
            if (Btn(x, by, 470, "Start battle", why == null))
                Battle.HostStart();
            by += 44;
            if (why != null)
                GUI.Label(new Rect(x, by, 470, 30), why, _small);
        }

        private static bool _inviting;
        private static int _friendPage;
        private static float _friendsAt;
        private static List<Friend> _friends = new List<Friend>();
        private static readonly HashSet<ulong> _invited = new HashSet<ulong>();
        private static void InviteList(float x, float y, float w)
        {
            float now = Time.realtimeSinceStartup;
            if (now - _friendsAt > 5)
            {
                _friendsAt = now;
                _friends = Steam.Friends();
            }
            const int per = 24;
            GUI.Label(new Rect(x, y, 700, 30), _friends.Count == 0 ? "No Steam friends found"
                : "Click a friend to send a Steam invite. They need this mod too.", _text);
            if (Btn(x + w - 130, y, 130, "Back"))
            {
                _inviting = false;
                return;
            }
            y += 52;
            int n = 0;
            foreach (var f in _friends.Skip(_friendPage * per).Take(per))
            {
                if (Btn(x + n % 2 * 495, y + n / 2 * 41, 485,
                    (_invited.Contains(f.Id) ? "Invited:  " : "") + f.Name + "   (" + f.State + ")",
                    !_invited.Contains(f.Id)) && Steam.Invite(f.Id))
                    _invited.Add(f.Id);
                n++;
            }
            y += per / 2 * 41 + 8;
            if (Btn(x, y, 235, "Previous", _friendPage > 0))
                _friendPage--;
            if (Btn(x + 245, y, 235, "Next", (_friendPage + 1) * per < _friends.Count))
                _friendPage++;
        }

        private static GUIStyle _over, _overDark;
        /// <summary>Centred line with a dark outline so it stays readable on sky and grass.</summary>
        private static void Shadowed(float x, float y, string t, float w = 700)
        {
            if (_over == null)
            {
                _over = new GUIStyle(_small) { alignment = TextAnchor.UpperCenter, fontSize = 17 };
                _overDark = new GUIStyle(_over);
                _overDark.normal.textColor = new Color(0, 0, 0, 0.85f);
            }
            GUI.Label(new Rect(x + 1.5f, y + 1.5f, w, 28), t, _overDark);
            GUI.Label(new Rect(x, y, w, 28), t, _over);
        }

        private static void Overlay(float sw)
        {
            float now = Time.realtimeSinceStartup, y = 78;
            Net.Feed.RemoveAll(f => now - f.T > 8);
            foreach (var f in Net.Feed)
            {
                Shadowed(sw / 2 - 350, y, f.Text);
                y += 24;
            }
            if (Battle.Waiting is { } wait)
                Shadowed(sw / 2 - 350, 200, wait);
            if (EditorSync.Active && EditorSync.InEditor)
                Shadowed(sw / 2 - 350, 52, "Shared editor: " + string.Join(", ", Net.S.Players.Select(p => p.Name)));
            var cam = Battle.Running ? Camera.main : null;
            if (cam == null)
                return;
            float k = Screen.height / 1000f;
            var own = Battle.Own;
            if (own == null)
                return;
            foreach (var t in Battle.Tanks)
            {
                if (t.Mine || t.V == null || t.Slot.Team != own.Slot.Team)
                    continue;
                var p = cam.WorldToScreenPoint(t.V.transform.position + Vector3.up * 4);
                if (p.z > 0)
                    Shadowed(p.x / k - 150, 1000 - p.y / k - 26, t.Slot.Name, 300);
            }
        }
    }
}
