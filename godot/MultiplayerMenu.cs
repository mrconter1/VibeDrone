using Godot;

// The Multiplayer entry screen: enter a name, then Host a LAN game or Join one by IP. Hosting opens
// the lobby immediately (the host is peer 1); joining opens the lobby once the connection handshake
// completes (Net raises Connected -> DroneController opens the lobby). Over a virtual LAN (Tailscale/
// Radmin) the joiner just types the peer's virtual IP - no code difference.
public partial class MultiplayerMenu : MenuScreen
{
    private LineEdit _name = null!, _ip = null!;
    private Label _status = null!;
    private Button _first = null!;
    private string _pendingStatus = "";
    private bool _pendingErr;

    // Deliver a status/error line (e.g. "Host disconnected") that persists into the next OnShow, so a
    // disconnect that routes back here still surfaces its reason.
    public void SetStatus(string msg, bool error)
    {
        _pendingStatus = msg; _pendingErr = error;
        if (Visible) ApplyPending();
    }

    private void ApplyPending()
    {
        _status.AddThemeColorOverride("font_color", _pendingErr ? new Color(1f, 0.4f, 0.35f) : UiTheme.Good);
        _status.Text = _pendingStatus;
    }

    protected override void OnShow()
    {
        if (_pendingStatus.Length > 0) { ApplyPending(); _pendingStatus = ""; }
        else _status.Text = "";
        _first.CallDeferred(Control.MethodName.GrabFocus);
    }

    protected override void Back() => Ctrl.MenuBack();

    protected override void Build()
    {
        VBoxContainer col = CenteredPanel(new Vector2(520, 0), sep: 14);
        col.AddChild(UiTheme.Title("MULTIPLAYER", 44));
        col.AddChild(UiTheme.Body("LAN  ·  host from one PC, others join by IP", UiTheme.TextDim, 15));
        col.AddChild(new HSeparator());

        col.AddChild(UiTheme.Body("YOUR NAME", UiTheme.TextDim, 14));
        _name = new LineEdit
        {
            Text = Config.PlayerName,
            PlaceholderText = "Pilot",
            CustomMinimumSize = new Vector2(420, 44),
        };
        col.AddChild(_name);

        col.AddChild(new Control { CustomMinimumSize = new Vector2(0, UiTheme.S2) });
        _first = UiTheme.MenuItem("Host game", OnHost, 420f);
        col.AddChild(_first);

        col.AddChild(new HSeparator());
        col.AddChild(UiTheme.Body("HOST IP", UiTheme.TextDim, 14));
        _ip = new LineEdit
        {
            Text = "127.0.0.1",
            PlaceholderText = "192.168.x.x  /  100.x.x.x (Tailscale)",
            CustomMinimumSize = new Vector2(420, 44),
        };
        col.AddChild(_ip);
        col.AddChild(UiTheme.MenuItem("Join game", OnJoin, 420f));

        _status = UiTheme.Body("", UiTheme.Good, 15);
        col.AddChild(_status);

        col.AddChild(new HSeparator());
        col.AddChild(UiTheme.MenuItem("‹  Back", () => Ctrl.MenuBack(), 200f));
        col.AddChild(UiTheme.Body("Esc / Space  back", UiTheme.TextDim, 14));
    }

    private string SaveName()
    {
        string n = _name.Text.Trim();
        if (n.Length == 0) n = "Pilot";
        Config.PlayerName = n;
        Config.Save();
        return n;
    }

    private void OnHost()
    {
        string n = SaveName();
        Error e = Net.I.Host(n);
        if (e != Error.Ok) { _status.Text = $"Could not host ({e})."; _status.AddThemeColorOverride("font_color", new Color(1f, 0.4f, 0.35f)); return; }
        Ctrl.OpenLobby();   // host has no Connected handshake - open the lobby directly
    }

    private void OnJoin()
    {
        string n = SaveName();
        string ip = _ip.Text.Trim();
        if (ip.Length == 0) { _status.Text = "Enter the host IP."; return; }
        _status.AddThemeColorOverride("font_color", UiTheme.Good);
        _status.Text = $"Connecting to {ip}...";
        Error e = Net.I.Join(ip, n);
        if (e != Error.Ok) _status.Text = $"Could not start client ({e}).";
        // success path: Net.Connected -> DroneController.OpenLobby; failure -> Net.Disconnected toast
    }
}
