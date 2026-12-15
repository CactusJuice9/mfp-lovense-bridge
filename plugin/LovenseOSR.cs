#:plugin
#:name LovenseOSR
#:version 1.8.0
#:author CactusJuice
#:url https://github.com/CactusJuice9/mfp-lovense-bridge
#:description Lets games with Lovense integration drive MFP axes (OSR / T-code) by pretending to be Lovense Remote's Game Mode API.
#:reference System.Net.Sockets
#:reference System.Net.Primitives
#:reference System.Net.Security
#:reference System.Security.Cryptography
#:reference System.Security.Cryptography.Pkcs
#:reference System.Net.NetworkInformation
// ---------------------------------------------------------------------------------------------
//  LovenseOSR — MultiFunPlayer plugin
//
//  Pretends to be the Lovense Remote app's local "Game Mode" API, so games with Lovense
//  integration (Third Crisis, ...) can drive any MFP device (OSR / SR6 / T-code) instead.
//
//    Game --HTTP(S) POST /command--> [this plugin, inside MFP] --Axis::Value::Set--> MFP --> OSR
//
//  Each Lovense function (Vibrate, Vibrate1-3, Thrusting, Depth, ...) is routed by the user: to
//  the stroke axis (intensity = stroke speed, Depth = stroke length), to any other axis (intensity
//  as the axis value, e.g. V0/V1 for vibration motors) or nowhere. Stroker commands (Position,
//  PatternV2) move the stroke axis directly.
//
//  Install: copy LovenseOSR.cs + LovenseOSR.xaml into <MFP>\Plugins\, start MFP, open the
//  Plugins tab and start "LovenseOSR". In the game, enter IP 127.0.0.1 and port 20010
//  (or 30010 if the game insists on HTTPS).
//
//  by CactusJuice · MIT license
// ---------------------------------------------------------------------------------------------
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;

[DisplayName("LovenseOSR")]
[JsonObject(MemberSerialization = MemberSerialization.OptIn)]
public class LovenseOSRPlugin : PluginBase
{
    private static readonly Logger Log = LogManager.GetLogger("LovenseOSR");

    // ---------------------------------------------------------------- settings (saved by MFP)
    private bool _enabled = true;
    public const int DefaultHttpPort = 20010, DefaultHttpsPort = 30010;
    private int? _httpPort;   // null = default (shown greyed out in the empty box)
    private bool _httpsEnabled = true;
    private int? _httpsPort;
    private bool _listenOnLan;
    private string _axisName = "L0";
    private int _updateRate = 50;
    private double _minSpeedHz = 0.5;
    private double _maxSpeedHz = 2.5;
    private bool _scaleStroke = true;
    private int _minStrokePercent = 30;
    private int _rangeMinPercent;
    private int _rangeMaxPercent = 100;
    private int _idlePercent = 50;
    private bool _invert;
    private double _levelSmoothingSec = 0.3;
    private int _safetyTimeoutSec;
    private string _toy = LovenseToys.AllKey;
    private bool _takeControl = true;

    [JsonProperty] public bool Enabled { get => _enabled; set { if (SetAndNotify(ref _enabled, value)) { _serverDirty = true; if (!value) Engine.StopAll(); } } }
    /// <summary>Port the user typed, or null for the default (20010). 0 = HTTP off.</summary>
    [JsonProperty] public int? HttpPort { get => _httpPort; set { if (SetAndNotify(ref _httpPort, value is int p ? Math.Clamp(p, 0, 65535) : null)) { _serverDirty = true; NotifyOfPropertyChange(nameof(HttpPortText)); } } }
    [JsonProperty] public bool HttpsEnabled { get => _httpsEnabled; set { if (SetAndNotify(ref _httpsEnabled, value)) _serverDirty = true; } }
    /// <summary>Port the user typed, or null for the default (30010).</summary>
    [JsonProperty] public int? HttpsPort { get => _httpsPort; set { if (SetAndNotify(ref _httpsPort, value is int p ? Math.Clamp(p, 0, 65535) : null)) { _serverDirty = true; NotifyOfPropertyChange(nameof(HttpsPortText)); } } }
    public int EffectiveHttpPort => _httpPort ?? DefaultHttpPort;
    public int EffectiveHttpsPort => _httpsPort ?? DefaultHttpsPort;
    /// <summary>Panel text boxes: empty = default port (the box then shows it greyed out).</summary>
    public string HttpPortText { get => _httpPort?.ToString() ?? ""; set { if (TryParsePort(value, out var p)) HttpPort = p; Echo(); } }
    public string HttpsPortText { get => _httpsPort?.ToString() ?? ""; set { if (TryParsePort(value, out var p)) HttpsPort = p; Echo(); } }

    /// <summary>
    /// After a text box writes a value, show what was actually kept (clamped number, rejected junk,
    /// trimmed text). WPF ignores a change notification raised while it is writing, so it is posted.
    /// </summary>
    private void Echo([System.Runtime.CompilerServices.CallerMemberName] string property = null)
        => Execute.PostToUIThread(() => NotifyOfPropertyChange(property));

    /// <summary>Text boxes for the number settings: {Binding Fields[MinSpeedHz]}.</summary>
    public LovenseNumberFields Fields => _fields ??= new LovenseNumberFields(this);
    private LovenseNumberFields _fields;

    /// <summary>Toy dropdown: the Lovense toy the game sees. Only its functions are reported to the game
    /// and listed in the routing grid. "all" = every function, reported as a Solace Pro.</summary>
    public IReadOnlyList<LovenseToy> Toys => LovenseToys.All;
    [JsonProperty] public string Toy
    {
        get => _toy;
        set { if (value != null && SetAndNotify(ref _toy, LovenseToys.Find(value).Key)) { NotifyOfPropertyChange(nameof(ToyName)); NotifyOfPropertyChange(nameof(ToyDisplay)); ApplyToy(); } }
    }
    /// <summary>Model name reported to the game (GetToys / GetToyName).</summary>
    public string ToyName => LovenseToys.Find(_toy).ReportedName;
    /// <summary>Toy name as the dropdown shows it ("Edge", "All functions"), for the read-only view under MFP's arrow.</summary>
    public string ToyDisplay => LovenseToys.Find(_toy).Display;

    private void ApplyToy()
    {
        var toy = LovenseToys.Find(_toy);
        Engine.ToyName = toy.ReportedName;
        Engine.ShortFunctions = toy.ShortFunctions;
        Engine.FullFunctions = toy.FullFunctions;
        if (_routeRows != null)
            foreach (var row in _routeRows)
            {
                row.Shown = toy.Has(row.Channel);
                row.Label = LovenseChannels.LabelFor(row.Channel, toy);
            }
        if (_positionRow != null) _positionRow.Shown = toy.Position;
        UpdateRoutingInfo();
    }
    public string DefaultHttpPortHint => DefaultHttpPort.ToString();
    public string DefaultHttpsPortHint => DefaultHttpsPort.ToString();

