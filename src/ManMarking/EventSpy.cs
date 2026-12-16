using System.Reflection;
using HarmonyLib;

namespace ManMarking;

/// <summary>
/// Stage 4 probe: log-only Harmony prefixes on the UI -> native event funnel
/// (FM.GamePlugin SendEvent and friends). Never skips or alters the original call.
/// Goal: record what the game sends when the user sets "Mark Specific Player"
/// manually, so the Man Marking screen can send the same thing.
/// Types are resolved by name at runtime, so the build needs no game files.
/// </summary>
internal static class EventSpy
{
    static readonly (string Type, string[] Methods)[] Targets =
    {
        // GamePlugin.SendEvent just mirrors GameInteropSubsystem.SendEvent; hook one level only.
        // v0.3 showed closing Player Instructions sends no SendEvent payload, so v0.4 also
        // watches the channel-data API (SetData/AddData/SetTarget/...).
        ("FM.GamePlugin.GameInteropSubsystem", new[]
        {
            "SendEvent", "SendSicoreEvent", "SetData", "AddData", "SetTarget", "AddNode",
            "RemoveNode", "ReleaseData", "OpenChannel", "CloseChannel", "UpdateChannelData",
        }),
        // GamePlugin.PerformChannelActions/UpdateChannelData only mirror the calls above and
        // doubled the log volume; dropped in v0.7.
        // Property writes from UI bindings to game objects (candidate path for marking target).
        ("SI.Interop.InteropReference", new[] { "SetValue" }),
        // NOT FM.GamePlugin.GameReceiver: hooking its Span<byte> methods (native -> UI data)
        // froze FM27 at startup on 2026-12-08.
    };

    static StreamWriter? _out;
    static Type? _eventIdEnum;
    static string? _last;
    static int _repeat;
    static readonly object Gate = new();

    /// <summary>When false (default), only SetData is hooked (tactic capture + pump) and calls aren't logged.</summary>
    public static bool Verbose;

    public static void Install(Harmony harmony, string logFile, bool verbose)
    {
        Verbose = verbose;
        _out = new StreamWriter(logFile, append: false) { AutoFlush = true };
        _eventIdEnum = AccessTools.TypeByName("FM.GamePlugin.InteropEventIDs");
        Write($"# EventSpy started {DateTime.Now:u}; InteropEventIDs enum: {_eventIdEnum != null}");

        var prefix = new HarmonyMethod(typeof(EventSpy).GetMethod(nameof(Prefix),
            BindingFlags.Static | BindingFlags.NonPublic));
        int patched = 0;
        if (!verbose) { Plugin.Logger.LogInfo("EventSpy: logging off (VerboseSpy=false)"); return; }

        foreach (var (typeName, methods) in Targets)
        {
            var type = AccessTools.TypeByName(typeName);
            if (type == null) { Write($"# type not found: {typeName}"); continue; }

            foreach (var m in AccessTools.GetDeclaredMethods(type).Where(m => methods.Contains(m.Name)))
            {
                var sig = $"{typeName}.{m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})";
                // Span-like parameters froze the game once (GameReceiver); never hook them.
                if (m.GetParameters().Any(p => p.ParameterType.Name.Contains("Span") || p.ParameterType.IsByRefLike))
                {
                    Write($"# skipped (span param) {sig}");
                    continue;
                }
                try
                {
                    harmony.Patch(m, prefix: prefix);
                    patched++;
                    Write($"# hooked {sig}");
                }
                catch (Exception e)
                {
                    Write($"# FAILED {sig}: {e.GetType().Name}: {e.Message}");
                }
            }
        }

        Plugin.Logger.LogInfo($"EventSpy: {patched} methods hooked -> {logFile}");
    }

    /// <summary>Hookable methods with the given names among the spy targets (span-like parameters excluded).</summary>
    public static List<MethodBase> FindMethods(params string[] names)
    {
        var list = new List<MethodBase>();
        foreach (var (typeName, methods) in Targets)
        {
            var type = AccessTools.TypeByName(typeName);
            if (type == null) continue;
            list.AddRange(AccessTools.GetDeclaredMethods(type)
                .Where(m => methods.Contains(m.Name) && names.Contains(m.Name))
                .Where(m => !m.GetParameters().Any(p => p.ParameterType.Name.Contains("Span") || p.ParameterType.IsByRefLike)));
        }
        return list;
    }

    // Per-method rate limit: some channel methods may run every frame.
    // v0.6 showed dialog data also loads outside a fixed window, so the limit is now only a
    // safety valve against runaway per-frame loops, not a filter.
    const int MaxPerSecond = 20000;

    // Once-per-second UI counter channel (pure noise), seen in every capture.
    const string NoiseKey = "Key:2994855520794946279";
    static readonly Dictionary<string, (long Second, int Count)> Rate = new();

    // Player Instructions dialog open (native UI id, observed in v0.3/v0.4 logs).
    const uint DialogOpenSicoreId = 1330856259;
    const double BurstSeconds = 4;
    static DateTime _burstUntil = DateTime.MinValue;

    static bool Allow(string key)
    {
        lock (Gate)
        {
            // Right after the dialog opens, log everything: player context hides in SetData floods.
            if (DateTime.UtcNow < _burstUntil) return true;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Rate.TryGetValue(key, out var r);
            if (r.Second != now)
            {
                if (r.Count > MaxPerSecond)
                    WriteUnlocked($"# {key}: {r.Count - MaxPerSecond} calls suppressed in 1s");
                r = (now, 0);
            }
            r.Count++;
            Rate[key] = r;
            return r.Count <= MaxPerSecond;
        }
    }

