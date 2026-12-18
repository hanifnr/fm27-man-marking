using System.Text;
using System.Text.RegularExpressions;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.UIElements;
using static ManMarking.Marking;

namespace ManMarking;

/// <summary>
/// Stage 6: Man Marking window inside FM (UI Toolkit). The hotkey (default Ctrl+M, see Hotkey) toggles it.
/// Input is polled from the Input System and hit-tested here (no generic UI Toolkit event callbacks,
/// which are fragile through IL2CPP interop). Shapes are plain absolutely-positioned elements; lines are
/// rotated thin boxes. Reads/writes go through Marking's State/Apply on a worker thread.
/// Main thread only, except the Task bodies.
/// </summary>
public static class InGamePanel
{
    // ---- layout constants (panel units)
    const float W = 340, H = 500, PAD = 18, R = 11;
    static readonly Dictionary<string, float> SideX = new() { ["L"] = .1f, ["CL"] = .3f, ["C"] = .5f, ["CR"] = .7f, ["R"] = .9f };
    static readonly Dictionary<string, float> OursY = new() { ["GK"] = 0.95f, ["D"] = 0.78f, ["WB"] = 0.70f, ["DM"] = 0.62f, ["M"] = 0.46f, ["AM"] = 0.38f, ["ST"] = 0.31f };   // match-like shape: lines interleave
    static readonly Dictionary<string, float> OppY = new() { ["GK"] = 0.05f, ["D"] = 0.22f, ["WB"] = 0.30f, ["DM"] = 0.38f, ["M"] = 0.54f, ["AM"] = 0.62f, ["ST"] = 0.72f };   // mirror of ours
    static readonly Dictionary<long, (string Role, string Side)> Base = new()
    {
        [1] = ("GK", "C"), [4] = ("D", "R"), [8] = ("D", "L"), [16] = ("D", "C"), [32] = ("WB", "R"), [64] = ("WB", "L"),
        [128] = ("DM", "C"), [256] = ("M", "R"), [512] = ("M", "L"), [1024] = ("M", "C"), [2048] = ("AM", "R"),
        [4096] = ("AM", "L"), [8192] = ("AM", "C"), [16384] = ("ST", "C"), [32768] = ("ST", "R"), [65536] = ("ST", "L"),
    };
    const long CL = 0x100000, CR = 0x200000;
    static readonly Color Ours = new(.30f, .61f, 1f), Opp = new(1f, .36f, .36f), Arrow = new(1f, .82f, .40f),
        Grass = new(.12f, .32f, .19f), Chalk = new(.18f, .48f, .28f), Bg = new(.07f, .09f, .12f, 1f), Muted = new(.6f, .65f, .7f),
        BtnBg = new(.11f, .14f, .17f), BtnLine = new(.25f, .3f, .36f), WinLine = new(.2f, .24f, .3f), RowLine = new(.16f, .19f, .24f),
        Warn = new(1f, .7f, .28f), Error = new(1f, .48f, .48f), Danger = new(1f, .7f, .7f), DangerArmed = new(.55f, .12f, .12f),
        OppName = new(1f, .82f, .82f), OurName = new(.84f, .9f, 1f);

    static VisualElement? _win, _pitch, _layer, _backdrop;
    static bool _closeOnRelease;
    static Label? _error, _warn, _warnHead;
    static VisualElement? _notice;   // big "open the Tactics screen" overlay on the pitch
    static VisualElement? _table;
    static StateDto? _state;
    static int _inflight;
    static float _nextSync;
    static bool _wasFocused = true;

    // drag / tap
    static (int Slot, Vector2 From, Vector2 Down)? _drag;
    static VisualElement? _dragLine;
    static (int Slot, float T) _lastTap = (-1, 0);
    static int _lastFrame = -1;
    static bool _prevLeft, _prevHotkey;
    static (long Opp, float T) _lastOppTap = (long.MinValue, 0);
    static (Opt O, Vector2 Down)? _oppPress;
    // our circles and opponents as drawn, for hit-testing
    static readonly List<(int Slot, Vector2 P)> _ourPts = new();
    static readonly List<(Opt O, Vector2 P)> _oppPts = new();

    public static string HostName = "ShortcutData";

    // ---------------------------------------------------------------- frame

    public static void Tick()
    {
        var frame = Time.frameCount;   // Pump runs from several hooks per frame
        if (frame == _lastFrame) return;
        _lastFrame = frame;

        var kb = UnityEngine.InputSystem.Keyboard.current;
        var hot = kb != null && Hotkey.IsDown(kb);
        if (hot && !_prevHotkey) EventSpy.Log($"# UI {Hotkey.Label}: " + Toggle());
        _prevHotkey = hot;
        // No periodic sync while FM is in the background (minimized: ticks drop to ~0/s, binding jobs pile up);
        // resync once when focus returns.
        var focused = Application.isFocused;
        if (focused && !_wasFocused) _nextSync = 0;
        if (!focused && _wasFocused) CancelGesture();   // alt-tab mid-drag must not "drop" on return
        _wasFocused = focused;
        if (_win == null) return;
        if (_resetArmedUntil > 0 && Time.realtimeSinceStartup > _resetArmedUntil) DisarmReset();

        PollMouse(kb);
        // Until the tactic is captured, check quickly so the panel fills in right after the Tactics screen opens.
        var waiting = PiBinding.Tactic == null && !PiBinding.HasCandidates;
        if (waiting != (_notice?.style.display.value == DisplayStyle.Flex)) { UpdateNotice(); if (!waiting) _nextSync = 0; }
        if (waiting) return;
        if (focused && Time.realtimeSinceStartup >= _nextSync && _inflight == 0 && _drag == null) Sync();
    }