    /// <summary>"" = default (null), 0..65535 = that port; anything else is rejected.</summary>
    public static bool TryParsePort(string text, out int? port)
    {
        port = null;
        text = (text ?? "").Trim();
        if (text.Length == 0) return true;
        if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) || p > 65535) return false;
        port = p;
        return true;
    }
    /// <summary>Listen on all network interfaces (game on another PC / phone) instead of only this PC.</summary>
    [JsonProperty] public bool ListenOnLan { get => _listenOnLan; set { if (SetAndNotify(ref _listenOnLan, value)) _serverDirty = true; } }
    /// <summary>The one MFP axis that strokes / follows positions (L0 on an OSR). Empty = none.</summary>
    [JsonProperty] public string AxisName
    {
        get => _axisName;
        set
        {
            if (!SetAndNotify(ref _axisName, (value ?? "").Trim())) return;
            EnsureAxisOption(_axisName);
            NotifyOfPropertyChange(nameof(StrokeAxisChoice));
            // A function already sent to this axis now means the same as "Stroker Axis Speed (<axis>)".
            if (_routeRows != null && _axisName.Length > 0)
                foreach (var row in _routeRows.Where(r => r.Target.Equals(_axisName, StringComparison.OrdinalIgnoreCase)))
                    row.Target = LovenseChannels.Stroke;
            if (_positionRow != null && _axisName.Length > 0 && _positionRow.Target.Equals(_axisName, StringComparison.OrdinalIgnoreCase))
                _positionRow.Target = LovenseChannels.StrokerAxis;
            RefreshRouteOptions(); // "Stroker Axis Speed (L0)" labels name the stroker axis, and it leaves the function lists
            UpdateRoutingInfo();
        }
    }

    /// <summary>Stroke axis dropdown: "Off" or an axis name.</summary>
    public string StrokeAxisChoice
    {
        get => string.IsNullOrEmpty(_axisName) ? LovenseChannels.Off : _axisName;
        set { if (value != null) AxisName = value == LovenseChannels.Off ? "" : value; } // null: the ComboBox is swapping its list
    }

    private List<string> _axisNames = DefaultAxisNames();
    /// <summary>Stroke axis dropdown items. Updated in place (a ComboBox whose list is swapped loses its selection).</summary>
    public BindableCollection<string> StrokeAxisOptions => _strokeAxisOptions ??= new BindableCollection<string>([LovenseChannels.Off, .. _axisNames]);
    private BindableCollection<string> _strokeAxisOptions;

    /// <summary>One dropdown per Lovense function: Stroke / Stroke length (Depth) / Off / an axis.</summary>
    public List<LovenseRouteRow> RouteRows
    {
        get
        {
            if (_routeRows == null) { _routeRows = CreateRouteRows(); ApplyToy(); }
            return _routeRows;
        }
    }

    /// <summary>What the routing grid shows: the Position line, then one dropdown per function.</summary>
    public List<LovenseRouteRow> PanelRows => _panelRows ??= [PositionRow, .. RouteRows];
    private List<LovenseRouteRow> _panelRows;

    /// <summary>Position / PatternV2: positions, so they move an axis directly (no stroking). By default
    /// the stroker axis; can be any other axis, or Off.</summary>
    public LovenseRouteRow PositionRow => _positionRow ??= new LovenseRouteRow(-1, "Position",
        PositionOptions(_axisNames, _axisName), _axisName, LovenseChannels.StrokerAxis, OnPositionChanged) { Shown = LovenseToys.Find(_toy).Position };
    private LovenseRouteRow _positionRow;
    private volatile string _positionTarget = LovenseChannels.StrokerAxis;

    /// <summary>Saved Position line: "Stroker axis" (default), "Off" or an axis name.</summary>
    [JsonProperty] public string PositionAxis
    {
        get => PositionRow.Target;
        set
        {
            var v = (value ?? "").Trim();
            if (v.Length == 0 || v.Equals(LovenseChannels.StrokerAxis, StringComparison.OrdinalIgnoreCase)
                || (_axisName.Length > 0 && v.Equals(_axisName, StringComparison.OrdinalIgnoreCase))) v = LovenseChannels.StrokerAxis;
            else if (v.Equals(LovenseChannels.Off, StringComparison.OrdinalIgnoreCase)) v = LovenseChannels.Off;
            PositionRow.Target = v;
        }
    }

    public static List<string> PositionOptions(IEnumerable<string> axes, string strokeAxis)
        => [LovenseChannels.StrokerAxis, LovenseChannels.Off, .. axes.Where(a => string.IsNullOrEmpty(strokeAxis) || !a.Equals(strokeAxis, StringComparison.OrdinalIgnoreCase))];

    private void OnPositionChanged()
    {
        _positionTarget = PositionRow.Target;
        UpdateRoutingInfo();
    }
    private List<LovenseRouteRow> _routeRows;

    /// <summary>Saved as { "Vibrate1": "V0", "Thrusting": "Stroke", ... }. Replace: the getter builds a new
    /// dictionary, so loading must go through the setter instead of filling that copy.</summary>
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public Dictionary<string, string> Routes
    {
        get => RouteRows.ToDictionary(r => LovenseChannels.All[r.Channel].Key, r => r.Target);
        set
        {
            if (value == null) return;
            foreach (var row in RouteRows)
                if (value.TryGetValue(LovenseChannels.All[row.Channel].Key, out var target) && !string.IsNullOrWhiteSpace(target))
                    row.Target = NormalizeRoute(row.Channel, target);
        }
    }

    private volatile string[] _routes;

    private string _routingInfo = "";
    /// <summary>Warnings about the routing (e.g. a channel sent to the stroke axis), shown in the panel.</summary>
    public string RoutingInfo { get => _routingInfo; private set => SetAndNotify(ref _routingInfo, value); }

    public static List<string> DefaultAxisNames() => ["L0", "L1", "L2", "R0", "R1", "R2", "V0", "V1", "V2", "A0", "A1", "A2"];

    /// <summary>Axis names of the device selected in MFP, or the usual T-code axes outside MFP.</summary>
    private static List<string> ReadAxisNames()
    {
        try
        {
            var names = DeviceAxis.All.Select(a => a.Name).Where(n => !string.IsNullOrEmpty(n)).ToList();
            if (names.Count > 0) return names;
        }
        catch { }
        return DefaultAxisNames();
    }

    /// <summary>Values a function's dropdown offers. The stroke axis itself is left out: a function sent
    /// there would fight the stroke ("Stroker Axis Speed / Depth" are the ways to drive it).</summary>
    public static List<string> RouteOptions(int channel, IEnumerable<string> axes, string strokeAxis = null)
    {
        axes = axes.Where(a => string.IsNullOrEmpty(strokeAxis) || !a.Equals(strokeAxis, StringComparison.OrdinalIgnoreCase));
        var list = new List<string>();
        if (channel is LovenseChannels.Vibrate2 or LovenseChannels.Vibrate3) list.Add(LovenseChannels.LikeMotor1);
        list.Add(LovenseChannels.Stroke);
        if (channel == LovenseChannels.Depth) list.Add(LovenseChannels.StrokeLength);
        list.Add(LovenseChannels.Off);
        list.AddRange(axes);
        return list;
    }

    private string NormalizeRoute(int channel, string target)
    {
        target = (target ?? "").Trim();
        if (target.Length == 0 || target.Equals(LovenseChannels.Off, StringComparison.OrdinalIgnoreCase)) return LovenseChannels.Off;
        if (target.Equals(LovenseChannels.Stroke, StringComparison.OrdinalIgnoreCase)) return LovenseChannels.Stroke;
        if (target.Equals(LovenseChannels.LikeMotor1, StringComparison.OrdinalIgnoreCase))
            return channel is LovenseChannels.Vibrate2 or LovenseChannels.Vibrate3 ? LovenseChannels.LikeMotor1 : LovenseChannels.Stroke;
        if (target.Equals(LovenseChannels.StrokeLength, StringComparison.OrdinalIgnoreCase))
            return channel == LovenseChannels.Depth ? LovenseChannels.StrokeLength : LovenseChannels.Stroke;
        var known = _axisNames.FirstOrDefault(a => a.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (known != null) return known;
        EnsureAxisOption(target);
        return target;
    }

    /// <summary>A saved axis the current device doesn't list stays selectable instead of vanishing.</summary>
    private void EnsureAxisOption(string axis)
    {
        if (string.IsNullOrEmpty(axis) || axis == LovenseChannels.Off || _axisNames.Contains(axis, StringComparer.OrdinalIgnoreCase)) return;
        _axisNames = [.. _axisNames, axis];
        RefreshOptions();
    }

    private void RefreshOptions()
    {
        var names = _axisNames;
        Execute.OnUIThread(() =>
        {
            foreach (var axis in names.Where(a => !StrokeAxisOptions.Contains(a)).ToList())
                StrokeAxisOptions.Add(axis);
            NotifyOfPropertyChange(nameof(StrokeAxisChoice));
        });
        RefreshRouteOptions();
    }

    private void RefreshRouteOptions()
    {
        _positionRow?.SetOptions(PositionOptions(_axisNames, _axisName), _axisName);
        if (_routeRows == null) return;
        foreach (var row in _routeRows)
            row.SetOptions(RouteOptions(row.Channel, _axisNames, _axisName), _axisName);
    }

    private void OnRouteChanged()
    {
        _routes = RouteRows.Select(r => r.Target).ToArray();
        UpdateRoutingInfo();
    }

    private void UpdateRoutingInfo()
    {
        if (_routeRows == null) return;
        var notes = new List<string>();
        if (string.IsNullOrEmpty(_axisName) && (RouteRows.Any(r => r.Shown && r.Target is LovenseChannels.Stroke or LovenseChannels.StrokeLength or LovenseChannels.LikeMotor1)
                                                 || (_positionRow is { Shown: true } && _positionRow.Target == LovenseChannels.StrokerAxis)))
            notes.Add("No Stroker Axis selected: lines set to Stroker Axis do nothing.");
        RoutingInfo = string.Join("\n", notes);
    }

    // (MFP plugins must not declare constructors, so the rows are created on first use.)
    private List<LovenseRouteRow> CreateRouteRows()
    {
        _routeRows = Enumerable.Range(0, LovenseChannels.Count)
            .Select(c => new LovenseRouteRow(c, LovenseChannels.All[c].Label, RouteOptions(c, _axisNames, _axisName), _axisName, LovenseChannels.DefaultRoute(c), OnRouteChanged))
            .ToList();
        OnRouteChanged();
        return _routeRows;
    }
    [JsonProperty] public int UpdateRate { get => _updateRate; set => SetAndNotify(ref _updateRate, Math.Clamp(value, 10, 200)); }
    /// <summary>Strokes per second at the lowest intensity.</summary>
    [JsonProperty] public double MinSpeedHz { get => _minSpeedHz; set => SetAndNotify(ref _minSpeedHz, Math.Clamp(value, 0.05, 10)); }
    /// <summary>Strokes per second at full intensity (20/20).</summary>
    [JsonProperty] public double MaxSpeedHz { get => _maxSpeedHz; set => SetAndNotify(ref _maxSpeedHz, Math.Clamp(value, 0.05, 10)); }
    /// <summary>Stroke length grows with intensity (from MinStrokePercent to the full range).</summary>
    [JsonProperty] public bool ScaleStroke { get => _scaleStroke; set => SetAndNotify(ref _scaleStroke, value); }
    [JsonProperty] public int MinStrokePercent { get => _minStrokePercent; set => SetAndNotify(ref _minStrokePercent, Math.Clamp(value, 0, 100)); }
    /// <summary>Usable part of the axis, %. MFP's own output-target limits still apply on top.</summary>
    [JsonProperty] public int RangeMinPercent { get => _rangeMinPercent; set => SetAndNotify(ref _rangeMinPercent, Math.Clamp(value, 0, 100)); }
    [JsonProperty] public int RangeMaxPercent { get => _rangeMaxPercent; set => SetAndNotify(ref _rangeMaxPercent, Math.Clamp(value, 0, 100)); }
    /// <summary>Where the axis rests when the game stops, %.</summary>
    [JsonProperty] public int IdlePercent { get => _idlePercent; set => SetAndNotify(ref _idlePercent, Math.Clamp(value, 0, 100)); }
    [JsonProperty] public bool Invert { get => _invert; set => SetAndNotify(ref _invert, value); }
    /// <summary>How quickly speed follows intensity changes (seconds). 0 = instant.</summary>
    [JsonProperty] public double LevelSmoothingSec { get => _levelSmoothingSec; set => SetAndNotify(ref _levelSmoothingSec, Math.Clamp(value, 0, 5)); }
    /// <summary>Stop if the game sends nothing for this many seconds. 0 = never.</summary>
    [JsonProperty] public int SafetyTimeoutSec { get => _safetyTimeoutSec; set => SetAndNotify(ref _safetyTimeoutSec, Math.Clamp(value, 0, 3600)); }
    /// <summary>While the game drives an axis, turn off that axis's MFP motion provider, script and
    /// auto-home (MFP ignores or overrides external values otherwise); restored when the game goes idle.</summary>
    [JsonProperty] public bool TakeControl { get => _takeControl; set { if (SetAndNotify(ref _takeControl, value) && !value) _releaseRequested = true; } }

    /// <summary>Settings format version, for one-time upgrades of saved configs.</summary>
    [JsonProperty] public int SettingsVersion { get; set; } = CurrentSettingsVersion;
    private const int CurrentSettingsVersion = 5;

    /// <summary>MFP loads/saves [JsonProperty] settings here; upgrade old configs before they are applied.</summary>
    public override void HandleSettings(JObject settings, SettingsAction action)
    {
        if (action == SettingsAction.Loading && settings != null)
            UpgradeSettings(settings);
        base.HandleSettings(settings, action);
        if (action == SettingsAction.Loading) _fields?.Refresh();
    }

    /// <summary>
    /// v1 (no SettingsVersion) saved the old default toy "lush"; v2 defaults to "solace pro".
    /// v3: ports are empty unless the user typed one (the saved old defaults become empty again), and
    /// the single "Vibration axis" becomes a route of the vibration motors to that axis.
    /// v4: toy name -> Toy dropdown. v5: routes left at the old defaults take the new ones.
    /// </summary>
    public static void UpgradeSettings(JObject settings)
    {
        var version = settings["SettingsVersion"]?.Type == JTokenType.Integer ? (int)settings["SettingsVersion"] : 1;
        if (version < 2 && string.Equals((string)settings["ToyName"], "lush", StringComparison.OrdinalIgnoreCase))
            settings["ToyName"] = "solace pro";
        if (version < 3)
        {
            if (settings["HttpPort"]?.Type == JTokenType.Integer && (int)settings["HttpPort"] == DefaultHttpPort) settings.Remove("HttpPort");
            if (settings["HttpsPort"]?.Type == JTokenType.Integer && (int)settings["HttpsPort"] == DefaultHttpsPort) settings.Remove("HttpsPort");
            var vib = ((string)settings["VibrateAxisName"])?.Trim();
            if (!string.IsNullOrEmpty(vib) && settings["Routes"] == null)
                settings["Routes"] = new JObject { ["Vibrate1"] = vib };
            settings.Remove("VibrateAxisName");
        }
        if (version < 4)
        {
            // The free "toy name" box became the Toy dropdown. "solace pro" was the default, which
            // reported every function: that is now "All functions". A known toy name picks that toy.
            var name = ((string)settings["ToyName"])?.Trim() ?? "";
            var toy = LovenseToys.All.FirstOrDefault(t => t.Key != LovenseToys.AllKey && t.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (settings["Toy"] == null)
                settings["Toy"] = toy == null || toy.Key == "solace pro" ? LovenseToys.AllKey : toy.Key;
            settings.Remove("ToyName");
        }
        if (version < 5 && settings["Routes"] is JObject routes)
        {
            // New defaults (Thrusting/Depth on the stroke, Vibrate 1/2 on V0/V1, the rest off). Routes
            // still exactly at the old defaults (everything on the stroke) were never chosen: drop them.
            var untouched = Enumerable.Range(0, LovenseChannels.Count).All(c =>
                string.Equals((string)routes[LovenseChannels.All[c].Key], LovenseChannels.OldDefaultRoute(c), StringComparison.OrdinalIgnoreCase));
            if (untouched) settings.Remove("Routes");
        }
        settings["SettingsVersion"] = CurrentSettingsVersion;
    }

    // ---------------------------------------------------------------- status (UI only)
    private string _statusText = "Starting...";
    private string _serverStatus = "";
    private string _connectInfo = "";
    private string _connectShort = "";
    private string _activity = "";
    private string _logText = "";
    public string StatusText { get => _statusText; private set => SetAndNotify(ref _statusText, value); }
    public string ServerStatus { get => _serverStatus; private set => SetAndNotify(ref _serverStatus, value); }
    /// <summary>What to type into the game's Lovense settings (IP + port), shown in the panel.</summary>
    public string ConnectInfo { get => _connectInfo; private set => SetAndNotify(ref _connectInfo, value); }
    /// <summary>Panel line: just the IP and ports, e.g. "IP 127.0.0.1    Port 20010    HTTPS 30010".</summary>
    public string ConnectLine { get => _connectLine; private set => SetAndNotify(ref _connectLine, value); }
    private string _connectLine = "";
    /// <summary>One-line version for the toolbar, e.g. "Game: 127.0.0.1 : 20010".</summary>
    public string ConnectShort { get => _connectShort; private set => SetAndNotify(ref _connectShort, value); }
    public string Activity { get => _activity; private set => SetAndNotify(ref _activity, value); }
    public string LogText { get => _logText; private set => SetAndNotify(ref _logText, value); }

    // ---------------------------------------------------------------- runtime
    public LovenseEngine Engine { get; } = new LovenseEngine();
    private readonly ConcurrentQueue<string> _log = new();
    private volatile bool _serverDirty = true;
    private volatile bool _logDirty;
    private LovenseHttpServer _http;
    private LovenseHttpServer _https;
    private X509Certificate2 _cert;

    private readonly LovenseMotion _motion = new();

    protected override void OnInitialize()
    {
        ApplyToy();
        Engine.Logger = AddLog;
        _ = RouteRows;
        var saved = _axisNames.Except(DefaultAxisNames(), StringComparer.OrdinalIgnoreCase);
        _axisNames = ReadAxisNames().Union(saved, StringComparer.OrdinalIgnoreCase).ToList();
        RefreshOptions();
        AddLog("Plugin started.");
        StartThread(OutputLoop);
        StartThread(ServerLoop);
    }

    protected override void OnDispose()
    {
        try { Execute.OnUIThread(() => _settingsWindow?.Close()); } catch { }
        try { ReleaseControl(); } catch { }
        StopServers();
        _cert?.Dispose();
    }

    // ================================================================ buttons (Stylet actions)
    private System.Windows.Window _settingsWindow;

    /// <summary>Opens the settings in their own window (the "SettingsContent" template of the panel's
    /// XAML, bound to this plugin), so the MFP panel itself stays small. A second click brings it forward.</summary>
    public void OpenSettings()
    {
        if (_settingsWindow != null) { _settingsWindow.Activate(); return; }
        if (View is not System.Windows.FrameworkElement view || view.TryFindResource("SettingsContent") is not System.Windows.DataTemplate template)
        {
            AddLog("Settings window: panel template not found.");
            return;
        }

        var owner = System.Windows.Window.GetWindow(view);
        var w = new System.Windows.Window
        {
            Title = "LovenseOSR settings",
            Width = 690,
            SizeToContent = System.Windows.SizeToContent.Height,
            MaxHeight = System.Windows.SystemParameters.WorkArea.Height - 40,
            Owner = owner,
            WindowStartupLocation = owner != null ? System.Windows.WindowStartupLocation.CenterOwner : System.Windows.WindowStartupLocation.CenterScreen,
            Content = this,
            ContentTemplate = template,
            DataContext = this,
            ShowInTaskbar = false,
        };
        // The panel's styles, MFP's theme colours and font, and Stylet actions (buttons) for this window.
        foreach (var key in view.Resources.Keys) w.Resources[key] = view.Resources[key];
        w.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "MaterialDesignPaper");
        w.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "MaterialDesignBody");
        w.FontFamily = System.Windows.Documents.TextElement.GetFontFamily(view);
        w.FontSize = System.Windows.Documents.TextElement.GetFontSize(view);
        Stylet.Xaml.View.SetActionTarget(w, this);
        w.SourceInitialized += (_, _) => LovenseWindowFrame.Apply(w);
        w.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow = w;
        w.Show();
    }

    public void StopMotion() { Engine.StopAll(); AddLog("Stopped from the plugin panel."); }

    public void TestStroke()
    {
        // Simulates a game command: half intensity for 5 seconds.
        var req = JObject.Parse("{\"command\":\"Function\",\"action\":\"Vibrate:10\",\"timeSec\":5,\"apiVer\":1}");
        Engine.HandleCommand(req, "panel test");
    }

    public void ClearLog() { while (_log.TryDequeue(out _)) { } _logDirty = true; }

    // ================================================================ servers
    private void ServerLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (_serverDirty)
                {
                    _serverDirty = false;
                    RestartServers();
                }
                else if (DateTime.UtcNow >= _portRetryAt)
                    RetryBusyPorts();
            }
            catch (Exception e) { AddLog("Server error: " + e.Message); }

            token.WaitHandle.WaitOne(250);
        }

        StopServers();
    }

    /// <summary>A port that was in use is tried again every few seconds, quietly: when MFP reloads the
    /// plugin the old copy may still hold the ports for a moment, and a second MFP (or Lovense Remote)
    /// may be closed later. Ports that did start are left alone, so a connected game is not dropped.</summary>
    private const double PortRetrySec = 3;
    private DateTime _portRetryAt = DateTime.MaxValue;
    private int _httpWanted, _httpsWanted;

    private void RestartServers()
    {
        StopServers();
        _portRetryAt = DateTime.MaxValue;
        _httpWanted = _httpsWanted = 0;
        if (!_enabled)
        {
            ServerStatus = "Disabled";
            ConnectInfo = "Plugin is disabled - turn it on to let games connect.";
            ConnectShort = "";
            return;
        }

        _httpWanted = EffectiveHttpPort;
        _httpsWanted = _httpsEnabled ? EffectiveHttpsPort : 0;
        StartMissingServers(AddLog);
    }

    private void RetryBusyPorts()
    {
        _portRetryAt = DateTime.MaxValue;
        if (!_enabled) return;
        bool httpWas = _http != null, httpsWas = _https != null;
        StartMissingServers(null);
        if ((_http != null && !httpWas) || (_https != null && !httpsWas))
            AddLog("A port that was in use is free now.");
    }

    /// <summary>Starts the wanted servers that are not running. log null = a quiet retry: nothing is
    /// logged unless a server now starts.</summary>
    private void StartMissingServers(Action<string> log)
    {
        var quiet = log == null;
        Action<string> serverLog = quiet ? _ => { } : log;
        var address = _listenOnLan ? IPAddress.Any : IPAddress.Loopback;
        var parts = new List<string>();
        var busy = false;
        var started = false;

        if (_httpWanted > 0)
        {
            if (_http == null)
            {
                var server = new LovenseHttpServer("HTTP", HandleRequest, serverLog);
                if (server.Start(address, _httpWanted, null)) { _http = server; started = true; }
                else { busy |= server.InUse; server.Dispose(); parts.Add($"HTTP :{_httpWanted} FAILED ({server.Error})"); }
            }
            if (_http != null) parts.Insert(0, $"HTTP :{_httpWanted}");
        }

        if (_httpsWanted > 0)
        {
            if (_https == null)
            {
                try
                {
                    _cert ??= LovenseHttpServer.CreateSelfSignedCertificate();
                    var server = new LovenseHttpServer("HTTPS", HandleRequest, serverLog);
                    if (server.Start(address, _httpsWanted, _cert)) { _https = server; started = true; }
                    else { busy |= server.InUse; server.Dispose(); parts.Add($"HTTPS :{_httpsWanted} FAILED ({server.Error})"); }
                }
                catch (Exception e) { parts.Add("HTTPS FAILED (" + e.Message + ")"); }
            }
            if (_https != null) parts.Add($"HTTPS :{_httpsWanted}");
        }

        if (busy) _portRetryAt = DateTime.UtcNow.AddSeconds(PortRetrySec);
        if (quiet && !started) return;

        ServerStatus = (_listenOnLan ? "LAN " : "local ") + string.Join(", ", parts);
        AddLog("Listening: " + ServerStatus);
        if (busy && !quiet) AddLog($"Trying the busy port again every {PortRetrySec:0} s.");
        UpdateConnectInfo(_http != null ? _httpWanted : 0, _https != null ? _httpsWanted : 0);
    }

    /// <summary>Builds the "enter this in the game" text from the ports that really started.</summary>
    private void UpdateConnectInfo(int httpPort, int httpsPort)
    {
        var lanIps = _listenOnLan ? GetLanAddresses() : new List<string>();
        var (info, shortInfo) = FormatConnectInfo(httpPort, httpsPort, lanIps);
        ConnectInfo = info;
        ConnectShort = shortInfo;
        ConnectLine = FormatConnectLine(httpPort, httpsPort, lanIps);
        foreach (var line in info.Split('\n')) AddLog(line);
    }

    public static (string Info, string Short) FormatConnectInfo(int httpPort, int httpsPort, IReadOnlyList<string> lanIps)
    {
        if (httpPort <= 0 && httpsPort <= 0)
            return ("Not listening - no game can connect. Check the log (is Lovense Remote running?).", "Game: not listening");

        var port = httpPort > 0 ? httpPort : httpsPort;
        var sb = new StringBuilder();
        sb.Append($"In the game's Lovense settings enter:  IP 127.0.0.1   Port {port}");
        if (httpPort <= 0) sb.Append("  (HTTPS)");
        if (httpPort > 0 && httpsPort > 0) sb.Append($"\nIf the game only offers HTTPS (\"SSL\"), use port {httpsPort} instead.");
        if (lanIps.Count > 0)
            sb.Append($"\nGame on another device on your network: IP {string.Join(" or ", lanIps)}   Port {port}");
        return (sb.ToString(), $"Game: 127.0.0.1 : {port}");
    }

    public static string FormatConnectLine(int httpPort, int httpsPort, IReadOnlyList<string> lanIps)
    {
        if (httpPort <= 0 && httpsPort <= 0) return "Not listening (see the log in Settings)";
        var parts = new List<string> { "IP 127.0.0.1" };
        if (httpPort > 0) parts.Add($"Port {httpPort}");
        if (httpsPort > 0) parts.Add($"HTTPS {httpsPort}");
        if (lanIps.Count > 0) parts.Add($"LAN IP {string.Join(" / ", lanIps)}");
        return string.Join("    ", parts);
    }

    /// <summary>IPv4 addresses of network adapters that are up (best guess first: ones with a gateway).</summary>
    private static List<string> GetLanAddresses()
    {
        var result = new List<(string Ip, bool HasGateway)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var a in props.UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address) && !a.Address.ToString().StartsWith("169.254."))
                        result.Add((a.Address.ToString(), hasGateway));
            }
        }
        catch { }
        return result.OrderByDescending(r => r.HasGateway).Select(r => r.Ip).Distinct().ToList();
    }

    private void StopServers()
    {
        _http?.Dispose(); _http = null;
        _https?.Dispose(); _https = null;
    }

    private LovenseHttpResponse HandleRequest(LovenseHttpRequest req)
    {
        if (req.Method == "GET" && req.Path.Trim('/').Equals("status", StringComparison.OrdinalIgnoreCase))
            return LovenseHttpResponse.Json(200, StatusJson());
        if (!_enabled)
            return LovenseHttpResponse.Json(200, LovenseEngine.Error(500, "Disabled"));
        return LovenseRouter.Route(Engine, req);
    }

    private string SafeArgs(string action)
    {
        try { return string.Join(", ", GetActionArgumentTypes(action).Select(t => t.Name)); }
        catch (Exception e) { return "error: " + e.Message; }
    }

    /// <summary>GET /status — for debugging in a browser: plugin state, live MFP axis values, log.</summary>
    private JObject StatusJson()
    {
        var s = Engine.Snapshot();
        var axes = new JObject();
        var routed = (_routes ?? []).Append(_positionTarget).Where(r => !LovenseChannels.IsSpecial(r));
        foreach (var name in new[] { _axisName }.Concat(routed).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!DeviceAxis.TryParse(name, out var axis)) { axes[name] = "unknown axis - check the axis name / selected device in MFP"; continue; }
            var info = new JObject();
            foreach (var p in new[] { "Axis::Value", "Axis::TransitionValue", "Axis::ScriptValue", "Axis::MotionProviderValue" })
                try { info[p.Split("::")[1]] = Math.Round(ReadProperty<DeviceAxis, double>(p, axis), 4); } catch (Exception e) { info[p] = "error: " + e.Message; }
            foreach (var p in new[] { "Axis::Bypass::Transition", "Axis::Bypass::Script", "Axis::Bypass::MotionProvider", "Axis::Invalid", "Axis::IsAutoHoming" })
                try { info[p.Replace("Axis::", "")] = ReadProperty<DeviceAxis, bool>(p, axis); } catch (Exception e) { info[p] = "error: " + e.Message; }
            try { info["MotionProvider"] = ReadProperty<DeviceAxis, string>("Axis::MotionProvider", axis); } catch (Exception e) { info["MotionProvider"] = "error: " + e.Message; }
            axes[name] = info;
        }

        return new JObject
        {
            ["enabled"] = _enabled,
            ["server"] = ServerStatus,
            ["connect"] = ConnectInfo,
            ["toy"] = _toy,
            ["positionAxis"] = _positionTarget,
            ["mode"] = s.Mode.ToString(),
            ["intensity"] = Math.Round(s.Level * 20, 2),
            ["channels"] = new JObject(Enumerable.Range(0, LovenseChannels.Count).Select(c => new JProperty(LovenseChannels.All[c].Key,
                new JObject { ["level"] = Math.Round(s.Channels[c] * 20, 2), ["route"] = _routes?[c] }))),
            ["strokesPerSecond"] = Math.Round(_motion.CurrentHz, 3),
            ["position"] = Math.Round(s.Position, 4),
            ["mfpAxisValues"] = axes,
            ["lastClient"] = s.LastClient,
            ["valueSetArgs"] = SafeArgs("Axis::Value::Set"),
            ["valueActions"] = new JArray(AvailableActions.Where(a => a.StartsWith("Axis::Value", StringComparison.Ordinal)).ToArray()),
            ["axisProperties"] = new JArray(AvailableProperties.Where(a => a.StartsWith("Axis::", StringComparison.Ordinal)).ToArray()),
            ["log"] = new JArray(_log.Reverse().Take(30)),
        };
    }

    // ================================================================ output
    private void OutputLoop(CancellationToken token)
    {
        var sw = Stopwatch.StartNew();
        var last = sw.Elapsed.TotalSeconds;
        var nextUi = 0.0;
        var nextMeter = 0.0;

        while (!token.IsCancellationRequested)
        {
            var period = 1.0 / _updateRate;
            var now = sw.Elapsed.TotalSeconds;
            var dt = Math.Clamp(now - last, 0.001, 0.25);
            last = now;

            try { Tick(dt, period); }
            catch (Exception e) { AddLog("Output error: " + e.Message); token.WaitHandle.WaitOne(500); }

            if (now >= nextMeter)
            {
                nextMeter = now + 1.0 / 30;
                UpdateMeters();
            }

            if (now >= nextUi)
            {
                nextUi = now + 0.2;
                UpdateUi();
            }

            // Sleep until the next tick. MFP interpolates between our points, so jitter is harmless.
            var wait = period - (sw.Elapsed.TotalSeconds - now);
            if (wait > 0)
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(wait));
        }
    }

    private void Tick(double dt, double period)
    {
        var nowMs = Engine.Clock();

        if (_safetyTimeoutSec > 0 && Engine.IsActive(nowMs) && nowMs - Engine.LastCommandAt > _safetyTimeoutSec * 1000.0)
        {
            Engine.StopAll();
            AddLog($"Safety stop: no command from the game for {_safetyTimeoutSec} s.");
        }

        var m = _motion;
        m.StrokeAxis = _axisName;
        m.Routes = _routes;
        m.PositionAxis = _positionTarget;
        m.MinSpeedHz = _minSpeedHz;
        m.MaxSpeedHz = _maxSpeedHz;
        m.ScaleStroke = _scaleStroke;
        m.MinStroke = _minStrokePercent / 100.0;
        m.RangeMin = _rangeMinPercent / 100.0;
        m.RangeMax = _rangeMaxPercent / 100.0;
        m.Idle = _idlePercent / 100.0;
        m.Invert = _invert;
        m.LevelSmoothingSec = _levelSmoothingSec;

        var wasIdle = m.IsIdle;
        var outputs = m.Tick(Engine.Evaluate(nowMs), dt, period);

        if (_releaseRequested) { _releaseRequested = false; ReleaseControl(); }
        if (_takeControl && !m.IsIdle)
        {
            foreach (var o in outputs) TakeOverAxis(o.Axis);
            _releaseAt = double.NaN;
        }

        foreach (var o in outputs)
            Send(o.Axis, o.Value, o.DurationSec, o.Continuous);

        if (!wasIdle && m.IsIdle)
        {
            AddLog("Idle.");
            _releaseAt = nowMs + 1000; // let the move back to the rest position finish first
        }

        if (m.IsIdle && double.IsFinite(_releaseAt) && nowMs >= _releaseAt)
        {
            _releaseAt = double.NaN;
            ReleaseControl();
        }
    }

    // ---------------------------------------------------------------- axis takeover
    // MFP only applies external values ("Axis::Value::Set") when the axis has no motion provider
    // selected and no active script; with a motion provider selected, auto-home also keeps pulling
    // the axis home. So while the game plays we temporarily: deselect the motion provider, bypass
    // the script and disable auto-home — and put all three back when the game goes idle.
    private sealed record AxisBackup(string MotionProvider, bool BypassScript, bool AutoHome);
    private readonly Dictionary<string, AxisBackup> _controlled = [];
    private double _releaseAt = double.NaN;
    private volatile bool _releaseRequested;

    private void TakeOverAxis(string axisName)
    {
        if (string.IsNullOrEmpty(axisName) || _controlled.ContainsKey(axisName) || !DeviceAxis.TryParse(axisName, out var axis))
            return;

        T Read<T>(string p, T fallback) { try { return ReadProperty<DeviceAxis, T>(p, axis); } catch { return fallback; } }
        var backup = new AxisBackup(Read<string>("Axis::MotionProvider", null), Read("Axis::Bypass::Script", false), Read("Axis::AutoHomeEnabled", false));
        _controlled[axisName] = backup;

        var changed = new List<string>();
        if (!string.IsNullOrEmpty(backup.MotionProvider)) { InvokeAction<DeviceAxis, string>("Axis::MotionProvider::Set", axis, null, true); changed.Add($"motion provider \"{backup.MotionProvider}\" off"); }
        if (!backup.BypassScript) { InvokeAction("Axis::Bypass::Script::Set", axis, true, true); changed.Add("script bypassed"); }
        if (backup.AutoHome) { InvokeAction("Axis::AutoHomeEnabled::Set", axis, false, true); changed.Add("auto-home off"); }
        AddLog($"Took control of {axisName}" + (changed.Count > 0 ? $" ({string.Join(", ", changed)})." : "."));
    }

    private void ReleaseControl()
    {
        foreach (var (axisName, backup) in _controlled.ToList())
        {
            if (!DeviceAxis.TryParse(axisName, out var axis)) continue;
            try
            {
                if (!string.IsNullOrEmpty(backup.MotionProvider)) InvokeAction("Axis::MotionProvider::Set", axis, backup.MotionProvider, true);
                if (!backup.BypassScript) InvokeAction("Axis::Bypass::Script::Set", axis, false, true);
                if (backup.AutoHome) InvokeAction("Axis::AutoHomeEnabled::Set", axis, true, true);
                AddLog($"Gave {axisName} back to MFP (settings restored).");
            }
            catch (Exception e) { AddLog($"Could not restore {axisName}: {e.Message}"); }
        }
        _controlled.Clear();
    }

    private void Send(string axisName, double value, double durationSec, bool continuous)
    {
        if (string.IsNullOrEmpty(axisName) || !DeviceAxis.TryParse(axisName, out var axis))
            return;

        _setValue ??= BuildSetValue();
        _setValue?.Invoke(axis, Math.Clamp(value, 0, 1), Math.Max(0, durationSec), continuous);
    }

    private Action<DeviceAxis, double, double, bool> _setValue;

    /// <summary>
    /// "Axis::Value::Set" is (axis, value 0..1, duration s) in older MFP and
    /// (axis, value, duration, DeviceAxisUpdateType) in 1.34.x. That enum is internal to MFP, so the
    /// 4-argument call is built by reflection.
    /// </summary>
    private Action<DeviceAxis, double, double, bool> BuildSetValue()
    {
        const string action = "Axis::Value::Set";
        IReadOnlyList<Type> types;
        try { types = GetActionArgumentTypes(action); }
        catch (Exception e) { AddLog($"{action} not available yet: {e.Message}"); return null; }

        if (types == null || types.Count < 3)
        {
            AddLog($"{action} not available yet.");
            return null;
        }

        if (types.Count == 3)
        {
            AddLog($"Using {action}(axis, value, duration).");
            return (a, v, d, _) => InvokeAction(action, a, v, d, true);
        }

        var enumType = types[3];
        if (types.Count != 4 || !enumType.IsEnum)
        {
            AddLog($"Unsupported {action} signature: {string.Join(", ", types.Select(t => t.Name))}. Update the plugin.");
            return (_, _, _, _) => { };
        }

        var values = Enum.GetValues(enumType);
        object Pick(string name, int fallback) => Enum.GetNames(enumType).Contains(name) ? Enum.Parse(enumType, name) : values.GetValue(Math.Min(fallback, values.Length - 1));
        // Tested in MFP 1.34.4: values sent as PolledUpdate never reach fixed-rate outputs (serial /
        // UDP / WebSocket T-code, i.e. an OSR), so everything is sent as FixedUpdate; MFP interpolates
        // over the given duration either way.
        var fixedUpdate = Pick("FixedUpdate", 0);
        var polledUpdate = fixedUpdate;

        var invoke = typeof(PluginBase)
            .GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            .First(m => m.Name == "InvokeAction" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 4)
            .MakeGenericMethod(typeof(DeviceAxis), typeof(double), typeof(double), enumType);

        AddLog($"Using {action}(axis, value, duration, {enumType.Name}).");
        return (a, v, d, continuous) => invoke.Invoke(this, [action, a, v, d, continuous ? fixedUpdate : polledUpdate, true]);
    }

    // ================================================================ UI / log
    private void UpdateUi()
    {
        var s = Engine.Snapshot();
        StatusText = !_enabled ? "Disabled"
            : s.Mode != LovenseEngine.Mode.Idle ? s.Mode.ToString()
            : _http == null && _https == null ? "Port busy" // another program has the ports (retried every few seconds)
            : "Waiting for game";
        Activity = s.Mode switch
        {
            LovenseEngine.Mode.Levels => (_motion.Level > 0 ? $"Stroke {_motion.Level * 20:0.#}/20  →  {_motion.CurrentHz:0.00} strokes/s" : "Stroke off") + AxisActivity(),
            LovenseEngine.Mode.Position or LovenseEngine.Mode.PatternV2 => $"Position {s.Position * 100:0}%",
            _ => s.LastClient == null ? "No game has connected yet" : $"Last game request: {s.LastClient}, {s.SecondsSinceCommand:0}s ago",
        };

        if (_logDirty)
        {
            _logDirty = false;
            LogText = string.Join(Environment.NewLine, _log.Reverse());
        }
    }

    /// <summary>Live bars under each function: what the game is sending right now (0..1).</summary>
    private void UpdateMeters()
    {
        var s = Engine.Snapshot();
        foreach (var row in RouteRows)
            row.Level = s.Channels != null && row.Channel < s.Channels.Length ? s.Channels[row.Channel] : 0;
        PositionRow.Level = s.Mode is LovenseEngine.Mode.Position or LovenseEngine.Mode.PatternV2 ? s.Position : 0;
    }

    private string AxisActivity()
    {
        var active = _motion.AxisLevels.Where(kv => kv.Value > 0).Select(kv => $"{kv.Key} {kv.Value * 100:0}%").ToList();
        return active.Count > 0 ? "   " + string.Join(", ", active) : "";
    }

    private void AddLog(string line)
    {
        Log.Info(line);
        _log.Enqueue($"{DateTime.Now:HH:mm:ss}  {line}");
        while (_log.Count > 200 && _log.TryDequeue(out _)) { }
        _logDirty = true;
    }
}

