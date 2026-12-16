using Il2CppInterop.Runtime;
using SI.Bindable;
using SI.Core;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;

namespace ManMarking;

/// <summary>
/// v0.10: read/write player instructions through a private SI.Bindable request, the way the
/// public FM27 MCP bridges do it (MadDogFG/fm27-assistant-mcp, FootballManagerMCP; both MIT).
/// Reimplemented here, not copied.
///
/// Request: source = the team tactic (TeamTacticReference captured from UI traffic),
/// contexts = InPossession (bool), TeamSelectionIndex (slot 0..10), PlayerInstructionGroupID,
/// path = "SelectedPlayerInstruction". No FM dialog needs to be open.
///
/// Everything runs on the main thread from <see cref="Tick"/> (driven by CommandRunner.Pump).
/// Native callbacks are wrapped in try/catch: an exception escaping into native code kills the game.
/// </summary>
internal static class PiBinding
{
    sealed class Req
    {
        public int Slot;
        public Bindings.Key ReqKey;
        public Bindings.Key ValueKey;
        public bool Got;
        public string Value = "?";
        public string Path = "";
        public TypedValue? Raw;            // copy of the latest value (pi-target needs the list items)
        public Bindings.ValueChangedCallback? Cb;   // keep the delegate alive while bound
    }

    sealed class Op
    {
        public string Name = "";
        public Bindings.Key Container;
        public readonly List<Req> Reqs = new();
        public System.DateTime Started, WroteAt = System.DateTime.MinValue, End;
        public uint? WriteOption;
        public TypedValue? WriteValue;     // overrides WriteOption (pi-writep)
        public int? TargetValue;           // pi-target: opponent PropertyValue to pick from the options list
        public bool Wrote, Done;
    }

    static TypedValue? _tactic;            // copy of a TeamTacticReference value seen in UI traffic
    public static TypedValue? Tactic => _tactic;
    public static int Captures;   // how many TeamTacticReference values FM has sent (latest wins)

    /// <summary>
    /// Forget the captured tactic so the next TeamTacticReference FM sends is captured again.
    /// FM uses a separate tactic during a match: writes to the pre-match reference had no effect in game
    /// (2026-12-10), so the in-game window re-captures every time it opens.
    /// </summary>
    public static void ForgetTactic()
    {
        _tactic = null;
        _tacticDesc = "";
        EventSpy.Log("# PI tactic forgotten; waiting for FM to send the current one");
    }
    static string _tacticDesc = "";
    static readonly List<Op> Ops = new();
    static readonly Il2CppSystem.Object Owner = new();

    /// <summary>Called from EventSpy for every TypedValue argument (main thread).</summary>
    // A tactics screen load pushes the same reference hundreds of times within a millisecond; copying each
    // one (and dropping the previous copy) left FM's own tactic header empty (2026-12-10). Take one copy
    // per screen load, and keep earlier copies alive instead of letting them be collected.
    static readonly List<TypedValue> OldTactics = new();
    static System.DateTime _lastCapture = System.DateTime.MinValue;
    const double CaptureGapSeconds = 2;

    // Pre-match FM edits the team tactic (TeamTacticReference). During a match its dialogs read and write a
    // separate match copy (MatchTacticReference); writes to the team tactic are never seen by the match
    // (spy log 2026-12-10). Both expose the same SelectedPlayerInstruction channel, so take whichever FM
    // sent last: the match's Tactics screen sends the match copy, the next pre-match screen the team tactic.
    static readonly string[] TacticTypes = { "FM.UI.TeamTacticReference", "FM.UI.MatchTacticReference" };
    static string _tacticType = "";
    public static bool InMatch => _tacticType == "FM.UI.MatchTacticReference";

    // During a match FM sends BOTH teams' match tactics (2026-12-12: the panel showed Wolves on both sides,
    // and writes would have gone to the AI's tactic). A team tactic is taken at once; a match tactic only
    // becomes the source after Marking checks that its players are ours (CheckCandidates).
    static readonly List<(TypedValue V, string Key)> _candidates = new();
    static readonly HashSet<string> _rejected = new();
    static string _activeKey = "";
    static readonly object Gate = new();
    /// <summary>Bumped whenever the source tactic changes (opponent lists must be re-read).</summary>
    public static int Generation;

    public static bool HasCandidates { get { lock (Gate) return _candidates.Count > 0; } }

