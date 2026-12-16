using HarmonyLib;
using Il2CppInterop.Runtime;
using SI.Bindable;
using SI.Core;

namespace ManMarking;

/// <summary>
/// Batches of private SI.Bindable requests on the team tactic.
/// Lifecycle: Start (main thread) -> callbacks fill values -> Done completes when every request
/// answered or the deadline passes -> caller may Set values (main thread) -> Release -> teardown
/// after a hold period (FM needs the binding alive briefly to take a write).
/// </summary>
internal static class BindingJobs
{
    public sealed class Spec
    {
        public string Path = "";
        public string Tag = "";
        public readonly List<(string Name, Func<TypedValue> Value)> Contexts = new();
    }

    public sealed class Req
    {
        public Spec Spec = null!;
        public Bindings.Key ReqKey, ValueKey;
        public bool Got;
        public TypedValue? Raw;
        public string Text = "";
        public Bindings.ValueChangedCallback? Cb;
        public bool Unbound;
    }

    public sealed class Job
    {
        public readonly List<Req> Reqs = new();
        public Bindings.Key Container;
        public System.DateTime Deadline, TeardownAt = System.DateTime.MaxValue;
        public readonly TaskCompletionSource<Job> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<Spec>? Pending;   // not bound yet (Tick binds at most one job per frame)
        internal bool HasContainer;
        internal int TimeoutMs, Errors, LateTicks;
        internal readonly int Id = ++_nextId;
        internal TypedValue? Source;    // binding source; null = PiBinding.Tactic

        /// <summary>Schedule teardown (any thread).</summary>
        public void Release(int holdMs) => TeardownAt = System.DateTime.UtcNow.AddMilliseconds(holdMs);

        /// <summary>Write a value to request i. Main thread only.</summary>
        public void Set(int i, TypedValue value)
        {
            var vk = Reqs[i].ValueKey;
            GetBindings().Set(ref vk, value, Bindings.SetFlags.UpdateHandler);
        }
    }

    static readonly List<Job> Jobs = new();
    static readonly Il2CppSystem.Object Owner = new();
    static int _nextId, _bindFrame = -1;

    /// <summary>
    /// Until when our bindings may still make FM send our tactic back through SetData (a few frames later).
    /// TacticHook ignores captures before this, so it only picks up tactics FM sends on its own.
    /// </summary>
    public static System.DateTime BusyUntil = System.DateTime.MinValue;
    const double EchoGraceSeconds = 0.5;
    const int MaxErrors = 3;

    /// <summary>Requests left bound in FM because they never answered or teardown kept failing. Main thread.</summary>
    public static int OrphanedBinds { get; private set; }

    public static Bindings GetBindings()
    {
        var sub = FM.UI.EmbeddedDataHandler.s_bindingSubsystem
                  ?? throw new InvalidOperationException("binding subsystem not ready");
        return sub.TryCast<Bindings>() ?? throw new InvalidOperationException("binding subsystem is not Bindings");
    }

    static Il2CppSystem.ReadOnlySpan<char> Span(string s) => Il2CppSystem.MemoryExtensions.AsSpan(s);

    /// <summary>
    /// Main thread only. Queues the job; Tick binds at most one job per frame (a state read is 66 binds),
    /// so a burst of requests can't put thousands of native binds into one frame.
    /// </summary>
    public static Job Start(IEnumerable<Spec> specs, int timeoutMs = 3000, TypedValue? source = null)
    {
        _ = source ?? PiBinding.Tactic ?? throw new InvalidOperationException("open FM's tactics screen once first");
        GetBindings();
        var job = new Job { Pending = specs.ToList(), TimeoutMs = timeoutMs, Source = source };
        Jobs.Add(job);
        BusyUntil = System.DateTime.UtcNow.AddSeconds(EchoGraceSeconds);
        return job;
    }