/// <summary>
/// The number settings as text, for the panel's text boxes. Accepts "0,5" as well as "0.5"; an empty
/// or unreadable entry is dropped and the box shows the current value again, and a clamped value
/// shows as clamped (with plain number bindings WPF keeps showing what was typed).
/// </summary>
public sealed class LovenseNumberFields(object owner) : PropertyChangedBase
{
    private static readonly IFormatProvider Inv = System.Globalization.CultureInfo.InvariantCulture;

    public string this[string name]
    {
        get => owner.GetType().GetProperty(name)?.GetValue(owner) switch
        {
            double d => d.ToString("0.###", Inv),
            int i => i.ToString(Inv),
            _ => "",
        };
        set
        {
            var p = owner.GetType().GetProperty(name);
            var text = (value ?? "").Trim().Replace(',', '.');
            if (p != null && double.TryParse(text, System.Globalization.NumberStyles.Float, Inv, out var d) && double.IsFinite(d))
            {
                if (p.PropertyType == typeof(int)) p.SetValue(owner, (int)Math.Clamp(Math.Round(d), int.MinValue, int.MaxValue));
                else if (p.PropertyType == typeof(double)) p.SetValue(owner, d);
            }
            Execute.PostToUIThread(Refresh); // PropertyChangedBase.Refresh: every box re-reads
        }
    }
}