    public static List<(TypedValue V, string Key)> TakeCandidates()
    {
        lock (Gate) { var l = _candidates.ToList(); _candidates.Clear(); return l; }
    }

    public static void Observe(object? arg)
    {
        if (arg is not TypedValue tv) return;
        try
        {
            if (tv.IsNull) return;
            var type = tv.DataType?.FullName;
            if (type == null || Array.IndexOf(TacticTypes, type) < 0) return;
            var key = Dump(tv, 0);
            var hasId = key != type;     // Dump shows the reference ID when it can read it
            lock (Gate)
            {
                if (hasId && (key == _activeKey || _rejected.Contains(key) || _candidates.Any(c => c.Key == key))) return;
                // Without an ID, fall back to one copy per screen load per kind.
                if (!hasId && (System.DateTime.UtcNow - _lastCapture).TotalSeconds < CaptureGapSeconds
                    && (type == _tacticType || _candidates.Count > 0)) return;
                _lastCapture = System.DateTime.UtcNow;
                var copy = TypedValue.CreateCopyFrom(tv);
                if (type == "FM.UI.TeamTacticReference") Activate(copy, type, key);
                else
                {
                    _candidates.Add((copy, key));
                    EventSpy.Log($"# PI match tactic seen, checking it is ours: {key}");
                }
            }
        }
        catch (Exception e) { EventSpy.Log($"# PI observe error: {e.Message}"); }
    }

    /// <summary>Make a tactic the binding source. Earlier copies stay alive (see OldTactics).</summary>
    public static void Activate(TypedValue v, string type, string key)
    {
        lock (Gate)
        {
            var first = _tactic == null;
            if (_tactic is { } prev) OldTactics.Add(prev);
            _tactic = v;
            _tacticType = type;
            _activeKey = key;
            _tacticDesc = key;
            Generation++;
            Captures++;
            EventSpy.Log($"# PI {(first ? "captured" : "updated")} tactic source: {key} (#{Captures})");
        }
    }

    public static void Reject(TypedValue v, string key, string why)
    {
        lock (Gate) { _rejected.Add(key); OldTactics.Add(v); }
        EventSpy.Log($"# PI ignored match tactic {key}: {why}");
    }

    static Bindings GetBindings()
    {
        var sub = FM.UI.EmbeddedDataHandler.s_bindingSubsystem
                  ?? throw new InvalidOperationException("EmbeddedDataHandler.s_bindingSubsystem is null");
        // BindingSubsystem exposes the Bindings tree; property name differs by build, so look it up.
        var t = sub.GetType();
        var b = (t.GetProperty("Bindings")?.GetValue(sub) ?? t.GetProperty("m_bindings")?.GetValue(sub)) as Bindings;
        return b ?? sub.TryCast<Bindings>() ?? throw new InvalidOperationException($"no Bindings on {t.FullName}");
    }

    static Il2CppSystem.ReadOnlySpan<char> Span(string s) => Il2CppSystem.MemoryExtensions.AsSpan(s);

