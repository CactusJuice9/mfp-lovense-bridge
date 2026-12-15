using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

// Self-tests for the LovenseOSR plugin's logic. Exit code 0 = all passed.
internal static class Program
{
    private static int _passed, _failed;

    private static int Main()
    {
        Run("Engine: GetToys format", EngineGetToys);
        Run("Engine: Function levels, timeSec, stopPrevious", EngineFunction);
        Run("Engine: Function loopRunningSec/loopPauseSec", EngineLoops);
        Run("Engine: All + named functions", EngineAll);
        Run("Engine: Stroke range + Thrusting", EngineStroke);
        Run("Engine: Pattern", EnginePattern);
        Run("Engine: Preset", EnginePreset);
        Run("Engine: Position stream", EnginePosition);
        Run("Engine: PatternV2 setup/play/stop", EnginePatternV2);
        Run("Engine: Stop + unknown command", EngineStopUnknown);
        Run("Engine: legacy Lovense Connect URLs", EngineLegacy);
        Run("Motion: speed follows intensity, stays in range", MotionSpeed);
        Run("Motion: idle return + vibrate axis", MotionIdle);
        Run("Motion: invert + user range", MotionInvert);
        Run("Motion: position mode passes positions through", MotionPosition);
        Run("Engine: Vibrate1/Vibrate2 drive separate motors (Edge)", EngineMotors);
        Run("Motion: routing - motors to V0/V1, thrusting strokes", MotionRouting);
        Run("Motion: Depth sets stroke length, speed from Thrusting", MotionDepth);
        Run("Motion: vibration only - stroke axis untouched", MotionVibrateOnly);
        Run("Motion: channel routed to the stroke axis is ignored", MotionConflict);
        Run("HTTP: game-like requests over keep-alive", HttpRequests).Wait();
        Run("HTTP: chunked body, CORS preflight, legacy GET", HttpOddRequests).Wait();
        Run("HTTPS: self-signed TLS works for a lenient client", () => HttpsRequests(false)).Wait();
        Run("HTTPS: Wine / Proton fallback certificate works too", () => HttpsRequests(true)).Wait();
        Run("HTTP: port in use is reported and can be retried", PortInUse);
        Run("Panel: Position colour = opposite hue of the theme colour", AccentColor);
        Run("XAML: settings panel parses", XamlParses);
        Run("MFP's own plugin compiler accepts LovenseOSR.cs", MfpCompiler);
        Run("Panel: tells the user which IP and port to enter", ConnectInfoText);
        Run("Settings: toy name becomes the Toy dropdown; old default routes take the new ones", SettingsUpgrade);
        Run("Settings: v3 - default ports cleared, vibration axis becomes routes", SettingsUpgradeV3);
        Run("Panel: port box - empty = default, typed port kept, junk rejected", PortText);
        Run("Motion: Position line can go to another axis or Off", MotionPositionAxis);
        Run("Panel: live bar level - clamped, tiny changes skipped, zero always shown", BarLevel);
        Run("Settings: routes, stroke axis and ports survive save + load", SettingsRoundTrip);
        Run("Header: starts with the #:plugin line MFP 1.34.7 requires", PluginHeader);

        Console.WriteLine();
        Console.WriteLine($"{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ harness
    private static void Run(string name, Action test)
    {
        try { test(); _passed++; Console.WriteLine($"PASS  {name}"); }
        catch (Exception e) { _failed++; Console.WriteLine($"FAIL  {name}\n      {e.Message}"); }
    }

    private static async Task Run(string name, Func<Task> test)
    {
        try { await test(); _passed++; Console.WriteLine($"PASS  {name}"); }
        catch (Exception e) { _failed++; Console.WriteLine($"FAIL  {name}\n      {e.GetType().Name}: {e.Message}"); }
    }

    private static void Check(bool ok, string what) { if (!ok) throw new Exception(what); }
    private static void Near(double a, double b, string what, double eps = 1e-6) => Check(Math.Abs(a - b) <= eps, $"{what}: expected {b}, got {a}");

    // MFP 1.34.7 silently ignores a .cs file in Plugins\ unless its header has a `#:plugin` line
    // (followed by optional #:name/#:version/#:author/#:description/#:url and #:reference lines).
    private static void PluginHeader()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "LovenseOSR.cs");
        var header = File.ReadLines(file).TakeWhile(l => l.TrimStart().StartsWith("#:")).Select(l => l.Trim()).ToList();
        Check(header.Contains("#:plugin"), "no '#:plugin' line in the header - MFP 1.34.7 would not load the plugin");
        Check(header.Any(l => l.StartsWith("#:reference ")), "#:reference lines must be part of the header");
    }

    private static void ConnectInfoText()
    {
        var (info, shortInfo) = LovenseOSRPlugin.FormatConnectInfo(20010, 30010, new List<string>());
        Check(info.Contains("IP 127.0.0.1") && info.Contains("Port 20010") && info.Contains("port 30010"), "local: " + info);
        Check(shortInfo == "Game: 127.0.0.1 : 20010", "short: " + shortInfo);
        (info, _) = LovenseOSRPlugin.FormatConnectInfo(0, 30010, new List<string>());
        Check(info.Contains("Port 30010") && info.Contains("HTTPS"), "https only: " + info);
        (info, _) = LovenseOSRPlugin.FormatConnectInfo(20010, 0, new List<string> { "192.168.1.20" });
        Check(info.Contains("IP 192.168.1.20   Port 20010") && !info.Contains("30010"), "lan: " + info);
        (info, shortInfo) = LovenseOSRPlugin.FormatConnectInfo(0, 0, new List<string>());
        Check(info.StartsWith("Not listening") && shortInfo == "Game: not listening", "none: " + info);
        Check(LovenseOSRPlugin.FormatConnectLine(20010, 30010, new List<string>()) == "IP 127.0.0.1    Port 20010    HTTPS 30010", "panel line");
        Check(LovenseOSRPlugin.FormatConnectLine(20010, 0, new List<string> { "192.168.1.20" }) == "IP 127.0.0.1    Port 20010    LAN IP 192.168.1.20", "panel line, LAN");
        Check(LovenseOSRPlugin.FormatConnectLine(0, 0, new List<string>()).StartsWith("Not listening"), "panel line, none");
    }