/// <summary>A dropdown entry: the saved value ("Stroke", "V0", ...) and what the panel shows ("Stroker Axis Speed (L0)", "V0").</summary>
public sealed class LovenseRouteOption(string value, string display) : PropertyChangedBase
{
    private string _display = display;
    public string Value { get; } = value;
    public string Display { get => _display; set => SetAndNotify(ref _display, value); }
    public override string ToString() => Display;
}

/// <summary>A second colour that goes with the user's MFP theme: MFP sets the secondary colour equal to
/// the primary one, so the primary colour's hue is turned around (blue -> orange), kept bright enough
/// to read on a dark or light background.</summary>
public static class LovenseAccent
{
    public static System.Windows.Media.Brush Brush()
    {
        var primary = System.Windows.Application.Current?.TryFindResource("PrimaryHueMidBrush") as System.Windows.Media.SolidColorBrush;
        var brush = new System.Windows.Media.SolidColorBrush(Complement(primary?.Color ?? System.Windows.Media.Color.FromRgb(0x15, 0x83, 0xBA)));
        brush.Freeze();
        return brush;
    }

    public static System.Windows.Media.Color Complement(System.Windows.Media.Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), l = (max + min) / 2, d = max - min;
        double h = 0, sat = 0;
        if (d > 0)
        {
            sat = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
            h /= 6;
        }
        if (sat < 0.25) { h = 210 / 360.0; sat = 0.8; } // grey theme: comes out plain orange
        h = (h + 0.5) % 1;
        l = Math.Clamp(l, 0.55, 0.65);
        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1; if (t > 1) t -= 1;
            return t < 1 / 6.0 ? p + (q - p) * 6 * t : t < 0.5 ? q : t < 2 / 3.0 ? p + (q - p) * (2 / 3.0 - t) * 6 : p;
        }
        var q2 = l < 0.5 ? l * (1 + sat) : l + sat - l * sat;
        var p2 = 2 * l - q2;
        byte To(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
        return System.Windows.Media.Color.FromRgb(To(Hue(p2, q2, h + 1 / 3.0)), To(Hue(p2, q2, h)), To(Hue(p2, q2, h - 1 / 3.0)));
    }
}

/// <summary>One line of the routing table in the panel: a Lovense function and where it goes.</summary>
public sealed class LovenseRouteRow : PropertyChangedBase
{
    private readonly Action _changed;
    private string _target;
    private string _strokeAxis;
    private List<string> _wanted = [];

    public LovenseRouteRow(int channel, string label, List<string> options, string strokeAxis, string target, Action changed)
    {
        Channel = channel;
        _label = label;
        _target = target;
        _changed = changed;
        SetOptions(options, strokeAxis);
    }

    public int Channel { get; }
    /// <summary>Grid cell width: Position (channel -1) spans both columns of the two-column grid.</summary>
    public double CellWidth => Channel < 0 ? 528 : 260;
    public double BarWidth => CellWidth - 10;
    /// <summary>Position is drawn apart (accent colour, bold): it is a place, not an intensity.</summary>
    public bool IsPosition => Channel < 0;
    /// <summary>Position's colour: the opposite hue of the MFP theme colour (orange for a blue theme).</summary>
    public System.Windows.Media.Brush AccentBrush => LovenseAccent.Brush();
    private string _label;
    /// <summary>"Vibrate" for a one-motor toy, "Vibrate 1" when the toy has more motors.</summary>
    public string Label { get => _label; set => SetAndNotify(ref _label, value); }

    /// <summary>Only the functions of the selected toy are shown.</summary>
    private bool _shown = true;
    public bool Shown { get => _shown; set { if (SetAndNotify(ref _shown, value)) NotifyOfPropertyChange(nameof(RowVisibility)); } }
    public System.Windows.Visibility RowVisibility => _shown ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;


    /// <summary>What the game sends on this function right now, 0..1 (the bar under it). Only changes
    /// of at least 0.5 % notify, so an idle panel costs nothing.</summary>
    private double _level;
    public double Level
    {
        get => _level;
        set
        {
            value = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
            if (Math.Abs(value - _level) < 0.005 && !(value == 0 && _level != 0)) return;
            _level = value;
            NotifyOfPropertyChange();
        }
    }

    /// <summary>What the dropdown lists (its SelectedValue is Target). Only changed on the UI thread
    /// (MFP loads settings on another thread, and WPF throws if a bound list changes there) and only
    /// item by item: a ComboBox whose ItemsSource is swapped loses its selection.</summary>
    public BindableCollection<LovenseRouteOption> Choices { get; } = new();

    /// <summary>Saved values, in dropdown order.</summary>
    public List<string> Options => _wanted;