    /// <summary>pi-read group ip | pi-write slot group ip option</summary>
    public static string Start(string[] p)
    {
        if (_tactic == null) throw new InvalidOperationException("tactic source not captured yet (open the tactics screen once)");
        var b = GetBindings();
        var op = new Op { Name = string.Join(' ', p), Started = System.DateTime.UtcNow };
        var rootKey = b.m_root.m_key;
        op.Container = BindingUtils.CreateUniqueChild(b, rootKey, Span("ManMarking"), Bindings.NodeFlags.None);

        int group, slotFrom, slotTo;
        bool ip;
        var path = "SelectedPlayerInstruction";
        if (p[0] == "pi-readp")
        {
            // pi-readp <path> <group> <ip>
            path = p[1]; p = new[] { "pi-read", p[2], p[3] };
        }
        TypedValue? writeValue = null;
        if (p[0] == "pi-writep")
        {
            path = p[1];
            writeValue = TypedValue.Create(int.Parse(p[5]));
            p = new[] { "pi-write", p[2], p[3], p[4], "0" };
        }
        string[] paths = { path };
        if (p[0] == "pi-target")
        {
            // pi-target <slot> <opponentValue>: pick the matching item of ExtraValuesList, write it to ExtraValue
            op.TargetValue = int.Parse(p[2]);
            paths = new[] { "SelectedPlayerInstructionExtraValuesList", "SelectedPlayerInstructionExtraValue" };
            p = new[] { "pi-write", p[1], "14", "0", "0" };
        }
        if (p[0] == "pi-read")
        {
            group = int.Parse(p[1]); ip = p[2] == "1"; slotFrom = 0; slotTo = 10;
            op.End = op.Started.AddSeconds(3);
        }
        else
        {
            slotFrom = slotTo = int.Parse(p[1]); group = int.Parse(p[2]); ip = p[3] == "1";
            op.WriteOption = uint.Parse(p[4]);
            op.WriteValue = writeValue;
            op.End = op.Started.AddSeconds(5);
        }

        for (int slot = slotFrom; slot <= slotTo; slot++)
        foreach (var reqPath in paths)
        {
            var r = new Req { Slot = slot, Path = reqPath };
            r.Cb = DelegateSupport.ConvertDelegate<Bindings.ValueChangedCallback>(new Action<Bindings.Key, TypedValue>((k, v) =>
            {
                try
                {
                    r.ValueKey = k;
                    r.Got = true;
                    r.Value = Dump(v, 0);
                    r.Raw = v == null ? null : TypedValue.CreateCopyFrom(v);
                    EventSpy.Log($"# PI cb slot={r.Slot} value={r.Value}");
                }
                catch (Exception e) { EventSpy.Log($"# PI cb error: {e.Message}"); }
            }));
            var builder = BindingUtils.BuildRequest(b, op.Container, TypedValue.CreateCopyFrom(_tactic));
            builder = builder.AddContext(Span("InPossession"), TypedValue.Create(ip));
            builder = builder.AddContext(Span("TeamSelectionIndex"), TypedValue.Create(slot));
            builder = builder.AddContext(Span("PlayerInstructionGroupID"), TypedValue.Create(group));
            r.ReqKey = builder.Bind(Span(reqPath), Owner, r.Cb);
            op.Reqs.Add(r);
        }
        Ops.Add(op);
        return $"started: {op.Reqs.Count} request(s) on {_tacticDesc}, group={group} inPossession={ip}";
    }

