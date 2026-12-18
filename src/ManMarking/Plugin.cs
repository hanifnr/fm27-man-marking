using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace ManMarking;

[BepInPlugin(Guid, Name, Version)]
public class Plugin : BasePlugin
{
    public const string Guid = "fm27.manmarking";
    public const string Name = "FM27 Man Marking";
    public const string Version = "1.1.0";
    /// <summary>FM versions this build was tested on (prefix match on Application.version).</summary>
    public static readonly string[] TestedFm = { "27.2." };

    internal static ManualLogSource Logger = null!;

    public override void Load()
    {
        Logger = Log;
        Logger.LogInfo($"{Name} {Version} loaded — hello from {Environment.OSVersion}");

        var pluginDir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location)!;

        // Debug switch (BepInEx/config/fm27.manmarking.cfg). Off = light hooks, no call logging, no scan.
        var verbose = Config.Bind("Debug", "VerboseSpy", false,
            "Log every UI->native interop call (huge log, slower). Only for reverse-engineering.").Value;

        // Windows (2026-12-16, sortitoutsi report): with only this plugin installed FM crashes right after the
        // first frame with 0xc0000005, and the last thing we did was detour GameInteropSubsystem.SetData
        // (DataKey struct + TypedValue, by value). Since 1.1.0 Windows installs a typed prefix only when the window
        // is first opened (onF7), confirmed working by a Windows tester on 2026-12-17.
        var hotkeyErr = Hotkey.Configure(Config.Bind("General", "Hotkey", Hotkey.Default,
            "Key that opens/closes the Man Marking window. Examples: Ctrl+M, F7, Ctrl+Shift+K. " +
            "Ctrl is the Control key on macOS too. A single letter without Ctrl also fires while you type in FM's search boxes.").Value);
        if (hotkeyErr != null) Logger.LogWarning(hotkeyErr);
        Logger.LogInfo($"Window hotkey: {Hotkey.Label}");

        var isWindows = OperatingSystem.IsWindows();
        var hookMode = Config.Bind("Debug", "SetDataHook", isWindows ? "onF7" : "startup",
            "How the mod hooks FM's SetData to capture your tactic (the window needs it). " +
            "startup = from launch (macOS default); onF7 = only once the Man Marking window is first opened, with a typed prefix " +
            "(Windows default; hooking at startup crashed FM on Windows); off = never.").Value.Trim().ToLowerInvariant();

        if (verbose)
        {
            // Stage 4 probe 1: list marking-related game types without touching game state.
            var interopDir = Path.Combine(Paths.BepInExRootPath, "interop");
            var scanFile = Path.Combine(pluginDir, "ManMarking-scan.txt");
            Task.Run(() =>
            {
                try { Logger.LogInfo($"Interop scan: {InteropScanner.Scan(interopDir, scanFile)} candidate types -> {scanFile}"); }
                catch (Exception e) { Logger.LogError($"Interop scan failed: {e}"); }
            });
        }

        // Leave a trace if something of ours ever takes the process down.
        var crashLog = Path.Combine(pluginDir, "ManMarking-crash.log");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { File.AppendAllText(crashLog, $"{DateTime.Now:u} unhandled (terminating={e.IsTerminating}):\n{e.ExceptionObject}\n\n"); } catch { }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try { File.AppendAllText(crashLog, $"{DateTime.Now:u} unobserved task:\n{e.Exception}\n\n"); } catch { }
            e.SetObserved();
        };

        // Normal mode: per-frame pump from our own MonoBehaviour, SetData hooked only until the tactic
        // is captured. Verbose mode additionally logs UI->native traffic (reverse-engineering only).
        try
        {
            var harmony = new Harmony(Guid);
            EventSpy.Install(harmony, Path.Combine(pluginDir, "ManMarking-events.log"), verbose);
            if (verbose) ChannelSpy.Install(harmony);
            else if (hookMode == "startup") TacticHook.Init(harmony, EventSpy.FindMethods("SetData"), typed: false, armNow: true);
            else if (hookMode == "onf7")
            {
                TacticHook.Init(harmony, EventSpy.FindMethods("SetData"), typed: true, armNow: false);
                Logger.LogInfo("SetData hook: typed prefix, installed when the Man Marking window is first opened");
            }
            else
            {
                TacticHook.Unsupported = true;
                Logger.LogWarning("SetData hook off ([Debug] SetDataHook). The window can't read your tactic.");
            }
            AddComponent<Ticker>();
        }
        catch (Exception e)
        {
            Logger.LogError($"EventSpy install failed: {e}");
        }

        // Stage 4 write test: commands from ManMarking-cmd.txt run on this (main) thread.
        var cmdFile = Path.Combine(pluginDir, "ManMarking-cmd.txt");
        CommandRunner.Start(cmdFile, Environment.CurrentManagedThreadId);
        Logger.LogInfo($"CommandRunner watching {cmdFile}");

        // Marking read/write service used by the in-game window (hotkey).
        try { Marking.Init(pluginDir); }
        catch (Exception e) { Logger.LogError($"Marking init failed: {e}"); }
    }
}