    private static void SettingsUpgrade()
    {
        var old = JObject.Parse("{\"ToyName\":\"lush\",\"HttpPort\":20010}");
        LovenseOSRPlugin.UpgradeSettings(old);
        Check((string)old["Toy"] == "all" && old["ToyName"] == null && (int)old["SettingsVersion"] == 5, "v1 lush -> old default -> All functions: " + old);
        var chosen = JObject.Parse("{\"ToyName\":\"lush\",\"SettingsVersion\":2}");
        LovenseOSRPlugin.UpgradeSettings(chosen);
        Check((string)chosen["Toy"] == "lush", "v2 lush is the user's choice: Lush toy");
        var other = JObject.Parse("{\"ToyName\":\"Nora\",\"SettingsVersion\":3}");
        LovenseOSRPlugin.UpgradeSettings(other);
        Check((string)other["Toy"] == "nora", "known toy name picks that toy");
        var unknown = JObject.Parse("{\"ToyName\":\"whatever\",\"SettingsVersion\":3}");
        LovenseOSRPlugin.UpgradeSettings(unknown);
        Check((string)unknown["Toy"] == "all", "unknown name -> All functions");
        var pro = JObject.Parse("{\"ToyName\":\"solace pro\",\"SettingsVersion\":3}");
        LovenseOSRPlugin.UpgradeSettings(pro);
        Check((string)pro["Toy"] == "all", "old default solace pro (which reported everything) -> All functions");
        var oldRoutes = JObject.Parse("{\"SettingsVersion\":4,\"Routes\":{\"Vibrate1\":\"Stroke\",\"Vibrate2\":\"Like motor 1\",\"Vibrate3\":\"Like motor 1\",\"Rotate\":\"Stroke\",\"Thrusting\":\"Stroke\",\"Oscillate\":\"Stroke\",\"Pump\":\"Stroke\",\"Suction\":\"Stroke\",\"Fingering\":\"Stroke\",\"Depth\":\"Stroke length\"}}");
        LovenseOSRPlugin.UpgradeSettings(oldRoutes);
        Check(oldRoutes["Routes"] == null, "v5: routes at the old defaults are dropped (new defaults apply)");
        var p5 = new LovenseOSRPlugin();
        JsonConvert.PopulateObject(oldRoutes.ToString(), p5);
        Check(p5.RouteRows[LovenseChannels.Pump].Target == "Off" && p5.RouteRows[LovenseChannels.Vibrate1].Target == "V0", "upgraded config loads the new defaults");
        var ownRoutes = JObject.Parse("{\"SettingsVersion\":4,\"Routes\":{\"Vibrate1\":\"V0\",\"Pump\":\"Stroke\"}}");
        LovenseOSRPlugin.UpgradeSettings(ownRoutes);
        Check((string)ownRoutes["Routes"]["Vibrate1"] == "V0", "v5: routes the user changed are kept");
    }

    private sealed class FakeClock { public double Ms; }

    private static (LovenseEngine, FakeClock, List<string>) NewEngine()
    {
        var clock = new FakeClock();
        var log = new List<string>();
        var e = new LovenseEngine { Clock = () => clock.Ms, Logger = log.Add };
        return (e, clock, log);
    }

    private static JObject Cmd(LovenseEngine e, string json) => e.HandleCommand(JObject.Parse(json), "test");

    // ------------------------------------------------------------------ engine
    private static void EngineGetToys()
    {
        var (e, _, _) = NewEngine();
        var r = Cmd(e, "{\"command\":\"GetToys\"}");
        Check((int)r["code"] == 200 && (string)r["type"] == "OK", "code/type");
        Check(r["data"]["toys"].Type == JTokenType.String, "toys must be a JSON *string*");
        var toys = JObject.Parse((string)r["data"]["toys"]);
        var toy = (JObject)toys.Properties().First().Value;
        Check((string)toy["status"] == "1", "status 1");
        Check((string)toy["name"] == "solace pro", "name");
        Check(toy["shortFunctionNames"].Count() == 9 && toy["shortFunctionNames"].Any(t => (string)t == "pos"), "functions (all 8 + pos)");

        var n = Cmd(e, "{\"command\":\"GetToyName\"}");
        Check((string)n["data"][0] == "solace pro", "GetToyName");

        // A picked toy reports only its own functions.
        string[] Short(string key) => LovenseToys.Find(key).ShortFunctions;
        Check(Short("lush").SequenceEqual(["v"]), "lush: v");
        Check(Short("edge").SequenceEqual(["v", "v1", "v2"]) && LovenseToys.Find("edge").FullFunctions.SequenceEqual(["Vibrate", "Vibrate1", "Vibrate2"]), "edge: " + string.Join(",", Short("edge")));
        Check(Short("nora").SequenceEqual(["v", "r"]), "nora: v r");
        Check(Short("solace pro").SequenceEqual(["t", "d", "pos"]), "solace pro: " + string.Join(",", Short("solace pro")));
        Check(Short("all").SequenceEqual(["v", "r", "p", "t", "f", "s", "d", "o", "pos"]), "all: unchanged");
        Check(LovenseToys.Find("nonsense").Key == "all" && LovenseToys.Find(" MAX ").Key == "max", "lookup");
    }

    private static void EngineFunction()
    {
        var (e, c, _) = NewEngine();
        var r = Cmd(e, "{\"command\":\"Function\",\"action\":\"Vibrate:10\",\"timeSec\":2,\"apiVer\":1}");
        Check((int)r["code"] == 200, "ok");
        var f = e.Evaluate(c.Ms);
        Check(f.Mode == LovenseEngine.Mode.Levels, "mode Levels");
        Near(f.Level, 0.5, "level");

        // stopPrevious=0 keeps vibrate, adds rotate 20 -> max = 1
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Rotate:20\",\"timeSec\":0,\"stopPrevious\":0,\"apiVer\":1}");
        Near(e.Evaluate(c.Ms).Level, 1, "max of functions");