    static void Prefix(MethodBase __originalMethod, object? __instance, object[] __args)
    {
        try
        {
            // v0.8: run queued write-test commands on the main thread (see CommandRunner).
            CommandRunner.Pump(__originalMethod, __instance);
            // v0.10: remember a TeamTacticReference value to use as binding source.
            foreach (var a in __args) PiBinding.Observe(a);
            if (!Verbose) return;
            if (__originalMethod.Name == "SendSicoreEvent" && __args.Length > 0 && __args[0] is uint id
                && id == DialogOpenSicoreId)
            {
                _burstUntil = DateTime.UtcNow.AddSeconds(BurstSeconds);
                Write($"# BURST start ({BurstSeconds}s, no rate limit)");
            }
            if (!Allow($"{__originalMethod.DeclaringType?.Name}.{__originalMethod.Name}")) return;
            var args = string.Join(", ", __args.Select(Format));
            if (args.Contains(NoiseKey)) return;
            // For instance methods (InteropReference.SetValue) show which object is written.
            var target = __instance != null && __originalMethod.DeclaringType?.Name == "InteropReference"
                ? Describe(__instance) + "." : "";
            Write($"{__originalMethod.DeclaringType?.Name}.{target}{__originalMethod.Name}({args})");
        }
        catch (Exception e)
        {
            Write($"# prefix error: {e.Message}");
        }
    }

    static string Format(object? a)
    {
        if (a == null) return "null";
        if (_eventIdEnum != null && a is int or uint or long or ulong or short or ushort)
        {
            try
            {
                var name = Enum.GetName(_eventIdEnum, Convert.ChangeType(a, Enum.GetUnderlyingType(_eventIdEnum)));
                if (name != null) return $"{name}({a})";
            }
            catch (OverflowException) { /* not an event id */ }
        }
        var s = Describe(a);
        if (s.Length > 400) s = s[..400] + "…";
        return $"{a.GetType().Name}:{s}";
    }

    static readonly Dictionary<string, Type?> TypeCache = new();

    /// <summary>
    /// Interop getters return the declared base type (Il2CppSystem.Object). Re-wrap the object
    /// as its real il2cpp class via Il2CppObjectBase.TryCast&lt;T&gt; so its properties are visible.
    /// </summary>
    static object Unwrap(object o)
    {
        try
        {
            var il2cppType = o.GetType().GetMethod("GetIl2CppType", Type.EmptyTypes)?.Invoke(o, null);
            var name = il2cppType?.GetType().GetProperty("FullName")?.GetValue(il2cppType) as string;
            if (string.IsNullOrEmpty(name)) return o;
            Type? t;
            lock (TypeCache)
                if (!TypeCache.TryGetValue(name, out t))
                    TypeCache[name] = t = AccessTools.TypeByName(name) ?? AccessTools.TypeByName("Il2Cpp" + name);
            if (t == null || t == o.GetType()) return o;
            var tryCast = o.GetType().GetMethod("TryCast")?.MakeGenericMethod(t);
            return tryCast?.Invoke(o, null) ?? o;
        }
        catch
        {
            return o;
        }
    }

    /// <summary>Best-effort readable value for SI types; falls back to ToString().</summary>
    static string Describe(object a, int depth = 0)
    {
        var t = a.GetType();
        try
        {
            // SI.Core.TypedValue: DataType + AsString()
            var dataTypeObj = t.GetProperty("DataType")?.GetValue(a);
            // DataType is an Il2CppSystem.Type; its ToString() is just "Il2CppSystem.Type".
            var dataType = dataTypeObj?.GetType().GetProperty("FullName")?.GetValue(dataTypeObj) ?? dataTypeObj;
            var asString = t.GetMethod("AsString", Type.EmptyTypes);
            if (dataType != null || asString != null)
            {
                var isNull = t.GetProperty("IsNull")?.GetValue(a) as bool? == true;
                if (isNull) return $"{dataType}=null";
                var val = asString?.Invoke(a, null)?.ToString();
                // Reference payloads print only their type name; unwrap via a non-generic Get().
                if (depth == 0 && val != null && val.Contains('.'))
                {
                    var get = t.GetMethods().FirstOrDefault(m =>
                        m.Name == "Get" && !m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
                    var inner = get?.Invoke(a, null);
                    if (inner != null) val = $"{val}{{{Describe(Unwrap(inner), depth + 1)}}}";
                }
                return $"{dataType}={val}";
            }
            // InteropReference / DynamicReference / PropertyID: ID, UID, Identifier
            var parts = new List<string>();
            foreach (var p in new[] { "ID", "UID", "Identifier", "Index", "Version" })
            {
                var v = t.GetProperty(p)?.GetValue(a);
                if (v != null) parts.Add($"{p}={v}");
            }
            if (parts.Count > 0) return string.Join(" ", parts);
        }
        catch (Exception e)
        {
            return $"<describe failed: {e.GetType().Name}>";
        }
        return a.ToString() ?? "";
    }

    public static void Log(string line) => Write(line);

    static void Write(string line)
    {
        lock (Gate) WriteUnlocked(line);
    }

    static void WriteUnlocked(string line)
    {
        {
            if (_out == null) return;
            // Collapse identical consecutive lines (e.g. per-frame events).
            if (line == _last) { _repeat++; return; }
            if (_repeat > 0) _out.WriteLine($"  (x{_repeat + 1})");
            _repeat = 0;
            _last = line;
            _out.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {line}");
        }
    }
}
