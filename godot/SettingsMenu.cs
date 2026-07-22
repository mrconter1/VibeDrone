using System.Collections.Generic;
using Godot;

// Settings screen, organised into tabs: Graphics (UI size, volume, AA, HUD debug, sound test),
// Race Mode (auto-reset on no input), and Drone (FPV camera uptilt). Reachable from the main menu and
// the pause menu. Esc/Space go back. The panel auto-fits so it never overflows at any UI scale.
public partial class SettingsMenu : MenuScreen
{
    private MotorAudio _audio = null!;
    private SoundMenu _sound = null!;
    private Button _debug = null!, _msaa = null!, _fxaa = null!, _ssaa = null!, _autoReset = null!;
    private Button _glow = null!, _shadows = null!;

    private readonly List<Button> _tabBtns = new();
    private readonly List<Control> _tabPanels = new();
    private int _active;

    private Label _hint = null!;
    private bool _editing;
    private Control? _editCtrl;
    private StyleBoxFlat _tabOn = null!, _tabOff = null!, _tabHover = null!;

    private const string NavHint = "‹ ›  switch tab      Enter  edit value      Esc  back";
    private const string EditHint = "‹ ›  adjust      Enter / Esc  done";

    public void Setup(DroneController ctrl, MotorAudio audio, SoundMenu sound)
    {
        Ctrl = ctrl; _audio = audio; _sound = sound;
    }

    protected override void OnShow()
    {
        _debug.Text = DebugLabel();
        _glow.Text = GlowLabel();
        _shadows.Text = ShadowsLabel();
        if (_editing) ExitEdit();
        Callable.From(EqualizeTabHeights).CallDeferred();   // after layout, once font metrics are known
        ShowTab(_active);
        FocusFirstIn(_active);
    }

    protected override void Back() => Ctrl.MenuBack();

    // Left/Right always switch tabs; Enter on a value enters "edit mode" where Left/Right adjust it and
    // Enter/Esc leave. This runs before the focused control, so we choose what it sees.
    public override void _Input(InputEvent ev)
    {
        if (!Visible || ev is not InputEventKey { Pressed: true } k) { base._Input(ev); return; }

        if (_editing)
        {
            if (k.Keycode is Key.Enter or Key.KpEnter or Key.Escape or Key.Space)
            {
                ExitEdit();
                GetViewport().SetInputAsHandled();
            }
            else if (k.Keycode is not (Key.Left or Key.Right))
            {
                GetViewport().SetInputAsHandled();   // lock focus on the value while editing
            }
            return;   // Left/Right fall through to the focused slider
        }

        if (k.Keycode is Key.Left or Key.Right)
        {
            SwitchTab(k.Keycode == Key.Right ? 1 : -1);
            GetViewport().SetInputAsHandled();
            return;
        }

        if (k.Keycode is Key.Enter or Key.KpEnter && GetViewport().GuiGetFocusOwner() is HSlider)
        {
            EnterEdit();
            GetViewport().SetInputAsHandled();
            return;
        }

        base._Input(ev);   // back keys + Enter on buttons (which handle it themselves)
    }

    private void SwitchTab(int dir)
    {
        int n = _tabPanels.Count;
        int next = ((_active + dir) % n + n) % n;
        ShowTab(next);
        FocusFirstIn(next);
    }

    private void FocusFirstIn(int idx)
    {
        foreach (Node child in _tabPanels[idx].GetChildren())
            if (child is Control c && c.FocusMode == Control.FocusModeEnum.All && c.Visible)
            {
                c.CallDeferred(Control.MethodName.GrabFocus);
                return;
            }
    }

    private void EnterEdit()
    {
        _editing = true;
        _editCtrl = GetViewport().GuiGetFocusOwner();
        if (_editCtrl != null) _editCtrl.Modulate = UiTheme.Accent;
        _hint.Text = EditHint;
    }

    private void ExitEdit()
    {
        if (_editCtrl != null) _editCtrl.Modulate = Colors.White;
        _editCtrl = null;
        _editing = false;
        _hint.Text = NavHint;
    }