        // default stopPrevious=1 replaces everything
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Vibrate:4\",\"timeSec\":2,\"apiVer\":1}");
        Near(e.Evaluate(c.Ms).Level, 0.2, "replaced");

        c.Ms += 2100;
        var f2 = e.Evaluate(c.Ms);
        Check(f2.Mode == LovenseEngine.Mode.Idle, "expired after timeSec -> Idle, got " + f2.Mode);

        // values as strings, and numbers like "12.5"
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Vibrate:12.5\",\"timeSec\":\"0\",\"apiVer\":\"1\"}");
        Near(e.Evaluate(c.Ms).Level, 0.625, "string numbers");
    }

    private static void EngineLoops()
    {
        var (e, c, _) = NewEngine();
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Vibrate:20\",\"timeSec\":10,\"loopRunningSec\":2,\"loopPauseSec\":1,\"apiVer\":1}");
        c.Ms = 1000; Near(e.Evaluate(c.Ms).Level, 1, "running");
        c.Ms = 2500; Near(e.Evaluate(c.Ms).Level, 0, "paused");
        c.Ms = 3100; Near(e.Evaluate(c.Ms).Level, 1, "running again");
        c.Ms = 10001; Check(e.Evaluate(c.Ms).Mode == LovenseEngine.Mode.Idle, "done");
    }

    private static void EngineAll()
    {
        var (e, c, _) = NewEngine();
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Vibrate:4,All:10\",\"timeSec\":0,\"apiVer\":1}");
        Near(e.Evaluate(c.Ms).Level, 0.5, "All 10 dominates (max)");
        Cmd(e, "{\"command\":\"Function\",\"action\":\"All:2,Vibrate:16\",\"timeSec\":0,\"apiVer\":1}");
        Near(e.Evaluate(c.Ms).Level, 0.8, "named Vibrate kept even when All comes first");
    }

    private static void EngineStroke()
    {
        var (e, c, _) = NewEngine();
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Stroke:20-80,Thrusting:10\",\"timeSec\":0,\"apiVer\":1}");
        var f = e.Evaluate(c.Ms);
        Near(f.StrokeLo, 0.2, "lo"); Near(f.StrokeHi, 0.8, "hi"); Near(f.Level, 0.5, "thrust level");
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Stroke:40-50,Thrusting:10\",\"timeSec\":0,\"apiVer\":1}");
        Near(e.Evaluate(c.Ms).StrokeLo, 0.2, "range < 20 ignored");
    }

    private static void EnginePattern()
    {
        var (e, c, _) = NewEngine();
        Cmd(e, "{\"command\":\"Pattern\",\"rule\":\"V:1;F:v,r;S:1000#\",\"strength\":\"20;10;0\",\"timeSec\":0,\"apiVer\":2}");
        c.Ms = 100; Near(e.Evaluate(c.Ms).Level, 1, "step 0");
        c.Ms = 1100; Near(e.Evaluate(c.Ms).Level, 0.5, "step 1");
        c.Ms = 2100; Near(e.Evaluate(c.Ms).Level, 0, "step 2");
        c.Ms = 3100; Near(e.Evaluate(c.Ms).Level, 1, "loops");

        Cmd(e, "{\"command\":\"Pattern\",\"rule\":\"V:1;F:;S:500#\",\"strength\":\"8\",\"timeSec\":1,\"apiVer\":2}");
        Near(e.Evaluate(c.Ms).Level, 0.4, "empty F = all");
        c.Ms += 1001; Check(e.Evaluate(c.Ms).Mode == LovenseEngine.Mode.Idle, "pattern timeSec");
    }

    private static void EnginePreset()
    {
        var (e, c, _) = NewEngine();
        Cmd(e, "{\"command\":\"Preset\",\"name\":\"pulse\",\"timeSec\":0,\"apiVer\":1}");
        c.Ms = 100; Near(e.Evaluate(c.Ms).Level, 1, "pulse on");
        c.Ms = 600; Near(e.Evaluate(c.Ms).Level, 0, "pulse off");
    }

    private static void EnginePosition()
    {
        var (e, c, _) = NewEngine();
        Cmd(e, "{\"command\":\"Position\",\"value\":\"38\",\"apiVer\":1}");
        var f = e.Evaluate(c.Ms);
        Check(f.Mode == LovenseEngine.Mode.Position && f.NewPosition, "new position");
        Near(f.Position, 0.38, "pos");
        Near(f.PositionDurationSec, 0.3, "first move 300 ms");
        Check(!e.Evaluate(c.Ms).NewPosition, "consumed");

        c.Ms += 100;
        Cmd(e, "{\"command\":\"Position\",\"value\":90,\"apiVer\":1}");
        f = e.Evaluate(c.Ms);
        Near(f.PositionDurationSec, 0.1, "stream glides over the 100 ms gap");
    }

    private static void EnginePatternV2()
    {
        var (e, c, _) = NewEngine();
        Cmd(e, "{\"command\":\"PatternV2\",\"type\":\"Setup\",\"actions\":[{\"ts\":0,\"pos\":0},{\"ts\":1000,\"pos\":100},{\"ts\":500,\"pos\":3},{\"ts\":2000,\"pos\":0}],\"apiVer\":1}");
        Check(e.Evaluate(c.Ms).Mode == LovenseEngine.Mode.Idle, "setup alone does not play");
        Cmd(e, "{\"command\":\"PatternV2\",\"type\":\"Play\",\"startTime\":0,\"offsetTime\":0,\"apiVer\":1}");
        c.Ms += 500; Near(e.Evaluate(c.Ms).Position, 0.5, "interpolated (out-of-order point dropped)");
        c.Ms += 500; Near(e.Evaluate(c.Ms).Position, 1, "peak");
        c.Ms += 1001; Check(e.Evaluate(c.Ms).Mode == LovenseEngine.Mode.Idle, "ends after last point");

        Cmd(e, "{\"command\":\"PatternV2\",\"type\":\"InitPlay\",\"actions\":[{\"ts\":0,\"pos\":0},{\"ts\":1000,\"pos\":100}],\"startTime\":500,\"apiVer\":1}");
        Near(e.Evaluate(c.Ms).Position, 0.5, "InitPlay with startTime");
        Cmd(e, "{\"command\":\"PatternV2\",\"type\":\"Stop\",\"apiVer\":1}");
        Check(e.Evaluate(c.Ms).Mode == LovenseEngine.Mode.Idle, "stop");
        var r = Cmd(e, "{\"command\":\"PatternV2\",\"type\":\"SyncTime\",\"apiVer\":1}");
        Check((int)r["code"] == 200, "synctime ok");
    }

    private static void EngineStopUnknown()
    {
        var (e, c, _) = NewEngine();
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Vibrate:20\",\"timeSec\":0,\"apiVer\":1}");
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Stop\",\"timeSec\":0,\"apiVer\":1}");
        Check(e.Evaluate(c.Ms).Mode == LovenseEngine.Mode.Idle, "Function Stop");
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Vibrate:20\",\"timeSec\":0,\"apiVer\":1}");
        Cmd(e, "{\"command\":\"Stop\"}");
        Check(e.Evaluate(c.Ms).Mode == LovenseEngine.Mode.Idle, "Stop command");
        var r = Cmd(e, "{\"command\":\"Bogus\"}");
        Check((int)r["code"] == 400, "unknown -> 400");
    }

    private static void EngineLegacy()
    {
        var (e, c, _) = NewEngine();
        var q = new Dictionary<string, string> { ["v"] = "10", ["t"] = "abc" };
        e.HandleLegacy("Vibrate", q, "test");
        Near(e.Evaluate(c.Ms).Level, 0.5, "legacy vibrate");
        var toys = e.HandleLegacy("GetToys", new Dictionary<string, string>(), "test");
        Check(toys["data"].Type == JTokenType.Object, "legacy toys is an object");
    }

    // ------------------------------------------------------------------ motion
    private static List<(double t, double v)> Simulate(LovenseMotion m, Func<double, LovenseEngine.Frame> frames, double seconds, double rate = 50)
    {
        var dt = 1 / rate;
        var outs = new List<(double, double)>();
        for (var t = 0.0; t < seconds; t += dt)
            foreach (var o in m.Tick(frames(t), dt, dt))
                if (o.Axis == m.StrokeAxis) outs.Add((t, o.Value));
        return outs;
    }

    private static int CountTopCrossings(List<(double t, double v)> s, double threshold)
    {
        var n = 0;
        for (var i = 1; i < s.Count; i++)
            if (s[i - 1].v < threshold && s[i].v >= threshold) n++;
        return n;
    }

    private static LovenseEngine.Frame Levels(double level) => new() { Mode = LovenseEngine.Mode.Levels, Level = level, StrokeLo = 0, StrokeHi = 1 };

    private static void MotionSpeed()
    {
        var m = new LovenseMotion { MinSpeedHz = 0.5, MaxSpeedHz = 2.5, LevelSmoothingSec = 0, ScaleStroke = false };
        var full = Simulate(m, _ => Levels(1), 10);
        var cycles = CountTopCrossings(full, 0.9);
        Check(cycles is >= 24 and <= 26, $"full intensity: expected ~25 strokes in 10 s, got {cycles}");
        Check(full.All(x => x.v is >= 0 and <= 1), "in range");
        Check(full.Max(x => x.v) > 0.99 && full.Min(x => x.v) < 0.01, "full stroke");

        var m2 = new LovenseMotion { MinSpeedHz = 0.5, MaxSpeedHz = 2.5, LevelSmoothingSec = 0, ScaleStroke = true, MinStroke = 0.3 };
        var low = Simulate(m2, _ => Levels(0.05), 10);
        var amp = low.Max(x => x.v) - low.Min(x => x.v);
        Check(amp is > 0.3 and < 0.4, $"low intensity: short stroke expected, got {amp:0.00}");
        var lowCycles = CountTopCrossings(low, 0.5 + 0.1);
        Check(lowCycles is >= 5 and <= 7, $"low intensity: ~6 strokes in 10 s expected, got {lowCycles}");

        // no jumps between ticks at full speed: max step = 2*pi*f*A*dt = 2*pi*2.5*0.5/50 ~ 0.157
        var maxStep = full.Zip(full.Skip(1), (a, b) => Math.Abs(b.v - a.v)).Max();
        Check(maxStep < 0.17, $"smooth steps, max {maxStep:0.000}");
    }

    private static void MotionIdle()
    {
        var m = new LovenseMotion { Routes = Route(("Vibrate1", "V0")), LevelSmoothingSec = 0.2, Idle = 0.5 };
        var dt = 0.02;
        var outs = new List<LovenseMotion.Output>();
        for (var t = 0.0; t < 2; t += dt) outs.AddRange(m.Tick(Levels(1), dt, dt));
        Check(outs.Any(o => o.Axis == "V0" && o.Value > 0.9), "vibrate axis follows level");
        Check(outs.Any(o => o.Axis == "L0"), "other functions still stroke");
        outs.Clear();
        for (var t = 0.0; t < 2; t += dt) outs.AddRange(m.Tick(Levels(0), dt, dt));
        Check(m.IsIdle, "idle after level drops to 0");
        var last = outs.Last(o => o.Axis == "L0");
        Near(last.Value, 0.5, "returns to idle position");
        Check(last.DurationSec >= 0.5, "returns slowly");
        Check(outs.Last(o => o.Axis == "V0").Value == 0, "vibrate axis back to 0");
        outs.Clear();
        for (var t = 0.0; t < 1; t += dt) outs.AddRange(m.Tick(Levels(0), dt, dt));
        Check(outs.Count == 0, "nothing sent while idle (MFP keeps control)");
    }

    private static void MotionInvert()
    {
        var m = new LovenseMotion { RangeMin = 0.2, RangeMax = 0.6, Invert = true, LevelSmoothingSec = 0, ScaleStroke = false };
        var s = Simulate(m, _ => Levels(1), 3);
        Check(s.Min(x => x.v) >= 0.2 - 1e-9 && s.Max(x => x.v) <= 0.6 + 1e-9, $"stays in 20..60% ({s.Min(x => x.v):0.00}..{s.Max(x => x.v):0.00})");

        var p = new LovenseMotion { Invert = true };
        var o = p.Tick(new LovenseEngine.Frame { Mode = LovenseEngine.Mode.Position, Position = 0.9, NewPosition = true, PositionDurationSec = 0.1, StrokeHi = 1 }, 0.02, 0.02);
        Near(o.Single().Value, 0.1, "inverted position");
    }

    private static void MotionPosition()
    {
        var m = new LovenseMotion();
        var o = m.Tick(new LovenseEngine.Frame { Mode = LovenseEngine.Mode.Position, Position = 0.25, NewPosition = true, PositionDurationSec = 0.1, StrokeHi = 1 }, 0.02, 0.02);
        Near(o.Single().Value, 0.25, "value"); Near(o.Single().DurationSec, 0.1, "duration");
        o = m.Tick(new LovenseEngine.Frame { Mode = LovenseEngine.Mode.Position, Position = 0.25, NewPosition = false, StrokeHi = 1 }, 0.02, 0.02);
        Check(o.Count == 0, "no repeat sends between commands");
    }

    /// <summary>Default routes with some channels changed, e.g. Route(("Vibrate1", "V0")).</summary>
    private static string[] Route(params (string Key, string Target)[] changes)
    {
        var r = Enumerable.Range(0, LovenseChannels.Count).Select(LovenseChannels.DefaultRoute).ToArray();
        foreach (var (key, target) in changes)
            r[Array.FindIndex(LovenseChannels.All, a => a.Key == key)] = target;
        return r;
    }

    private static LovenseEngine.Frame Channels(params (int Channel, double Level)[] levels)
    {
        var c = new double[LovenseChannels.Count];
        foreach (var (ch, l) in levels) c[ch] = l;
        return new LovenseEngine.Frame { Mode = LovenseEngine.Mode.Levels, Level = c.Max(), Channels = c, StrokeLo = 0, StrokeHi = 1 };
    }

    private static void EngineMotors()
    {
        var (e, c, _) = NewEngine();
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Vibrate1:20,Vibrate2:5\",\"timeSec\":0,\"apiVer\":1}");
        var f = e.Evaluate(c.Ms);
        Near(f.Channels[LovenseChannels.Vibrate1], 1, "motor 1");
        Near(f.Channels[LovenseChannels.Vibrate2], 0.25, "motor 2");
        Near(f.Channels[LovenseChannels.Vibrate3], 0, "motor 3 not sent");
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Vibrate:10,Vibrate2:2\",\"timeSec\":0,\"apiVer\":1}");
        f = e.Evaluate(c.Ms);
        Near(f.Channels[LovenseChannels.Vibrate1], 0.5, "plain Vibrate drives motor 1");
        Near(f.Channels[LovenseChannels.Vibrate2], 0.1, "Vibrate2 wins over Vibrate");
        Cmd(e, "{\"command\":\"Function\",\"action\":\"Thrusting:20,Depth:3\",\"timeSec\":0,\"apiVer\":1}");
        f = e.Evaluate(c.Ms);
        Near(f.Channels[LovenseChannels.Thrusting], 1, "thrusting"); Near(f.Channels[LovenseChannels.Depth], 1, "depth 3/3");
        Near(f.Channels[LovenseChannels.Vibrate1], 0, "stopPrevious cleared vibrate");
        e.HandleLegacy("Vibrate2", new Dictionary<string, string> { ["v"] = "20" }, "test");
        Near(e.Evaluate(c.Ms).Channels[LovenseChannels.Vibrate2], 1, "legacy /Vibrate2");
    }

    private static void MotionRouting()
    {
        var m = new LovenseMotion { Routes = Route(("Vibrate1", "V0"), ("Vibrate2", "V1")), LevelSmoothingSec = 0 };
        var outs = m.Tick(Channels((LovenseChannels.Vibrate1, 0.8), (LovenseChannels.Vibrate2, 0.3), (LovenseChannels.Thrusting, 0.5)), 0.02, 0.02);
        Near(outs.Single(o => o.Axis == "V0").Value, 0.8, "motor 1 -> V0");
        Near(outs.Single(o => o.Axis == "V1").Value, 0.3, "motor 2 -> V1");
        Check(outs.Any(o => o.Axis == "L0"), "thrusting strokes L0");
        Near(m.Level, 0.5, "stroke speed from thrusting only (vibration not mixed in)");
        // Motors 2/3 set to Like Vibrate 1: a plain Vibrate (all motors) only reaches V0, never the stroke.
        var one = new LovenseMotion { Routes = Route(("Vibrate1", "V0"), ("Vibrate2", "Like motor 1"), ("Vibrate3", "Like motor 1")), LevelSmoothingSec = 0 };
        var o1 = one.Tick(Channels((LovenseChannels.Vibrate1, 0.5), (LovenseChannels.Vibrate2, 0.5), (LovenseChannels.Vibrate3, 0.5)), 0.02, 0.02);
        Check(o1.Count == 1 && o1[0].Axis == "V0", "plain Vibrate -> V0 only: " + string.Join(",", o1.Select(o => o.Axis)));
        // New defaults: a plain Vibrate drives both motors -> V0 and V1; Pump (off) does nothing.
        var def = new LovenseMotion { Routes = Route(), LevelSmoothingSec = 0 };
        var od = def.Tick(Channels((LovenseChannels.Vibrate1, 0.1), (LovenseChannels.Vibrate2, 0.1), (LovenseChannels.Vibrate3, 0.1), (LovenseChannels.Pump, 0.33), (LovenseChannels.Thrusting, 0.1)), 0.02, 0.02);
        Check(od.Any(o => o.Axis == "V0") && od.Any(o => o.Axis == "V1") && !od.Any(o => o.Axis == "V2"), "default: Vibrate -> V0 + V1: " + string.Join(",", od.Select(o => o.Axis)));
        Near(def.Level, 0.1, "default: stroke speed from Thrusting only, Pump's higher 0-3 value ignored");
        // Two channels on one axis: the stronger wins.
        var both = new LovenseMotion { Routes = Route(("Vibrate1", "V0"), ("Rotate", "V0")), LevelSmoothingSec = 0 };
        Near(both.Tick(Channels((LovenseChannels.Vibrate1, 0.2), (LovenseChannels.Rotate, 0.6)), 0.02, 0.02).Single(o => o.Axis == "V0").Value, 0.6, "max on shared axis");
        // Off = nothing.
        var off = new LovenseMotion { Routes = Route(("Vibrate1", "Off")), LevelSmoothingSec = 0 };
        Check(off.Tick(Channels((LovenseChannels.Vibrate1, 1)), 0.02, 0.02).Count == 0, "Off sends nothing");
        Check(off.IsIdle, "Off stays idle");
    }

    private static void MotionPositionAxis()
    {
        LovenseEngine.Frame Pos(double p) => new() { Mode = LovenseEngine.Mode.Position, Position = p, NewPosition = true, PositionDurationSec = 0.2, StrokeHi = 1 };
        var def = new LovenseMotion();
        Check(def.Tick(Pos(0.7), 0.02, 0.02).Single().Axis == "L0", "default: positions go to the stroker axis");
        var r1 = new LovenseMotion { PositionAxis = "R1" };
        var o = r1.Tick(Pos(0.7), 0.02, 0.02);
        Check(o.Count == 1 && o[0].Axis == "R1", "Position -> R1: " + string.Join(",", o.Select(x => x.Axis)));
        Near(o[0].Value, 0.7, "R1 gets the position");
        var back = r1.Tick(new LovenseEngine.Frame { Mode = LovenseEngine.Mode.Idle, StrokeHi = 1 }, 0.02, 0.02);
        Check(back.Count == 1 && back[0].Axis == "R1", "R1 goes back to rest when the game stops");
        var off = new LovenseMotion { PositionAxis = "Off" };
        Check(off.Tick(Pos(0.7), 0.02, 0.02).Count == 0, "Position Off: nothing moves");
    }

    private static void MotionDepth()
    {
        LovenseMotion M() => new() { LevelSmoothingSec = 0, MinStroke = 0.3, ScaleStroke = true };
        double Amp(double thrust, double depth)
        {
            var m = M();
            var s = Simulate(m, _ => Channels((LovenseChannels.Thrusting, thrust), (LovenseChannels.Depth, depth)), 4);
            return s.Max(x => x.v) - s.Min(x => x.v);
        }
        Check(Amp(1, 1 / 3.0) is > 0.5 and < 0.6, $"depth 1/3 at full speed -> short stroke, got {Amp(1, 1 / 3.0):0.00}");
        Check(Amp(0.1, 1) > 0.97, $"depth 3/3 at low speed -> full stroke, got {Amp(0.1, 1):0.00}");
        var fast = CountTopCrossings(Simulate(M(), _ => Channels((LovenseChannels.Thrusting, 1), (LovenseChannels.Depth, 0.34)), 10), 0.5 + 0.2);
        Check(fast is >= 24 and <= 26, $"speed still from thrusting (~25 strokes), got {fast}");
        var depthOnly = M();
        Simulate(depthOnly, _ => Channels((LovenseChannels.Depth, 1)), 1);
        Near(depthOnly.Level, 1, "Depth alone still strokes");
    }

    private static void MotionVibrateOnly()
    {
        var m = new LovenseMotion { Routes = Route(("Vibrate1", "V0")), LevelSmoothingSec = 0 };
        var dt = 0.02;
        var outs = new List<LovenseMotion.Output>();
        for (var t = 0.0; t < 1; t += dt) outs.AddRange(m.Tick(Channels((LovenseChannels.Vibrate1, 0.5)), dt, dt));
        Check(outs.All(o => o.Axis == "V0"), "only V0 gets values: " + string.Join(",", outs.Select(o => o.Axis).Distinct()));
        Check(!m.IsIdle, "busy while vibrating");
        outs = m.Tick(new LovenseEngine.Frame { Mode = LovenseEngine.Mode.Idle }, dt, dt);
        Check(outs.Count == 1 && outs[0].Axis == "V0" && outs[0].Value == 0, "V0 back to 0, L0 not touched");
        Check(m.IsIdle, "idle after stop");
        // Position commands still go to the stroke axis, vibration axes go to 0.
        m.Tick(Channels((LovenseChannels.Vibrate1, 0.5)), dt, dt);
        outs = m.Tick(new LovenseEngine.Frame { Mode = LovenseEngine.Mode.Position, Position = 0.7, NewPosition = true, PositionDurationSec = 0.1, StrokeHi = 1 }, dt, dt);
        Check(outs.Any(o => o.Axis == "L0" && Math.Abs(o.Value - 0.7) < 1e-9) && outs.Any(o => o.Axis == "V0" && o.Value == 0), "position -> L0, V0 off");
    }

    private static void MotionConflict()
    {
        // Sending a function to the stroke axis by name = "Speed → that axis": it strokes, at its intensity.
        var m = new LovenseMotion { StrokeAxis = "L1", Routes = Route(("Vibrate1", "L1"), ("Thrusting", "Off")), LevelSmoothingSec = 0, ScaleStroke = false };
        Check(m.IsStrokeAxisRoute(LovenseChannels.Vibrate1), "route to the stroke axis recognised");
        var outs = new List<LovenseMotion.Output>();
        for (var t = 0.0; t < 2; t += 0.02) outs.AddRange(m.Tick(Channels((LovenseChannels.Vibrate1, 0.5)), 0.02, 0.02));
        Check(outs.All(o => o.Axis == "L1"), "only L1 used");
        Near(m.Level, 0.5, "stroke speed from the function");
        var v = outs.Select(o => o.Value).ToList();
        Check(v.Min() < 0.05 && v.Max() > 0.95, "L1 strokes, not held at the level");
    }

    private static void SettingsUpgradeV3()
    {
        var old = JObject.Parse("{\"SettingsVersion\":2,\"HttpPort\":20010,\"HttpsPort\":30011,\"VibrateAxisName\":\"V0\"}");
        LovenseOSRPlugin.UpgradeSettings(old);
        Check(old["HttpPort"] == null, "default HTTP port cleared: " + old);
        Check((int)old["HttpsPort"] == 30011, "user's HTTPS port kept");
        Check((string)old["Routes"]["Vibrate1"] == "V0" && old["VibrateAxisName"] == null, "vibration axis -> routes: " + old);
        var mine = JObject.Parse("{\"SettingsVersion\":3,\"HttpPort\":20010}");
        LovenseOSRPlugin.UpgradeSettings(mine);
        Check((int)mine["HttpPort"] == 20010, "a v3 port is the user's choice");
    }

    private static void PortText()
    {
        Check(LovenseOSRPlugin.TryParsePort("", out var p) && p == null, "empty = default");
        Check(LovenseOSRPlugin.TryParsePort(" 20011 ", out p) && p == 20011, "typed port");
        Check(LovenseOSRPlugin.TryParsePort("0", out p) && p == 0, "0 = off");
        Check(!LovenseOSRPlugin.TryParsePort("abc", out _) && !LovenseOSRPlugin.TryParsePort("70000", out _) && !LovenseOSRPlugin.TryParsePort("-5", out _), "junk rejected");
    }

    private static void BarLevel()
    {
        var row = new LovenseOSRPlugin().RouteRows[LovenseChannels.Vibrate1];
        var notified = 0;
        row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(LovenseRouteRow.Level)) notified++; };
        row.Level = 0.5; Check(row.Level == 0.5 && notified == 1, "set");
        row.Level = 0.502; Check(row.Level == 0.5 && notified == 1, "tiny change skipped");
        row.Level = 7; Check(row.Level == 1, "clamped high");
        row.Level = double.NaN; Check(row.Level == 0, "NaN = 0");
        row.Level = 0.003; row.Level = 0; Check(row.Level == 0, "back to exactly 0");
    }

    private static void SettingsRoundTrip()
    {
        var a = new LovenseOSRPlugin();
        a.RouteRows[LovenseChannels.Vibrate1].Target = "V0";
        a.RouteRows[LovenseChannels.Vibrate2].Target = "V1";
        a.StrokeAxisChoice = "L1";
        a.HttpPortText = "20011";
        var json = JObject.FromObject(a);
        Check((string)json["Routes"]["Vibrate2"] == "V1" && (string)json["AxisName"] == "L1" && (int)json["HttpPort"] == 20011 && json["HttpsPort"].Type == JTokenType.Null, "saved: " + json);

        var b = new LovenseOSRPlugin();
        JsonConvert.PopulateObject(json.ToString(), b);
        Check(b.RouteRows[LovenseChannels.Vibrate1].Target == "V0" && b.RouteRows[LovenseChannels.Vibrate2].Target == "V1", "routes loaded");
        Check(b.RouteRows[LovenseChannels.Thrusting].Target == "Stroke" && b.RouteRows[LovenseChannels.Depth].Target == "Stroke length", "defaults kept");
        Check(b.StrokeAxisChoice == "L1" && b.EffectiveHttpPort == 20011 && b.EffectiveHttpsPort == 30010 && b.HttpsPortText == "", "axis + ports loaded");

        // Text boxes: junk is dropped, clamps show, "0,5" works, empty toy name = default.
        var f = new LovenseOSRPlugin();
        f.Fields["MinSpeedHz"] = "0,8"; Near(f.MinSpeedHz, 0.8, "comma decimal");
        f.Fields["MinSpeedHz"] = "abc"; Near(f.MinSpeedHz, 0.8, "junk ignored");
        Check(f.Fields["MinSpeedHz"] == "0.8", "box shows the kept value: " + f.Fields["MinSpeedHz"]);
        f.Fields["IdlePercent"] = "500"; Check(f.IdlePercent == 100 && f.Fields["IdlePercent"] == "100", "clamped and shown clamped");
        f.Fields["UpdateRate"] = ""; Check(f.UpdateRate == 50, "empty ignored");
        f.Fields["RangeMaxPercent"] = "79.6"; Check(f.RangeMaxPercent == 80, "int rounds");
        Check(f.Toy == "all" && f.ToyName == "solace pro", "default toy: All functions, reported as solace pro");
        f.Toy = "Edge"; Check(f.Toy == "edge" && f.ToyName == "edge" && f.Engine.ToyName == "edge" && f.Engine.ShortFunctions.Contains("v2"), "toy picked");
        Check(f.RouteRows[LovenseChannels.Vibrate2].Shown && !f.RouteRows[LovenseChannels.Rotate].Shown && !f.PositionRow.Shown, "only the toy's functions are shown");
        Check(f.RouteRows[LovenseChannels.Vibrate1].Label == "Vibrate 1", "two motors: Vibrate 1");
        f.Toy = "lush"; Check(f.RouteRows[LovenseChannels.Vibrate1].Label == "Vibrate" && !f.RouteRows[LovenseChannels.Vibrate2].Shown, "one motor: Vibrate");
        f.Toy = "solace pro"; Check(f.PositionRow.Shown && f.RouteRows[LovenseChannels.Depth].Shown && !f.RouteRows[LovenseChannels.Vibrate1].Shown, "stroker: Position, Thrusting, Depth");
        f.Toy = null; Check(f.Toy == "solace pro", "null from the ComboBox ignored");
        f.Toy = "all"; Check(f.PanelRows.All(r => r.Shown), "All functions: everything shown");
        f.HttpPortText = "abc"; Check(f.HttpPortText == "" && f.EffectiveHttpPort == 20010, "junk port ignored");

        var c = new LovenseOSRPlugin();
        JsonConvert.PopulateObject("{\"Routes\":{\"Rotate\":\"R9\",\"Pump\":\"Stroke length\"},\"AxisName\":\"\"}", c);
        Check(c.RouteRows[LovenseChannels.Rotate].Options.Contains("R9") && c.RouteRows[LovenseChannels.Rotate].Target == "R9", "unknown saved axis stays selectable");
        Check(c.RouteRows[LovenseChannels.Pump].Target == "Stroke", "Stroke length only for Depth");
        Check(c.RouteRows[LovenseChannels.Vibrate2].Options.Contains("Like motor 1") && !c.RouteRows[LovenseChannels.Vibrate1].Options.Contains("Like motor 1"), "only motors 2/3 offer Like Vibrate 1");
        var fresh = new LovenseOSRPlugin();
        string T(int ch) => fresh.RouteRows[ch].Target;
        Check(T(LovenseChannels.Thrusting) == "Stroke" && T(LovenseChannels.Depth) == "Stroke length" && T(LovenseChannels.Vibrate1) == "V0" && T(LovenseChannels.Vibrate2) == "V1"
              && T(LovenseChannels.Pump) == "Off" && T(LovenseChannels.Rotate) == "Off" && T(LovenseChannels.Vibrate3) == "Off" && fresh.PositionRow.Target == "Stroker axis",
              "defaults: Position, Thrusting, Depth on the stroker; Vibrate 1/2 -> V0/V1; the rest off");
        Check(c.StrokeAxisChoice == "Off" && c.RoutingInfo.Contains("No Stroker Axis"), "no stroke axis warning: " + c.RoutingInfo);
        c.AxisName = "R9";
        Check(c.RouteRows[LovenseChannels.Rotate].Target == "Stroke" && string.IsNullOrEmpty(c.RoutingInfo), "a function on the new stroke axis becomes Speed → R9: " + c.RoutingInfo);

        // Labels: "Stroke" shows as "Speed → <stroke axis>", and the stroke axis is not offered per function.
        var d = new LovenseOSRPlugin();
        string Shown(LovenseRouteRow r) => r.Choices.Single(o => o.Value == r.Target).Display;
        Check(Shown(d.RouteRows[LovenseChannels.Thrusting]) == "Stroker Axis Speed (L0)", "speed label: " + Shown(d.RouteRows[LovenseChannels.Thrusting]));
        Check(Shown(d.RouteRows[LovenseChannels.Depth]) == "Stroker Axis Depth (L0)", "depth label");
        Check(!d.RouteRows[LovenseChannels.Rotate].Options.Contains("L0") && d.RouteRows[LovenseChannels.Rotate].Options.Contains("L1"), "stroke axis left out of the function lists");
        Check(d.PanelRows[0] == d.PositionRow && Shown(d.PositionRow) == "Stroker Axis (L0)" && d.PanelRows.Count == LovenseChannels.Count + 1, "Position line first, default Stroker Axis (L0)");
        Check(d.PositionRow.Options.Contains("Off") && d.PositionRow.Options.Contains("R1") && !d.PositionRow.Options.Contains("L0"), "Position offers Off and other axes, not the stroker axis twice");
        d.StrokeAxisChoice = "L1";
        Check(Shown(d.RouteRows[LovenseChannels.Thrusting]) == "Stroker Axis Speed (L1)", "label follows the stroke axis");
        Check(Shown(d.PositionRow) == "Stroker Axis (L1)", "Position label follows the stroker axis");
        d.PositionAxis = "R1";
        Check(d.PositionRow.Target == "R1" && JObject.FromObject(d)["PositionAxis"]?.ToString() == "R1", "Position -> R1, saved");
        var e2 = new LovenseOSRPlugin();
        JsonConvert.PopulateObject("{\"PositionAxis\":\"R1\"}", e2);
        Check(e2.PositionRow.Target == "R1", "Position axis loaded");
        e2.StrokeAxisChoice = "R1";
        Check(e2.PositionRow.Target == "Stroker axis", "Position on the new stroker axis becomes Stroker Axis");
        Check(!d.Routes.ContainsKey("Position") && d.Routes.Count == LovenseChannels.Count, "Position line is not a saved route");
        Check(d.RouteRows[LovenseChannels.Rotate].Options.Contains("L0") && !d.RouteRows[LovenseChannels.Rotate].Options.Contains("L1"), "lists follow the stroke axis");
        d.StrokeAxisChoice = null;
        Check(d.AxisName == "L1", "a null from the ComboBox does not clear the stroke axis");
        var choicesBefore = d.RouteRows[LovenseChannels.Rotate].Choices;
        var selectedBefore = choicesBefore.Single(o => o.Value == "Stroke");
        d.StrokeAxisChoice = "L2";
        Check(ReferenceEquals(choicesBefore, d.RouteRows[LovenseChannels.Rotate].Choices) && choicesBefore.Contains(selectedBefore), "dropdown items updated in place (selection survives)");
        var strokeList = d.StrokeAxisOptions;
        d.RouteRows[LovenseChannels.Rotate].Target = "V0";
        d.StrokeAxisChoice = "V0";
        Check(d.RouteRows[LovenseChannels.Rotate].Target == "Stroke" && ReferenceEquals(strokeList, d.StrokeAxisOptions), "picking V0 as stroke axis turns Rotate → V0 into Speed → V0");
        d.StrokeAxisChoice = "Off";
        Check(Shown(d.RouteRows[LovenseChannels.Thrusting]) == "Stroker Axis Speed (off)", "no stroke axis label");
    }

    // ------------------------------------------------------------------ http
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static (LovenseHttpServer, LovenseEngine, int) StartServer(bool tls, bool managedPfx = false)
    {
        var engine = new LovenseEngine();
        var port = FreePort();
        var server = new LovenseHttpServer(tls ? "HTTPS" : "HTTP", r => LovenseRouter.Route(engine, r), Console.WriteLine);
        var cert = tls ? LovenseHttpServer.CreateSelfSignedCertificate(managedPfx) : null;
        Check(server.Start(IPAddress.Loopback, port, cert), "server start: " + server.Error);
        return (server, engine, port);
    }

    private static async Task<JObject> Post(HttpClient http, string url, string json)
    {
        var resp = await http.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));
        Check(resp.StatusCode == HttpStatusCode.OK, "HTTP " + (int)resp.StatusCode);
        return JObject.Parse(await resp.Content.ReadAsStringAsync());
    }

    private static async Task HttpRequests()
    {
        var (server, engine, port) = StartServer(false);
        using var _ = server;
        using var http = new HttpClient();
        var url = $"http://127.0.0.1:{port}/command";

        var toys = await Post(http, url, "{\"command\":\"GetToys\"}");
        Check((int)toys["code"] == 200 && toys["data"]["toys"].Type == JTokenType.String, "GetToys over HTTP");

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 50; i++)
            await Post(http, url, $"{{\"command\":\"Function\",\"action\":\"Vibrate:{i % 21}\",\"timeSec\":0,\"apiVer\":1}}");
        var avg = sw.Elapsed.TotalMilliseconds / 50;
        Check(avg < 20, $"latency per request {avg:0.0} ms");
        Console.WriteLine($"      (average request round-trip {avg:0.00} ms)");

        Near(engine.Evaluate(engine.Clock()).Level, 49 % 21 / 20.0, "last level applied");

        var status = await http.GetStringAsync($"http://127.0.0.1:{port}/");
        Check(status.Contains("LovenseOSR"), "status page");
    }

    private static async Task HttpOddRequests()
    {
        var (server, engine, port) = StartServer(false);
        using var _ = server;

        // Raw socket: chunked body
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            var s = tcp.GetStream();
            var body = "{\"command\":\"Function\",\"action\":\"Vibrate:20\",\"timeSec\":0,\"apiVer\":1}";
            var half = body.Length / 2;
            var req = "POST /command HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" +
                      $"{half:x}\r\n{body[..half]}\r\n{body.Length - half:x}\r\n{body[half..]}\r\n0\r\n\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(req));
            var resp = await new StreamReader(s).ReadToEndAsync();
            Check(resp.StartsWith("HTTP/1.1 200") && resp.Contains("\"code\":200"), "chunked: " + resp);
            Near(engine.Evaluate(engine.Clock()).Level, 1, "chunked level");
        }

        using var http = new HttpClient();
        var pre = await http.SendAsync(new HttpRequestMessage(HttpMethod.Options, $"http://127.0.0.1:{port}/command"));
        Check(pre.StatusCode == HttpStatusCode.NoContent && pre.Headers.Contains("Access-Control-Allow-Origin"), "CORS preflight");

        var legacy = JObject.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/Vibrate?v=4&t=abc"));
        Check((int)legacy["code"] == 200, "legacy ok");
        Near(engine.Evaluate(engine.Clock()).Level, 0.2, "legacy level");

        var bad = await Post(http, $"http://127.0.0.1:{port}/command", "not json");
        Check((int)bad["code"] == 404, "bad json -> error code in body");
    }

    private static async Task HttpsRequests(bool managedPfx)
    {
        var (server, _, port) = StartServer(true, managedPfx);
        using var _s = server;
        using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        using var http = new HttpClient(handler);
        var toys = await Post(http, $"https://127.0.0.1:{port}/command", "{\"command\":\"GetToys\"}");
        Check((int)toys["code"] == 200, "GetToys over HTTPS");
    }

    private static void XamlParses()
    {
        // Loads the view the way MFP does (XamlReader on an STA thread). MFP's app-level
        // MaterialDesign resources are not available here, so only real parse errors count.
        Exception error = null;
        object view = null;
        var t = new Thread(() =>
        {
            try
            {
                _ = typeof(Stylet.Screen).Assembly; _ = typeof(MaterialDesignThemes.Wpf.PackIcon).Assembly; // loaded in MFP
                var path = Path.Combine(AppContext.BaseDirectory, "LovenseOSR.xaml");
                using var f = File.OpenRead(path);
                view = System.Windows.Markup.XamlReader.Load(f);
            }
            catch (Exception e) { error = e; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null) throw new Exception(error.GetType().Name + ": " + error.Message + (error.InnerException != null ? " / " + error.InnerException.Message : ""));
        Check(view is MultiFunPlayer.Plugin.PluginViewBase, "root is PluginViewBase, got " + view?.GetType().Name);
    }

    private static void MfpCompiler()
    {
        // Runs MultiFunPlayer's internal PluginCompiler (same Roslyn setup, directives and global
        // usings as inside MFP). Without MFP's IoC container the instance build-up step fails;
        // anything that fails *before* that (syntax, references, directives) is a real problem.
        _ = typeof(Stylet.Screen).Assembly;
        var mfp = typeof(MultiFunPlayer.Plugin.PluginBase).Assembly;
        var compiler = mfp.GetType("MultiFunPlayer.Plugin.PluginCompiler", true);
        var compile = compiler.GetMethod("Compile", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                                         [typeof(FileInfo)]) ?? throw new Exception("PluginCompiler.Compile(FileInfo) not found");

        object result = null;
        Exception error = null;
        var t = new Thread(() =>
        {
            try { result = compile.Invoke(null, [new FileInfo(Path.Combine(AppContext.BaseDirectory, "LovenseOSR.cs"))]); }
            catch (Exception e) { error = e.InnerException ?? e; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null) throw new Exception("compiler threw: " + error);

        var ex = (Exception)result.GetType().GetProperty("Exception").GetValue(result);
        if (ex == null) return;
        var text = ex.ToString();
        if (text.Contains("compile due to errors") || text.Contains("Unable to find") || text.Contains("Constructors") || text.Contains("more than one"))
            throw new Exception(ex.Message);
        Console.WriteLine("      (compiled OK; build-up outside MFP failed as expected: " + ex.GetType().Name + ": " + (ex.InnerException?.Message ?? ex.Message).Split('\n')[0] + ")");
    }

    private static void AccentColor()
    {
        var c = LovenseAccent.Complement(System.Windows.Media.Color.FromRgb(0x15, 0x83, 0xBA));
        Check(c.R > c.B && c.R > 0xC0, $"blue theme -> orange, got #{c.R:X2}{c.G:X2}{c.B:X2}");
        var g = LovenseAccent.Complement(System.Windows.Media.Color.FromRgb(0x80, 0x80, 0x80));
        Check(g.R > g.B, "grey theme -> orange");
    }

    private static void PortInUse()
    {
        var (server, _, port) = StartServer(false);
        using var _s = server;
        var second = new LovenseHttpServer("HTTP", r => null, _ => { });
        Check(!second.Start(IPAddress.Loopback, port, null), "second bind must fail");
        Check(second.Error.Contains("in use"), "error text: " + second.Error);
        Check(second.InUse, "InUse must be set so the plugin retries the port");
        second.Dispose(); // a server that never started can be disposed
        server.Dispose();
        var third = new LovenseHttpServer("HTTP", r => null, _ => { });
        Check(third.Start(IPAddress.Loopback, port, null), "port must be usable again once freed");
        third.Dispose();
    }
}
