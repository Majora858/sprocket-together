using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
namespace SprocketTogether.Core
{
    /// <summary>
    /// The tank several people edit. The host owns the order of all edits; a client shows the host's version plus its own
    /// edits that the host has not confirmed yet.
    /// </summary>
    public sealed class SharedDoc
    {
        private readonly Session _s;
        private BlueprintDoc _doc;
        private readonly List<(int Id, string Patch)> _pending = new List<(int, string)>();
        private int _next = 1;
        /// <summary>Somebody else's change is waiting to be shown in the local editor.</summary>
        public bool Dirty;
        public bool Ready => _doc != null;
        public event Action<int> EditedBy;
        public event Action Refused;
        public SharedDoc(Session s)
        {
            _s = s;
            s.Received += On;
        }

        public void Detach() => _s.Received -= On;
        public void HostStart(string json)
        {
            _doc = BlueprintDoc.Parse(json);
            SendFull(0);
        }

        private void SendFull(int to)
        {
            var d = Wire.Pack(w => w.WriteBlob(Wire.Zip(_doc.ToJson())));
            if (to == 0)
                _s.Send(Msg.EditFull, d);
            else
                _s.SendTo(to, Msg.EditFull, d);
        }

        public void LocalChange(string patch)
        {
            if (_doc == null)
                return;
            if (_s.IsHost)
            {
                if (_doc.TryApply(patch, out _))
                    Broadcast(_s.MyId, 0, patch);
                else
                    Dirty = true;
                return;
            }
            _pending.Add((_next, patch));
            int id = _next++;
            _s.Send(Msg.EditPatch, Wire.Pack(w =>
            {
                w.Write(0);
                w.Write(id);
                w.WriteBlob(Wire.Zip(patch));
            }));
        }

        private void Broadcast(int author, int id, string patch) => _s.Send(Msg.EditPatch, Wire.Pack(w =>
        {
            w.Write(author);
            w.Write(id);
            w.WriteBlob(Wire.Zip(patch));
        }));
        public string View()
        {
            if (_pending.Count == 0)
                return _doc.ToJson();
            var d = _doc.Clone();
            foreach (var p in _pending)
                d.TryApply(p.Patch, out _);
            return d.ToJson();
        }

        private void On(Packet pk)
        {
            if (_s.IsHost)
            {
                if (pk.Type == Msg.Hello && _doc != null)
                    SendFull(pk.Sender);
                if (pk.Type != Msg.EditPatch || _doc == null)
                    return;
                int id;
                string patch;
                using (var r = pk.Read())
                {
                    r.ReadInt32();
                    id = r.ReadInt32();
                    patch = id < 0 ? null : Wire.Unzip(r.ReadBlob());
                }
                if (id < 0)
                {
                    SendFull(pk.Sender);
                    return;
                }
                bool ok = false;
                try
                {
                    BlueprintDoc.CheckSafe(patch);
                    ok = _doc.TryApply(patch, out _);
                }
                catch (Exception e)
                {
                    _s.Log("bad edit from player " + pk.Sender + ": " + e.Message);
                }
                if (ok)
                {
                    Broadcast(pk.Sender, id, patch);
                    Dirty = true;
                    EditedBy?.Invoke(pk.Sender);
                }
                else
                    _s.SendTo(pk.Sender, Msg.EditNack, Wire.Pack(w => w.Write(id)));
                return;
            }
            if (pk.Type == Msg.EditFull)
            {
                using var r = pk.Read();
                var js = Wire.Unzip(r.ReadBlob());
                BlueprintDoc.CheckSafe(js);
                _doc = BlueprintDoc.Parse(js);
                _pending.Clear();
                Dirty = true;
            }
            else if (pk.Type == Msg.EditNack)
            {
                using var r = pk.Read();
                int id = r.ReadInt32();
                _pending.RemoveAll(p => p.Id == id);
                Dirty = true;
                Refused?.Invoke();
            }
            else if (pk.Type == Msg.EditPatch && _doc != null)
            {
                using var r = pk.Read();
                int author = r.ReadInt32(), id = r.ReadInt32();
                var patch = Wire.Unzip(r.ReadBlob());
                BlueprintDoc.CheckSafe(patch);
                // out of step: ask for the whole tank
                if (!_doc.TryApply(patch, out _))
                {
                    _s.Send(Msg.EditPatch, Wire.Pack(w =>
                    {
                        w.Write(0);
                        w.Write(-1);
                    }));
                    return;
                }
                if (author == _s.MyId)
                    _pending.RemoveAll(p => p.Id == id);
                else
                {
                    Dirty = true;
                    EditedBy?.Invoke(author);
                }
            }
        }
    }
}