    protected override void Build()
    {
        BuildTabStyles();

        VBoxContainer v = CenteredPanel(Vector2.Zero);

        v.AddChild(UiTheme.Title("SETTINGS", 46));

        var tabBar = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        tabBar.AddThemeConstantOverride("separation", 6);
        v.AddChild(tabBar);
        v.AddChild(new HSeparator());

        AddTab(tabBar, v, "Graphics", BuildGraphicsTab());
        AddTab(tabBar, v, "Race Mode", BuildRaceTab());
        AddTab(tabBar, v, "Drone", BuildDroneTab());

        v.AddChild(new HSeparator());
        v.AddChild(UiTheme.MenuItem("‹  Back", () => Ctrl.MenuBack(), 200f));
        _hint = UiTheme.Body(NavHint, UiTheme.TextDim, 14);
        v.AddChild(_hint);

        ShowTab(0);
    }

    private void AddTab(HBoxContainer bar, VBoxContainer host, string name, Control panel)
    {
        int idx = _tabPanels.Count;
        // Tabs aren't keyboard-focusable - Left/Right switch them; the button stays mouse-clickable.
        var b = UiTheme.MenuItem(name, () => { ShowTab(idx); FocusFirstIn(idx); }, 150f);
        b.Alignment = HorizontalAlignment.Center;
        b.FocusMode = Control.FocusModeEnum.None;
        bar.AddChild(b);
        _tabBtns.Add(b);
        panel.CustomMinimumSize = new Vector2(480, 0);   // keep the panel width steady across tabs
        host.AddChild(panel);
        _tabPanels.Add(panel);
    }

    private void BuildTabStyles()
    {
        _tabOn = new StyleBoxFlat { BgColor = new Color(UiTheme.Accent, 0.16f) };
        _tabOn.SetCornerRadiusAll(UiTheme.RadSm);
        _tabOn.BorderColor = new Color(UiTheme.Accent, 0.6f);
        _tabOn.SetBorderWidthAll(1);
        _tabOn.SetContentMarginAll(10);

        _tabOff = new StyleBoxFlat { BgColor = new Color(1, 1, 1, 0f) };
        _tabOff.SetCornerRadiusAll(UiTheme.RadSm);
        _tabOff.SetContentMarginAll(10);

        _tabHover = new StyleBoxFlat { BgColor = new Color(1, 1, 1, 0.06f) };
        _tabHover.SetCornerRadiusAll(UiTheme.RadSm);
        _tabHover.SetContentMarginAll(10);
    }

    private void ShowTab(int i)
    {
        if (_editing) ExitEdit();
        _active = i;
        for (int k = 0; k < _tabPanels.Count; k++)
        {
            _tabPanels[k].Visible = k == i;
            bool on = k == i;
            Button b = _tabBtns[k];
            b.AddThemeStyleboxOverride("normal", on ? _tabOn : _tabOff);
            b.AddThemeStyleboxOverride("hover", on ? _tabOn : _tabHover);
            b.AddThemeStyleboxOverride("pressed", on ? _tabOn : _tabHover);
            b.AddThemeColorOverride("font_color", on ? UiTheme.Accent : UiTheme.TextDim);
            b.AddThemeColorOverride("font_hover_color", on ? UiTheme.Accent : UiTheme.Text);
        }
    }

    // Give every tab panel the same height (the tallest), so switching tabs doesn't resize the card.
    private void EqualizeTabHeights()
    {
        float h = 0f;
        foreach (Control p in _tabPanels)
        {
            p.CustomMinimumSize = new Vector2(480, 0);
            h = Mathf.Max(h, p.GetCombinedMinimumSize().Y);
        }
        foreach (Control p in _tabPanels)
            p.CustomMinimumSize = new Vector2(480, h);
    }