    // ---------------------------------------------------------------- show / hide

    static List<UIDocument> Documents()
    {
        var list = new List<UIDocument>();
        foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<UIDocument>()))
        {
            var d = o.TryCast<UIDocument>();
            if (d != null) list.Add(d);
        }
        return list;
    }

    public static string Probe()
    {
        var sb = new StringBuilder();
        foreach (var d in Documents())
        {
            var root = d.rootVisualElement;
            sb.AppendLine($"- go={d.gameObject.name} active={d.gameObject.activeInHierarchy} sort={d.sortingOrder} " +
                          $"panelSettings={(d.panelSettings != null ? d.panelSettings.name : "null")} children={root?.childCount}");
        }
        return sb.ToString();
    }

    public static string Toggle()
    {
        if (_win != null) { Hide(); return "hidden"; }
        var doc = Documents().FirstOrDefault(d => d.gameObject.name == HostName && d.rootVisualElement?.panel != null);
        if (doc == null) return $"host {HostName} not found";
        TacticHook.ArmIfLazy();
        Build(doc.rootVisualElement);
        _nextSync = 0;
        return $"shown on {HostName}";
    }

    public static string SetHost(string name)
    {
        HostName = name;
        if (_win == null) return $"host = {name}";
        Hide();
        return Toggle();
    }

    static void CancelGesture()
    {
        _dragLine?.RemoveFromHierarchy();
        _dragLine = null;
        _drag = null;
        _oppPress = null;
        _prevLeft = false;
    }

    static void Hide()
    {
        _win?.RemoveFromHierarchy();
        _backdrop?.RemoveFromHierarchy();
        _win = _pitch = _layer = _backdrop = _notice = null;
        _closeOnRelease = false;
        _drag = null;
    }

    // ---------------------------------------------------------------- element helpers

    static VisualElement Box(float x, float y, float w, float h, Color? bg = null, VisualElement? parent = null)
    {
        var e = new VisualElement();
        e.style.position = new StyleEnum<Position>(Position.Absolute);
        e.style.left = new StyleLength(x);
        e.style.top = new StyleLength(y);
        e.style.width = new StyleLength(w);
        e.style.height = new StyleLength(h);
        if (bg is { } c) e.style.backgroundColor = new StyleColor(c);
        e.pickingMode = PickingMode.Ignore;
        parent?.Add(e);
        return e;
    }

    static void Border(VisualElement e, Color c, float width = 1, float radius = 0)
    {
        e.style.borderTopWidth = e.style.borderBottomWidth = e.style.borderLeftWidth = e.style.borderRightWidth = new StyleFloat(width);
        e.style.borderTopColor = e.style.borderBottomColor = e.style.borderLeftColor = e.style.borderRightColor = new StyleColor(c);
        if (radius > 0)
            e.style.borderTopLeftRadius = e.style.borderTopRightRadius =
                e.style.borderBottomLeftRadius = e.style.borderBottomRightRadius = new StyleLength(radius);
    }

    static Label Text(string s, float x, float y, float w, float size, Color c, VisualElement parent, TextAnchor align = TextAnchor.MiddleCenter)
    {
        var l = new Label(s);
        l.style.position = new StyleEnum<Position>(Position.Absolute);
        l.style.left = new StyleLength(x);
        l.style.top = new StyleLength(y);
        l.style.width = new StyleLength(w);
        l.style.fontSize = new StyleLength(size);
        l.style.color = new StyleColor(c);
        l.style.unityTextAlign = new StyleEnum<TextAnchor>(align);
        l.style.paddingLeft = l.style.paddingRight = l.style.paddingTop = l.style.paddingBottom = new StyleLength(0f);
        l.style.marginLeft = l.style.marginRight = l.style.marginTop = l.style.marginBottom = new StyleLength(0f);
        l.pickingMode = PickingMode.Ignore;
        parent.Add(l);
        return l;
    }

    /// <summary>A straight line as a thin box rotated about its centre.</summary>
    static VisualElement Line(Vector2 a, Vector2 b, Color c, float width, VisualElement parent)
    {
        var len = Vector2.Distance(a, b);
        var mid = (a + b) / 2;
        var e = Box(mid.x - len / 2, mid.y - width / 2, len, width, c, parent);
        var deg = Mathf.Atan2(b.y - a.y, b.x - a.x) * Mathf.Rad2Deg;
        e.style.rotate = new StyleRotate(new Rotate(new Angle(deg, AngleUnit.Degree)));
        return e;
    }

    /// <summary>
    /// Arrow from a to b. Straight when the way is clear; otherwise a quadratic curve bent just enough
    /// (trying both sides, growing offsets) to pass around the other players' circles.
    /// </summary>
    static void ArrowLine(Vector2 a, Vector2 b, bool dashed, VisualElement parent, IReadOnlyList<Vector2> obstacles)
    {
        var pts = CurvePoints(a, b, obstacles);
        // trim the ends so the arrow starts/stops at the circles' edges
        pts = pts.Where(q => Vector2.Distance(q, a) > R + 2 && Vector2.Distance(q, b) > R + 2).ToList();
        if (pts.Count < 2)
        {
            // circles almost touching (e.g. an opponent slid next to the player marking them): no curve
            // sample is left between them, so draw a short straight arrow edge to edge instead of nothing
            var u = (b - a).normalized;
            var s0 = a + u * (R + 1);
            var s1 = b - u * (R + 1);
            if (Vector2.Dot(s1 - s0, u) < 2) return;
            // Short dashes so Mark Position (dashed) stays distinguishable from Mark Player (solid).
            var len = Vector2.Distance(s0, s1);
            var n = Mathf.Max(2, Mathf.RoundToInt(len / 3f) / 2 * 2);   // even segment count: ends on a dash
            pts = Enumerable.Range(0, n + 1).Select(i => Vector2.Lerp(s0, s1, i / (float)n)).ToList();
        }
        var end = pts[^1];
        var dir = (end - pts[^2]).normalized;
        var heads = new[] { 1f, -1f }.Select(sgn =>
        {
            var ang = Mathf.Atan2(dir.y, dir.x) + sgn * 2.6f;
            return end + new Vector2(Mathf.Cos(ang), Mathf.Sin(ang)) * 8;
        }).ToArray();
        var path = pts.ToArray();

        // Stroke the whole arrow as one vector path. Rotated boxes per piece left notches at every bend of a
        // curve, so a solid curved arrow looked like a solid line over a dashed one (2026-12-11).
        var canvas = Box(0, 0, W, H, null, parent);
        canvas.generateVisualContent = (Il2CppSystem.Action<MeshGenerationContext>)(Action<MeshGenerationContext>)(ctx =>
        {
            var g = ctx.painter2D;
            g.strokeColor = Arrow;
            g.lineWidth = 2;
            g.lineJoin = LineJoin.Round;
            g.lineCap = LineCap.Round;
            g.BeginPath();
            if (!dashed)
            {
                g.MoveTo(path[0]);
                for (int i = 1; i < path.Length; i++) g.LineTo(path[i]);
            }
            else
                for (int i = 1; i < path.Length; i += 2) { g.MoveTo(path[i - 1]); g.LineTo(path[i]); }
            g.MoveTo(heads[0]); g.LineTo(end); g.LineTo(heads[1]);
            g.Stroke();
        });
    }

    static List<Vector2> CurvePoints(Vector2 a, Vector2 b, IReadOnlyList<Vector2> obstacles)
    {
        var others = obstacles.Where(o => Vector2.Distance(o, a) > 1 && Vector2.Distance(o, b) > 1).ToList();
        var mid = (a + b) / 2;
        var dir = (b - a).normalized;
        var normal = new Vector2(-dir.y, dir.x);
        var steps = Mathf.Clamp((int)(Vector2.Distance(a, b) / 6), 8, 60);

        List<Vector2> Sample(float offset)
        {
            var c = mid + normal * offset * 2;   // control point; the curve's apex sits at half this offset
            var list = new List<Vector2>(steps + 1);
            for (int i = 0; i <= steps; i++)
            {
                var t = i / (float)steps;
                list.Add((1 - t) * (1 - t) * a + 2 * (1 - t) * t * c + t * t * b);
            }
            return list;
        }
        float Clearance(List<Vector2> curve) =>
            others.Count == 0 ? float.MaxValue : curve.Min(q => others.Min(o => Vector2.Distance(o, q)));

        // Bend outwards (towards the nearer touchline) first; inwards only if nothing outward is clear.
        var outward = Mathf.Sign(mid.x - W / 2) * (Mathf.Abs(normal.x) < .01f ? 1 : Mathf.Sign(normal.x));
        if (outward == 0) outward = 1;
        var mags = new[] { 30f, 45, 60, 78, 96 };
        var offsets = new[] { 0f }.Concat(mags.Select(m => m * outward)).Concat(mags.Select(m => -m * outward));

        List<Vector2>? best = null;
        var bestClear = float.MinValue;
        foreach (var off in offsets)
        {
            var curve = Sample(off);
            var clear = Clearance(curve);
            if (clear > 2 * R + 2) return curve;      // first (smallest bend) with comfortable room
            if (clear > bestClear) { bestClear = clear; best = curve; }
        }
        return best!;
    }

    // ---------------------------------------------------------------- build

    static void StyleButton(Button b, Color? text = null)
    {
        b.style.backgroundColor = new StyleColor(BtnBg);
        Border(b, BtnLine, 1, 6);
        b.style.color = new StyleColor(text ?? Color.white);
        b.style.fontSize = new StyleLength(13f);
        b.style.paddingLeft = b.style.paddingRight = new StyleLength(10f);
        b.style.paddingTop = b.style.paddingBottom = new StyleLength(4f);
    }

    const float SideW = 320, Header = 56, Margin = 24;

    static void Build(VisualElement root)
    {
        // Size from the host panel: pitch as tall as the screen allows, window centred.
        var rw = root.layout.width; var rh = root.layout.height;
        if (float.IsNaN(rw) || rw < 100) { rw = root.worldBound.width; rh = root.worldBound.height; }
        var kH = (rh * 0.94f - Header - Margin) / H;
        var kW = (rw * 0.96f - 3 * Margin - SideW) / W;   // narrow screens: keep the side column on screen
        var k = Mathf.Clamp(Mathf.Min(kH, kW), 0.8f, 3f);
        var winW = Margin + W * k + Margin + SideW + Margin;
        var winH = Header + H * k + Margin;
        var win = Box((rw - winW) / 2, (rh - winH) / 2, winW, winH, Bg);
        win.pickingMode = PickingMode.Position;   // swallow clicks so FM underneath doesn't get them
        Border(win, WinLine, 1, 10);

        var title = Text("Man marking", Margin, 16, 300, 18, Color.white, win, TextAnchor.MiddleLeft);
        title.style.unityFontStyleAndWeight = new StyleEnum<FontStyle>(FontStyle.Bold);
        Text($"{Hotkey.Label} to open / close", Margin + 140, 19, 260, 12, Muted, win, TextAnchor.MiddleLeft);

        // Close: a drawn cross, not a letter "X".
        var close = new Button();
        close.text = "";
        StyleButton(close);
        close.style.width = close.style.height = new StyleLength(30f);
        close.style.paddingLeft = close.style.paddingRight = close.style.paddingTop = close.style.paddingBottom = new StyleLength(0f);
        var cross = new VisualElement();
        cross.style.flexGrow = 1;
        cross.pickingMode = PickingMode.Ignore;
        cross.generateVisualContent = (Il2CppSystem.Action<MeshGenerationContext>)(Action<MeshGenerationContext>)(ctx =>
        {
            var g = ctx.painter2D;
            g.strokeColor = Color.white;
            g.lineWidth = 2;
            g.lineCap = LineCap.Round;
            g.BeginPath();
            g.MoveTo(new Vector2(9, 9)); g.LineTo(new Vector2(19, 19));
            g.MoveTo(new Vector2(19, 9)); g.LineTo(new Vector2(9, 19));
            g.Stroke();
        });
        close.Add(cross);
        close.style.position = new StyleEnum<Position>(Position.Absolute);
        close.style.right = new StyleLength(14f);
        close.style.top = new StyleLength(12f);
        close.add_clicked((Il2CppSystem.Action)(Action)(() => Hide()));
        win.Add(close);

        // Pitch drawn in 340x500 units and scaled up; WorldToLocal undoes the scale for hit-testing.
        _pitch = Box(Margin, Header, W, H, Grass, win);
        _pitch.style.transformOrigin = new StyleTransformOrigin(new TransformOrigin(new Length(0f), new Length(0f), 0f));
        _pitch.style.scale = new StyleScale(new Scale(new Vector3(k, k, 1f)));
        Border(_pitch, Chalk, 1, 8);
        var p = _pitch;
        Line(new Vector2(0, H / 2), new Vector2(W, H / 2), Chalk, 1, p);
        Border(Box(W / 2 - 40, H / 2 - 40, 80, 80, null, p), Chalk, 1, 40);
        Border(Box(W / 2 - 70, 0, 140, 60, null, p), Chalk, 1);
        Border(Box(W / 2 - 70, H - 60, 140, 60, null, p), Chalk, 1);
        _layer = Box(0, 0, W, H, null, p);

        // Overlay over the (unscaled) pitch area until FM's tactic has been captured.
        _notice = Box(Margin, Header, W * k, H * k, new Color(0, 0, 0, .6f), win);
        _notice.style.justifyContent = new StyleEnum<Justify>(Justify.Center);
        _notice.style.alignItems = new StyleEnum<Align>(Align.Center);
        var nt = Para(8, 22, Color.white, _notice);
        nt.text = TacticHook.Unsupported ? "Can't read your tactic" : "Open FM's Tactics screen to sync";
        nt.style.unityTextAlign = new StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
        var ns = Para(0, 14, Muted, _notice);
        ns.text = TacticHook.Unsupported
            ? "SetDataHook is off in fm27.manmarking.cfg. Nothing is changed in your game."
            : TacticHook.Lazy
                ? "Already on Tactics? Switch to another screen and back once. The panel fills in by itself."
                : "During a match, use the match's Tactics screen. The panel fills in by itself.";
        ns.style.unityTextAlign = new StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
        UpdateNotice();

        // Side column: instructions, warnings, how-to, reset.
        var sx = Margin + W * k + Margin;
        var side = Box(sx, Header, SideW, H * k, null, win);
        Heading("Instructions", 0, side);
        _table = new VisualElement();
        _table.style.marginBottom = new StyleLength(26f);
        _table.pickingMode = PickingMode.Ignore;
        side.Add(_table);
        Heading("Warnings", 0, side, out var warnHead);
        _warnHead = warnHead;
        _warn = Para(0, 13, Warn, side);
        _error = Para(0, 13, Error, side);

        var help = Box(0, H * k - 190, SideW, 150, null, side);
        Heading("How to", 0, help);
        var y = 26f;
        foreach (var (gesture, action) in new[]
        {
            ("Drag to opponent", "Mark Position"),
            ("Shift + drag to opponent", "Mark Player"),
            ("Drag away from everyone", "Unmark"),
            ("Double-click our player", "Tighter on / off"),
            ("Double-click opponent", "Position / Player"),
        })
        {
            Text(gesture, 0, y, 190, 12, Muted, help, TextAnchor.MiddleLeft);
            Text(action, 190, y, SideW - 190, 12, Color.white, help, TextAnchor.MiddleLeft);
            y += 22;
        }

        var reset = new Button();
        reset.text = "Reset all";
        StyleButton(reset, Danger);
        _reset = reset;
        _resetArmedUntil = 0;
        reset.style.position = new StyleEnum<Position>(Position.Absolute);
        reset.style.left = new StyleLength(0f);
        reset.style.bottom = new StyleLength(0f);
        reset.style.marginLeft = new StyleLength(0f);
        reset.add_clicked((Il2CppSystem.Action)(Action)ResetAllClicked);
        side.Add(reset);

        // Transparent full-screen backdrop under the window: eats clicks outside it so they never reach FM.
        _backdrop?.RemoveFromHierarchy();
        _backdrop = Box(0, 0, rw, rh, new Color(0, 0, 0, 0));
        _backdrop.pickingMode = PickingMode.Position;
        root.Add(_backdrop);
        _backdrop.BringToFront();
        root.Add(win);
        win.BringToFront();
        _win = win;
        if (_state != null) Draw();
    }

    static void Heading(string text, float top, VisualElement parent) => Heading(text, top, parent, out _);

    static void Heading(string text, float top, VisualElement parent, out Label label)
    {
        label = new Label(text.ToUpperInvariant());
        label.style.fontSize = new StyleLength(11f);
        label.style.color = new StyleColor(Muted);
        label.style.marginTop = new StyleLength(top == 0 ? 0f : top);
        label.style.marginBottom = new StyleLength(6f);
        label.style.paddingLeft = new StyleLength(0f);
        label.pickingMode = PickingMode.Ignore;
        parent.Add(label);
    }

    /// <summary>Flowing, wrapping text block (not absolutely positioned) inside a column.</summary>
    static Label Para(float marginBottom, float size, Color c, VisualElement parent)
    {
        var l = new Label("");
        l.style.fontSize = new StyleLength(size);
        l.style.color = new StyleColor(c);
        l.style.whiteSpace = new StyleEnum<WhiteSpace>(WhiteSpace.Normal);
        l.style.marginBottom = new StyleLength(marginBottom);
        l.style.paddingLeft = new StyleLength(0f);
        l.pickingMode = PickingMode.Ignore;
        parent.Add(l);
        return l;
    }

    // ---------------------------------------------------------------- positions

    static (string Role, string Side)? Decode(long mask)
    {
        if (!Base.TryGetValue(mask & 0xFFFFF, out var b)) return null;
        var side = (mask & CL) != 0 ? "CL" : (mask & CR) != 0 ? "CR" : b.Side;
        return (b.Role, side);
    }

    // "Name (D (C))" in English, "Name (MO (E))" in Portuguese: any letters, FM's language.
    static readonly Regex LabelRx = new(@"\(([^()\s]+) \(([^()\s]+)\)\)\s*$");
    static readonly Regex PosRx = new(@"^\s*([^()\s]+) \(([^()\s]+)\)\s*$");
    static Dictionary<string, string> _roleMap = new(), _sideMap = new();
    static int _mapFrom = -1;

    /// <summary>
    /// Localized role/side abbreviations -> English, learned from FM's Mark Specific Position list (same values
    /// as <see cref="Positions"/>, labels in FM's language). English labels map onto themselves.
    /// </summary>
    static void LearnPositionLabels(List<Opt>? positions)
    {
        if (positions == null || positions.Count == _mapFrom) return;
        _mapFrom = positions.Count;
        var roles = new Dictionary<string, string>();
        var sides = new Dictionary<string, string>();
        foreach (var o in positions)
        {
            var en = Positions.FirstOrDefault(p => p.Value == o.Value).Label;
            if (en == null) continue;
            var (l, e) = (PosRx.Match(o.Label ?? ""), PosRx.Match(en));
            if (!l.Success || !e.Success) continue;
            roles.TryAdd(l.Groups[1].Value, e.Groups[1].Value);
            sides.TryAdd(l.Groups[2].Value, e.Groups[2].Value);
        }
        _roleMap = roles;
        _sideMap = sides;
    }

    static (string Role, string Side)? ParseLabel(string label)
    {
        var m = LabelRx.Match(label ?? "");
        if (!m.Success) return null;
        var (role, side) = (m.Groups[1].Value, m.Groups[2].Value);
        // FM's own list is authoritative (English maps onto itself); without it, use the label as is.
        if (_roleMap.TryGetValue(role, out var r)) role = r;
        if (_sideMap.TryGetValue(side, out var sd)) side = sd;
        return (role, side);
    }

    static string PosText((string Role, string Side)? p) => p is not { } v ? "?" : v.Role == "GK" ? "GK" : $"{v.Role} ({v.Side})";
    static string PersonName(string label) { var i = label.IndexOf(" (", StringComparison.Ordinal); return i < 0 ? label : label[..i]; }
    static string Short(string name) { var i = name.IndexOf(' '); return i < 0 ? name : name[(i + 1)..]; }

    static Vector2 Pt((string Role, string Side) p, bool opp)
    {
        var sx = SideX.TryGetValue(p.Side, out var v) ? v : .5f;
        var x = opp ? 1 - sx : sx;
        var y = (opp ? OppY : OursY).TryGetValue(p.Role, out var yy) ? yy : .5f;
        return new Vector2(PAD + x * (W - 2 * PAD), PAD + y * (H - 2 * PAD));
    }

    // FM's Mark Specific Position list (26 options).
    static readonly (long Value, string Label)[] Positions =
    {
        (0, "None"), (4, "D (R)"), (8, "D (L)"), (16, "D (C)"), (1048592, "D (CL)"), (2097168, "D (CR)"), (32, "WB (R)"), (64, "WB (L)"),
        (128, "DM (C)"), (1048704, "DM (CL)"), (2097280, "DM (CR)"), (256, "M (R)"), (512, "M (L)"), (1024, "M (C)"),
        (1049600, "M (CL)"), (2098176, "M (CR)"), (2048, "AM (R)"), (4096, "AM (L)"), (8192, "AM (C)"), (1056768, "AM (CL)"),
        (2105344, "AM (CR)"), (16384, "ST (C)"), (1064960, "ST (CL)"), (2113536, "ST (CR)"), (32768, "ST (R)"), (65536, "ST (L)"),
    };

    // ---------------------------------------------------------------- draw

    static void Draw()
    {
        if (_layer == null || _state == null) return;
        _layer.Clear();
        _ourPts.Clear();
        _oppPts.Clear();

        var ours = new List<(SlotState S, Vector2 P)>();
        foreach (var s in _state.slots)
            if (Decode(s.Position) is { } d) ours.Add((s, Spread(ours.Select(o => o.P), Pt(d, false))));
        LearnPositionLabels(_state.positions);
        var opps = new List<(Opt O, Vector2 P)>();
        foreach (var o in _state.opponents.Where(o => o.Value >= 0))
            if (ParseLabel(o.Label) is { } d) opps.Add((o, Spread(opps.Select(x => x.P), Pt(d, true))));

        // opponents standing on one of ours: slide to the roomiest nearby spot
        for (int i = 0; i < opps.Count; i++)
        {
            var o = opps[i];
            if (!ours.Any(u => Vector2.Distance(u.P, o.P) < 30)) continue;
            var others = ours.Select(u => u.P).Concat(opps.Where((_, j) => j != i).Select(x => x.P)).ToList();
            float Room(Vector2 v) => v.x < PAD || v.x > W - PAD ? -1 : others.Min(q => Vector2.Distance(q, v));
            var best = new[] { new Vector2(42, 0), new Vector2(-42, 0), new Vector2(30, 30), new Vector2(-30, 30) }
                .Select(d => o.P + d).OrderByDescending(v => Room(v) >= 28 ? 1000 - Vector2.Distance(v, o.P) : Room(v)).First();
            opps[i] = (o.O, best);
        }

        // arrows below circles; they bend around players they don't belong to
        var obstacles = ours.Select(o => o.P).Concat(opps.Select(o => o.P)).ToList();
        foreach (var (s, p) in ours)
        {
            Vector2? to = null;
            if (s.Mode == 34) to = opps.FirstOrDefault(o => o.O.Value == s.Target).O != null ? opps.First(o => o.O.Value == s.Target).P : null;
            if (s.Mode == 35 && s.Target > 0 && Decode(s.Target) is { } d)
            {
                var at = opps.Where(o => PosText(ParseLabel(o.O.Label)) == PosText(d)).Select(o => (Vector2?)o.P).FirstOrDefault();
                to = at ?? Pt(d, true);
            }
            if (to is { } t) ArrowLine(p, t, s.Mode == 35, _layer, obstacles);
        }

        // Name boxes (approximate text width at 9 units) so an opponent's name can dodge ours and every circle.
        Rect NameBox(string s, Vector2 p, bool below) { var w = Mathf.Min(90, 5.2f * s.Length + 4); return new Rect(p.x - w / 2, below ? p.y + R + 2 : p.y - R - 14, w, 12); }
        var taken = ours.Select(u => NameBox(Short(u.S.Name), u.P, true))
            .Concat(obstacles.Select(q => new Rect(q.x - R, q.y - R, 2 * R, 2 * R))).ToList();
        foreach (var (o, p) in opps)
        {
            var c = Box(p.x - R, p.y - R, 2 * R, 2 * R, Opp, _layer);
            Border(c, Opp, 0, R);
            var name = Short(PersonName(o.Label));
            var below = ParseLabel(o.Label) is { } home && p.y > Pt(home, true).y + 1;
            bool Clashes(bool b) { var r = NameBox(name, p, b); return taken.Any(t => t.Overlaps(r)); }
            if (Clashes(below) && !Clashes(!below)) below = !below;
            taken.Add(NameBox(name, p, below));
            Text(name, p.x - 45, below ? p.y + R + 2 : p.y - R - 14, 90, 9, OppName, _layer);
            _oppPts.Add((o, p));
        }
        foreach (var (s, p) in ours)
        {
            var c = Box(p.x - R, p.y - R, 2 * R, 2 * R, Ours, _layer);
            Border(c, s.Intensity == 33 ? Arrow : Ours, s.Intensity == 33 ? 2.5f : 0, R);
            Text(Short(s.Name), p.x - 45, p.y + R + 2, 90, 9, OurName, _layer);
            _ourPts.Add((s.Slot, p));
        }

        _dragLine = null;
        var warnings = Warnings().ToList();
        if (_warn != null) _warn.text = string.Join("\n", warnings);
        if (_warnHead != null) _warnHead.style.display = new StyleEnum<DisplayStyle>(warnings.Count > 0 ? DisplayStyle.Flex : DisplayStyle.None);
        FillTable();
    }

    // Instructions table: only players whose marking isn't standard.
    static readonly float[] Cols = { 110, 140, 70 };

    static void FillTable()
    {
        if (_table == null || _state == null) return;
        _table.Clear();
        var rows = _state.slots.Where(s => s.Position != 0 && (s.Intensity != 0 || s.Mode != 0)).ToList();
        if (rows.Count == 0) { Row(_table, Muted, 13, "No marking instructions."); return; }
        Row(_table, Muted, 11, "PLAYER", "MARKS", "MARKING");
        foreach (var s in rows)
        {
            var marks = s.Mode switch
            {
                34 => s.TargetLabel.Length > 0 ? PersonName(s.TargetLabel) : "Player (none)",
                35 => s.TargetLabel.Length > 0 ? "Position " + s.TargetLabel : "Position (none)",
                _ => "-",
            };
            Row(_table, Color.white, 13, Short(s.Name), marks, s.Intensity == 33 ? "Tighter" : "Standard");
        }
    }

    static void Row(VisualElement parent, Color c, float size, params string[] cells)
    {
        var row = new VisualElement();
        row.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
        row.style.paddingTop = row.style.paddingBottom = new StyleLength(3f);
        row.style.borderBottomWidth = new StyleFloat(1f);
        row.style.borderBottomColor = new StyleColor(RowLine);
        row.pickingMode = PickingMode.Ignore;
        for (int i = 0; i < cells.Length; i++)
        {
            var l = new Label(cells[i]);
            l.style.width = new StyleLength(cells.Length == 1 ? SideW : Cols[i]);
            l.style.fontSize = new StyleLength(size);
            l.style.color = new StyleColor(i == 2 && cells[i] == "Tighter" ? Arrow : c);
            l.style.overflow = new StyleEnum<Overflow>(Overflow.Hidden);
            l.style.paddingLeft = l.style.marginLeft = new StyleLength(0f);
            l.pickingMode = PickingMode.Ignore;
            row.Add(l);
        }
        parent.Add(row);
    }

    static Vector2 Spread(IEnumerable<Vector2> taken, Vector2 p)
    {
        var n = taken.Count(q => Vector2.Distance(q, p) < 1);
        return n == 0 ? p : p + new Vector2(n * 22, 0);
    }

    /// <summary>Set at startup when FM's version isn't one this build was tested on.</summary>
    public static string? VersionWarning;

    static IEnumerable<string> Warnings()
    {
        if (VersionWarning != null) yield return VersionWarning;
        if (_state == null) yield break;
        foreach (var g in _state.slots.Where(s => s.Position != 0 && s.Mode == 34 && s.Target >= 0).GroupBy(s => s.Target).Where(g => g.Count() > 1))
            yield return $"{PersonName(_state.opponents.FirstOrDefault(o => o.Value == g.Key)?.Label ?? g.Key.ToString())} is marked by {g.Count()} players";
        foreach (var s in _state.slots.Where(s => s.Position != 0))
        {
            if (s.Mode == 34 && s.Target < 0) yield return $"{s.Name}: Mark Player without a target";
            if (s.Mode == 35 && s.Target <= 0) yield return $"{s.Name}: Mark Position without a target";
            if (s.Mode == 35 && s.Target > 0)
            {
                var want = PosText(Decode(s.Target));
                if (!_state.opponents.Any(o => PosText(ParseLabel(o.Label)) == want))
                    yield return $"{s.Name} marks {want}, but no opponent plays there";
            }
        }
    }

    // ---------------------------------------------------------------- input

    static Vector2? PitchMouse()
    {
        var mouse = UnityEngine.InputSystem.Mouse.current;
        if (mouse == null || _pitch?.panel == null) return null;
        var sp = mouse.position.ReadValue();
        var panelPos = RuntimePanelUtils.ScreenToPanel(_pitch.panel, new Vector2(sp.x, Screen.height - sp.y));
        return _pitch.WorldToLocal(panelPos);
    }

    static void PollMouse(UnityEngine.InputSystem.Keyboard? kb)
    {
        var mouse = UnityEngine.InputSystem.Mouse.current;
        if (mouse == null || _layer == null || _state == null) return;
        var pressed = mouse.leftButton.isPressed;
        var justPressed = pressed && !_prevLeft;
        _prevLeft = pressed;

        // click outside the window (on the backdrop) closes it; not while a drag is in progress
        if (justPressed && _drag == null && _win?.panel != null)
        {
            var sp = mouse.position.ReadValue();
            var pp = RuntimePanelUtils.ScreenToPanel(_win.panel, new Vector2(sp.x, Screen.height - sp.y));
            if (!_win.worldBound.Contains(pp)) _closeOnRelease = true;
        }
        // close on release, so the backdrop is still there for the whole click (press + release)
        if (_closeOnRelease) { if (!pressed) Hide(); return; }

        if (justPressed && PitchMouse() is { } down)
        {
            if (HitOurs(down) is { } slot) _drag = (slot, _ourPts.First(o => o.Slot == slot).P, down);
            else if (HitOpp(down, R + 3) is { } opp) _oppPress = (opp, down);
        }

        // double-click an opponent: whoever marks him switches Mark Position <-> Mark Player
        if (_oppPress is { } op && !pressed)
        {
            _oppPress = null;
            var up = PitchMouse() ?? op.Down;
            if (Vector2.Distance(up, op.Down) < 5)
            {
                var now = Time.realtimeSinceStartup;
                if (_lastOppTap.Opp == op.O.Value && now - _lastOppTap.T < .4f) { _lastOppTap = (long.MinValue, 0); ToggleMarkMode(op.O); }
                else _lastOppTap = (op.O.Value, now);
            }
        }
        if (_drag is not { } d) return;

        var cur = PitchMouse() ?? d.Down;
        if (pressed)
        {
            _dragLine?.RemoveFromHierarchy();
            if (Vector2.Distance(cur, d.Down) > 4) _dragLine = Line(d.From, cur, Color.white, 2, _layer);
            return;
        }

        // released
        _dragLine?.RemoveFromHierarchy();
        _dragLine = null;
        _drag = null;
        if (Vector2.Distance(cur, d.Down) < 5)
        {
            var now = Time.realtimeSinceStartup;
            if (_lastTap.Slot == d.Slot && now - _lastTap.T < .4f) { _lastTap = (-1, 0); Write(new SetRequest { Slot = d.Slot, Intensity = _state.slots[d.Slot].Intensity == 33 ? 0 : 33 }); }
            else _lastTap = (d.Slot, now);
            return;
        }
        var target = HitOpp(cur, 20);
        if (target == null)
        {
            // dropped well away from every opponent: remove the marking target (Tighter is kept)
            var clear = _oppPts.All(o => Vector2.Distance(o.P, cur) > 40);
            if (!clear) Note("Dropped between opponents: drop onto an opponent to mark them, or well away from everyone to unmark.");
            else if (_state.slots[d.Slot].Mode != 0) Write(new SetRequest { Slot = d.Slot, Mode = 0 });
            return;
        }
        var shift = kb != null && kb.shiftKey.isPressed;
        var slotState = _state.slots[d.Slot];
        if (!shift)
        {
            var want = PosText(ParseLabel(target.Label));
            var pos = Positions.FirstOrDefault(x => x.Label == want);
            if (pos.Label != null) { Write(new SetRequest { Slot = d.Slot, Mode = 35, Target = pos.Value }); return; }
            ShowError($"Position {want} is not in FM's list; using Mark Player");
        }
        Write(new SetRequest { Slot = d.Slot, Mode = 34, Target = target.Value });
    }

    static int? HitOurs(Vector2 p) =>
        _ourPts.Where(o => Vector2.Distance(o.P, p) <= R + 3).Select(o => (int?)o.Slot).FirstOrDefault();

    static Opt? HitOpp(Vector2 p, float within) =>
        _oppPts.Where(o => Vector2.Distance(o.P, p) < within).OrderBy(o => Vector2.Distance(o.P, p)).Select(o => o.O).FirstOrDefault();

    static void ToggleMarkMode(Opt opp)
    {
        if (_state == null) return;
        var oppPos = PosText(ParseLabel(opp.Label));
        var posValue = Positions.FirstOrDefault(x => x.Label == oppPos);
        var markers = _state.slots.Where(s => (s.Mode == 34 && s.Target == opp.Value)
                                           || (s.Mode == 35 && s.Target > 0 && PosText(Decode(s.Target)) == oppPos)).ToList();
        if (markers.Count == 0) { ShowError($"Nobody marks {PersonName(opp.Label)}"); return; }
        foreach (var s in markers)
        {
            if (s.Mode == 34 && posValue.Label != null) Write(new SetRequest { Slot = s.Slot, Mode = 35, Target = posValue.Value });
            else if (s.Mode == 35) Write(new SetRequest { Slot = s.Slot, Mode = 34, Target = opp.Value });
        }
    }

    // ---------------------------------------------------------------- data

    static void ShowError(string s)
    {
        if (_error == null) return;
        _error.style.color = new StyleColor(Error);
        _error.text = s;
    }

    /// <summary>Neutral hint in the error slot (not a failure), cleared by the next sync like errors.</summary>
    static void Note(string s)
    {
        if (_error == null) return;
        _error.style.color = new StyleColor(Muted);
        _error.text = s;
    }

    static void UpdateNotice()
    {
        if (_notice == null) return;
        var waiting = PiBinding.Tactic == null && !PiBinding.HasCandidates;
        _notice.style.display = new StyleEnum<DisplayStyle>(waiting ? DisplayStyle.Flex : DisplayStyle.None);
        if (waiting) ShowError("");
    }

    /// <summary>Optimistic: redraw at once, write in the background; only the last answer replaces the view.</summary>
    static void Write(SetRequest r)
    {
        if (_state != null)
        {
            var slots = _state.slots.ToList();
            var s = slots[r.Slot];
            if (r.Mode == null) slots[r.Slot] = s with { Intensity = r.Intensity ?? s.Intensity };
            else
            {
                var label = r.Mode == 34 ? _state.opponents.FirstOrDefault(o => o.Value == r.Target)?.Label ?? ""
                    : r.Mode == 35 ? Positions.FirstOrDefault(p => p.Value == r.Target).Label ?? "" : "";
                slots[r.Slot] = s with { Intensity = r.Intensity ?? s.Intensity, Mode = r.Mode.Value, Target = r.Target ?? -1, TargetLabel = label };
            }
            _state = _state with { slots = slots };
            Draw();
        }
        _inflight++;
        Task.Run(async () =>
        {
            string? err = null;
            ApplyDto? res = null;
            try { res = await ApplyOne(r); if (res.errors.Count > 0) err = string.Join("; ", res.errors); }
            catch (Exception e) { err = e.GetBaseException().Message; }
            await MainThread.Run(() =>
            {
                _inflight--;
                if (err != null) ShowError($"{_state?.slots[r.Slot].Name}: {err}");
                else ShowError("");
                if (_inflight == 0)
                {
                    if (res != null) _state = new StateDto(res.slots, res.opponents, res.positions);
                    if (err != null) _nextSync = 0; else Draw();
                }
            }, Timeout.InfiniteTimeSpan);
        });
    }

    static Button? _reset;
    static float _resetArmedUntil;

    /// <summary>First click arms (3 s), second click clears: Reset all wipes every slot's marking and has no undo.</summary>
    static void ResetAllClicked()
    {
        var now = Time.realtimeSinceStartup;
        if (now > _resetArmedUntil)
        {
            _resetArmedUntil = now + 3;
            if (_reset != null)
            {
                _reset.text = "Click again to clear all marking";
                _reset.style.backgroundColor = new StyleColor(DangerArmed);
            }
            return;
        }
        DisarmReset();
        _inflight++;
        Task.Run(async () =>
        {
            string? err = null;
            try { await ResetAll(); } catch (Exception e) { err = e.GetBaseException().Message; }
            await MainThread.Run(() => { _inflight--; ShowError(err ?? ""); _nextSync = 0; }, Timeout.InfiniteTimeSpan);
        });
    }

    static void DisarmReset()
    {
        _resetArmedUntil = 0;
        if (_reset == null) return;
        _reset.text = "Reset all";
        _reset.style.backgroundColor = new StyleColor(BtnBg);
    }

    static void Sync()
    {
        _nextSync = Time.realtimeSinceStartup + 10;
        _inflight++;
        Task.Run(async () =>
        {
            StateDto? st = null;
            string? err = null;
            try { st = await GetState(); } catch (Exception e) { err = e.GetBaseException().Message; }
            await MainThread.Run(() =>
            {
                _inflight--;
                if (st != null && _inflight == 0 && _drag == null) { _state = st; Draw(); }
                if (err != null && PiBinding.Tactic != null) ShowError("Cannot read FM: " + err);
            }, Timeout.InfiniteTimeSpan);
        });
    }
}