    public string Target
    {
        get => _target;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return; // the ComboBox briefly clears it while its options change
            if (!_wanted.Contains(value)) { _wanted = [.. _wanted, value]; Sync(); }
            if (SetAndNotify(ref _target, value)) { NotifyOfPropertyChange(nameof(TargetDisplay)); _changed?.Invoke(); }
        }
    }

    /// <summary>Where this function goes, as text (read-only view under MFP's expand arrow).</summary>
    public string TargetDisplay => Describe(_target, _strokeAxis);

    /// <summary>Panel text for a saved value: the stroke options name the axis they move.</summary>
    public static string Describe(string value, string strokeAxis)
    {
        var axis = string.IsNullOrEmpty(strokeAxis) ? "off" : strokeAxis;
        return value switch
        {
            LovenseChannels.Stroke => $"Stroker Axis Speed ({axis})",
            LovenseChannels.StrokeLength => $"Stroker Axis Depth ({axis})",
            LovenseChannels.LikeMotor1 => "Like Vibrate 1",
            LovenseChannels.StrokerAxis => $"Stroker Axis ({axis})",
            _ when !string.IsNullOrEmpty(strokeAxis) && value.Equals(strokeAxis, StringComparison.OrdinalIgnoreCase) => $"Stroker Axis Speed ({axis})",
            _ => value,
        };
    }

    /// <summary>New option list (axes of the selected device, stroke axis); keeps the current target selectable.</summary>
    public void SetOptions(List<string> options, string strokeAxis)
    {
        _strokeAxis = strokeAxis;
        _wanted = options.Contains(_target) ? [.. options] : [.. options, _target];
        Sync();
    }

    private void Sync() => Execute.OnUIThread(() =>
    {
        var wanted = _wanted;
        var axis = _strokeAxis;
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = -1;
            for (var j = i; j < Choices.Count; j++)
                if (Choices[j].Value == wanted[i]) { at = j; break; }
            if (at < 0) Choices.Insert(i, new LovenseRouteOption(wanted[i], Describe(wanted[i], axis)));
            else if (at != i) Choices.Move(at, i);
        }
        while (Choices.Count > wanted.Count) Choices.RemoveAt(Choices.Count - 1);
        foreach (var c in Choices) c.Display = Describe(c.Value, axis);
        NotifyOfPropertyChange(nameof(Target)); // re-select once the entry exists
        NotifyOfPropertyChange(nameof(TargetDisplay));
    });
}

// =================================================================================================
//  Lovense command model. Pure logic, no MFP types, so it can be tested on its own.
// =================================================================================================
public sealed class LovenseEngine
{
    public enum Mode { Idle, Levels, Position, PatternV2 }

    public struct Frame
    {
        public Mode Mode;
        public double Level;               // Levels: 0..1, max over all active functions
        public double[] Channels;          // Levels: 0..1 per LovenseChannel (null = every channel at Level)
        public double Position;            // Position / PatternV2: 0..1
        public bool NewPosition;           // Position: a new target arrived since the last frame
        public double PositionDurationSec; // Position: how long to take to get there
        public double StrokeLo, StrokeHi;  // game's Stroke:min-max window, 0..1
    }

    public struct Status
    {
        public Mode Mode; public double Level; public double Position; public double[] Channels;
        public string LastClient; public double SecondsSinceCommand;
    }

