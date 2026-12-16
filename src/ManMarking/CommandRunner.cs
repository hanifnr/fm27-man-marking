using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;

namespace ManMarking;

/// <summary>
/// Stage 4 write test (v0.8). A background thread watches ManMarking-cmd.txt; each line is queued
/// and executed on the game's main thread the next time a hooked GameInteropSubsystem method runs
/// (EventSpy calls <see cref="Pump"/>). No Unity input or MonoBehaviour is needed.
///
/// Commands (one per line):
///   ucd &lt;channelKey&gt; &lt;type&gt; &lt;value&gt;   GameInteropSubsystem.UpdateChannelData(Key, TypedValue)
///   pi-read <group> <inPossession 0|1>          read SelectedPlayerInstruction for slots 0..10
///   pi-write <slot> <group> <ip 0|1> <option>  write it for one slot via a private binding
///   pi-readp <path> <group> <ip>               read any per-slot instruction property
///   pi-writep <path> <slot> <group> <ip> <int> write an int to it (e.g. SelectedPlayerInstructionExtraValue)
///   pi-target <slot> <opponentValue>           Mark Specific Player target: write the matching option item
///   gen                                    log GameInteropSubsystem channel generation counters
///       type: i32 u32 i64 u64 i16 u16 u8 i8 bool str, or enum:&lt;Full.Type.Name&gt;
/// Results are written to the events log as "# CMD ..." lines.
/// </summary>
internal static class CommandRunner
{
    static readonly ConcurrentQueue<string> Pending = new();
    static object? _gis;               // GameInteropSubsystem instance captured from a hooked call
    static int _mainThread;
    static bool _running;               // re-entrancy guard: our own call re-enters the hooks

