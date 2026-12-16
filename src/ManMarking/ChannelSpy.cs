using System.Collections;
using System.Reflection;
using HarmonyLib;

namespace ManMarking;

/// <summary>
/// v0.9: watches the batched native channel path (FM.GamePlugin.GamePlugin) for one channel key.
/// GameInteropSubsystem queues requests; GamePlugin.OpenChannels / PerformChannelActions /
/// UpdateChannelData are what native actually receives, including ChannelData.generation.
/// Only entries touching the watched key (or the marking PropertyID) are logged, to keep volume low.
/// </summary>
internal static class ChannelSpy
{
    const ulong WatchKey = 4584934476054778770;   // Player Instructions marking channel
    const uint WatchProp = 1481799789;            // PropertyID seen with marking channels

    public static void Install(Harmony harmony)
    {
        var gp = AccessTools.TypeByName("FM.GamePlugin.GamePlugin");
        if (gp == null) { EventSpy.Log("# ChannelSpy: GamePlugin type not found"); return; }
        foreach (var (name, prefix) in new[]
                 {
                     ("OpenChannels", nameof(OpenChannelsPrefix)),
                     ("PerformChannelActions", nameof(PerformPrefix)),
                     ("UpdateChannelData", nameof(UpdatePrefix)),
                     ("Tick", nameof(TickPrefix)),
                 }.Where(x => EventSpy.Verbose || x.Item1 == "Tick"))
        {
            foreach (var m in AccessTools.GetDeclaredMethods(gp).Where(x => x.Name == name))
            {
                try
                {
                    harmony.Patch(m, prefix: new HarmonyMethod(typeof(ChannelSpy).GetMethod(prefix,
                        BindingFlags.Static | BindingFlags.NonPublic)));
                    EventSpy.Log($"# ChannelSpy hooked GamePlugin.{name}");
                }
                catch (Exception e) { EventSpy.Log($"# ChannelSpy FAILED {name}: {e.Message}"); }
            }
        }
    }

    // ---- reflection helpers (interop structs expose fields or properties depending on blittability)
    static object? Member(object o, string name)
    {
        var t = o.GetType();
        return t.GetProperty(name)?.GetValue(o) ?? t.GetField(name)?.GetValue(o);
    }

    static ulong KeyValue(object? key)
    {
        if (key == null) return 0;
        if (key is ulong u) return u;
        var inner = Member(key, "m_key");
        if (inner is ulong v) return v;
        return ulong.TryParse(key.ToString(), out var p) ? p : 0;
    }

    static uint PropValue(object? prop)
    {
        if (prop == null) return 0;
        var id = Member(prop, "ID") ?? Member(prop, "m_id") ?? Member(prop, "id");
        if (id != null && uint.TryParse(id.ToString(), out var v)) return v;
        return uint.TryParse(prop.ToString(), out var p) ? p : 0;
    }

    static IEnumerable<object> Items(object? list)
    {
        if (list == null) yield break;
        var t = list.GetType();
        var count = (int)(t.GetProperty("Count")?.GetValue(list) ?? 0);
        var item = t.GetProperty("Item") ?? null;
        var getItem = item?.GetGetMethod() ?? t.GetMethod("get_Item");
        for (int i = 0; i < count; i++)
        {
            var x = getItem?.Invoke(list, new object[] { i });
            if (x != null) yield return x;
        }
    }

    static string Chan(object cd) =>
        $"{{prop={PropValue(Member(cd, "property"))} key={KeyValue(Member(cd, "key"))} gen={Member(cd, "generation")}}}";

    static int _controlOpen, _controlPerform;

    // v0.11: GamePlugin.Tick runs every frame; drive main-thread work (panel jobs, commands) from it.
    static void TickPrefix()
    {
        try { CommandRunner.Pump(null, null); }
        catch { /* never let an exception reach native code */ }
    }

    // ---- prefixes
    static void OpenChannelsPrefix(object[] __args)
    {
        try
        {
            object? __0 = __args[0], __1 = __args[1];
            if (_controlOpen++ < 3)
                EventSpy.Log($"# CH control OpenChannels: {string.Join(" ", Items(__1).Take(4).Select(Chan))}");
            var hits = Items(__1).Where(cd => KeyValue(Member(cd, "key")) == WatchKey
                                              || PropValue(Member(cd, "property")) == WatchProp).ToList();
            if (hits.Count == 0) return;
            var reff = __0 == null ? "null" : (Member(__0, "ID")?.ToString() ?? __0.ToString());
            EventSpy.Log($"# CH OpenChannels({reff}) {string.Join(" ", hits.Select(Chan))}");
        }
        catch (Exception e) { EventSpy.Log($"# CH OpenChannels error: {e.Message}"); }
    }

    static void PerformPrefix(object[] __args)
    {
        try
        {
            object? __0 = __args[0], __1 = __args[1];
            if (_controlPerform++ < 3)
                EventSpy.Log($"# CH control Perform: {string.Join(" ", Items(__0).Take(4).Select(a => $"mode={Member(a, "mode")} key={KeyValue(Member(a, "key"))}"))}");
            foreach (var a in Items(__0))
            {
                var k = KeyValue(Member(a, "key"));
                var ak = Member(a, "additionalKey") is ulong u ? u : 0;
                if (k == WatchKey || ak == WatchKey)
                    EventSpy.Log($"# CH Perform action mode={Member(a, "mode")} key={k} additionalKey={ak}");
            }
            // batchedRequestDataUpdate: (int, TypedValue, InteropReference, List<ChannelData>)
            foreach (var tup in Items(__1))
            {
                var chans = Member(tup, "Item4");
                var hits = Items(chans).Where(cd => KeyValue(Member(cd, "key")) == WatchKey).ToList();
                if (hits.Count > 0)
                    EventSpy.Log($"# CH Perform request id={Member(tup, "Item1")} ref={Member(tup, "Item3")} {string.Join(" ", hits.Select(Chan))}");
            }
        }
        catch (Exception e) { EventSpy.Log($"# CH Perform error: {e.Message}"); }
    }

    static void UpdatePrefix(object[] __args)
    {
        try
        {
            object? __0 = __args[0];
            if (__0 == null) return;
            var k = KeyValue(Member(__0, "key"));
            var ak = Member(__0, "additionalKey") is ulong u ? u : 0;
            if (k == WatchKey || ak == WatchKey)
                EventSpy.Log($"# CH GamePlugin.UpdateChannelData mode={Member(__0, "mode")} key={k} additionalKey={ak}");
        }
        catch (Exception e) { EventSpy.Log($"# CH Update error: {e.Message}"); }
    }
}