    // Lovense function letters, as used by Pattern's F: field. 'v' (Vibrate) drives every vibration
    // motor; '1'/'2'/'3' are single motors (Vibrate1/2/3, e.g. the Edge's two motors) and win over 'v'.
    public const string AllLetters = "vrptfsdo";
    private static readonly Dictionary<string, (char Letter, double Max)> Functions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Vibrate"] = ('v', 20), ["Vibrate1"] = ('1', 20), ["Vibrate2"] = ('2', 20), ["Vibrate3"] = ('3', 20),
        ["Rotate"] = ('r', 20), ["Pump"] = ('p', 3), ["Thrusting"] = ('t', 20), ["Fingering"] = ('f', 20),
        ["Suction"] = ('s', 20), ["Depth"] = ('d', 3), ["Oscillate"] = ('o', 20),
    };

    private static readonly Dictionary<string, (int IntervalMs, int[] Levels)> Presets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pulse"] = (500, [20, 0]),
        ["wave"] = (250, [4, 8, 12, 16, 20, 16, 12, 8]),
        ["fireworks"] = (200, [6, 10, 20, 20, 0, 8, 14, 20, 0, 0]),
        ["earthquake"] = (150, [20, 10, 18, 6, 20, 12, 16, 8]),
    };

    private static readonly Stopwatch ClockSource = Stopwatch.StartNew();

    /// <summary>Milliseconds, monotonic. Replaceable for tests.</summary>
    public Func<double> Clock = () => ClockSource.Elapsed.TotalMilliseconds;
    public Action<string> Logger = _ => { };
    public string ToyName = "solace pro";
    /// <summary>Functions reported by GetToys (the selected toy's; by default every function).</summary>
    public string[] ShortFunctions = LovenseToys.Find(LovenseToys.AllKey).ShortFunctions;
    public string[] FullFunctions = LovenseToys.Find(LovenseToys.AllKey).FullFunctions;
    public string ToyId = "a0b1c2d3e4f5";

    private readonly object _lock = new();
    private readonly Dictionary<char, LevelSource> _sources = [];
    private Mode _mode = Mode.Idle;
    private double _strokeLo, _strokeHi = 1;

    private double _posTarget = 0.5, _posAt = double.NegativeInfinity, _posPrevAt = double.NegativeInfinity;
    private bool _posNew;

    private List<(double Ts, double Pos)> _v2Actions = [];
    private double _v2PlayAt = double.NaN, _v2StartMs, _v2TimeMs;
    private double _lastPosition = 0.5;
    private double _lastLevel;
    private double[] _lastChannels = new double[LovenseChannels.Count];

    public double LastCommandAt { get; private set; } = double.NegativeInfinity;
    public string LastClient { get; private set; }

    // ------------------------------------------------------------------ commands
    public JObject HandleCommand(JObject req, string client)
    {
        var command = Str(req["command"]);
        lock (_lock)
        {
            var now = Clock();
            LastCommandAt = now;
            LastClient = client;

            switch (command.ToLowerInvariant())
            {
                case "gettoys": return GetToys();
                case "gettoyname": return new JObject { ["code"] = 200, ["data"] = new JArray(ToyName), ["type"] = "OK" };
                case "function": return Function(req, now);
                case "pattern": return Pattern(req, now);
                case "patternv2": return PatternV2(req, now);
                case "position": return Position(req, now);
                case "preset": return Preset(req, now);
                case "stop": StopAllNoLock("Stop"); return Ok();
                default:
                    Logger($"Unknown command \"{command}\": {req.ToString(Formatting.None)}");
                    return Error(400, "Invalid command");
            }
        }
    }

    public JObject GetToys()
    {
        var toy = new JObject
        {
            ["id"] = ToyId,
            ["status"] = "1",
            ["version"] = "",
            ["name"] = ToyName,
            ["battery"] = 100,
            ["nickName"] = "",
            ["shortFunctionNames"] = new JArray(ShortFunctions),
            ["fullFunctionNames"] = new JArray(FullFunctions),
        };
        var toys = new JObject { [ToyId] = toy };
        Logger("Game asked for toys (GetToys).");
        return new JObject
        {
            ["code"] = 200,
            ["data"] = new JObject { ["toys"] = toys.ToString(Formatting.None), ["platform"] = "pc", ["appType"] = "remote" },
            ["type"] = "OK",
        };
    }

    /// <summary>Old "Lovense Connect" style toy list: data is an object, not a string.</summary>
    public JObject GetToysLegacy()
    {
        var list = JObject.Parse((string)GetToys()["data"]["toys"]);
        return new JObject { ["code"] = 200, ["data"] = list, ["type"] = "OK" };
    }

    private JObject Function(JObject req, double now)
    {
        var action = Str(req["action"]);
        var timeSec = Num(req["timeSec"], 0);
        var run = Num(req["loopRunningSec"], 0);
        var pause = Num(req["loopPauseSec"], 0);
        var stopPrevious = Num(req["stopPrevious"], 1) != 0;

        if (stopPrevious)
            _sources.Clear();

        var applied = new List<string>();
        var named = new HashSet<char>();
        double? allLevel = null;
        foreach (var part in action.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split(':', 2, StringSplitOptions.TrimEntries);
            var name = kv[0];
            var arg = kv.Length > 1 ? kv[1] : "";

            if (name.Equals("Stop", StringComparison.OrdinalIgnoreCase))
            {
                StopAllNoLock("Function Stop");
                return Ok();
            }

            if (name.Equals("Stroke", StringComparison.OrdinalIgnoreCase))
            {
                var r = arg.Split('-', StringSplitOptions.TrimEntries);
                if (r.Length == 2 && double.TryParse(r[0], NumberStyles, Inv, out var a) && double.TryParse(r[1], NumberStyles, Inv, out var b) && Math.Abs(b - a) >= 20)
                {
                    _strokeLo = Math.Clamp(Math.Min(a, b) / 100, 0, 1);
                    _strokeHi = Math.Clamp(Math.Max(a, b) / 100, 0, 1);
                    applied.Add($"Stroke {a}-{b}");
                }
                continue;
            }

            if (!double.TryParse(arg, NumberStyles, Inv, out var value))
                continue;

            if (name.Equals("All", StringComparison.OrdinalIgnoreCase))
            {
                allLevel = Math.Clamp(value / 20, 0, 1);
                applied.Add($"All {value}");
                continue;
            }

            if (!Functions.TryGetValue(name, out var fn))
            {
                applied.Add($"{name}? (ignored)");
                continue;
            }

            _sources[fn.Letter] = new ConstantSource(Math.Clamp(value / fn.Max, 0, 1), now, timeSec, run, pause);
            named.Add(fn.Letter);
            applied.Add($"{name} {value}");
        }

        // "All" applies to every function not named explicitly in the same command.
        if (allLevel is double all)
            foreach (var l in AllLetters.Where(l => !named.Contains(l)))
                _sources[l] = new ConstantSource(all, now, timeSec, run, pause);

        _mode = Mode.Levels;
        Logger($"Function {string.Join(", ", applied)}" + Timing(timeSec, run, pause));
        return Ok();
    }

    private JObject Pattern(JObject req, double now)
    {
        // rule "V:1;F:v,r;S:1000#"   strength "20;20;5;20;10"
        var rule = Str(req["rule"]).TrimEnd('#');
        var letters = "";
        var interval = 1000.0;
        foreach (var seg in rule.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = seg.Split(':', 2, StringSplitOptions.TrimEntries);
            if (kv.Length < 2) continue;
            if (kv[0].Equals("F", StringComparison.OrdinalIgnoreCase)) letters = new string(kv[1].ToLowerInvariant().Where(AllLetters.Contains).ToArray());
            else if (kv[0].Equals("S", StringComparison.OrdinalIgnoreCase) && double.TryParse(kv[1].TrimEnd('#'), NumberStyles, Inv, out var s)) interval = s;
        }

        if (letters.Length == 0) letters = AllLetters;
        interval = Math.Max(interval, 50);

        var levels = Str(req["strength"]).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => double.TryParse(x, NumberStyles, Inv, out var v) ? Math.Clamp(v / 20, 0, 1) : 0)
            .ToArray();
        if (levels.Length == 0)
            return Error(404, "Invalid parameter");

        var timeSec = Num(req["timeSec"], 0);
        _sources.Clear();
        foreach (var l in letters.Distinct())
            _sources[l] = new PatternSource(levels, interval, now, timeSec);

        _mode = Mode.Levels;
        Logger($"Pattern [{letters}] every {interval} ms: {Str(req["strength"])}" + Timing(timeSec, 0, 0));
        return Ok();
    }

    private JObject Preset(JObject req, double now)
    {
        var name = Str(req["name"]);
        var timeSec = Num(req["timeSec"], 0);
        if (!Presets.TryGetValue(name, out var p))
            p = Presets["pulse"];

        _sources.Clear();
        _sources['v'] = new PatternSource(p.Levels.Select(x => x / 20.0).ToArray(), p.IntervalMs, now, timeSec);
        _mode = Mode.Levels;
        Logger($"Preset {name}" + Timing(timeSec, 0, 0));
        return Ok();
    }

    private JObject Position(JObject req, double now)
    {
        var value = Num(req["value"], double.NaN);
        if (!double.IsFinite(value))
            return Error(404, "Invalid parameter");

        _posPrevAt = _posAt;
        _posAt = now;
        _posTarget = Math.Clamp(value / 100, 0, 1);
        _posNew = true;
        _sources.Clear();
        _v2PlayAt = double.NaN;
        if (_mode != Mode.Position) Logger($"Position stream started ({value}).");
        _mode = Mode.Position;
        return Ok();
    }

    private JObject PatternV2(JObject req, double now)
    {
        var type = Str(req["type"]);
        switch (type.ToLowerInvariant())
        {
            case "setup":
                if (!ReadActions(req)) return Error(404, "Invalid parameter");
                Logger($"PatternV2 Setup: {_v2Actions.Count} points, {(_v2Actions.Count > 0 ? _v2Actions[^1].Ts / 1000 : 0):0.#} s");
                return Ok();
            case "initplay":
                if (!ReadActions(req)) return Error(404, "Invalid parameter");
                Play(req, now);
                return Ok();
            case "play":
                Play(req, now);
                return Ok();
            case "stop":
                _v2PlayAt = double.NaN;
                if (_mode == Mode.PatternV2) _mode = Mode.Idle;
                Logger("PatternV2 Stop");
                return Ok();
            case "synctime":
            case "getsynctime":
                return new JObject { ["code"] = 200, ["type"] = "ok", ["data"] = new JObject { ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
            default:
                Logger($"PatternV2 unknown type \"{type}\"");
                return Error(404, "Invalid parameter");
        }
    }

    private bool ReadActions(JObject req)
    {
        if (req["actions"] is not JArray arr)
            return false;

        var list = new List<(double, double)>();
        var lastTs = -1.0;
        foreach (var a in arr.OfType<JObject>())
        {
            var ts = Num(a["ts"], double.NaN);
            var pos = Num(a["pos"], double.NaN);
            if (!double.IsFinite(ts) || !double.IsFinite(pos) || ts <= lastTs) continue;
            list.Add((ts, Math.Clamp(pos / 100, 0, 1)));
            lastTs = ts;
        }

        _v2Actions = list;
        return true;
    }

    private void Play(JObject req, double now)
    {
        _v2StartMs = Num(req["startTime"], 0) + Num(req["offsetTime"], 0);
        var timeMs = Num(req["timeMs"], 0);
        _v2TimeMs = timeMs > 100 ? timeMs : double.PositiveInfinity;
        _v2PlayAt = now;
        _sources.Clear();
        _mode = Mode.PatternV2;
        Logger($"PatternV2 Play from {_v2StartMs:0} ms ({_v2Actions.Count} points)");
    }

    /// <summary>Old Lovense Connect URLs: /Vibrate?v=10, /Rotate?v=5, /AirAuto?v=2, /Preset?v=1, /GetToys ...</summary>
    public JObject HandleLegacy(string name, IReadOnlyDictionary<string, string> query, string client)
    {
        lock (_lock)
        {
            var now = Clock();
            LastCommandAt = now;
            LastClient = client;
            query.TryGetValue("v", out var vs);
            double.TryParse(vs, NumberStyles, Inv, out var v);
            var lower = name.ToLowerInvariant();

            if (lower is "gettoys" or "getdevices") return GetToysLegacy();
            if (lower is "getbattery") return new JObject { ["code"] = 200, ["data"] = 100, ["type"] = "OK" };
            if (lower is "vibrate1" or "vibrate2" or "vibrate3") return Legacy(lower[^1], v / 20, now, name);
            if (lower.StartsWith("vibrate") || lower.StartsWith("avibrate")) return Legacy('v', v / 20, now, name);
            if (lower.StartsWith("rotate") || lower.StartsWith("arotate")) return Legacy('r', v / 20, now, name);
            if (lower.StartsWith("airauto") || lower.StartsWith("airin") || lower.StartsWith("airout")) return Legacy('p', v / 3, now, name);
            if (lower.StartsWith("preset"))
            {
                var key = (int)v switch { 1 => "pulse", 2 => "wave", 3 => "fireworks", 4 => "earthquake", _ => null };
                if (key == null) { StopAllNoLock("Preset 0"); return Ok(); }
                return Preset(new JObject { ["name"] = key, ["timeSec"] = 0 }, now);
            }
            if (lower is "stop") { StopAllNoLock("Stop"); return Ok(); }

            Logger($"Unknown legacy request /{name}");
            return Error(400, "Invalid command");
        }
    }

    private JObject Legacy(char letter, double level, double now, string name)
    {
        _sources[letter] = new ConstantSource(Math.Clamp(level, 0, 1), now, 0, 0, 0);
        _mode = Mode.Levels;
        Logger($"{name} {level * 20:0.#}/20 (legacy API)");
        return Ok();
    }

    public void StopAll() { lock (_lock) StopAllNoLock("Stop"); }

    private void StopAllNoLock(string why)
    {
        _sources.Clear();
        _v2PlayAt = double.NaN;
        _mode = Mode.Idle;
        Logger(why);
    }

    // ------------------------------------------------------------------ evaluation
    public bool IsActive(double now) { lock (_lock) return _mode != Mode.Idle; }

    public Frame Evaluate(double now)
    {
        lock (_lock)
        {
            var f = new Frame { StrokeLo = _strokeLo, StrokeHi = _strokeHi };
            switch (_mode)
            {
                case Mode.Levels:
                {
                    var level = 0.0;
                    var raw = new Dictionary<char, double>();
                    foreach (var key in _sources.Keys.ToList())
                    {
                        var l = _sources[key].Level(now);
                        if (l == null) { _sources.Remove(key); continue; }
                        raw[key] = l.Value;
                        level = Math.Max(level, l.Value);
                    }

                    f.Channels = LovenseChannels.FromLetters(raw);
                    _lastChannels = f.Channels;

                    if (_sources.Count == 0)
                    {
                        _mode = Mode.Idle;
                        Logger("Commands finished (timeSec elapsed).");
                    }

                    f.Level = level;
                    _lastLevel = level;
                    break;
                }

                case Mode.Position:
                {
                    f.Position = _posTarget;
                    if (_posNew)
                    {
                        _posNew = false;
                        f.NewPosition = true;
                        // Streams (e.g. every 100 ms): glide over the gap between commands.
                        // A lone command after a pause: take 300 ms, like a real Solace Pro.
                        var gap = _posAt - _posPrevAt;
                        f.PositionDurationSec = gap is > 20 and < 600 ? gap / 1000 : 0.3;
                    }
                    _lastPosition = _posTarget;
                    break;
                }

                case Mode.PatternV2:
                {
                    var t = _v2StartMs + (now - _v2PlayAt);
                    if (_v2Actions.Count == 0 || t > _v2Actions[^1].Ts || now - _v2PlayAt > _v2TimeMs)
                    {
                        _mode = Mode.Idle;
                        Logger("PatternV2 finished.");
                        break;
                    }

                    f.Position = Interpolate(_v2Actions, t);
                    _lastPosition = f.Position;
                    break;
                }
            }

            f.Mode = _mode;
            return f;
        }
    }

    public Status Snapshot()
    {
        lock (_lock)
            return new Status
            {
                Mode = _mode,
                Level = _lastLevel,
                Channels = _mode == Mode.Levels ? (double[])_lastChannels.Clone() : new double[LovenseChannels.Count],
                Position = _lastPosition,
                LastClient = LastClient,
                SecondsSinceCommand = double.IsFinite(LastCommandAt) ? (Clock() - LastCommandAt) / 1000 : double.NaN,
            };
    }

    private static double Interpolate(List<(double Ts, double Pos)> a, double t)
    {
        if (t <= a[0].Ts) return a[0].Pos;
        var lo = 0; var hi = a.Count - 1;
        while (hi - lo > 1)
        {
            var mid = (lo + hi) / 2;
            if (a[mid].Ts <= t) lo = mid; else hi = mid;
        }

        var (t0, p0) = a[lo];
        var (t1, p1) = a[hi];
        return t1 <= t0 ? p1 : p0 + (p1 - p0) * Math.Clamp((t - t0) / (t1 - t0), 0, 1);
    }

    // ------------------------------------------------------------------ helpers
    private const System.Globalization.NumberStyles NumberStyles = System.Globalization.NumberStyles.Float;
    private static readonly IFormatProvider Inv = System.Globalization.CultureInfo.InvariantCulture;

    public static JObject Ok() => new() { ["code"] = 200, ["type"] = "ok" };
    public static JObject Error(int code, string message) => new() { ["code"] = code, ["type"] = "error", ["message"] = message };

    private static string Str(JToken t) => t == null || t.Type == JTokenType.Null ? "" : t.ToString().Trim();
    private static double Num(JToken t, double def)
    {
        if (t == null || t.Type == JTokenType.Null) return def;
        if (t.Type is JTokenType.Integer or JTokenType.Float) return t.Value<double>();
        return double.TryParse(t.ToString(), NumberStyles, Inv, out var v) ? v : def;
    }

    private static string Timing(double timeSec, double run, double pause)
        => (timeSec > 0 ? $" for {timeSec:0.#} s" : " (until stopped)") + (run > 0 && pause > 0 ? $", {run:0.#} s on / {pause:0.#} s off" : "");

    private abstract class LevelSource
    {
        /// <summary>0..1, or null when finished.</summary>
        public abstract double? Level(double now);
    }

    private sealed class ConstantSource(double level, double start, double timeSec, double runSec, double pauseSec) : LevelSource
    {
        public override double? Level(double now)
        {
            var t = now - start;
            if (timeSec > 0 && t >= timeSec * 1000) return null;
            if (runSec > 0 && pauseSec > 0 && t % ((runSec + pauseSec) * 1000) >= runSec * 1000) return 0;
            return level;
        }
    }

    private sealed class PatternSource(double[] levels, double intervalMs, double start, double timeSec) : LevelSource
    {
        public override double? Level(double now)
        {
            var t = now - start;
            if (timeSec > 0 && t >= timeSec * 1000) return null;
            return levels[(int)(t / intervalMs) % levels.Length];
        }
    }
}

// =================================================================================================
//  The Lovense functions a game can drive, each of which the user routes to the stroke, to its own
//  MFP axis, or nowhere.
// =================================================================================================
public static class LovenseChannels
{
    public const int Vibrate1 = 0, Vibrate2 = 1, Vibrate3 = 2, Rotate = 3, Thrusting = 4, Oscillate = 5,
                     Pump = 6, Suction = 7, Fingering = 8, Depth = 9, Count = 10;

    /// <summary>Settings key and panel label of every channel, in index order.</summary>
    public static readonly (string Key, string Label)[] All =
    [
        ("Vibrate1", "Vibrate 1"),
        ("Vibrate2", "Vibrate 2"),
        ("Vibrate3", "Vibrate 3"),
        ("Rotate", "Rotate"),
        ("Thrusting", "Thrusting"),
        ("Oscillate", "Oscillate"),
        ("Pump", "Pump"),
        ("Suction", "Suction"),
        ("Fingering", "Fingering"),
        ("Depth", "Depth"),
    ];

    /// <summary>Panel label for the selected toy: plain "Vibrate" when it has one motor.</summary>
    public static string LabelFor(int channel, LovenseToy toy)
        => channel == Vibrate1 && toy.Key != LovenseToys.AllKey && !toy.Has(Vibrate2) ? "Vibrate" : All[channel].Label;

    /// <summary>Route targets besides an axis name.</summary>
    public const string Stroke = "Stroke", StrokeLength = "Stroke length", Off = "Off", LikeMotor1 = "Like motor 1";
    /// <summary>Position line only: positions go to whatever the stroker axis is.</summary>
    public const string StrokerAxis = "Stroker axis";

    /// <summary>Thrusting strokes, Depth sets the stroke length, vibration motors 1/2 go to V0/V1 and the
    /// rest is off. (Games often send the same intensity on every function, and Lovense's 0-3 Pump then
    /// reads far higher than the rest; with several functions on the stroke the strongest would win.)
    /// A plain Vibrate drives every motor, so a one-motor toy's Vibrate goes to V0.</summary>
    public static string DefaultRoute(int channel) => channel switch
    {
        Thrusting => Stroke,
        Depth => StrokeLength,
        Vibrate1 => "V0",
        Vibrate2 => "V1",
        _ => Off,
    };

    /// <summary>Routes that were the defaults before v1.8 (everything on the stroke).</summary>
    public static string OldDefaultRoute(int channel) => channel switch
    {
        Depth => StrokeLength,
        Vibrate2 or Vibrate3 => LikeMotor1,
        _ => Stroke,
    };

    /// <summary>Route names that are not axes.</summary>
    public static bool IsSpecial(string route) => route is Stroke or StrokeLength or Off or LikeMotor1 or StrokerAxis;

    /// <summary>Engine letters -> channel levels. A motor without its own VibrateN command follows Vibrate.</summary>
    public static double[] FromLetters(IReadOnlyDictionary<char, double> raw)
    {
        double Get(char k) => raw.TryGetValue(k, out var v) ? v : 0;
        double Motor(char k) => raw.TryGetValue(k, out var v) ? v : Get('v');
        var c = new double[Count];
        c[Vibrate1] = Motor('1'); c[Vibrate2] = Motor('2'); c[Vibrate3] = Motor('3');
        c[Rotate] = Get('r'); c[Thrusting] = Get('t'); c[Oscillate] = Get('o'); c[Pump] = Get('p');
        c[Suction] = Get('s'); c[Fingering] = Get('f'); c[Depth] = Get('d');
        return c;
    }
}

// =================================================================================================
//  Settings window frame in MFP's colours: title bar and border in the theme's primary colour with
//  white text, like MFP's own window (Windows 11). Older Windows: dark title bar on dark themes.
// =================================================================================================
public static class LovenseWindowFrame
{
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private const int DarkMode = 20, BorderColor = 34, CaptionColor = 35, TextColor = 36;

    private static int ColorRef(System.Windows.Media.Color c) => c.R | (c.G << 8) | (c.B << 16);

    public static void Apply(System.Windows.Window window)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            void Set(int attribute, int value) => DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int));

            if (window.Background is System.Windows.Media.SolidColorBrush bg)
            {
                var c = bg.Color;
                if (0.299 * c.R + 0.587 * c.G + 0.114 * c.B <= 128) Set(DarkMode, 1);
            }
            if (window.TryFindResource("PrimaryHueMidBrush") is System.Windows.Media.SolidColorBrush primary)
            {
                Set(CaptionColor, ColorRef(primary.Color));
                Set(BorderColor, ColorRef(primary.Color));
                var fg = window.TryFindResource("PrimaryHueMidForegroundBrush") is System.Windows.Media.SolidColorBrush f ? f.Color : System.Windows.Media.Colors.White;
                Set(TextColor, ColorRef(fg));
            }
        }
        catch { }
    }
}

