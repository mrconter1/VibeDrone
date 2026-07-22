using Godot;

// FPV race HUD: centre lap clock + last/best, a best-laps board (top right), speed/alt,
// throttle, crosshair and artificial horizon. Debug readouts (FPS/FOV/etc) are hidden
// unless ShowDebug is set from the Esc menu.
public partial class Hud : Control
{
    public float Speed, Alt, Throttle, RollDeg, PitchDeg, TimeSec, Fov, Fps;
    public string Mode = "LIVE", Sound = "OFF";
    public bool ShowDebug, DevReload, FreeFly;

    public float LapTime, LastLap, BestLap;
    public string RaceStatus = "", Ranks = "", LevelName = "";
    public int Ammo = -1;   // rounds left (-1 = launcher not initialised yet; hide readout)

    // battle mode (multiplayer): a kill scoreboard, the local health bar, and a winner banner
    public bool ShowBattle;
    public int Health = -1;         // local drone health 0..100
    public string Scoreboard = "";  // preformatted "name  K / D" lines, best first
    public string Banner = "";      // e.g. "ALICE WINS" (blank while the match is live)

    // race mode (multiplayer): live standings + a start countdown
    public bool ShowStandings;
    public string Standings = "";   // preformatted "1. name  L0 g2  time" lines
    public string Countdown = "";   // "3"/"2"/"1"/"GO" or blank

    // top-down radar (north-up, world-fixed - does NOT rotate with the drone): blips of other drones
    // relative to the player, x=east, y=south, each in the unit disk (clamped to the rim if far).
    public bool ShowRadar;
    public Vector2[] Radar = System.Array.Empty<Vector2>();
    public Vector2 RadarForward;   // player facing on the map (screen space: x=east, y=south), for the heading line

    private Font _font = null!;
    private StyleBoxFlat _timerBox = null!, _pillBox = null!, _barBox = null!;

    public override void _Ready()
    {
        _font = ThemeDB.FallbackFont;
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsPreset(LayoutPreset.FullRect);

        // cached rounded panels (avoid per-frame allocation in _Draw)
        _timerBox = RoundBox(new Color(0.04f, 0.05f, 0.07f, 0.58f), 9, new Color(1, 1, 1, 0.08f));
        _pillBox  = RoundBox(new Color(0.04f, 0.05f, 0.07f, 0.55f), 9, new Color(0.24f, 0.80f, 0.96f, 0.35f));
        _barBox   = RoundBox(new Color(0f, 0f, 0f, 0.35f), 5, null);
    }

    private static StyleBoxFlat RoundBox(Color bg, int radius, Color? border)
    {
        var s = new StyleBoxFlat { BgColor = bg, CornerDetail = 6 };
        s.SetCornerRadiusAll(radius);
        if (border is Color b) { s.BorderColor = b; s.SetBorderWidthAll(1); }
        return s;
    }

    public override void _Process(double delta) => QueueRedraw();

