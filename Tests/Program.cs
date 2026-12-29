using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SprocketTogether.Core;

int fails = 0;
var gate = new object();
void Check(string n, bool ok, string info = "")
{
    lock (gate)
    {
        if (!ok)
            fails++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {n} {info}");
    }
}
bool Wait(Func<bool> c, params Session[] s)
{
    var t = Stopwatch.StartNew();
    while (t.ElapsedMilliseconds < 5000)
    {
        foreach (var x in s)
            x.Poll();
        if (c())
            return true;
        Thread.Sleep(2);
    }

    return false;
}
string Canon(string j) => JsonNode.Parse(j).ToJsonString();
var files = args.SelectMany(d => Directory.GetFiles(d, "*.blueprint")).ToArray();
void Blueprints()
{
    int n = 0;
    var bad = new List<string>();
    Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 4 }, f =>
    {
        try
        {
            var j = File.ReadAllText(f);
            var d = BlueprintDoc.Parse(j);
            if (Canon(d.ToJson()) != Canon(j) || d.DiffFrom(BlueprintDoc.Parse(j)) != null || Wire.Unzip(Wire.Zip(j)) != j)
                lock (bad)
                    bad.Add(Path.GetFileName(f) + ": roundtrip");
            Interlocked.Increment(ref n);
        }
        catch (Exception e)
        {
            lock (bad)
                bad.Add(Path.GetFileName(f) + ": " + e.Message);
        }
    });
    Check("all blueprints survive parse, zip and rewrite", bad.Count == 0
        && n > 0, $"{n} files " + string.Join("; ", bad.Take(4)));
    var src = File.ReadAllText(files.First(f => f.EndsWith("Panther.blueprint")));
    JsonObject N() => (JsonObject)JsonNode.Parse(src);
    BlueprintDoc D(JsonNode x) => BlueprintDoc.Parse(x.ToJsonString());
    var bas = BlueprintDoc.Parse(src);
    var a = N();
    a["objects"][3]["transform"]["pos"][0] = 9.5;
    var b = N();
    b["objects"][5]["transform"]["pos"][1] = -4.25;
    ((JsonArray)b["objects"]).RemoveAt(b["objects"].AsArray().Count - 1);
    var pa = D(a).DiffFrom(bas);
    var pb = D(b).DiffFrom(bas);
    var h1 = bas.Clone();
    var h2 = bas.Clone();
    bool ok = h1.TryApply(pa, out _) & h1.TryApply(pb, out _) & h2.TryApply(pb, out _) & h2.TryApply(pa, out _);
    var r = JsonNode.Parse(h1.ToJson());
    Check("two people editing different parts keep both edits, in any order", ok && h1.ToJson() == h2.ToJson()
        && (double)r["objects"][3]["transform"]["pos"][0] == 9.5 && (double)r["objects"][5]["transform"]["pos"][1] == -4.25
        && r["objects"].AsArray().Count == bas.PartCount - 1);
    Check("a small edit is a small message", Wire.Zip(pa).Length < 1500,
        $"{Wire.Zip(pa).Length} bytes instead of {Wire.Zip(src).Length}");
    JsonObject Add(double x)
    {
        var q = N();
        var c = JsonNode.Parse(q["objects"][3].ToJsonString());
        c["vuid"] = 999999;
        c["transform"]["pos"][0] = x;
        q["objects"].AsArray().Add(c);
        return q;
    }

    var c1 = bas.Clone();
    c1.TryApply(D(Add(1)).DiffFrom(bas), out _);
    var before = c1.ToJson();
    bool second = c1.TryApply(D(Add(2)).DiffFrom(bas), out var why);
    Check("two different new parts with the same number are refused, nothing is damaged", !second && why == "objects 999999"
        && c1.ToJson() == before, why);
    var e1 = N();
    e1["objects"].AsArray().RemoveAt(4);
    var e2 = N();
    e2["objects"][4]["transform"]["pos"][0] = 3;
    var c2 = bas.Clone();
    c2.TryApply(D(e1).DiffFrom(bas), out _);
    c2.TryApply(D(e2).DiffFrom(bas), out _);
    Check("moving a part someone else deleted does not bring it back", c2.PartCount == bas.PartCount - 1);
    Check("rename only touches the name", BlueprintDoc.NameOf(BlueprintDoc.Rename(src, "Panther [Max]")) == "Panther [Max]"
        && BlueprintDoc.Parse(BlueprintDoc.Rename(src, BlueprintDoc.NameOf(src))).DiffFrom(bas) == null);
}
void Network()
{
    const int port = 27999;
    var tank = Wire.Zip(File.ReadAllText(files.First(f => f.EndsWith("Panther.blueprint"))));
    using var h = Session.Host(Mode.Battle, "Max", "1", port, true);
    using var a = Session.Join(Mode.Battle, "Max", "1", "127.0.0.1", port);
    Wait(() => a.Players.Count == 2, h, a);
    using var b = Session.Join(Mode.Battle, "Kim<b>", "1", "127.0.0.1", port);
    bool j = Wait(() => a.Players.Count == 3 && b.Players.Count == 3, h, a, b);
    Check("three players join and get unique, clean names", j
        && h.Players.Select(p => p.Name).SequenceEqual(new[] { "Max", "Max 2", "Kimb" }),
        string.Join(",", h.Players.Select(p => p.Name)));
    a.SetMe(1, true, "Panther", tank);
    h.SetMe(0, true, "Heliot", tank);
    Check("tanks reach every player",
        Wait(() => new[] { h, a, b }.All(s => s.Players.Count(p => p.Blueprint != null && p.Ready) == 2), h, a, b)
        && b.Find(a.MyId).Blueprint.SequenceEqual(tank) && b.Find(a.MyId).Team == 1);
    var got = new List<string>();
    h.Received += p => got.Add("h" + p.Type + p.Sender);
    a.Received += p => got.Add("a" + p.Type + p.Sender);
    b.Received += p => got.Add("b" + p.Type + p.Sender);
    a.Send(Msg.Shot, new byte[] { 1 });
    bool relay = Wait(() => got.Count >= 2, h, a, b);
    a.Send(Msg.Start, new byte[1]);
    a.Send(Msg.Spawns, new byte[1]);
    a.Send(Msg.State, new byte[1]);
    Wait(() => got.Count >= 4, h, a, b);
    Check("shots are relayed with the true sender, clients cannot start battles", relay
        && got.OrderBy(x => x).SequenceEqual(new[] { "bShot2", "bState2", "hShot2", "hState2" }), string.Join(",", got));
    int n = 0;
    b.Received += p =>
    {
        if (p.Type == Msg.State)
            n++;
    };
    var t = Stopwatch.StartNew();
    for (int i = 0; i < 3000; i++)
        a.Send(Msg.State, new byte[90]);
    bool all = Wait(() => n == 3000, h, a, b);
    Check("3000 position updates arrive complete", all, $"{t.ElapsedMilliseconds} ms");
    using var v = Session.Join(Mode.Battle, "Old", "2", "127.0.0.1", port);
    using var m = Session.Join(Mode.Editor, "Ed", "1", "127.0.0.1", port);
    Wait(() => v.Error != null && m.Error != null, h, v, m);
    Check("wrong game version and wrong mode are refused with a reason", (v.Error ?? "").Contains("game version")
        && (m.Error ?? "").Contains("Battle"), v.Error + " | " + m.Error);
    int left = 0;
    b.PlayerLeft += _ => left++;
    a.Dispose();
    Check("leaving is noticed by everyone", Wait(() => h.Players.Count == 2 && b.Players.Count == 2 && left == 1, h, b));
    using (var raw = new System.Net.Sockets.TcpClient("127.0.0.1", port))
    {
        raw.GetStream().Write(new byte[] { 255, 255, 255, 127, 9, 9, 9, 9, 9, 9, 9 });
        Thread.Sleep(50);
    }

    b.Send(Msg.Chat, new byte[1]);
    int c = got.Count;
    Check("garbage from a stranger does not disturb the session", Wait(() => got.Contains("hChat3"), h, b)
        && h.Players.Count == 2);
    string end = null;
    b.Closed += x => end = x;
    h.Dispose();
    Check("host leaving ends the session for clients", Wait(() => end != null, b), end);
}
void Shared()
{
    const int port = 27998;
    var src = File.ReadAllText(files.First(f => f.EndsWith("Panther.blueprint")));
    var bas = BlueprintDoc.Parse(src);
    var paint =
        "{\"v\":\"0.2\",\"blueprints\":[{\"id\":7,\"type\":\"paintJob\"},{ \"id\" : 2000009, \"type\" : \"paintJobRegister\", \"blueprint\":{\"paintJobIDs\":[7]}}],\"objects\":[],\"meshes\":[]}";
    var fixedA = BlueprintDoc.FixPaintListId(paint);
    var fixedB = BlueprintDoc.FixPaintListId(paint.Replace("2000009", "48"));
    Check("paint list number is the same everywhere, other numbers are untouched", fixedA == fixedB
        && BlueprintDoc.Parse(fixedA).ToJson().Contains("{\"id\":7,") && fixedA.Contains("900000000"));
    Check("header totals are ignored",
        BlueprintDoc.Parse(BlueprintDoc.WithoutTotals(src.Replace("\"mass\"",
        "\"mass\""))).DiffFrom(BlueprintDoc.Parse(BlueprintDoc.WithoutTotals(System.Text.RegularExpressions.Regex.Replace(src,
        "\"mass\"\\s*:\\s*[0-9.]+", "\"mass\":1")))) == null);
    using var h = Session.Host(Mode.Editor, "H", "1", port, true);
    var dh = new SharedDoc(h);
    dh.HostStart(src);
    using var a = Session.Join(Mode.Editor, "A", "1", "127.0.0.1", port);
    var da = new SharedDoc(a);
    using var b = Session.Join(Mode.Editor, "B", "1", "127.0.0.1", port);
    var db = new SharedDoc(b);
    Check("everyone starts with the host's tank", Wait(() => da.Ready && db.Ready && h.Players.Count == 3, h, a, b)
        && da.View() == dh.View() && db.View() == dh.View());
    var rnd = new Random(7);
    int refused = 0;
    da.Refused += () => refused++;
    db.Refused += () => refused++;
    int edits = 0;
    foreach (var _ in Enumerable.Range(0, 120))
        foreach (var (doc, s) in new[] { (dh, h), (da, a), (db, b) })
        {
            var cur = doc.View();
            var n = JsonNode.Parse(cur);
            var obj = n["objects"].AsArray();
            int k = rnd.Next(4);
            if (k < 2)
                obj[rnd.Next(obj.Count)]["transform"]["pos"][0] = Math.Round(rnd.NextDouble() * 9, 4);
            else if (k == 2 && obj.Count > 40)
                obj.RemoveAt(rnd.Next(1, obj.Count));
            else
            {
                var c = JsonNode.Parse(obj[1].ToJsonString());
                c["vuid"] = (rnd.Next(5) == 0 ? 5000 : s.MyId * 1000000) + edits;
                obj.Add(c);
            }
            var p = BlueprintDoc.Parse(n.ToJsonString()).DiffFrom(BlueprintDoc.Parse(cur));
            if (p != null)
            {
                doc.LocalChange(p);
                edits++;
            }
            if (rnd.Next(3) > 0)
            {
                h.Poll();
                a.Poll();
                b.Poll();
            }
        }

    bool same = Wait(() => da.View() == dh.View() && db.View() == dh.View(), h, a, b);
    Check("three people editing at once end up with the same tank", same, $"{edits} edits, {refused} refused");
    var evil = JsonNode.Parse(src);
    evil["objects"][0]["$type"] = "x";
    var before = dh.View();
    da.LocalChange("{\"root\":{},\"objects\":{\"set\":[],\"add\":[{\"vuid\":77777777,\"\\u0024type\":\"x\"}],\"del\":[]}}");
    int r0 = refused;
    Check("edits with hidden type fields are refused", Wait(() => refused > r0, h, a, b) && dh.View() == before
        && Wait(() => da.View() == before, h, a, b));
}
var sw = Stopwatch.StartNew();
await Task.WhenAll(Task.Run(Blueprints), Task.Run(Network), Task.Run(Shared));
Console.WriteLine($"{(fails == 0 ? "ALL PASSED" : fails + " FAILED")} in {sw.Elapsed.TotalSeconds:n1}s");
return fails;
