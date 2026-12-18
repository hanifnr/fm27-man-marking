using System.Text.Json;
using SI.Core;

namespace ManMarking;

/// <summary>
/// Reads and writes FM's marking instructions (Mark Tighter, Mark Specific Player / Position) for the
/// lineup slots. Callers (the in-game window) run these on a worker thread; all game work goes through
/// MainThread + BindingJobs. Config: ManMarking.json next to the DLL, re-read on every call.
/// </summary>
internal static class Marking
{
    const string IntensityPath = "SelectedPlayerInstruction";
    const string ExtraValue = "SelectedPlayerInstructionExtraValue";
    const string ExtraList = "SelectedPlayerInstructionExtraValuesList";
    const int GroupMarking = 12, GroupTarget = 14;

    static string _configFile = "";
    // Option lists seen most recently, so the panel can offer opponents/positions for any slot.
    static List<Opt> _opponents = new(), _positions = new();

    public sealed record Opt(string Label, long Value);

    sealed class Config
    {
        public string? NamePath { get; set; } = "PlayerFromTeamSelectionIndex.Name";   // dotted path from the tactic
        public Dictionary<string, string> NameContexts { get; set; } = new() { ["TeamSelectionIndex"] = "$slot" };
        public Dictionary<string, string> SlotNames { get; set; } = new();   // manual fallback, "2": "Van Hecke"
        // Write timing (re-read on every request, so it can be tuned while FM runs).
        public int HoldMs { get; set; } = 600;      // keep a written binding alive this long (background, not blocking)
        public int PollMs { get; set; } = 100;      // re-check interval while waiting for FM
        public int VerifyMs { get; set; } = 3000;   // give up waiting for FM to show the written values
        public int GapMs { get; set; } = 100;       // pause between two plain writes to the same slot (intensity, then mode)
    }

    public static void Init(string pluginDir)
    {
        _configFile = Path.Combine(pluginDir, "ManMarking.json");
        if (!File.Exists(_configFile))
            File.WriteAllText(_configFile, JsonSerializer.Serialize(new Config(), new JsonSerializerOptions { WriteIndented = true }));
    }

    static Config LoadConfig()
    {
        try { return JsonSerializer.Deserialize<Config>(File.ReadAllText(_configFile)) ?? new Config(); }
        catch { return new Config(); }
    }

