using System;
using System.Collections.Generic;
using System.Linq;
using Sprocket.SceneManagement;
using Sprocket.VehicleDesigner;
using Sprocket.Vehicles;
using Sprocket.Vehicles.Selection;
using Sprocket.Vehicles.Serialization;
using SprocketTogether.Core;
using UnityEngine;
using UnityEngine.InputSystem;
using ITask = Il2CppSystem.Threading.Tasks.Task;
namespace SprocketTogether
{
    /// <summary>Keeps the tank in the local editor in step with the shared one.</summary>
    public static class EditorSync
    {
        public static bool Active => _doc != null;
        public static SharedDoc Doc => _doc;
        public static int Reloads, Sent;
        private static SharedDoc _doc;
        private static Session _s;
        private static VehicleDesignerCore _core;
        private static float _next, _nextFind;
        private static ITask _loading;
        private static string _lastJson;
        private static BlueprintDoc _shadow;
        private static readonly int[] _ids = new int[3];
        private static float _lastInput;
        private static readonly List<int> _selected = new List<int>();
        public static void Attach(Session s)
        {
            Stop();
            _s = s;
            _doc = new SharedDoc(s);
            Array.Clear(_ids, 0, 3);
            _doc.EditedBy += id => Net.Say((s.Find(id)?.Name ?? "Someone") + " changed the tank");
            _doc.Refused += () => Net.Say("Your last change collided with another one and was undone");
        }

        public static void Stop()
        {
            _doc?.Detach();
            _doc = null;
            _s = null;
            _core = null;
            _lastJson = null;
            _shadow = null;
            _loading = null;
        }

        public static void Enter()
        {
            ISceneManager.Instance.Load("Sandbox", null, SceneLoadOptions.Animations,
                Il2CppSystem.Threading.CancellationToken.None);
        }

        public static int FreeId(int kind, Func<int, bool> used)
        {
            int start = (_s?.MyId ?? 1) * 1000000;
            if (_ids[kind] < start)
                _ids[kind] = start;
            while (used(_ids[kind]))
                _ids[kind]++;
            return _ids[kind]++;
        }

        public static bool InEditor => _core != null && _core.HasEditor && _core.editor != null && _core.Target != null;
        private static bool Busy => _core.editor.OperationInProgress
            || (Mouse.current != null && (Mouse.current.leftButton.isPressed || Mouse.current.rightButton.isPressed))
            || (_core.currentDesignLoadTask != null && !_core.currentDesignLoadTask.IsCompleted);
        public static void Update()
        {
            if (_doc == null || !_s.Connected)
                return;
            float now = Time.realtimeSinceStartup;
            var mouse = Mouse.current;
            var keys = Keyboard.current;
            if ((mouse != null && (mouse.leftButton.isPressed || mouse.scroll.ReadValue() != Vector2.zero))
                || (keys != null && keys.anyKey.isPressed))
                _lastInput = now;
            if (_core == null)
            {
                if (now < _nextFind)
                    return;
                _nextFind = now + 0.5f;
                _core = UnityEngine.Object.FindObjectOfType<VehicleDesignerCore>();
                _lastJson = null;
                if (_core == null)
                    return;
            }
            if (now < _next)
                return;
            _next = now + 0.3f;
            if (_loading != null)
            {
                if (!_loading.IsCompleted)
                    return;
                if (_loading.IsFaulted)
                    Net.Say("The game could not load the shared tank");
                _loading = null;
                _shadow = null;
                _lastJson = null;
                Runner.Guard("selection", Reselect);
            }
            if (!InEditor || Busy)
                return;
            if (!_doc.Ready)
            {
                if (_s.IsHost)
                {
                    _lastJson = Read();
                    _shadow = BlueprintDoc.Parse(_lastJson);
                    _doc.HostStart(_lastJson);
                    Net.Say("Your tank is now shared");
                }
                return;
            }
            if (_shadow == null)
            {
                // state right after loading: nothing of it is an edit of mine
                if (_s.IsHost || !_doc.Dirty)
                {
                    _lastJson = Read();
                    _shadow = BlueprintDoc.Parse(_lastJson);
                    if (!_doc.Dirty)
                        return;
                }
            }
            if (_shadow != null)
            {
                var js = Read();
                if (js != _lastJson)
                {
                    var cur = BlueprintDoc.Parse(js);
                    var p = cur.DiffFrom(_shadow);
                    if (p != null)
                    {
                        _doc.LocalChange(p);
                        Sent++;
                    }
                    _shadow = cur;
                    _lastJson = js;
                }
            }
            if (!_doc.Dirty || now - _lastInput < 0.8f)
                return; // never pull the tank away from under someone's mouse
            Runner.Guard("selection", RememberSelection);
            _doc.Dirty = false;
            Reloads++;
            _loading =
                _core.Load(IVehicleBlueprintSerializer.Serializer.DeserializeJSON(_doc.View()),
                Il2CppSystem.Threading.CancellationToken.None);
        }

        private static void RememberSelection()
        {
            _selected.Clear();
            var sel = _core.editor.SelectionReader;
            int n = sel.Count;
            if (n == 0)
                return;
            foreach (var o in Objects())
                foreach (var c in o.behaviours)
                    if (_core.editor.Selector != null && IsSelected(sel, n, c))
                    {
                        _selected.Add(o.VUID.Value);
                        break;
                    }
        }

        private static bool IsSelected(IReadOnlyVehicleObjectSelection sel, int n, VehicleComponent c)
        {
            var items = sel.Items.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<VehicleComponent>>();
            for (int i = 0; i < n; i++)
                if (items[i] != null && items[i].Pointer == c.Pointer)
                    return true;
            return false;
        }

        private static void Reselect()
        {
            if (_selected.Count == 0 || !InEditor)
                return;
            foreach (var o in Objects())
                if (_selected.Contains(o.VUID.Value) && o.behaviours.Length > 0)
                    _core.editor.Selector.Select(o.behaviours[0], SelectionMode.Additive);
            _selected.Clear();
        }

        private static IEnumerable<VehicleObject> Objects() =>
            _core.Target.Cast<Il2CppSystem.Object>().Cast<Vehicle>().objects.GetAll((VehicleObjectFlags)0)
            .Where(o => o != null && o.behaviours != null);
        /// <summary>Mass and cost in the header are recalculated by every game on its own and are not edits.</summary>
        public static string Read()
        {
            var ser = IVehicleBlueprintSerializer.Serializer;
            var bp = ser.ToBlueprint(_core.Target.Cast<IVehicleGateway>());
            return BlueprintDoc.FixPaintListId(BlueprintDoc.WithoutTotals(ser.SerializeToJSON(bp, false)));
        }
    }
}