    static void Bind(Job job, List<Spec> specs)
    {
        var tactic = job.Source ?? PiBinding.Tactic ?? throw new InvalidOperationException("open FM's tactics screen once first");
        var b = GetBindings();
        job.Deadline = System.DateTime.UtcNow.AddMilliseconds(job.TimeoutMs);
        job.Container = BindingUtils.CreateUniqueChild(b, b.m_root.m_key, Span("ManMarkingPanel"), Bindings.NodeFlags.None);
        job.HasContainer = true;
        foreach (var spec in specs)
        {
            var r = new Req { Spec = spec };
            r.Cb = DelegateSupport.ConvertDelegate<Bindings.ValueChangedCallback>(new Action<Bindings.Key, TypedValue>((k, v) =>
            {
                try
                {
                    r.ValueKey = k;
                    r.Raw = v == null ? null : TypedValue.CreateCopyFrom(v);
                    r.Text = PiBinding.Dump(v, 0);
                    r.Got = true;
                }
                catch (Exception e) { EventSpy.Log($"# JOB cb error: {e.Message}"); }
            }));
            var builder = BindingUtils.BuildRequest(b, job.Container, TypedValue.CreateCopyFrom(tactic));
            foreach (var (name, value) in spec.Contexts) builder = builder.AddContext(Span(name), value());
            r.ReqKey = builder.Bind(Span(spec.Path), Owner, r.Cb);
            job.Reqs.Add(r);
        }
    }

    /// <summary>Main thread only, every frame.</summary>
    public static void Tick()
    {
        if (Jobs.Count == 0) return;
        var now = System.DateTime.UtcNow;
        BusyUntil = now.AddSeconds(EchoGraceSeconds);
        var frame = UnityEngine.Time.frameCount;   // Pump may run several times a frame
        foreach (var job in Jobs.ToList())
        {
            try
            {
                if (job.Pending is { } specs)
                {
                    // Released before it was bound (caller gave up): nothing native to clean up.
                    if (job.TeardownAt != System.DateTime.MaxValue) { Jobs.Remove(job); continue; }
                    if (frame == _bindFrame) continue;
                    _bindFrame = frame;
                    job.Pending = null;
                    try { Bind(job, specs); }
                    catch
                    {
                        // Partly bound: tear down whatever exists.
                        job.Deadline = now;
                        job.Release(0);
                        throw;
                    }
                }
                if (!job.Done.Task.IsCompleted && (job.Reqs.All(r => r.Got) || now >= job.Deadline))
                    job.Done.TrySetResult(job);
                // Safety net: a caller that never releases still gets torn down.
                if (job.Done.Task.IsCompleted && job.TeardownAt == System.DateTime.MaxValue && now >= job.Deadline.AddSeconds(10))
                    job.Release(0);
                if (now >= job.TeardownAt) Teardown(job);
            }
            catch (Exception e)
            {
                job.Done.TrySetException(e);
                // Keep the job for another teardown attempt next tick, so its binds aren't silently left live.
                if (job.HasContainer && ++job.Errors < MaxErrors)
                {
                    EventSpy.Log($"# JOB {job.Id} tick error ({job.Errors}/{MaxErrors}, retrying teardown): {e.GetType().Name}: {e.Message}");
                    job.Release(0);
                    continue;
                }
                var live = job.Reqs.Count(r => !r.Unbound);
                OrphanedBinds += live;
                EventSpy.Log($"# JOB {job.Id} dropped after error: {e.GetType().Name}: {e.Message}; {live} request(s) left bound");
                Jobs.Remove(job);
            }
        }
    }

    /// <summary>
    /// Unbind answered requests. A request that never answered may still be referenced natively, so it is
    /// unbound only once its (late) callback arrives: the job stays for a grace period, since late answers
    /// come in when FM is restored from a minimize. The container is removed once every request is unbound.
    /// </summary>
    static void Teardown(Job job)
    {
        var b = GetBindings();
        foreach (var r in job.Reqs.Where(r => r.Got && !r.Unbound))
        {
            var k = r.ReqKey;
            b.Unbind(ref k, r.Cb);
            r.Unbound = true;
        }
        var open = job.Reqs.Count(r => !r.Unbound);
        if (open == 0)
        {
            if (job.HasContainer)
            {
                var c = job.Container;
                b.Remove(ref c);
            }
            Jobs.Remove(job);
            return;
        }
        // Grace in ticks and wall time: while minimized there are few ticks but much time passes.
        if (++job.LateTicks < 600 || System.DateTime.UtcNow < job.TeardownAt.AddSeconds(30)) return;
        OrphanedBinds += open;
        EventSpy.Log($"# JOB {job.Id}: {open}/{job.Reqs.Count} request(s) never answered; container left bound (orphaned total {OrphanedBinds})");
        Jobs.Remove(job);
    }