    // --- Graphics tab ---
    private Control BuildGraphicsTab()
    {
        var v = new VBoxContainer();
        v.AddThemeConstantOverride("separation", 10);

        v.AddChild(Row("UI size", out Label uiReadout));
        var uiScale = Tip(Slider(0.8, 1.5, 0.05, Ctrl.UiScale), "Scale the whole interface (fonts + panels). Purely visual - no effect on frame rate.");
        uiScale.ValueChanged += val => { Ctrl.ApplyUiScale((float)val); uiReadout.Text = $"{val:0.00}×"; };
        uiReadout.Text = $"{Ctrl.UiScale:0.00}×";
        v.AddChild(uiScale);

        v.AddChild(UiTheme.Body("Master volume", UiTheme.TextDim, 15));
        var vol = Tip(Slider(-40, 0, 1, MotorAudio.DefMasterDb), "Master output volume for the procedural motor audio.");
        vol.ValueChanged += val => _audio.SetMasterDb((float)val);
        v.AddChild(vol);

        v.AddChild(new HSeparator());
        _glow = Tip(UiTheme.MenuItem(GlowLabel(), ToggleGlow, 440f),
            "Glow / bloom around bright trails and the ghost drone. Pretty, but a full-screen blur and the\n"
            + "single most expensive effect on low-end GPUs (~+80% FPS with it OFF here). Default: OFF.");
        v.AddChild(_glow);
        _shadows = Tip(UiTheme.MenuItem(ShadowsLabel(), ToggleShadows, 440f),
            "Sun shadow cast on the ground - a genuine altitude cue when flying. Uses a cheap single split,\n"
            + "but still costs GPU time on weak hardware. Default: OFF.");
        v.AddChild(_shadows);

        v.AddChild(new HSeparator());
        _msaa = Tip(UiTheme.MenuItem(MsaaLabel(), CycleMsaa, 440f),
            "Multisample anti-aliasing - smooths jagged 3D edges. Higher = cleaner but heavier on the GPU.");
        v.AddChild(_msaa);
        _fxaa = Tip(UiTheme.MenuItem(FxaaLabel(), ToggleFxaa, 440f),
            "Fast post-process smoothing. Cheap; softens shader/edge aliasing (e.g. the grid shimmer).");
        v.AddChild(_fxaa);
        _ssaa = Tip(UiTheme.MenuItem(SsaaLabel(), ToggleSsaa, 440f),
            "Supersample the 3D behind menus only - kills the slow-orbit shimmer. No cost during gameplay.");
        v.AddChild(_ssaa);

        v.AddChild(Row("Render scale", out Label rsReadout));
        var rs = Tip(Slider(0.5, 1.0, 0.05, Ctrl.RenderScale),
            "Render the 3D below native resolution and FSR-upscale. Lower = big GPU saving on weak GPUs for a\n"
            + "slightly softer image; 1.0 = native. Applies when you return to flying.");
        rs.ValueChanged += val => { Ctrl.ApplyRenderScale((float)val); rsReadout.Text = $"{val * 100:0}%"; };
        rsReadout.Text = $"{Ctrl.RenderScale * 100:0}%";
        v.AddChild(rs);

        v.AddChild(new HSeparator());
        _debug = Tip(UiTheme.MenuItem(DebugLabel(), () => { Ctrl.SetShowDebug(!Ctrl.ShowDebug); _debug.Text = DebugLabel(); }, 440f),
            "Show the on-screen debug overlay (frame stats, flight-model values). No performance effect.");
        v.AddChild(_debug);
        v.AddChild(UiTheme.MenuItem("Advanced sound test", () => { Ctrl.MenuBack(); _sound.SetOpen(true); }, 440f));
        return v;
    }

    // --- Race Mode tab ---
    private Control BuildRaceTab()
    {
        var v = new VBoxContainer();
        v.AddThemeConstantOverride("separation", 10);

        v.AddChild(UiTheme.Body("Auto-reset the run to the start line when you stop flying "
            + "(e.g. after a crash). Only in Race mode.", UiTheme.TextDim, 14));

        _autoReset = Tip(UiTheme.MenuItem(AutoResetLabel(), ToggleAutoReset, 440f),
            "Automatically respawn at the start line after you stop giving input (e.g. after a crash). Race mode only.");
        v.AddChild(_autoReset);

        v.AddChild(Row("Reset after", out Label secReadout));
        var sec = Tip(Slider(0.5, 5.0, 0.5, Config.AutoResetSeconds), "How long with no stick input before the auto-reset fires.");
        sec.ValueChanged += val => { Config.AutoResetSeconds = (float)val; Config.Save(); secReadout.Text = $"{val:0.0} s"; };
        secReadout.Text = $"{Config.AutoResetSeconds:0.0} s";
        v.AddChild(sec);
        return v;
    }

