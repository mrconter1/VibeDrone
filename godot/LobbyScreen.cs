using System.Collections.Generic;
using Godot;

// The lobby: shows connected players, the chosen map (with preview) and mode. The host picks map +
// mode (broadcast to everyone) and starts the match; joiners see the host's selection and toggle
// Ready. Rebuilt from Net.LobbyChanged so every peer mirrors the host's authoritative lobby state.
public partial class LobbyScreen : MenuScreen
{
    private static readonly string[] ModeNames = { "Race", "Free Fly", "Battle" };

    private VBoxContainer _players = null!;
    private Label _mapName = null!, _status = null!;
    private MapPreview3D _preview = null!;
    private Button _start = null!, _ready = null!, _prevMap = null!, _nextMap = null!;
    private readonly Button[] _modeBtns = new Button[3];
    private List<int> _builtIns = null!;   // catalogue indices selectable in MP (built-ins only, v1)
    private bool _subscribed;

    protected override void OnShow()
    {
        // host defaults to the first built-in map/mode on first open
        if (Net.I.IsHost && Net.I.LevelId.Length == 0)
            Net.I.SetLobbyConfig(LevelStore.IdAt(_builtIns[0]), Net.I.ModeSel);
        Refresh();
        _ready.CallDeferred(Control.MethodName.GrabFocus);
    }

    protected override bool WantsBack(InputEvent ev) => false;   // leaving = disconnect, via the button
    protected override void Back() { }

    // Only render the 3D map preview while the lobby is on screen (off during the match).
    public override void Show(bool on) { base.Show(on); _preview?.SetActive(on); }

    protected override void Build()
    {
        _builtIns = new List<int>();
        for (int i = 0; i < LevelStore.Count; i++)
            if (LevelStore.IsBuiltIn(i)) _builtIns.Add(i);

        if (!_subscribed) { Net.I.LobbyChanged += Refresh; _subscribed = true; }

        VBoxContainer col = CenteredPanel(new Vector2(960, 640), sep: 16);
        col.AddChild(UiTheme.Title("LOBBY", 46));

        var split = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        split.AddThemeConstantOverride("separation", 28);
        col.AddChild(split);

        // left: player list
        var left = new VBoxContainer { CustomMinimumSize = new Vector2(360, 0) };
        left.AddThemeConstantOverride("separation", 8);
        split.AddChild(left);
        left.AddChild(UiTheme.Body("PLAYERS", UiTheme.TextDim, 14));
        _players = new VBoxContainer();
        _players.AddThemeConstantOverride("separation", 6);
        left.AddChild(_players);

        // right: map + mode
        var right = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        right.AddThemeConstantOverride("separation", 10);
        split.AddChild(right);

        right.AddChild(UiTheme.Body("MAP", UiTheme.TextDim, 14));
        var mapRow = new HBoxContainer();
        mapRow.AddThemeConstantOverride("separation", 8);
        right.AddChild(mapRow);
        _prevMap = UiTheme.MenuItem("‹", () => CycleMap(-1), 44f);
        _nextMap = UiTheme.MenuItem("›", () => CycleMap(1), 44f);
        _mapName = UiTheme.Heading("", 24);
        _mapName.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _mapName.HorizontalAlignment = HorizontalAlignment.Center;
        mapRow.AddChild(_prevMap);
        mapRow.AddChild(_mapName);
        mapRow.AddChild(_nextMap);
        _preview = new MapPreview3D { CustomMinimumSize = new Vector2(360, 220) };
        right.AddChild(_preview);

        right.AddChild(UiTheme.Body("MODE", UiTheme.TextDim, 14));
        var modeRow = new HBoxContainer();
        modeRow.AddThemeConstantOverride("separation", 8);
        right.AddChild(modeRow);
        for (int i = 0; i < 3; i++)
        {
            int sel = i;
            _modeBtns[i] = UiTheme.MenuItem(ModeNames[i], () => SetMode(sel), 150f);
            _modeBtns[i].Alignment = HorizontalAlignment.Center;
            modeRow.AddChild(_modeBtns[i]);
        }

        // footer: ready / start / leave
        col.AddChild(new HSeparator());
        var actions = new HBoxContainer();
        actions.AddThemeConstantOverride("separation", 12);
        col.AddChild(actions);
        _ready = UiTheme.MenuItem("Ready", () => Net.I.ToggleReady(), 200f);
        _ready.Alignment = HorizontalAlignment.Center;
        actions.AddChild(_ready);
        _start = UiTheme.MenuItem("Start match", () => Net.I.BeginMatch(), 220f);
        _start.Alignment = HorizontalAlignment.Center;
        actions.AddChild(_start);
        var leave = UiTheme.MenuItem("Leave", OnLeave, 160f);
        leave.Alignment = HorizontalAlignment.Center;
        actions.AddChild(leave);

        _status = UiTheme.Body("", UiTheme.TextDim, 15);
        col.AddChild(_status);
    }

    private void CycleMap(int dir)
    {
        if (!Net.I.IsHost) return;
        int cur = _builtIns.IndexOf(LevelStore.IndexOf(Net.I.LevelId));
        if (cur < 0) cur = 0;
        int next = ((cur + dir) % _builtIns.Count + _builtIns.Count) % _builtIns.Count;
        Net.I.SetLobbyConfig(LevelStore.IdAt(_builtIns[next]), Net.I.ModeSel);
    }

    private void SetMode(int mode)
    {
        if (Net.I.IsHost) Net.I.SetLobbyConfig(Net.I.LevelId, mode);
    }

    private void OnLeave()
    {
        Net.I.Leave();
        Ctrl.LeaveNet();
    }

    private void Refresh()
    {
        if (!Visible && !Net.I.Active) return;

        foreach (Node c in _players.GetChildren()) c.QueueFree();
        foreach (var p in Net.I.Players.Values)
        {
            string tag = p.Id == 1 ? "  (host)" : "";
            string state = p.Ready ? "  ✓" : "";
            var row = UiTheme.Body($"{p.Name}{tag}{state}", p.Ready ? UiTheme.Good : UiTheme.Text, 20);
            _players.AddChild(row);
        }

        int idx = LevelStore.IndexOf(Net.I.LevelId);
        _mapName.Text = idx >= 0 ? LevelStore.NameAt(idx) : "-";
        if (idx >= 0) _preview.SetLevel(Ctrl.PreviewLevel(idx));

        for (int i = 0; i < 3; i++)
            _modeBtns[i].AddThemeColorOverride("font_color", i == Net.I.ModeSel ? UiTheme.Accent : new Color(UiTheme.Text, 0.5f));

        bool host = Net.I.IsHost;
        _prevMap.Disabled = _nextMap.Disabled = !host;
        foreach (var b in _modeBtns) b.Disabled = !host;
        _start.Visible = host;
        _start.Disabled = Net.I.Players.Count < 2;
        _status.Text = host
            ? (Net.I.Players.Count < 2 ? "Waiting for players to join..." : "Ready to start.")
            : "Waiting for the host to start.";
    }

    public override void _ExitTree()
    {
        if (_subscribed) { Net.I.LobbyChanged -= Refresh; _subscribed = false; }
    }
}