    public static void Start(string cmdFile, int mainThreadId)
    {
        _mainThread = mainThreadId;
        var t = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    if (File.Exists(cmdFile))
                    {
                        var lines = File.ReadAllLines(cmdFile);
                        File.Delete(cmdFile);
                        foreach (var l in lines.Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith("#")))
                        {
                            Pending.Enqueue(l);
                            EventSpy.Log($"# CMD queued: {l}");
                        }
                    }
                }
                catch (Exception e)
                {
                    EventSpy.Log($"# CMD watcher error: {e.Message}");
                }
                Thread.Sleep(300);
            }
        }) { IsBackground = true, Name = "ManMarking-cmd" };
        t.Start();
    }

    /// <summary>Called from EventSpy's prefix on every hooked call.</summary>
    public static void Pump(MethodBase? original, object? instance)
    {
        if (instance != null && _gis == null && original?.DeclaringType?.Name == "GameInteropSubsystem")
            _gis = instance;
        if (_running || Environment.CurrentManagedThreadId != _mainThread) return;
        _running = true;
        TacticHook.OwnWork = true;   // our binding jobs make FM echo our (possibly stale) tactic through SetData
        try
        {
            MainThread.Drain();
            BindingJobs.Tick();
            try { InGamePanel.Tick(); } catch (Exception e) { EventSpy.Log("# UI tick failed: " + e.Message); }
            PiBinding.Tick();
        }
        catch (Exception e) { EventSpy.Log($"# main-thread tick failed: {e.Message}"); }
        finally { _running = false; TacticHook.OwnWork = false; }
        if (Pending.IsEmpty) return;

        _running = true;
        try
        {
            while (Pending.TryDequeue(out var cmd))
            {
                try { EventSpy.Log($"# CMD ok: {cmd} -> {Execute(cmd)}"); }
                catch (Exception e)
                {
                    var inner = e is TargetInvocationException { InnerException: { } ie } ? ie : e;
                    EventSpy.Log($"# CMD FAILED: {cmd} -> {inner.GetType().Name}: {inner.Message}");
                }
            }
        }
        finally { _running = false; }
    }

    static string Execute(string cmd)
    {
        var p = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        switch (p[0])
        {
            case "ucd" when p.Length == 4:
            {
                if (_gis == null) throw new InvalidOperationException("no GameInteropSubsystem instance captured yet");
                var m = AccessTools.Method(_gis.GetType(), "UpdateChannelData");
                var keyType = m.GetParameters()[0].ParameterType;
                var key = keyType.GetConstructor(new[] { typeof(ulong) })!.Invoke(new object[] { ulong.Parse(p[1]) });
                var value = MakeTypedValue(m.GetParameters()[1].ParameterType, p[2], p[3]);
                m.Invoke(_gis, new[] { key, value });
                return $"UpdateChannelData({p[1]}, {p[2]}:{p[3]}) sent";
            }
            case "props":
            {
                var type = p.Length > 1 ? p[1] : "FM.UI.TeamTacticReference";
                var text = BindingJobs.Props(type);
                var file = Path.Combine(Path.GetDirectoryName(typeof(CommandRunner).Assembly.Location)!, $"ManMarking-props-{type}.txt");
                File.WriteAllText(file, text);
                return $"{text.Split('\n').Length} properties -> {file}";
            }
            case "slots" when p.Length == 3:
            {
                // slots <from> <to>: name + OOPPosition per TeamSelectionIndex (where do substitutes go?)
                int a = int.Parse(p[1]), b = int.Parse(p[2]);
                Task.Run(async () =>
                {
                    try { EventSpy.Log("# CMD slots\n" + await Marking.DumpSlots(a, b)); }
                    catch (Exception e) { EventSpy.Log("# CMD slots failed: " + e.GetBaseException().Message); }
                });
                return $"reading slots {a}..{b}";
            }
            case "ui-probe":
                return InGamePanel.Probe();
            case "ui-host" when p.Length == 2:
                return InGamePanel.SetHost(p[1]);
            case "ui-toggle":
                return InGamePanel.Toggle();
            case "propname":
                return string.Join(" ", p.Skip(1).Select(x => $"{x}={PiBinding.PropName(uint.Parse(x))}"));
            case "pi-target" when p.Length == 3:
            case "pi-writep" when p.Length == 6:
            case "pi-readp" when p.Length == 4:
            case "pi-read" when p.Length == 3:
            case "pi-write" when p.Length == 5:
                return PiBinding.Start(p);
            case "gen":
            {
                if (_gis == null) throw new InvalidOperationException("no GameInteropSubsystem instance captured yet");
                var t = _gis.GetType();
                string Get(string n) => (t.GetProperty(n)?.GetValue(_gis) ?? t.GetField(n)?.GetValue(_gis))?.ToString() ?? "?";
                return $"m_lastChannelGeneration={Get("m_lastChannelGeneration")} UnsolicitedChannelGeneration={Get("UnsolicitedChannelGeneration")}";
            }
            default:
                throw new ArgumentException("unknown command or wrong argument count");
        }
    }

    static object MakeTypedValue(Type typedValue, string type, string raw)
    {
        object arg;
        if (type.StartsWith("enum:"))
        {
            var et = AccessTools.TypeByName(type[5..]) ?? throw new ArgumentException($"enum type not found: {type[5..]}");
            arg = Enum.ToObject(et, long.Parse(raw));
            var generic = typedValue.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(x => x.Name == "Create" && x.IsGenericMethodDefinition);
            return generic.MakeGenericMethod(et).Invoke(null, new[] { arg })!;
        }
        arg = type switch
        {
            "i32" => int.Parse(raw),
            "u32" => uint.Parse(raw),
            "i64" => long.Parse(raw),
            "u64" => ulong.Parse(raw),
            "i16" => short.Parse(raw),
            "u16" => ushort.Parse(raw),
            "u8" => byte.Parse(raw),
            "i8" => sbyte.Parse(raw),
            "bool" => bool.Parse(raw),
            "str" => raw,
            _ => throw new ArgumentException($"unknown type {type}"),
        };
        var create = typedValue.GetMethod("Create", BindingFlags.Public | BindingFlags.Static, new[] { arg.GetType() })
                     ?? throw new MissingMethodException($"TypedValue.Create({arg.GetType().Name})");
        return create.Invoke(null, new[] { arg })!;
    }
}
