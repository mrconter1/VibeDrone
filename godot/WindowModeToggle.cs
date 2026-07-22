using Godot;

// F12 toggles between borderless fullscreen and a normal maximized window (with title bar/chrome),
// and remembers the choice - plus which monitor the window sits on - across restarts (via Config).
// The game boots fullscreen (project.godot window/size/mode=3 + borderless); ApplySaved() then restores
// the last-used mode and screen. Runs while paused (ProcessMode.Always) so it works on every screen.
// Key binding lives in the input map as the "toggle_window_mode" action (project.godot), default F12.
public partial class WindowModeToggle : Node
{
    private const string Action = "toggle_window_mode";
    private int _lastScreen = -1;

    // Restore the saved window mode + monitor. Called once at startup from DroneController._Ready,
    // in place of the old hardcoded "always fullscreen". Static so it can run before the node exists.
    public static void ApplySaved()
    {
        // Only move to the saved monitor if it still exists; otherwise stay where the window opened.
        if (Config.WindowScreen >= 0 && Config.WindowScreen < DisplayServer.GetScreenCount())
            DisplayServer.WindowSetCurrentScreen(Config.WindowScreen);

        SetMode(Config.WindowMaximized);
    }

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
        // Fallback registration so F12 still works if the input-map action is ever missing (keeps
        // IsActionPressed from erroring on an undefined action). No-op when project.godot defines it.
        if (!InputMap.HasAction(Action))
        {
            InputMap.AddAction(Action);
            InputMap.ActionAddEvent(Action, new InputEventKey { PhysicalKeycode = Key.F12 });
        }
        _lastScreen = DisplayServer.WindowGetCurrentScreen();
    }

    public override void _Input(InputEvent ev)
    {
        if (!ev.IsActionPressed(Action)) return;
        SetMode(DisplayServer.WindowGetMode() == DisplayServer.WindowMode.Fullscreen);   // fullscreen -> maximized
        Save();
        GetViewport().SetInputAsHandled();
    }

    // Follow the window if the player drags a framed (maximized) window to another monitor, so the
    // next launch reopens there. Cheap: one int compare per frame, and it only touches disk on a move.
    public override void _Process(double delta)
    {
        int screen = DisplayServer.WindowGetCurrentScreen();
        if (screen == _lastScreen) return;
        Save();
    }

    private static void SetMode(bool maximized)
    {
        // Show window chrome only when maximized; fullscreen stays borderless (the project's default look).
        DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.Borderless, !maximized);
        DisplayServer.WindowSetMode(maximized
            ? DisplayServer.WindowMode.Maximized
            : DisplayServer.WindowMode.Fullscreen);
    }

    private void Save()
    {
        // Persist only the two states F12 produces; ignore transient windowed/minimized modes.
        var mode = DisplayServer.WindowGetMode();
        if (mode == DisplayServer.WindowMode.Fullscreen) Config.WindowMaximized = false;
        else if (mode == DisplayServer.WindowMode.Maximized) Config.WindowMaximized = true;
        _lastScreen = DisplayServer.WindowGetCurrentScreen();
        Config.WindowScreen = _lastScreen;
        Config.Save();
    }
}