    public override void _Draw()
    {
        Vector2 sz = GetViewportRect().Size;
        Vector2 c = sz / 2f;
        float cx = sz.X * 0.5f;
        var hud = new Color(0.62f, 0.98f, 0.76f);
        var faded = new Color(hud.R, hud.G, hud.B, 0.35f);
        var dim = new Color(1f, 1f, 1f, 0.5f);
        var gold = new Color(1f, 0.85f, 0.3f);

        // artificial horizon
        float roll = Mathf.DegToRad(RollDeg);
        Vector2 d = new Vector2(Mathf.Cos(roll), Mathf.Sin(roll));
        Vector2 mid = c + new Vector2(0, PitchDeg * 7f);
        DrawLine(mid - d * 260, mid - d * 40, faded, 2);
        DrawLine(mid + d * 40, mid + d * 260, faded, 2);

        // crosshair
        DrawLine(c + new Vector2(-16, 0), c + new Vector2(-5, 0), hud, 2);
        DrawLine(c + new Vector2(5, 0), c + new Vector2(16, 0), hud, 2);
        DrawLine(c + new Vector2(0, -5), c + new Vector2(0, 5), hud, 2);

        if (_font == null) return;

        // ammo readout, centred just below the crosshair; reds out when empty
        if (Ammo >= 0)
        {
            var ammoCol = Ammo == 0 ? new Color(1f, 0.35f, 0.3f)
                        : Ammo <= 20 ? gold
                        : hud;
            DrawString(_font, new Vector2(c.X - 60, c.Y + 34), $"{Ammo:000}",
                HorizontalAlignment.Center, 120, 20, ammoCol);
        }

        if (ShowBattle)
        {
            // kill scoreboard, top-right
            DrawString(_font, new Vector2(sz.X - 260, 40), "KILLS", HorizontalAlignment.Left, -1, 15, hud);
            if (Scoreboard.Length > 0)
                DrawMultilineString(_font, new Vector2(sz.X - 260, 64), Scoreboard, HorizontalAlignment.Left, -1, 18, -1, Colors.White);

            // local health bar, bottom centre
            if (Health >= 0)
            {
                float hbw = 220, hbx = c.X - hbw / 2f, hby = sz.Y - 54;
                float f = Mathf.Clamp(Health / 100f, 0f, 1f);
                var hp = f > 0.5f ? hud : f > 0.25f ? gold : new Color(1f, 0.35f, 0.3f);
                DrawStyleBox(_barBox, new Rect2(hbx, hby, hbw, 14));
                DrawRect(new Rect2(hbx + 2, hby + 2, (hbw - 4) * f, 10), hp);
                DrawString(_font, new Vector2(hbx, hby - 18), $"HP {Health}", HorizontalAlignment.Left, hbw, 15, dim);
            }

            // winner banner, centre
            if (Banner.Length > 0)
                DrawString(_font, new Vector2(0, c.Y - 60), Banner, HorizontalAlignment.Center, sz.X, 46, gold);
        }

        if (ShowStandings)
        {
            DrawString(_font, new Vector2(sz.X - 300, 40), "STANDINGS", HorizontalAlignment.Left, -1, 15, hud);
            if (Standings.Length > 0)
                DrawMultilineString(_font, new Vector2(sz.X - 300, 64), Standings, HorizontalAlignment.Left, -1, 18, -1, Colors.White);
        }

        // race start countdown, centre (shared by both networked race + any mode using it)
        if (Countdown.Length > 0)
            DrawString(_font, new Vector2(0, c.Y - 70), Countdown, HorizontalAlignment.Center, sz.X, 64,
                Countdown == "GO" ? hud : gold);

        if (ShowRadar)
        {
            float rad = 62f;
            Vector2 rc = new Vector2(rad + 28, sz.Y - rad - 96);   // lower-left, above the speed readout
            DrawCircle(rc, rad, new Color(0f, 0f, 0f, 0.35f));      // disc
            DrawArc(rc, rad, 0, Mathf.Tau, 48, faded, 2f);         // rim
            DrawArc(rc, rad * 0.5f, 0, Mathf.Tau, 32, new Color(hud.R, hud.G, hud.B, 0.15f), 1f);   // mid ring
            DrawLine(rc + new Vector2(-rad, 0), rc + new Vector2(rad, 0), new Color(hud.R, hud.G, hud.B, 0.12f), 1f);
            DrawLine(rc + new Vector2(0, -rad), rc + new Vector2(0, rad), new Color(hud.R, hud.G, hud.B, 0.12f), 1f);
            DrawString(_font, new Vector2(rc.X - 5, rc.Y - rad - 2), "N", HorizontalAlignment.Left, -1, 12, faded);   // north-up

            // player: a dot at centre + a heading line showing which way the drone faces (map stays north-up)
            DrawCircle(rc, 3f, hud);
            DrawLine(rc, rc + RadarForward * (rad * 0.5f), hud, 2f);

            var enemy = new Color(1f, 0.4f, 0.35f);
            foreach (Vector2 b in Radar)          // b: x=east, y=south -> screen x=right, y=down (north up)
                DrawCircle(rc + new Vector2(b.X, b.Y) * rad, 3.5f, enemy);

            DrawString(_font, new Vector2(rc.X - rad, rc.Y - rad - 16), "RADAR", HorizontalAlignment.Left, -1, 13, dim);
        }

        var accent = new Color(0.24f, 0.80f, 0.96f);

        // free fly: the whole race clock is hidden - just a small rounded mode pill, top centre
        if (FreeFly)
        {
            const float pw = 120, ph = 30, py = 18;
            DrawStyleBox(_pillBox, new Rect2(cx - pw / 2f, py, pw, ph));
            DrawString(_font, new Vector2(cx - pw / 2f, py + 20), "FREE FLY", HorizontalAlignment.Center, pw, 15, accent);
        }
        else
        {
            // race lap clock: a rounded panel with the running time, an optional last/best row, and a
            // status caption below. Panel grows to include last/best only once a lap has been set.
            bool hasLaps = BestLap > 0f;
            float pw = 236f, py = 16f, ph = hasLaps ? 92f : 60f, px = cx - pw / 2f;
            DrawStyleBox(_timerBox, new Rect2(px, py, pw, ph));

            DrawString(_font, new Vector2(px, py + 46), Format.Time(LapTime, blankZero: false), HorizontalAlignment.Center, pw, 40, Colors.White);

            if (hasLaps)
            {
                DrawRect(new Rect2(px + 20, py + 58, pw - 40, 1), new Color(1, 1, 1, 0.08f));   // divider
                DrawString(_font, new Vector2(px + 20, py + 82), $"LAST  {Format.Time(LastLap, blankZero: false)}", HorizontalAlignment.Left, pw / 2f - 24, 16, dim);
                DrawString(_font, new Vector2(cx, py + 82), $"BEST  {Format.Time(BestLap, blankZero: false)}", HorizontalAlignment.Right, pw / 2f - 20, 16, gold);
            }

            if (RaceStatus.Length > 0)
            {
                Color sc = RaceStatus.StartsWith("GO") ? hud : dim;
                DrawString(_font, new Vector2(px, py + ph + 16), RaceStatus, HorizontalAlignment.Center, pw, 14, sc);
            }
        }

        // track name + best-laps board (top right)
        if (LevelName.Length > 0)
            DrawString(_font, new Vector2(sz.X - 196, 24), LevelName, HorizontalAlignment.Left, -1, 15, gold);
        if (!FreeFly && Ranks.Length > 0)
        {
            DrawString(_font, new Vector2(sz.X - 196, 44), "BEST LAPS", HorizontalAlignment.Left, -1, 17, hud);
            DrawMultilineString(_font, new Vector2(sz.X - 196, 68), Ranks, HorizontalAlignment.Left, -1, 18, -1, Colors.White);
        }

        // speed + altitude (bottom)
        Text(40, sz.Y - 88, $"{Speed,4:0}", 54, hud);
        Text(46, sz.Y - 94, "m/s", 17, dim);
        Text(sz.X - 200, sz.Y - 88, $"{Alt,4:0}", 54, hud);
        Text(sz.X - 200, sz.Y - 94, "alt m", 17, dim);

        // throttle bar (right)
        float bh = 240, bx = sz.X - 52, by = c.Y - bh / 2;
        DrawStyleBox(_barBox, new Rect2(bx, by, 16, bh));
        DrawRect(new Rect2(bx + 2, by + 2 + (bh - 4) * (1 - Throttle), 12, (bh - 4) * Throttle), new Color(0.3f, 0.8f, 1f, 0.9f));

        // minimal hint
        Text(40, 42, "Esc menu     H help", 15, dim);

        // debug overlay (opt-in via Esc menu)
        if (ShowDebug)
        {
            string s = $"[{Mode}]  {Fps:0} FPS   FOV {Fov:0}   SND {Sound}   t {TimeSec:0.0}s";
            if (DevReload) s += "   R rebuild+relaunch";
            Text(40, sz.Y - 40, s, 15, dim);
        }
    }

    private void Text(float x, float y, string s, int size, Color col)
    {
        if (_font != null)
            DrawString(_font, new Vector2(x, y), s, HorizontalAlignment.Left, -1, size, col);
    }
}
