using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ManMarking;

/// <summary>
/// Per-frame main-thread pump driven by Unity itself (a MonoBehaviour's Update), so normal use needs
/// no Harmony detour on hot game methods. A detour turns any exception FM throws inside the hooked
/// method into a managed exception on the Il2CppInterop trampoline, which crashed FM once (2026-12-09).
/// </summary>
public class Ticker : MonoBehaviour
{
    public Ticker(IntPtr ptr) : base(ptr) { }

    static bool _versionChecked;

    private void Update()
    {
        try
        {
            if (!_versionChecked)
            {
                _versionChecked = true;
                var v = Application.version;
                var ok = Plugin.TestedFm.Any(p => v.StartsWith(p));
                Plugin.Logger.LogInfo($"FM version {v} ({(ok ? "tested" : "NOT tested")}; tested on {string.Join(", ", Plugin.TestedFm.Select(p => p + "x"))})");
                if (!ok) InGamePanel.VersionWarning = $"FM {v} is not a version this mod was tested on ({string.Join(", ", Plugin.TestedFm.Select(p => p + "x"))}). Check that changes show up in FM.";
            }
            CommandRunner.Pump(null, null);
            TacticHook.Tick();
        }
        catch (Exception e) { EventSpy.Log("# Ticker failed: " + e.Message); }
    }
}

/// <summary>
/// The panel needs one TeamTacticReference value as binding source; FM only sends it through
/// SetData calls. Hook SetData just until one is captured, then unhook (from Update, outside the call).
/// </summary>
public static class TacticHook
{
    static Harmony? _harmony;
    static List<MethodBase> _targets = new();
    static HarmonyMethod? _prefix;
    static bool _armed;

    /// <summary>Hook deliberately not installed (Windows): the window explains instead of waiting forever.</summary>
    public static bool Unsupported;

    /// <summary>Set when the hook waits for the window (Windows test, 2026-12-17).</summary>
    public static bool Lazy;

    /// <param name="typed">Prefix takes the TypedValue parameter by name instead of object[] __args
    /// (pattern used by another FM27 plugin that hooks GameInteropSubsystem on Windows).</param>
    public static void Init(Harmony harmony, List<MethodBase> targets, bool typed, bool armNow)
    {
        _harmony = harmony;
        _targets = targets;
        var name = typed ? nameof(TypedCapturePrefix) : nameof(CapturePrefix);
        _prefix = new HarmonyMethod(typeof(TacticHook).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        Lazy = !armNow;
        if (armNow) Arm();
    }

    /// <summary>Main thread, when the window opens.</summary>
    public static void ArmIfLazy()
    {
        if (!Lazy || _armed) return;
        Plugin.Logger.LogInfo($"SetData hook: installing on {_targets.Count} method(s) now (window opened)");
        Arm();
        Plugin.Logger.LogInfo("SetData hook: installed");
    }

    public static void Arm()
    {
        if (_armed || _harmony == null || _prefix == null) return;
        foreach (var m in _targets)
            try { _harmony.Patch(m, prefix: _prefix); }
            catch (Exception e) { EventSpy.Log($"# TacticHook patch failed {m.Name}: {e.Message}"); }
        _armed = true;
        EventSpy.Log($"# TacticHook armed ({_targets.Count} methods); open FM's tactics screen once");
    }

    static void Disarm()
    {
        if (!_armed || _harmony == null) return;
        foreach (var m in _targets)
            try { _harmony.Unpatch(m, HarmonyPatchType.Prefix, _harmony.Id); }
            catch (Exception e) { EventSpy.Log($"# TacticHook unpatch failed {m.Name}: {e.Message}"); }
        _armed = false;
        EventSpy.Log("# TacticHook disarmed (tactic captured)");
    }

    /// <summary>Main thread, from Update.</summary>
    public static void Tick()
    {
        // Stays armed: FM only sends the tactic when a tactics screen loads, and the match uses its own
        // tactic, so always keep the latest one (pre-match screen, then the match's Tactics screen).
    }

    /// <summary>
    /// True while our own main-thread work runs. Binding jobs and the window opening make FM send the tactic
    /// we passed in back through SetData; capturing that echo pinned the pre-match tactic during a match.
    /// </summary>
    public static bool OwnWork;

    static void TypedCapturePrefix(SI.Core.TypedValue value)
    {
        if (OwnWork || System.DateTime.UtcNow < BindingJobs.BusyUntil) return;
        try { PiBinding.Observe(value); }
        catch { }
    }

    static void CapturePrefix(object[] __args)
    {
        if (OwnWork || System.DateTime.UtcNow < BindingJobs.BusyUntil) return;
        try
        {
            foreach (var a in __args) PiBinding.Observe(a);
        }
        catch { }
    }
}