    // --- Drone tab ---
    private Control BuildDroneTab()
    {
        var v = new VBoxContainer();
        v.AddThemeConstantOverride("separation", 10);

        v.AddChild(UiTheme.Body("FPV camera uptilt - how far the nose camera looks up. Higher tilt "
            + "suits faster, more forward flying.", UiTheme.TextDim, 14));

        v.AddChild(Row("Camera angle", out Label tiltReadout));
        var tilt = Tip(Slider(0, 50, 1, Ctrl.CameraTilt), "FPV camera uptilt in degrees - how far the nose camera looks up. More tilt suits faster forward flight.");
        tilt.ValueChanged += val => { Ctrl.ApplyCameraTilt((float)val); tiltReadout.Text = $"{val:0}°"; };
        tiltReadout.Text = $"{Ctrl.CameraTilt:0}°";
        v.AddChild(tilt);
        return v;
    }

    private void ToggleAutoReset()
    {
        Config.AutoReset = !Config.AutoReset;
        Config.Save();
        _autoReset.Text = AutoResetLabel();
    }

    private void CycleMsaa()
    {
        Config.Msaa = Config.Msaa switch { 0 => 2, 2 => 4, 4 => 8, _ => 0 };
        Ctrl.ApplyAA(); Config.Save();
        _msaa.Text = MsaaLabel();
    }

    private void ToggleFxaa()
    {
        Config.Fxaa = !Config.Fxaa;
        Ctrl.ApplyAA(); Config.Save();
        _fxaa.Text = FxaaLabel();
    }

    private void ToggleSsaa()
    {
        Config.MenuSsaa = !Config.MenuSsaa;
        Ctrl.RefreshSsaa(); Config.Save();
        _ssaa.Text = SsaaLabel();
    }

    private void ToggleGlow() { Ctrl.ApplyGlow(!Ctrl.GlowOn); _glow.Text = GlowLabel(); }
    private void ToggleShadows() { Ctrl.ApplyShadows(!Ctrl.ShadowsOn); _shadows.Text = ShadowsLabel(); }

    private string GlowLabel() => "Glow / bloom:   " + (Ctrl.GlowOn ? "ON" : "OFF");
    private string ShadowsLabel() => "Ground shadows:   " + (Ctrl.ShadowsOn ? "ON" : "OFF");
    private string DebugLabel() => "HUD debug overlay:   " + (Ctrl.ShowDebug ? "ON" : "OFF");
    private string MsaaLabel() => "Anti-aliasing (MSAA):   " + (Config.Msaa == 0 ? "OFF" : $"{Config.Msaa}×");
    private string FxaaLabel() => "Smoothing (FXAA):   " + (Config.Fxaa ? "ON" : "OFF");
    private string SsaaLabel() => "Menu supersampling:   " + (Config.MenuSsaa ? "ON" : "OFF");
    private string AutoResetLabel() => "Auto-reset:   " + (Config.AutoReset ? "ON" : "OFF");

    // Attach hover help to any control; returns it so it can be inlined at the add site.
    private static T Tip<T>(T c, string tip) where T : Control { c.TooltipText = tip; return c; }

    private static HBoxContainer Row(string name, out Label readout)
    {
        var h = new HBoxContainer();
        h.AddChild(UiTheme.Body(name, UiTheme.TextDim, 15));
        readout = UiTheme.Body("", UiTheme.Accent, 15);
        readout.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        readout.HorizontalAlignment = HorizontalAlignment.Right;
        h.AddChild(readout);
        return h;
    }

    private static HSlider Slider(double min, double max, double step, double value) => new()
    {
        MinValue = min, MaxValue = max, Step = step, Value = value,
        CustomMinimumSize = new Vector2(440, 24), FocusMode = Control.FocusModeEnum.All,
    };
}