    // ---- helpers for specs and values

    public static Spec Pi(string path, int slot, int group, bool inPossession, string tag)
    {
        var s = new Spec { Path = path, Tag = tag };
        s.Contexts.Add(("InPossession", () => TypedValue.Create(inPossession)));
        s.Contexts.Add(("TeamSelectionIndex", () => TypedValue.Create(slot)));
        s.Contexts.Add(("PlayerInstructionGroupID", () => TypedValue.Create(group)));
        return s;
    }

    static readonly System.Reflection.MethodInfo GenericGet = typeof(TypedValue).GetMethods().First(m =>
        m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);

    /// <summary>Options list -> (label, value, item). Main thread only.</summary>
    public static List<(string Label, long Value, TypedValue Item)> Options(TypedValue? listValue)
    {
        var res = new List<(string, long, TypedValue)>();
        if (listValue == null || listValue.IsNull) return res;
        if (GenericGet.MakeGenericMethod(typeof(Il2CppSystem.Collections.Generic.List<TypedValue>))
                .Invoke(listValue, null) is not Il2CppSystem.Collections.Generic.List<TypedValue> list) return res;
        for (int i = 0; i < list.Count; i++)
        {
            var item = list[i];
            var obj = GenericGet.MakeGenericMethod(typeof(Il2CppSystem.Object)).Invoke(item, null) as Il2CppSystem.Object;
            var dict = obj?.TryCast<Il2CppSystem.Collections.Generic.Dictionary<uint, TypedValue>>();
            if (dict == null) continue;
            var label = dict.TryGetValue(1903577654u, out var dv) && dv != null ? dv.AsString() : "?";
            var value = dict.TryGetValue(1886680684u, out var pv) && pv != null && long.TryParse(pv.AsString(), out var n) ? n : 0;
            res.Add((label, value, item));
        }
        return res;
    }

    public static long Num(Req r) => long.TryParse(r.Text, out var n) ? n : 0;

    /// <summary>List properties (and their context names) of an FM reference type. Main thread.</summary>
    public static string Props(string typeName)
    {
        var t = AccessTools.TypeByName(typeName) ?? throw new ArgumentException($"type not found: {typeName}");
        var pidType = AccessTools.TypeByName("SI.Bindable.Reference.Core.PropertyID")!;
        var ctxType = AccessTools.TypeByName("SI.Bindable.Reference.Core.ContextID")!;
        var pidList = Activator.CreateInstance(typeof(Il2CppSystem.Collections.Generic.List<>).MakeGenericType(pidType))!;
        t.GetMethod("GetPropertiesInternal")!.Invoke(null, new[] { pidList });
        var count = (int)pidList.GetType().GetProperty("Count")!.GetValue(pidList)!;
        var item = pidList.GetType().GetProperty("Item")!;
        var getCtx = t.GetMethod("GetContextsInternal");
        var lines = new List<string>();
        for (int i = 0; i < count; i++)
        {
            var pid = item.GetValue(pidList, new object[] { i })!;
            var id = Convert.ToUInt32(pidType.GetProperty("ID")!.GetValue(pid));
            var name = pid.ToString()!.Split(':')[0];
            var ctxNames = "";
            if (getCtx != null)
            {
                var ctxList = Activator.CreateInstance(typeof(Il2CppSystem.Collections.Generic.List<>).MakeGenericType(ctxType))!;
                getCtx.Invoke(null, new object[] { id, ctxList });
                var cc = (int)ctxList.GetType().GetProperty("Count")!.GetValue(ctxList)!;
                var ci = ctxList.GetType().GetProperty("Item")!;
                ctxNames = string.Join(",", Enumerable.Range(0, cc).Select(j => ci.GetValue(ctxList, new object[] { j })!.ToString()!.Split(':')[0]));
            }
            lines.Add($"{name} [{ctxNames}]");
        }
        return string.Join("\n", lines.OrderBy(x => x));
    }
}