    /// <summary>Readable dump of a TypedValue: numbers/strings, references (with Index), records (recursive).</summary>
    public static string Dump(TypedValue? v, int depth)
    {
        if (v == null || v.IsNull) return "null";
        var s = v.AsString();
        if (depth > 3 || !s.Contains('.')) return s;               // plain number / string
        try
        {
            var genericGet = typeof(TypedValue).GetMethods().FirstOrDefault(m =>
                m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
            if (s.StartsWith("System.Collections.Generic.List") && genericGet != null)
            {
                var list = genericGet.MakeGenericMethod(typeof(Il2CppSystem.Collections.Generic.List<TypedValue>))
                    .Invoke(v, null) as Il2CppSystem.Collections.Generic.List<TypedValue>;
                if (list == null) return s + "<list null>";
                var items = new List<string>();
                for (int i = 0; i < list.Count && i < 40; i++) items.Add($"[{i}] {Dump(list[i], depth + 1)}");
                return $"List({list.Count}){{{string.Join("; ", items)}}}";
            }
            var get = typeof(TypedValue).GetMethods().FirstOrDefault(m =>
                m.Name == "Get" && !m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
            Il2CppSystem.Object? obj = null;
            try { obj = get?.Invoke(v, null) as Il2CppSystem.Object; } catch { /* fall through */ }
            if (obj == null && genericGet != null)
                obj = genericGet.MakeGenericMethod(typeof(Il2CppSystem.Object)).Invoke(v, null) as Il2CppSystem.Object;
            if (obj == null) return s;
            var typeName = obj.GetIl2CppType().FullName;
            var dict = obj.TryCast<Il2CppSystem.Collections.Generic.Dictionary<uint, TypedValue>>();
            if (dict != null)
            {
                var parts = new List<string>();
                foreach (var kv in dict)
                    parts.Add($"{kv.Key}({PropName(kv.Key)})={Dump(kv.Value, depth + 1)}");
                return $"{typeName}{{{string.Join(", ", parts)}}}";
            }
            var t = AccessTools.TypeByName(typeName);
            if (t != null)
            {
                var cast = typeof(Il2CppObjectBase).GetMethod("TryCast")!.MakeGenericMethod(t).Invoke(obj, null);
                var idx = cast?.GetType().GetProperty("Index")?.GetValue(cast);
                var id = cast?.GetType().GetProperty("ID")?.GetValue(cast);
                if (idx != null || id != null) return $"{typeName}{{ID={id} Index={idx}}}";
            }
            return typeName;
        }
        catch (Exception e) { return $"{s}<dump failed: {e.GetType().Name}>"; }
    }

    /// <summary>Find the DynamicReference in an options list whose PropertyValue (1886680684) equals want.</summary>
    static TypedValue? FindOption(TypedValue? listValue, int want)
    {
        if (listValue == null || listValue.IsNull) return null;
        var genericGet = typeof(TypedValue).GetMethods().First(m =>
            m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
        var list = genericGet.MakeGenericMethod(typeof(Il2CppSystem.Collections.Generic.List<TypedValue>))
            .Invoke(listValue, null) as Il2CppSystem.Collections.Generic.List<TypedValue>;
        if (list == null) return null;
        for (int i = 0; i < list.Count; i++)
        {
            var item = list[i];
            var obj = genericGet.MakeGenericMethod(typeof(Il2CppSystem.Object)).Invoke(item, null) as Il2CppSystem.Object;
            var dict = obj?.TryCast<Il2CppSystem.Collections.Generic.Dictionary<uint, TypedValue>>();
            if (dict != null && dict.TryGetValue(1886680684u, out var pv) && pv != null && pv.AsString() == want.ToString())
                return item;
        }
        return null;
    }

    public static string PropName(uint id)
    {
        try { return new SI.Bindable.Reference.Core.PropertyID(id).ToString(); }
        catch { return "?"; }
    }

    /// <summary>Advance pending operations. Main thread only.</summary>
    public static void Tick()
    {
        if (Ops.Count == 0) return;
        var now = System.DateTime.UtcNow;
        foreach (var op in Ops.ToList())
        {
            try
            {
                if (op.TargetValue is { } want && !op.Wrote && op.Reqs.All(x => x.Got))
                {
                    var listReq = op.Reqs[0];
                    var valReq = op.Reqs[1];
                    var item = FindOption(listReq.Raw, want)
                               ?? throw new InvalidOperationException($"no option with PropertyValue={want} in {listReq.Value}");
                    var vk = valReq.ValueKey;
                    GetBindings().Set(ref vk, TypedValue.CreateCopyFrom(item), Bindings.SetFlags.UpdateHandler);
                    op.Wrote = true;
                    EventSpy.Log($"# PI target slot={valReq.Slot} -> {Dump(item, 0)} (value now {valReq.Value})");
                }
                else if (op.TargetValue == null && op.WriteOption is { } opt && !op.Wrote && op.Reqs[0].Got)
                {
                    var r = op.Reqs[0];
                    var b = GetBindings();
                    var vk = r.ValueKey;
                    b.Set(ref vk, op.WriteValue ?? TypedValue.Create(opt), Bindings.SetFlags.UpdateHandler);
                    op.Wrote = true;
                    op.WroteAt = now;
                    EventSpy.Log($"# PI wrote slot={r.Slot} value={(op.WriteValue != null ? op.WriteValue.AsString() : opt.ToString())} (callback now {r.Value})");
                }
                if (now < op.End) continue;
                Teardown(op);
            }
            catch (Exception e)
            {
                EventSpy.Log($"# PI tick error ({op.Name}): {e.GetType().Name}: {e.Message}");
                Ops.Remove(op);
            }
        }
    }

    static void Teardown(Op op)
    {
        var b = GetBindings();
        var summary = string.Join(" ", op.Reqs.Select(r => $"{r.Slot}={(r.Got ? r.Value : "-")}"));
        EventSpy.Log($"# PI result ({op.Name}): {summary}");
        bool allGot = op.Reqs.All(r => r.Got);
        foreach (var r in op.Reqs.Where(r => r.Got))
        {
            var k = r.ReqKey;
            b.Unbind(ref k, r.Cb);
        }
        // A request that never answered may still be referenced natively; leave the container then.
        if (allGot)
        {
            var c = op.Container;
            b.Remove(ref c);
        }
        else EventSpy.Log("# PI some requests never answered; container left in place");
        Ops.Remove(op);
    }
}
