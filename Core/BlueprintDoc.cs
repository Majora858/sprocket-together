using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace SprocketTogether.Core
{
    /// <summary>
    /// A Sprocket blueprint split into its parts. A tank file is one JSON object with a header and three lists
    /// ("blueprints" keyed by id, "objects" and "meshes" keyed by vuid), so edits can be exchanged part by part.
    /// </summary>
    public sealed class BlueprintDoc
    {
        private static readonly (string List, string Key)[] Lists =
            { ("blueprints", "id"), ("objects", "vuid"), ("meshes", "vuid") };
        private static readonly JsonSerializerOptions Raw =
            new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                MaxDepth = 256
            };
        private readonly Dictionary<string, string> _root = new Dictionary<string, string>();
        private readonly List<string> _rootOrder = new List<string>();
        private readonly Dictionary<string, SortedParts> _parts = Lists.ToDictionary(l => l.List, _ => new SortedParts());
        private sealed class SortedParts
        {
            public List<long> Order = new List<long>();
            public Dictionary<long, string> Json = new Dictionary<long, string>();
        }

        public static BlueprintDoc Parse(string json)
        {
            var d = new BlueprintDoc();
            var root =
                JsonNode.Parse(json, null,
                new JsonDocumentOptions { MaxDepth = 256 }) as JsonObject ?? throw new FormatException("not a blueprint");
            foreach (var kv in root)
            {
                d._rootOrder.Add(kv.Key);
                var list = Lists.FirstOrDefault(l => l.List == kv.Key);
                if (list.List == null)
                {
                    d._root[kv.Key] = Text(kv.Value);
                    continue;
                }
                var p = d._parts[kv.Key];
                foreach (var item in (JsonArray)kv.Value)
                {
                    long id = item[list.Key].GetValue<long>();
                    if (!p.Json.TryAdd(id, Text(item)))
                        throw new FormatException($"duplicate {list.Key} {id} in {kv.Key}");
                    p.Order.Add(id);
                }
            }
            foreach (var l in Lists)
                if (!d._rootOrder.Contains(l.List))
                    throw new FormatException("missing list " + l.List);
            return d;
        }

        private static string Text(JsonNode n) => n == null ? "null" : n.ToJsonString(Raw);
        public string ToJson()
        {
            var sb = new System.Text.StringBuilder("{");
            for (int i = 0; i < _rootOrder.Count; i++)
            {
                if (i > 0)
                    sb.Append(',');
                var k = _rootOrder[i];
                sb.Append(JsonSerializer.Serialize(k)).Append(':');
                if (_parts.TryGetValue(k, out var p))
                    sb.Append('[').Append(string.Join(",", p.Order.Select(id => p.Json[id]))).Append(']');
                else
                    sb.Append(_root[k]);
            }
            return sb.Append('}').ToString();
        }

        public BlueprintDoc Clone() => Parse(ToJson());
        public int PartCount => _parts["objects"].Order.Count;
        /// <summary>Changes that turn <paramref name="from"/> into this document, or null if both are the same.</summary>
        public string DiffFrom(BlueprintDoc from)
        {
            var o = new JsonObject();
            bool any = false;
            var rootSet = new JsonObject();
            foreach (var kv in _root)
                if (!from._root.TryGetValue(kv.Key, out var v) || v != kv.Value)
                {
                    rootSet[kv.Key] = JsonNode.Parse(kv.Value);
                    any = true;
                }
            o["root"] = rootSet;
            foreach (var (list, _) in Lists)
            {
                SortedParts a = from._parts[list], b = _parts[list];
                var set = new JsonArray();
                var add = new JsonArray();
                var del = new JsonArray();
                foreach (var id in b.Order)
                {
                    if (!a.Json.TryGetValue(id, out var old))
                        add.Add(JsonNode.Parse(b.Json[id]));
                    else if (old != b.Json[id])
                        set.Add(JsonNode.Parse(b.Json[id]));
                }
                foreach (var id in a.Order)
                    if (!b.Json.ContainsKey(id))
                        del.Add(JsonNode.Parse(id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                if (set.Count + add.Count + del.Count == 0)
                    continue;
                any = true;
                o[list] = new JsonObject { ["set"] = set, ["add"] = add, ["del"] = del };
            }
            return any ? o.ToJsonString(Raw) : null;
        }

        /// <summary>
        /// Applies a patch part by part; for the same part the later edit wins. Fails without changing anything when both
        /// sides added a different part under the same number, because other parts refer to that number.
        /// </summary>
        public bool TryApply(string patch, out string conflict)
        {
            conflict = null;
            var o = (JsonObject)JsonNode.Parse(patch, null, new JsonDocumentOptions { MaxDepth = 256 });
            foreach (var (list, key) in Lists)
                if (o[list] is JsonObject c)
                    foreach (var n in (JsonArray)c["add"])
                    {
                        long id = n[key].GetValue<long>();
                        if (_parts[list].Json.TryGetValue(id, out var have) && have != Text(n))
                        {
                            conflict = $"{list} {id}";
                            return false;
                        }
                    }
            if (o["root"] is JsonObject root)
                foreach (var kv in root)
                {
                    if (!_root.ContainsKey(kv.Key) && !_parts.ContainsKey(kv.Key))
                        _rootOrder.Add(kv.Key);
                    if (!_parts.ContainsKey(kv.Key))
                        _root[kv.Key] = Text(kv.Value);
                }
            foreach (var (list, key) in Lists)
            {
                if (!(o[list] is JsonObject c))
                    continue;
                var p = _parts[list];
                foreach (var n in (JsonArray)c["del"])
                {
                    long id = n.GetValue<long>();
                    if (p.Json.Remove(id))
                        p.Order.Remove(id);
                }
                // deleted by someone else: stays deleted
                foreach (var n in (JsonArray)c["set"])
                {
                    long id = n[key].GetValue<long>();
                    if (p.Json.ContainsKey(id))
                        p.Json[id] = Text(n);
                }
                foreach (var n in (JsonArray)c["add"])
                {
                    long id = n[key].GetValue<long>();
                    if (!p.Json.ContainsKey(id))
                        p.Order.Add(id);
                    p.Json[id] = Text(n);
                }
            }
            return true;
        }

        /// <summary>Tank files never contain JSON metadata such as "$type"; refuse data from the network that does.</summary>
        public static void CheckSafe(string json)
        {
            var todo = new Stack<JsonNode>();
            todo.Push(JsonNode.Parse(json, null, new JsonDocumentOptions { MaxDepth = 256 }));
            while (todo.Count > 0)
            {
                var n = todo.Pop();
                if (n is JsonObject o)
                    foreach (var kv in o)
                    {
                        if (kv.Key.StartsWith("$"))
                            throw new FormatException("unexpected field " + kv.Key);
                        if (kv.Value != null)
                            todo.Push(kv.Value);
                    }
                else if (n is JsonArray a)
                    foreach (var x in a)
                        if (x != null)
                            todo.Push(x);
            }
        }

        /// <summary>Copy of a tank file with a different display name; used to tag tanks with their player.</summary>
        public static string Rename(string json, string name)
        {
            var d = Parse(json);
            var h = (JsonObject)JsonNode.Parse(d._root["header"]);
            h["name"] = name;
            d._root["header"] = Text(h);
            return d.ToJson();
        }

        /// <summary>Zeroes the calculated totals in the header without parsing the whole file.</summary>
        public static string WithoutTotals(string json)
        {
            int h = json.IndexOf("\"header\"");
            int e = h < 0 ? -1 : json.IndexOf('}', h);
            if (e < 0)
                return json;
            var head =
                System.Text.RegularExpressions.Regex.Replace(json.Substring(h, e - h), "\"(mass|cost)\"\\s*:\\s*[-0-9.eE+]+",
                "\"$1\":0");
            return json.Substring(0, h) + head + json.Substring(e);
        }

        /// <summary>
        /// The game hands out a new number for the paint list whenever a tank loads. Nothing refers to it, so every
        /// copy uses the same one.
        /// </summary>
        public static string FixPaintListId(string json) =>
            System.Text.RegularExpressions.Regex.Replace(json,
            "\"id\"\\s*:\\s*\\d+(\\s*,\\s*\"type\"\\s*:\\s*\"paintJobRegister\")", "\"id\":900000000$1");
        public static string NameOf(string json)
        {
            var d = Parse(json);
            return JsonNode.Parse(d._root["header"])["name"]?.GetValue<string>() ?? "";
        }
    }
}