// =================================================================================================
//  Lovense toy models the plugin can pretend to be. Games choose their commands by toy, so reporting
//  the right model makes the game send the functions you want; only those are listed in the panel.
// =================================================================================================
public sealed class LovenseToy(string key, string display, string reportedName, int[] channels, bool position)
{
    public string Key { get; } = key;
    public string Display { get; } = display;
    public string ReportedName { get; } = reportedName;
    public int[] Channels { get; } = channels;
    /// <summary>Position / PatternV2 support (stroker games).</summary>
    public bool Position { get; } = position;
    public bool Has(int channel) => Channels.Contains(channel);

    private static readonly (int Channel, string Short, string Full)[] Names =
    [
        (LovenseChannels.Vibrate1, "v", "Vibrate"), (LovenseChannels.Rotate, "r", "Rotate"), (LovenseChannels.Pump, "p", "Pump"),
        (LovenseChannels.Thrusting, "t", "Thrusting"), (LovenseChannels.Fingering, "f", "Fingering"), (LovenseChannels.Suction, "s", "Suction"),
        (LovenseChannels.Depth, "d", "Depth"), (LovenseChannels.Oscillate, "o", "Oscillate"),
    ];

    /// <summary>What GetToys reports for this toy.</summary>
    public string[] ShortFunctions { get; } = Functions(key, channels, position).Short;
    public string[] FullFunctions { get; } = Functions(key, channels, position).Full;

    private static (string[] Short, string[] Full) Functions(string key, int[] channels, bool position)
    {
        var list = Names.Where(n => channels.Contains(n.Channel)).Select(n => (n.Short, n.Full)).ToList();
        // Multi-motor toys: Vibrate (all motors) plus one VibrateN per motor.
        if (key != LovenseToys.AllKey && channels.Contains(LovenseChannels.Vibrate2))
            for (var m = 1; m <= 3; m++)
                if (channels.Contains(LovenseChannels.Vibrate1 + m - 1)) list.Insert(m, ($"v{m}", $"Vibrate{m}"));
        if (position) list.Add(("pos", "Position"));
        return (list.Select(f => f.Item1).ToArray(), list.Select(f => f.Item2).ToArray());
    }

    public override string ToString() => Display;
}

public static class LovenseToys
{
    public const string AllKey = "all";
    private const int V1 = LovenseChannels.Vibrate1, V2 = LovenseChannels.Vibrate2, V3 = LovenseChannels.Vibrate3;

    public static readonly LovenseToy[] All =
    [
        new(AllKey, "All functions", "solace pro", Enumerable.Range(0, LovenseChannels.Count).ToArray(), true),
        new("solace pro", "Solace Pro (stroker)", "solace pro", [LovenseChannels.Thrusting, LovenseChannels.Depth], true),
        new("solace", "Solace (stroker)", "solace", [LovenseChannels.Thrusting, LovenseChannels.Depth], false),
        new("gravity", "Gravity (thrusting)", "gravity", [V1, LovenseChannels.Thrusting], false),
        new("lush", "Lush (vibrator)", "lush", [V1], false),
        new("hush", "Hush (vibrator)", "hush", [V1], false),
        new("domi", "Domi (wand)", "domi", [V1], false),
        new("ambi", "Ambi (vibrator)", "ambi", [V1], false),
        new("edge", "Edge (2 motors)", "edge", [V1, V2], false),
        new("dolce", "Dolce (2 motors)", "dolce", [V1, V2], false),
        new("gemini", "Gemini (2 motors)", "gemini", [V1, V2], false),
        new("lapis", "Lapis (3 motors)", "lapis", [V1, V2, V3], false),
        new("nora", "Nora (vibrate + rotate)", "nora", [V1, LovenseChannels.Rotate], false),
        new("ridge", "Ridge (vibrate + rotate)", "ridge", [V1, LovenseChannels.Rotate], false),
        new("max", "Max (vibrate + air pump)", "max", [V1, LovenseChannels.Pump], false),
        new("osci", "Osci (oscillate)", "osci", [LovenseChannels.Oscillate], false),
        new("flexer", "Flexer (vibrate + fingering)", "flexer", [V1, LovenseChannels.Fingering], false),
        new("tenera", "Tenera (suction)", "tenera", [LovenseChannels.Suction], false),
    ];