    static async Task<BindingJobs.Job> Run(Func<IEnumerable<BindingJobs.Spec>> specs, int timeoutMs = 3000, TypedValue? source = null)
    {
        var job = await MainThread.Run(() => BindingJobs.Start(specs(), timeoutMs, source));
        return await job.Done.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs + 5000));
    }

    // ---- state

    public sealed record SlotState(int Slot, string Name, long Position, long Intensity, long Mode, long Target, string TargetLabel);

    internal static async Task<StateDto> GetState() => (StateDto)await State();
    internal static Task<ApplyDto> ApplyOne(SetRequest r) => Apply(new List<SetRequest> { r });
    internal static Task<object> ResetAll() => Reset();

    // TeamSelectionIndex 0..10 = starting XI, 11+ = bench. A substitute keeps their bench index and gets a
    // position; the player taken off keeps theirs with position 0 (slots dump, 2026-12-14). So read the bench
    // too and treat "position != 0" as "on the pitch". 23 covers a 12-player bench.
    internal const int LastSlot = 22;

    static readonly SemaphoreSlim CandidateGate = new(1, 1);
    const int MinSharedPlayers = 6;   // of 11: substitutions change a few, the other team shares none

    /// <summary>Names of the 11 players in a tactic (source null = current one).</summary>
    static async Task<HashSet<string>> ReadNames(TypedValue? source)
    {
        var cfg = LoadConfig();
        if (string.IsNullOrEmpty(cfg.NamePath)) return new();
        var job = await Run(() => Enumerable.Range(0, 11).Select(s =>
        {
            var spec = new BindingJobs.Spec { Path = cfg.NamePath!, Tag = $"name{s}" };
            spec.Contexts.Add(("TeamSelectionIndex", () => TypedValue.Create(s)));
            return spec;
        }), source: source);
        try
        {
            return await MainThread.Run(() => job.Reqs.Where(r => r.Got).Select(r => CleanName(r.Text))
                .Where(n => n.Length > 0 && n != "null").ToHashSet());
        }
        finally { job.Release(0); }
    }

    /// <summary>
    /// Match tactics FM sent since the last call: use one only if its players are ours. The current source
    /// (normally our pre-match team tactic) is the reference.
    /// </summary>
    static async Task CheckCandidates()
    {
        if (!PiBinding.HasCandidates) return;
        await CandidateGate.WaitAsync();
        try
        {
            var cands = PiBinding.TakeCandidates();
            if (cands.Count == 0) return;
            var ours = PiBinding.Tactic != null ? await ReadNames(null) : new HashSet<string>();
            if (ours.Count == 0)
                lock (CacheGate) if (_cache != null) ours = _cache.slots.Select(x => x.Name).ToHashSet();
            if (ours.Count == 0)
            {
                // No team to compare with: never guess, it may be the other team's tactic.
                EventSpy.Log($"# PI {cands.Count} match tactic(s) left unused: our team is not known yet (open the Tactics screen)");
                return;
            }
            foreach (var (v, key) in cands)
            {
                var names = await ReadNames(v);
                var shared = names.Count(ours.Contains);
                if (shared >= MinSharedPlayers)
                {
                    await MainThread.Run(() => PiBinding.Activate(v, "FM.UI.MatchTacticReference", key));
                    ours = names;
                }
                else
                    PiBinding.Reject(v, key, $"{shared} of our players (e.g. {string.Join(", ", names.Take(3))})");
            }
        }
        finally { CandidateGate.Release(); }
    }

    /// <summary>Debug: name and OOPPosition for TeamSelectionIndex from..to on the current tactic.</summary>
    internal static async Task<string> DumpSlots(int from, int to)
    {
        var cfg = LoadConfig();
        var job = await Run(() => Enumerable.Range(from, to - from + 1).SelectMany(s =>
        {
            var name = new BindingJobs.Spec { Path = cfg.NamePath ?? "PlayerFromTeamSelectionIndex.Name", Tag = $"name{s}" };
            name.Contexts.Add(("TeamSelectionIndex", () => TypedValue.Create(s)));
            var pos = new BindingJobs.Spec { Path = "OOPPosition", Tag = $"pos{s}" };
            pos.Contexts.Add(("TeamSelectionIndex", () => TypedValue.Create(s)));
            return new[] { name, pos };
        }));
        try
        {
            return await MainThread.Run(() =>
            {
                var by = job.Reqs.ToDictionary(r => r.Spec.Tag);
                return string.Join("\n", Enumerable.Range(from, to - from + 1).Select(s =>
                    $"  [{s}] name={(by[$"name{s}"].Got ? by[$"name{s}"].Text : "-")} oop={(by[$"pos{s}"].Got ? by[$"pos{s}"].Text : "-")}"));
            });
        }
        finally { job.Release(0); }
    }

    static int _opponentsGen = -1, _probedGen = -1;

    /// <summary>
    /// FM fills the opponents list only for a player set to Mark Specific Player. With nobody set that way,
    /// set one unmarked player to it for a moment, read the list, and set them back (option a, 2026-12-12).
    /// </summary>
    /// The position list is read the same way (Mark Specific Position): its labels are in FM's language and
    /// let the window place opponents whose labels aren't English ("MO (E)" in Portuguese = AM (L), 2026-12-18).
    static async Task ProbeOpponents(StateDto st, Config cfg)
    {
        var needOpp = _opponents.Count <= 1;
        var needPos = _positions.Count <= 1;
        if (!needOpp && !needPos || _probedGen == PiBinding.Generation) return;
        _probedGen = PiBinding.Generation;
        var slot = st.slots.Where(x => x.Slot > 0 && x.Position != 0 && x.Mode == 0).Select(x => (int?)x.Slot).FirstOrDefault();
        if (slot is not { } s) return;
        var errors = new List<string>();
        try
        {
            if (needOpp)
            {
                await Write(new List<SetRequest> { new() { Slot = s, Mode = 34 } }, cfg, errors);
                await ReadSlots(new List<int> { s });
            }
            if (needPos)
            {
                await Write(new List<SetRequest> { new() { Slot = s, Mode = 35 } }, cfg, errors);
                await ReadSlots(new List<int> { s });
            }
        }
        finally
        {
            await Write(new List<SetRequest> { new() { Slot = s, Mode = 0 } }, cfg, errors);
            var back = await ReadSlots(new List<int> { s });
            EventSpy.Log($"# PANEL opponents read via slot {s}: {_opponents.Count} option(s), positions {_positions.Count}; slot back to mode {back[s].Mode}"
                         + (errors.Count > 0 ? $"; {string.Join("; ", errors)}" : ""));
        }
    }

    static async Task<object> State()
    {
        await CheckCandidates();
        if (_opponentsGen != PiBinding.Generation) { _opponents = new(); _opponentsGen = PiBinding.Generation; }
        var st = await ReadState();
        if ((st.opponents.Count <= 1 || _positions.Count <= 1) && _probedGen != PiBinding.Generation)
        {
            await ProbeOpponents(st, LoadConfig());
            lock (CacheGate) st = _cache! with { opponents = _opponents, positions = _positions };
            lock (CacheGate) _cache = st;
        }
        return st;
    }

    static async Task<StateDto> ReadState()
    {
        var cfg = LoadConfig();
        var job = await Run(() =>
        {
            var specs = new List<BindingJobs.Spec>();
            for (int s = 0; s <= LastSlot; s++)
            {
                specs.Add(BindingJobs.Pi(IntensityPath, s, GroupMarking, false, $"int{s}"));
                specs.Add(BindingJobs.Pi(IntensityPath, s, GroupTarget, false, $"mode{s}"));
                specs.Add(BindingJobs.Pi(ExtraValue, s, GroupTarget, false, $"val{s}"));
                specs.Add(BindingJobs.Pi(ExtraList, s, GroupTarget, false, $"list{s}"));
                var slot = s;
                var pos = new BindingJobs.Spec { Path = "OOPPosition", Tag = $"pos{s}" };
                pos.Contexts.Add(("TeamSelectionIndex", () => TypedValue.Create(slot)));
                specs.Add(pos);
            }
            return specs;
        });
        // Names in a second pass, only where a player exists: an empty bench index never answers a name
        // request, which held every read until its timeout and left the binding behind (2026-12-14).
        BindingJobs.Job? names = null;
        if (!string.IsNullOrEmpty(cfg.NamePath))
        {
            var withPlayer = await MainThread.Run(() =>
            {
                var b0 = job.Reqs.ToDictionary(r => r.Spec.Tag);
                return Enumerable.Range(0, LastSlot + 1).Where(s => s <= 10 || BindingJobs.Num(b0[$"pos{s}"]) != 0).ToList();
            });
            names = await Run(() => withPlayer.Select(slot =>
            {
                var spec = new BindingJobs.Spec { Path = cfg.NamePath!, Tag = $"name{slot}" };
                foreach (var (k, v) in cfg.NameContexts)
                {
                    spec.Contexts.Add((k, () => v == "$slot" ? TypedValue.Create(slot)
                        : bool.TryParse(v, out var bv) ? TypedValue.Create(bv)
                        : int.TryParse(v, out var iv) ? TypedValue.Create(iv) : TypedValue.Create(v)));
                }
                return spec;
            }));
        }
        try
        {
            return await MainThread.Run(() =>
            {
                var by = job.Reqs.Concat(names?.Reqs ?? new()).ToDictionary(r => r.Spec.Tag);
                var slots = new List<SlotState>();
                for (int s = 0; s <= LastSlot; s++)
                {
                    var mode = BindingJobs.Num(by[$"mode{s}"]);
                    var target = BindingJobs.Num(by[$"val{s}"]);
                    var opts = BindingJobs.Options(by[$"list{s}"].Raw).Select(o => new Opt(o.Label, o.Value)).ToList();
                    if (mode == 34 && opts.Count > 1) _opponents = opts;
                    if (mode == 35 && opts.Count > 1) _positions = opts;
                    var label = opts.FirstOrDefault(o => o.Value == target)?.Label ?? "";
                    var name = by.TryGetValue($"name{s}", out var nr) && nr.Got ? CleanName(nr.Text)
                        : cfg.SlotNames.TryGetValue(s.ToString(), out var n) ? n : $"Slot {s}";
                    slots.Add(new SlotState(s, name, BindingJobs.Num(by[$"pos{s}"]), BindingJobs.Num(by[$"int{s}"]), mode, target, label));
                }
                var dto = new StateDto(slots, _opponents, _positions, BindingJobs.OrphanedBinds);
                lock (CacheGate) _cache = dto;
                return dto;
            });
        }
        finally { job.Release(0); names?.Release(0); }
    }

    // orphanedBinds: diagnostics, binding requests left in FM's tree.
    public sealed record StateDto(List<SlotState> slots, List<Opt> opponents, List<Opt> positions, int orphanedBinds = 0);

    // ---- set (batched: one binding job per step for all slots)

    public sealed class SetRequest
    {
        public int Slot { get; set; }
        public int? Intensity { get; set; }       // 0 Standard, 33 Tighter
        public int? Mode { get; set; }            // 0 none, 34 player, 35 position
        public long? Target { get; set; }         // opponent slot (mode 34) or position bitmask (mode 35)
    }

    /// <summary>
    /// One slot at a time: a single job writing several slots only took one of them
    /// (Reset all, 2026-12-10: 4 slots written, 3 "FM did not take the change"). Single-slot writes always stuck.
    /// </summary>
    // Last state read from FM: names/positions for partial reads, and the "before" values used to skip no-op writes.
    static StateDto? _cache;
    static readonly object CacheGate = new();

    /// <summary>
    /// Writes slot by slot, then verifies once, reading back only the affected slots.
    /// Writes that wouldn't change anything (per the cached state) are skipped; if verification then fails
    /// after skipping (cache was stale), the full requests are written once more.
    /// </summary>
    static async Task<ApplyDto> Apply(List<SetRequest> reqs)
    {
        foreach (var r in reqs)
            if (r.Slot < 0 || r.Slot > LastSlot) throw new ArgumentException($"slot must be 0..{LastSlot} (got {r.Slot})");
        var cfg = LoadConfig();
        var errors = new List<string>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await CheckCandidates();
        if (_cache == null) await State();

        StateDto before;
        lock (CacheGate) before = _cache!;
        var trimmed = new List<SetRequest>();
        var skipped = false;
        foreach (var r in reqs)
        {
            var t = Trim(r, before.slots[r.Slot]);
            if (t == null || !SameFields(t, r)) skipped = true;
            if (t != null) trimmed.Add(t);
        }
        var writes = await Write(trimmed, cfg, errors);
        var t1 = sw.ElapsedMilliseconds;

        var bad = await Verify(reqs, cfg);
        if (bad.Count > 0 && skipped)
        {
            EventSpy.Log($"# PANEL verify failed for {bad.Count} slot(s) after skipping unchanged writes; writing them in full");
            writes += await Write(bad, cfg, errors);
            bad = await Verify(bad, cfg);
        }
        errors.AddRange(bad.Select(r => $"slot {r.Slot}: FM did not take the change"));

        StateDto state;
        lock (CacheGate) state = _cache!;
        EventSpy.Log($"# PANEL apply {reqs.Count} slot(s), {writes} write(s) in {sw.ElapsedMilliseconds} ms (write {t1}, verify {sw.ElapsedMilliseconds - t1}), {errors.Count} error(s) {string.Join("; ", errors)} [{(PiBinding.InMatch ? "match" : "team")} tactic; " + string.Join(", ", reqs.Select(r => $"slot {r.Slot} i={r.Intensity} m={r.Mode} t={r.Target}")) + "]");
        return new ApplyDto(state.slots, state.opponents, state.positions, errors);
    }

    /// <summary>Drop the parts of a request that already match FM; null if nothing is left to write.</summary>
    static SetRequest? Trim(SetRequest r, SlotState s)
    {
        var t = new SetRequest { Slot = r.Slot, Intensity = r.Intensity, Mode = r.Mode, Target = r.Target };
        if (t.Intensity is { } i && i == s.Intensity) t.Intensity = null;
        if (t.Mode is { } m && m == s.Mode && (t.Target == null || m == 0 || t.Target == s.Target)) { t.Mode = null; t.Target = null; }
        else if (t.Mode == null && t.Target is { } tg && (s.Mode == 0 || tg == s.Target)) t.Target = null;
        return t.Intensity == null && t.Mode == null && t.Target == null ? null : t;
    }

    static bool SameFields(SetRequest a, SetRequest b) => a.Intensity == b.Intensity && a.Mode == b.Mode && a.Target == b.Target;

    static bool Matches(SetRequest r, SlotState s) =>
        !((r.Intensity is { } i && s.Intensity != i) || (r.Mode is { } m && s.Mode != m)
          || (r.Target is { } t && (r.Mode ?? s.Mode) != 0 && s.Target != t));

    /// <summary>Steps 1+2 for each slot in turn; returns the number of binding writes made.</summary>
    static async Task<int> Write(List<SetRequest> reqs, Config cfg, List<string> errors)
    {
        var n = 0;
        foreach (var g in reqs.GroupBy(r => r.Slot))
            n += await WriteSlot(g.ToList(), cfg, errors);
        return n;
    }

    static async Task<int> WriteSlot(List<SetRequest> reqs, Config cfg, List<string> errors)
    {
        var n = 0;
        // Step 1: intensity and mode, one job per group: a job setting both groups only took one of them
        // (Reset all, 2026-12-10: the 2 slots with Tighter + a mode failed).
        var plain = new List<(int Slot, int Group, uint Value)>();
        foreach (var r in reqs)
        {
            if (r.Intensity is { } i) plain.Add((r.Slot, GroupMarking, (uint)i));
            if (r.Mode is { } m) plain.Add((r.Slot, GroupTarget, (uint)m));
        }
        for (int k = 0; k < plain.Count; k++)
        {
            var p = plain[k];
            var job = await Run(() => new[] { BindingJobs.Pi(IntensityPath, p.Slot, p.Group, false, $"{p.Slot}:{p.Group}") });
            var wrote = false;
            try
            {
                await MainThread.Run(() =>
                {
                    if (!job.Reqs[0].Got) { errors.Add($"slot {p.Slot}: FM did not answer"); return; }
                    job.Set(0, TypedValue.Create(p.Value));
                    wrote = true;
                });
            }
            finally { job.Release(wrote ? cfg.HoldMs : 0); }
            if (wrote) n++;
            if (wrote && k < plain.Count - 1 && cfg.GapMs > 0) await Task.Delay(cfg.GapMs);
        }

        // Step 2: targets, picked from the slot's options list (FM rejects raw ints).
        // Right after a mode change FM can still serve the previous mode's list, so check the list kind
        // (positions have None = 0; opponents have None = -1) and retry until it switches.
        var pending = reqs.Where(r => r.Target != null && (r.Mode ?? 34) != 0).ToList();
        for (int attempt = 0; pending.Count > 0; attempt++)
        {
            var last = attempt * cfg.PollMs >= cfg.VerifyMs;
            var batch = pending;
            var job = await Run(() => batch.SelectMany(r => new[]
            {
                BindingJobs.Pi(ExtraList, r.Slot, GroupTarget, false, $"list{r.Slot}"),
                BindingJobs.Pi(ExtraValue, r.Slot, GroupTarget, false, $"val{r.Slot}"),
            }));
            var retry = new List<SetRequest>();
            var wrote = false;
            try
            {
                await MainThread.Run(() =>
                {
                    for (int k = 0; k < batch.Count; k++)
                    {
                        var r = batch[k];
                        var opts = BindingJobs.Options(job.Reqs[2 * k].Raw);
                        var isPositions = opts.Any(o => o.Label == "None" && o.Value == 0);
                        var kindOk = r.Mode switch { 35 => isPositions, 34 => !isPositions && opts.Count > 1, _ => opts.Count > 0 };
                        var opt = kindOk ? opts.FirstOrDefault(o => o.Value == r.Target) : default;
                        if (opt.Item == null)
                        {
                            if (!last) retry.Add(r);
                            else errors.Add($"slot {r.Slot}: target {r.Target} not available");
                            continue;
                        }
                        job.Set(2 * k + 1, TypedValue.CreateCopyFrom(opt.Item));
                        wrote = true;
                        n++;
                    }
                });
            }
            finally { job.Release(wrote ? cfg.HoldMs : 0); }
            pending = retry;
            if (pending.Count > 0) await Task.Delay(cfg.PollMs);
        }
        return n;
    }

    /// <summary>Step 3: read back only the affected slots until they show the requested values; returns what never did.</summary>
    static async Task<List<SetRequest>> Verify(List<SetRequest> reqs, Config cfg)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var slotIds = reqs.Select(r => r.Slot).Distinct().ToList();
        while (true)
        {
            var read = await ReadSlots(slotIds);
            var bad = reqs.Where(r => !Matches(r, read[r.Slot])).ToList();
            if (bad.Count == 0 || sw.ElapsedMilliseconds >= cfg.VerifyMs) return bad;
            await Task.Delay(cfg.PollMs);
        }
    }

    /// <summary>Marking values of a few slots (4 binds each instead of 6 x 11), merged into the cached state.</summary>
    static async Task<Dictionary<int, SlotState>> ReadSlots(List<int> slotIds)
    {
        var job = await Run(() => slotIds.SelectMany(s => new[]
        {
            BindingJobs.Pi(IntensityPath, s, GroupMarking, false, $"int{s}"),
            BindingJobs.Pi(IntensityPath, s, GroupTarget, false, $"mode{s}"),
            BindingJobs.Pi(ExtraValue, s, GroupTarget, false, $"val{s}"),
            BindingJobs.Pi(ExtraList, s, GroupTarget, false, $"list{s}"),
        }).ToList());
        try
        {
            return await MainThread.Run(() =>
            {
                var by = job.Reqs.ToDictionary(r => r.Spec.Tag);
                var result = new Dictionary<int, SlotState>();
                lock (CacheGate)
                {
                    var slots = _cache!.slots.ToList();
                    foreach (var s in slotIds)
                    {
                        var mode = BindingJobs.Num(by[$"mode{s}"]);
                        var target = BindingJobs.Num(by[$"val{s}"]);
                        var opts = BindingJobs.Options(by[$"list{s}"].Raw).Select(o => new Opt(o.Label, o.Value)).ToList();
                        if (mode == 34 && opts.Count > 1) _opponents = opts;
                        if (mode == 35 && opts.Count > 1) _positions = opts;
                        var label = opts.FirstOrDefault(o => o.Value == target)?.Label ?? "";
                        result[s] = slots[s] = slots[s] with { Intensity = BindingJobs.Num(by[$"int{s}"]), Mode = mode, Target = target, TargetLabel = label };
                    }
                    _cache = _cache with { slots = slots, opponents = _opponents, positions = _positions };
                }
                return result;
            });
        }
        finally { job.Release(0); }
    }

    public sealed record ApplyDto(List<SlotState> slots, List<Opt> opponents, List<Opt> positions, List<string> errors);

    static async Task<object> Reset()
    {
        var state = (StateDto)await State();
        var reqs = state.slots.Where(s => s.Intensity != 0 || s.Mode != 0)
            .Select(s => new SetRequest { Slot = s.Slot, Intensity = 0, Mode = 0 }).ToList();
        return reqs.Count == 0 ? new ApplyDto(state.slots, state.opponents, state.positions, new List<string>()) : await Apply(reqs);
    }

    /// <summary>FM link markup: "\x01&lt;base64 link&gt;\x02Display Name\x01" -> "Display Name".</summary>
    static string CleanName(string s)
    {
        var i = s.LastIndexOf('\x02');
        if (i < 0) return s;
        var rest = s[(i + 1)..];
        var j = rest.IndexOf('\x01');
        return j < 0 ? rest : rest[..j];
    }
}