    /// <summary>The toy with this key (case ignored); anything unknown is "All functions".</summary>
    public static LovenseToy Find(string key)
        => All.FirstOrDefault(t => t.Key.Equals((key ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) ?? All[0];
}

// =================================================================================================
//  Turns engine frames into axis values. Pure logic (no MFP types) so it can be tested.
// =================================================================================================
public sealed class LovenseMotion
{
    /// <summary>Continuous = part of a stream sent every tick; otherwise a single "go to X over T" move.</summary>
    public readonly record struct Output(string Axis, double Value, double DurationSec, bool Continuous);

    // settings
    /// <summary>The one axis that moves: Position / PatternV2 positions, and strokes whose speed and
    /// length come from the channels routed to "Stroke" / "Stroke length".</summary>
    public string StrokeAxis = "L0";
    /// <summary>Per LovenseChannels index: Stroke, Stroke length, Off (or empty), or an MFP axis name
    /// that gets the channel's level 0..1. Null = defaults (everything strokes, Depth = stroke length).</summary>
    public string[] Routes;
    /// <summary>Where Position / PatternV2 go: "Stroker axis" (or empty) = StrokeAxis, "Off" = nowhere, or an axis.</summary>
    public string PositionAxis;
    private string PosAxis => string.IsNullOrWhiteSpace(PositionAxis) || PositionAxis.Equals(LovenseChannels.StrokerAxis, StringComparison.OrdinalIgnoreCase) ? StrokeAxis
                            : PositionAxis.Equals(LovenseChannels.Off, StringComparison.OrdinalIgnoreCase) ? null : PositionAxis;
    public double MinSpeedHz = 0.5, MaxSpeedHz = 2.5;
    public bool ScaleStroke = true;
    public double MinStroke = 0.3;
    public double RangeMin = 0, RangeMax = 1;
    public double Idle = 0.5;
    public bool Invert;
    public double LevelSmoothingSec = 0.3;

    // state
    private double _level, _depth, _phase;
    private bool _stroking;
    private bool _positioning;
    private double _lastSent = double.NaN;
    private readonly Dictionary<string, double> _axisLevels = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeAxes = new(StringComparer.OrdinalIgnoreCase);

    public bool IsIdle => !_stroking && !_positioning && _activeAxes.Count == 0;
    public double Level => _level;
    public double CurrentHz => _level > 0 ? MinSpeedHz + (MaxSpeedHz - MinSpeedHz) * _level : 0;
    public double LastSent => _lastSent;
    /// <summary>Last level sent to each extra (vibration) axis, for the panel.</summary>
    public IReadOnlyDictionary<string, double> AxisLevels => _axisLevels;

    /// <summary>Where a channel goes, with "Like motor 1" resolved.</summary>
    public string Route(int channel)
    {
        var r = Routes != null && channel < Routes.Length ? Routes[channel] : null;
        r = string.IsNullOrWhiteSpace(r) ? (Routes == null ? LovenseChannels.DefaultRoute(channel) : LovenseChannels.Off) : r.Trim();
        if (r.Equals(LovenseChannels.LikeMotor1, StringComparison.OrdinalIgnoreCase))
            return channel == LovenseChannels.Vibrate1 ? LovenseChannels.Stroke : Route(LovenseChannels.Vibrate1);
        return r;
    }

    private static bool IsAxisRoute(string r) => !r.Equals(LovenseChannels.Stroke, StringComparison.OrdinalIgnoreCase)
                                                 && !r.Equals(LovenseChannels.StrokeLength, StringComparison.OrdinalIgnoreCase)
                                                 && !r.Equals(LovenseChannels.Off, StringComparison.OrdinalIgnoreCase)
                                                 && !r.Equals(LovenseChannels.LikeMotor1, StringComparison.OrdinalIgnoreCase);

    /// <summary>A channel routed to the stroke axis by name: the same as "Stroke" (speed of the stroke there).</summary>
    public bool IsStrokeAxisRoute(int channel)
    {
        var r = Route(channel);
        return IsAxisRoute(r) && !string.IsNullOrEmpty(StrokeAxis) && r.Equals(StrokeAxis, StringComparison.OrdinalIgnoreCase);
    }

    public List<Output> Tick(LovenseEngine.Frame frame, double dt, double period)
    {
        var outputs = new List<Output>();

        // Usable window = user range, narrowed by the game's Stroke:min-max (if it sent one).
        var userLo = Math.Min(RangeMin, RangeMax);
        var userHi = Math.Max(RangeMin, RangeMax);
        var lo = userLo + (userHi - userLo) * frame.StrokeLo;
        var hi = userLo + (userHi - userLo) * frame.StrokeHi;

        double Channel(int c) => frame.Channels != null && c < frame.Channels.Length ? frame.Channels[c] : frame.Level;

        // Split the channels: stroke speed, stroke length, and one level per extra axis.
        double speedTarget = 0, depthTarget = 0;
        var hasDepth = false;
        var axisTargets = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (frame.Mode == LovenseEngine.Mode.Levels)
        {
            for (var c = 0; c < LovenseChannels.Count; c++)
            {
                var route = Route(c);
                var v = Math.Clamp(Channel(c), 0, 1);
                if (route.Equals(LovenseChannels.Stroke, StringComparison.OrdinalIgnoreCase) || IsStrokeAxisRoute(c)) speedTarget = Math.Max(speedTarget, v);
                else if (route.Equals(LovenseChannels.StrokeLength, StringComparison.OrdinalIgnoreCase)) { hasDepth = true; depthTarget = Math.Max(depthTarget, v); }
                else if (IsAxisRoute(route)) axisTargets[route] = Math.Max(axisTargets.GetValueOrDefault(route), v);
            }

            // A game that only sends Depth still strokes (at that level), as before.
            if (speedTarget <= 0 && depthTarget > 0) speedTarget = depthTarget;
        }

        var k = LevelSmoothingSec <= 0 ? 1 : Math.Min(1, dt / LevelSmoothingSec);

        switch (frame.Mode)
        {
            case LovenseEngine.Mode.Levels:
            {
                _positioning = false;
                _level += (speedTarget - _level) * k;
                if (speedTarget <= 0 && _level < 0.02) _level = 0;
                _depth = hasDepth && depthTarget > 0 ? _depth + (depthTarget - _depth) * k : 0;

                if (_level <= 0)
                {
                    StrokeIdle(outputs);
                    break;
                }

                // Stroke length: from the Depth channel when the game sends one, else from intensity.
                var amp = _depth > 0 ? MinStroke + (1 - MinStroke) * _depth
                        : ScaleStroke ? MinStroke + (1 - MinStroke) * _level : 1.0;
                var mid = (lo + hi) / 2;
                var half = (hi - lo) / 2 * amp;

                if (!_stroking)
                {
                    // Start the wave from where the axis is now, so it doesn't jump.
                    var from = double.IsFinite(_lastSent) ? Flip(_lastSent, lo, hi) : mid;
                    _phase = half > 1e-6 ? Math.Acos(Math.Clamp((from - mid) / half, -1, 1)) : 0;
                    _stroking = true;
                }

                _phase = (_phase + 2 * Math.PI * CurrentHz * dt) % (2 * Math.PI);
                Stroke(outputs, Flip(mid + half * Math.Cos(_phase), lo, hi), period, true);
                break;
            }

            case LovenseEngine.Mode.Position:
                _level = 0; _depth = 0; _stroking = false; _positioning = true;
                if (frame.NewPosition)
                    MovePosition(outputs, Flip(lo + (hi - lo) * frame.Position, lo, hi), frame.PositionDurationSec, false);
                break;

            case LovenseEngine.Mode.PatternV2:
                _level = 0; _depth = 0; _stroking = false; _positioning = true;
                MovePosition(outputs, Flip(lo + (hi - lo) * frame.Position, lo, hi), period, true);
                break;

            default:
                _level = 0; _depth = 0;
                StrokeIdle(outputs);
                break;
        }

        AxisOutputs(outputs, axisTargets, period);
        return outputs;
    }

    /// <summary>Glides the stroke axis back to rest once, after it moved.</summary>
    private void StrokeIdle(List<Output> outputs)
    {
        if (_positioning) MovePosition(outputs, Idle, 0.6, false);
        else if (_stroking) Stroke(outputs, Idle, 0.6, false);
        _stroking = false;
        _positioning = false;
    }

    /// <summary>Extra axes follow their channel level; an axis that stops getting a level is set to 0 once.</summary>
    private void AxisOutputs(List<Output> outputs, Dictionary<string, double> targets, double period)
    {
        foreach (var axis in _activeAxes.Where(a => !targets.ContainsKey(a) || targets[a] <= 0).ToList())
        {
            outputs.Add(new Output(axis, 0, 0.1, false));
            _activeAxes.Remove(axis);
            _axisLevels[axis] = 0;
        }

        foreach (var (axis, level) in targets)
        {
            if (level <= 0) { _axisLevels[axis] = 0; continue; }
            outputs.Add(new Output(axis, level, period, true));
            _activeAxes.Add(axis);
            _axisLevels[axis] = level;
        }
    }

    // Invert flips a value inside the usable window.
    private double Flip(double v, double lo, double hi) => Invert ? lo + hi - v : v;

    /// <summary>A position for the Position line's axis (the stroker axis unless set otherwise).</summary>
    private void MovePosition(List<Output> outputs, double value, double durationSec, bool continuous)
    {
        var axis = PosAxis;
        if (string.IsNullOrEmpty(axis) || axis.Equals(StrokeAxis, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(axis)) Stroke(outputs, value, durationSec, continuous);
            return;
        }
        outputs.Add(new Output(axis, Math.Clamp(value, 0, 1), durationSec, continuous));
    }

    private void Stroke(List<Output> outputs, double value, double durationSec, bool continuous)
    {
        value = Math.Clamp(value, 0, 1);
        _lastSent = value;
        if (!string.IsNullOrEmpty(StrokeAxis))
            outputs.Add(new Output(StrokeAxis, value, durationSec, continuous));
    }
}

// =================================================================================================
//  Request routing: /command (Lovense Remote "Game Mode"), legacy Lovense Connect URLs, CORS.
// =================================================================================================
public static class LovenseRouter
{
    public static LovenseHttpResponse Route(LovenseEngine engine, LovenseHttpRequest req)
    {
        if (req.Method == "OPTIONS")
            return new LovenseHttpResponse { Status = 204 };

        var path = req.Path.Trim('/');
        if (path.Length == 0 && req.Method == "GET")
            return LovenseHttpResponse.Text(200, "LovenseOSR (MultiFunPlayer plugin) is running. Games POST to /command.");

        if (path.Equals("command", StringComparison.OrdinalIgnoreCase))
        {
            JObject body;
            try
            {
                if (!string.IsNullOrWhiteSpace(req.Body)) body = JObject.Parse(req.Body);
                else body = JObject.FromObject(req.Query);
            }
            catch (Exception)
            {
                engine.Logger($"Bad JSON from {req.Client}: {Truncate(req.Body)}");
                return LovenseHttpResponse.Json(200, LovenseEngine.Error(404, "Invalid parameter"));
            }

            // Lovense answers errors with HTTP 200 and an error code in the body.
            return LovenseHttpResponse.Json(200, engine.HandleCommand(body, req.Client));
        }

        return LovenseHttpResponse.Json(200, engine.HandleLegacy(path.Split('/')[^1], req.Query, req.Client));
    }

    private static string Truncate(string s) => s == null ? "" : s.Length > 200 ? s[..200] + "..." : s;
}

// =================================================================================================
//  Minimal HTTP/1.1 server on a raw socket (optional TLS). Avoids HttpListener, which needs
//  admin rights / URL ACLs for anything but localhost.
// =================================================================================================
public sealed class LovenseHttpRequest
{
    public string Method = "GET";
    public string Path = "/";
    public Dictionary<string, string> Query = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
    public string Body = "";
    public string Client = "";
}

public sealed class LovenseHttpResponse
{
    public int Status = 200;
    public string ContentType = "application/json";
    public string Body = "";

    public static LovenseHttpResponse Json(int status, JObject body) => new() { Status = status, Body = body.ToString(Formatting.None) };
    public static LovenseHttpResponse Text(int status, string text) => new() { Status = status, ContentType = "text/plain; charset=utf-8", Body = text };
}

public sealed class LovenseHttpServer : IDisposable
{
    private readonly string _name;
    private readonly Func<LovenseHttpRequest, LovenseHttpResponse> _handler;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener _listener;
    private X509Certificate2 _cert;
    private string _lastTlsError;

    public string Error { get; private set; }

    public LovenseHttpServer(string name, Func<LovenseHttpRequest, LovenseHttpResponse> handler, Action<string> log)
    {
        _name = name;
        _handler = handler;
        _log = log ?? (_ => { });
    }

    /// <summary>Start failed because another program holds the port.</summary>
    public bool InUse { get; private set; }

    public bool Start(IPAddress address, int port, X509Certificate2 certificate)
    {
        _cert = certificate;
        try
        {
            _listener = new TcpListener(address, port);
            _listener.Start();
        }
        catch (SocketException e)
        {
            InUse = e.SocketErrorCode == SocketError.AddressAlreadyInUse;
            Error = InUse ? "port in use - is Lovense Remote (or a second MultiFunPlayer) running?" : e.Message;
            _log($"{_name} server could not start on port {port}: {Error}");
            return false;
        }

        _ = Task.Run(AcceptLoop);
        return true;
    }

    private async Task AcceptLoop()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(token); }
            catch { break; }
            _ = Task.Run(() => HandleClient(client, token));
        }
    }

    private async Task HandleClient(TcpClient client, CancellationToken token)
    {
        using var _ = client;
        client.NoDelay = true;
        var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";

        try
        {
            Stream stream = client.GetStream();
            if (_cert != null)
            {
                var ssl = new SslStream(stream, false);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(10000);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _cert,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.None, // let the OS choose (TLS 1.2/1.3)
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    }, timeout.Token);
                }
                catch (Exception e)
                {
                    var msg = e.InnerException?.Message ?? e.Message;
                    if (msg != _lastTlsError)
                    {
                        _lastTlsError = msg;
                        _log($"HTTPS handshake from {remote} failed ({msg}). The game probably rejects the " +
                             "self-signed certificate - use the HTTP port in the game if it allows it.");
                    }
                    await ssl.DisposeAsync();
                    return;
                }
                stream = ssl;
            }

            await using (stream)
            {
                var reader = new HttpReader(stream);
                while (!token.IsCancellationRequested)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                    idle.CancelAfter(30000);
                    var req = await reader.ReadRequestAsync(idle.Token);
                    if (req == null) break;

                    req.Client = remote;
                    LovenseHttpResponse resp;
                    try { resp = _handler(req); }
                    catch (Exception e) { resp = LovenseHttpResponse.Json(200, LovenseEngine.Error(506, "Server error: " + e.Message)); }

                    var keepAlive = !(req.Headers.TryGetValue("Connection", out var c) && c.Equals("close", StringComparison.OrdinalIgnoreCase));
                    await WriteResponseAsync(stream, resp, keepAlive, token);
                    if (!keepAlive) break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception e) { _log($"{_name} connection error from {remote}: {e.Message}"); }
    }

    private static async Task WriteResponseAsync(Stream stream, LovenseHttpResponse resp, bool keepAlive, CancellationToken token)
    {
        var body = Encoding.UTF8.GetBytes(resp.Body ?? "");
        var reason = resp.Status switch { 200 => "OK", 204 => "No Content", 400 => "Bad Request", 404 => "Not Found", 500 => "Internal Server Error", _ => "OK" };
        var head = new StringBuilder()
            .Append($"HTTP/1.1 {resp.Status} {reason}\r\n")
            .Append($"Content-Type: {resp.ContentType}\r\n")
            .Append($"Content-Length: {body.Length}\r\n")
            .Append("Access-Control-Allow-Origin: *\r\n")
            .Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n")
            .Append("Access-Control-Allow-Headers: *\r\n")
            .Append("Access-Control-Allow-Private-Network: true\r\n")
            .Append(keepAlive ? "Connection: keep-alive\r\n" : "Connection: close\r\n")
            .Append("\r\n")
            .ToString();

        var headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, token);
        await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }

    /// <summary>Self-signed certificate for 127-0-0-1.lovense.club / localhost. Games that check
    /// certificates will refuse it; games that accept any certificate will work.</summary>
    public static X509Certificate2 CreateSelfSignedCertificate()
    {
        try { return CreateSelfSignedCertificate(false); }
        catch (CryptographicException) { return CreateSelfSignedCertificate(true); } // Wine / Proton
    }

    /// <param name="managedPfx">Build the PFX in managed code, for Wine / Proton (see <see cref="BuildPfxManaged"/>).</param>
    internal static X509Certificate2 CreateSelfSignedCertificate(bool managedPfx)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127-0-0-1.lovense.club", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("127-0-0-1.lovense.club");
        san.AddDnsName("*.lovense.club");
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));

        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        var notAfter = DateTimeOffset.UtcNow.AddYears(5);
        if (managedPfx) return BuildPfxManaged(request, rsa, notBefore, notAfter);

        using var cert = request.CreateSelfSigned(notBefore, notAfter);
        // SslStream on Windows needs the key in a persisted-style container: round-trip through PFX.
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    /// <summary>Wine / Proton can't attach an in-memory (CNG) key to a certificate (CreateSelfSigned throws
    /// "Success."), so sign the certificate without its key and put both into a PFX in managed code.
    /// 3DES because Wine also fails the key derivation AES-encrypted PFX files need; the PFX never
    /// leaves memory.</summary>
    private static X509Certificate2 BuildPfxManaged(CertificateRequest request, RSA rsa, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] = (byte)((serial[0] & 0x7F) | 0x40); // positive, no leading zero
        var signer = X509SignatureGenerator.CreateForRSA(rsa, RSASignaturePadding.Pkcs1);
        using var cert = request.Create(request.SubjectName, signer, notBefore, notAfter, serial);

        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var pbe = new PbeParameters(PbeEncryptionAlgorithm.TripleDes3KeyPkcs12, HashAlgorithmName.SHA1, 2000);
        var keyId = new Pkcs9LocalKeyId([1]); // ties the key to the certificate
        var keys = new Pkcs12SafeContents();
        keys.AddShroudedKey(rsa, password, pbe).Attributes.Add(keyId);
        var certs = new Pkcs12SafeContents();
        certs.AddCertificate(cert).Attributes.Add(keyId);

        var pfx = new Pkcs12Builder();
        pfx.AddSafeContentsEncrypted(certs, password, pbe);
        pfx.AddSafeContentsUnencrypted(keys); // the key itself is already encrypted (shrouded)
        pfx.SealWithMac(password, HashAlgorithmName.SHA1, 2000);
        return X509CertificateLoader.LoadPkcs12(pfx.Encode(), password);
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
    }

    // --------------------------------------------------------------------------------------------
    private sealed class HttpReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[16384];
        private int _start, _end;

        public async Task<LovenseHttpRequest> ReadRequestAsync(CancellationToken token)
        {
            var headerText = await ReadHeaderAsync(token);
            if (headerText == null) return null;

            var lines = headerText.Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;

            var req = new LovenseHttpRequest { Method = first[0].ToUpperInvariant() };
            var target = first[1];
            var q = target.IndexOf('?');
            req.Path = Uri.UnescapeDataString(q >= 0 ? target[..q] : target);
            if (q >= 0)
                foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split('=', 2);
                    req.Query[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
                }

            foreach (var line in lines.Skip(1))
            {
                var i = line.IndexOf(':');
                if (i > 0) req.Headers[line[..i].Trim()] = line[(i + 1)..].Trim();
            }

            byte[] body;
            if (req.Headers.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                body = await ReadChunkedAsync(token);
            else if (req.Headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var len) && len > 0)
                body = await ReadExactAsync(Math.Min(len, 1 << 20), token);
            else
                body = [];

            req.Body = Encoding.UTF8.GetString(body);
            return req;
        }

        private async Task<string> ReadHeaderAsync(CancellationToken token)
        {
            while (true)
            {
                var idx = IndexOf(_buffer, _start, _end, "\r\n\r\n"u8);
                if (idx >= 0)
                {
                    var text = Encoding.ASCII.GetString(_buffer, _start, idx - _start);
                    _start = idx + 4;
                    return text;
                }

                if (!await FillAsync(token)) return null;
            }
        }

        private async Task<byte[]> ReadExactAsync(int count, CancellationToken token)
        {
            var result = new byte[count];
            var got = 0;
            while (got < count)
            {
                if (_start == _end && !await FillAsync(token)) throw new IOException("Connection closed mid-body");
                var n = Math.Min(count - got, _end - _start);
                Array.Copy(_buffer, _start, result, got, n);
                _start += n; got += n;
            }
            return result;
        }

        private async Task<string> ReadLineAsync(CancellationToken token)
        {
            while (true)
            {
                var idx = IndexOf(_buffer, _start, _end, "\r\n"u8);
                if (idx >= 0)
                {
                    var line = Encoding.ASCII.GetString(_buffer, _start, idx - _start);
                    _start = idx + 2;
                    return line;
                }
                if (!await FillAsync(token)) throw new IOException("Connection closed mid-chunk");
            }
        }

        private async Task<byte[]> ReadChunkedAsync(CancellationToken token)
        {
            using var ms = new MemoryStream();
            while (true)
            {
                var sizeLine = (await ReadLineAsync(token)).Split(';')[0].Trim();
                var size = Convert.ToInt32(sizeLine, 16);
                if (size == 0)
                {
                    while ((await ReadLineAsync(token)).Length > 0) { } // trailers
                    return ms.ToArray();
                }
                ms.Write(await ReadExactAsync(size, token));
                await ReadLineAsync(token);
                if (ms.Length > (1 << 20)) throw new IOException("Body too large");
            }
        }

        private async Task<bool> FillAsync(CancellationToken token)
        {
            if (_start > 0)
            {
                Array.Copy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start; _start = 0;
            }
            if (_end == _buffer.Length) throw new IOException("Header too large");

            var n = await stream.ReadAsync(_buffer.AsMemory(_end), token);
            if (n <= 0) return false;
            _end += n;
            return true;
        }

        private static int IndexOf(byte[] data, int start, int end, ReadOnlySpan<byte> pattern)
        {
            var i = data.AsSpan(start, end - start).IndexOf(pattern);
            return i < 0 ? -1 : start + i;
        }
    }
}
