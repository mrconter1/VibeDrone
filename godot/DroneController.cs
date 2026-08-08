using System.Collections.Generic;
using System.Runtime;
using Godot;
using OpenDrone;
using NVec = System.Numerics.Vector3;
using NQuat = System.Numerics.Quaternion;

// Drives the portable FlightModel and applies the result to this Node3D, OR replays a
// recorded flight. Both paths go through ONE verified model->Godot conversion
// (ToGodot), so if the replay looks correct the live model is guaranteed consistent.
// The model integrates orientation as a proper quaternion (in the model's frame); we
// convert via a forward/up basis - no fragile per-axis sequential rotation.
public partial class DroneController : Node3D, ScreenCoordinator.IGame
{
    // FOV 95 deg ~ an FPV cam's mid range (90-100); lower than a real cam's 120+ to cut
    // the rectilinear edge-stretch warping. ~30 deg uptilt (freestyle 25-35), nose-mounted.
    [Export] public float CameraFovDeg = 95f;
    [Export] public float CameraTiltDeg = 30f;
    [Export] public float CameraForward = 0.08f;   // metres in front of CG
    [Export] public float CameraUp = 0.03f;        // metres above CG
    [Export] public int Substeps = 1;   // physics already ticks at 250 Hz (project.godot)
    [Export] public float DroneRadius = 0.15f;   // ~5" quad half-width, for gate collision
    [Export] public float Restitution = 0.18f;   // normal rebound (low: real quads barely bounce)
    [Export] public float HitFriction = 0.55f;   // tangential speed scrubbed off on a hit (deflect, not slide)
    [Export] public float MuzzleSpeed = 40f;      // ball launch speed (the axis-7 switch fires balls)
    [Export] public int MaxAmmo = 200;            // rounds per spawn; foot pedal (key 1) or axis-7 fires while held

    private readonly FlightModel _fm = new();
    private readonly FlightInput _input = new();   // gamepad/keyboard -> Sticks each physics tick
    private CharacterBody3D _drone = null!;   // kinematic body so it can collide/bounce off gates
    private Camera3D _cam = null!;
    private Hud _osd = null!;
    private MotorAudio _audio = null!;
    private float _flightTime;
    private float _curThrottle;
    private HudPresenter _hud = null!;   // marshals live state into the HUD each tick
    private SessionLog _sessionLog = null!;
    private Arena _arena = null!;

    // lap timing state
    private readonly RaceState _race = new();   // armed/running/lap-time/gate-progress/miss tracking
    private float _armSettle;      // time armed on the pad before lift-off is allowed
    private bool _gateHit;         // drone touched a gate bar this frame
    private bool _showDebug;       // FPS/FOV/etc overlay (off by default, toggled from the Esc menu)
    private bool _devSupervised;   // launched under StartDebug -> debug R hot-reloads

    // game mode: Race (timed, resets on crash/miss) vs Free Fly (no clock, no resets)
    private enum GameMode { Race, FreeFly, Battle }
    private GameMode _mode = GameMode.Race;
    private float _idleTime;       // seconds since meaningful pilot input (race auto-reset)
    private float _prevThrottle;   // to detect throttle changes as "input"
    private MeshInstance3D _startPad = null!;   // launch pad at the start; vanishes on lift-off
    private float _padRestY;                     // CG rest height on the launch pad (StepGround)

    private LapRecorder _recorder = null!;   // ghost + trail + best-lap board + persistence
    private PlaybackController _playback = null!;
    private EditController _edit = null!;

    // --- menu system ---
    private ScreenCoordinator _coord = null!;
    private MenuCamera _menuCam = null!;
    private MenuBackdrop _backdrop = null!;
    private MainMenu _mainMenu = null!;
    private LevelSelect _levelSelect = null!;
    private SettingsMenu _settings = null!;
    private PauseMenu _pause = null!;
    private HelpOverlay _help = null!;
    private MultiplayerMenu _multiplayerMenu = null!;
    private LobbyScreen _lobbyScreen = null!;

    // --- multiplayer runtime state (all inert unless Net.Active) ---
    private readonly System.Collections.Generic.Dictionary<long, RemoteDrone> _remotes = new();
    private int _netSendTick;            // physics-tick counter
    private const int SendEvery = 8;     // 250 Hz / 8 ≈ 31 Hz pose broadcast
    private bool _firedSinceSend;        // did the launcher fire since the last broadcast (for remote SFX)
    private int _lapCount;               // completed laps this networked race (for standings)
    private float _countdown;            // networked-race start countdown (seconds remaining, cosmetic)

    // --- single-player battle vs AI ---
    [Export] public float BotDifficulty = 0.6f;   // 0 easy .. 1 hard
    private const int BotCount = 1;
    private bool _spBattle;
    private BattleState _localBattle = null!;
    private readonly System.Collections.Generic.List<AiDrone> _aiDrones = new();
    private Area3D _playerHitArea = null!;
    private SoundMenu _sound = null!;

    public override void _Ready()
    {
        // prefer short GC pauses over throughput: fewer gen2 stalls = fewer missed frames
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;

        Config.Load();                                       // UI scale + blur + AA preferences
        _mode = Config.LastMode == 1 ? GameMode.FreeFly : GameMode.Race;   // resume last mode (main-menu shows it)
        LegacyMigration.Run();                               // old index-keyed records -> stable-id files
        _devSupervised = OS.GetEnvironment("OPENDRONE_DEV") == "1";   // StartDebug sets this
        if (_devSupervised) _showDebug = true;                        // debug on by default under StartDebug
        GetTree().Root.ContentScaleFactor = Config.UiScale;  // scale the whole UI (fonts + sizes)
        WindowModeToggle.ApplySaved();   // restore last window mode + monitor (default: borderless fullscreen)

        _sessionLog = new SessionLog();
        AddChild(_sessionLog);

        BuildWorld();
        BuildOverlays();
        BuildMenus();
        WireNet();
        BootIntoLevelOrMenu();
        MaybeAutoNet();
        MaybeBenchmark();
    }

    // Perf harness (OPENDRONE_BENCH=1): drop straight into a level and fly a scripted route while
    // Benchmark records frame + physics timing, then self-quits. See Benchmark.cs.
    private Benchmark? _bench;
    private void MaybeBenchmark()
    {
        if (OS.GetEnvironment("OPENDRONE_BENCH") != "1") return;
        _bench = new Benchmark();
        _mode = _bench.Race ? GameMode.Race : GameMode.FreeFly;
        SetLevelIndex(LevelStore.IndexOf(_bench.LevelId));   // loads the level + StartRace()
        _coord.ResumeGame();                                 // unpause the tree: no menu, just fly
        GD.Print($"[BENCH] start: level={_bench.LevelId} mode={(_bench.Race ? "race" : "free")} renderer={DisplayServer.GetName()}");
    }

    // Dev/CI hook (like OPENDRONE_DEV): auto host/join so two headless instances can smoke-test the
    // netcode end-to-end without menu input. OPENDRONE_MPTEST=host|join, OPENDRONE_MPIP=<host ip>,
    // OPENDRONE_MPMODE=0|1|2. Inert unless the env var is set.
    private bool _mpTest;
    private bool _spTest;
    private readonly System.Collections.Generic.HashSet<long> _loggedState = new();
    private void MaybeAutoNet()
    {
        if (OS.GetEnvironment("OPENDRONE_SPBATTLE") == "1") { _spTest = true; GD.Print("[SPTEST] starting SP battle"); StartBattleSP(); return; }
        string role = OS.GetEnvironment("OPENDRONE_MPTEST");
        if (role.Length == 0) return;
        _mpTest = true;
        int mode = OS.GetEnvironment("OPENDRONE_MPMODE") is { Length: > 0 } m ? m.ToInt() : 2;
        if (role == "host")
        {
            GD.Print("[MPTEST] hosting");
            if (Net.I.Host("HostBot") != Error.Ok) { GD.Print("[MPTEST] host FAILED"); return; }
            Net.I.SetLobbyConfig(LevelStore.IdAt(0), mode);
            Net.I.LobbyChanged += () => {
                if (Net.I.IsHost && Net.I.Players.Count >= 2 && !Net.I.MatchStarted)
                {
                    GD.Print($"[MPTEST] {Net.I.Players.Count} players - starting match");
                    Net.I.BeginMatch();
                }
            };
        }
        else if (role == "join")
        {
            string ip = OS.GetEnvironment("OPENDRONE_MPIP");
            if (ip.Length == 0) ip = "127.0.0.1";
            GD.Print($"[MPTEST] joining {ip}");
            if (Net.I.Join(ip, "JoinBot") != Error.Ok) GD.Print("[MPTEST] join FAILED");
        }
    }

    // Subscribe to the multiplayer singleton's lifecycle events (autoload persists across scene
    // reloads, so unsubscribe in _ExitTree to avoid stale handlers after a dev hot-reload).
    private void WireNet()
    {
        Net.I.Connected += OnNetConnected;
        Net.I.Disconnected += OnNetDisconnected;
        Net.I.MatchStarting += StartNetworkedMatch;
        Net.I.DroneStateReceived += OnRemoteDroneState;
        Net.I.PeerLeft += OnPeerLeft;
        Net.I.BattleChanged += OnBattleChanged;
        Net.I.LocalDied += OnLocalDied;
        Net.I.MatchWon += OnMatchWon;
        Net.I.RaceChanged += OnRaceChanged;
    }

    public override void _ExitTree()
    {
        if (Net.I == null) return;
        Net.I.Connected -= OnNetConnected;
        Net.I.Disconnected -= OnNetDisconnected;
        Net.I.MatchStarting -= StartNetworkedMatch;
        Net.I.DroneStateReceived -= OnRemoteDroneState;
        Net.I.PeerLeft -= OnPeerLeft;
        Net.I.BattleChanged -= OnBattleChanged;
        Net.I.LocalDied -= OnLocalDied;
        Net.I.MatchWon -= OnMatchWon;
        Net.I.RaceChanged -= OnRaceChanged;
    }

    public bool IsNetworked => Net.I.Active;

    private void OnNetConnected() => _coord.OpenLobby();      // client handshake done

    // Connection failed / host went away: clean up, restore single-player, and surface the reason on
    // the Multiplayer screen.
    private void OnNetDisconnected(string reason)
    {
        if (_mpTest) GD.Print($"[MPTEST] disconnected: {reason}");
        FinishNetCleanup();
        _coord.Networked = false;
        _multiplayerMenu.SetStatus(reason, error: true);
        _coord.OpenMultiplayer();
    }

    // Deliberately leave a match (pause menu "Leave match"): tear down the connection and drop back to
    // the title screen in a clean single-player state.
    public void LeaveMatch()
    {
        Net.I.Leave();
        FinishNetCleanup();
        _coord.LeaveNet();   // Networked = false, show the main menu
    }

    // Reset everything a match touched back to single-player defaults (remote drones, battle/race HUD,
    // mode) and rebuild the local world so Start behaves normally afterwards.
    private void FinishNetCleanup()
    {
        ClearRemotes();
        _osd.ShowBattle = false; _osd.ShowStandings = false; _osd.ShowRadar = false;
        _osd.Banner = ""; _osd.Countdown = ""; _osd.Health = -1;
        _countdown = 0f;
        _mode = Config.LastMode == 1 ? GameMode.FreeFly : GameMode.Race;
        SetLevelIndex(_levelIndex);   // fresh drone/race state for single-player
    }

    // Everyone runs this when the host starts the match: switch into the shared map + mode, spawn a
    // visual drone for each other player, and fly. Each peer simulates only its own drone.
    private void StartNetworkedMatch(string levelId, int modeSel)
    {
        _coord.Networked = true;
        _osd.ShowBattle = false;
        _osd.ShowStandings = false;
        _osd.Countdown = "";
        _mode = modeSel == 2 ? GameMode.Battle : modeSel == 0 ? GameMode.Race : GameMode.FreeFly;
        int idx = LevelStore.IndexOf(levelId);
        SetLevelIndex(idx < 0 ? 0 : idx);
        _coord.ResumeGame();
        ClearRemotes();
        foreach (var p in Net.I.Players.Values)
            if (p.Id != Net.I.SelfId) AddRemote(p.Id, p.Name);
        if (_mode == GameMode.Battle) StartBattle();
        if (_mode == GameMode.Race) StartRaceMp();
        if (_mpTest) GD.Print($"[MPTEST] match started mode={modeSel} level={levelId} remotes={_remotes.Count}");
    }

    // --- remote drones: additive visual mirrors of other peers (never touch _fm/_race) ---

    private RemoteDrone AddRemote(long id, string name)
    {
        var rd = new RemoteDrone { PeerId = id };
        AddChild(rd);
        rd.SetLabel(name);
        if (_mode == GameMode.Battle) { rd.EnableHitbox(); rd.BallHit += OnLocalBallHit; }
        _remotes[id] = rd;
        return rd;
    }

    private void OnLocalBallHit(long target) => Net.I.ReportLocalHit(target);

    private void OnRemoteDroneState(long sender, Vector3 pos, Quaternion rot, Vector3 vel, bool firing)
    {
        if (sender == Net.I.SelfId) return;
        if (!_remotes.TryGetValue(sender, out var rd))   // late/unknown sender: spawn on demand
            rd = AddRemote(sender, Net.I.Players.TryGetValue(sender, out var p) ? p.Name : $"P{sender}");
        rd.Receive(pos, rot, vel);
        if (_mpTest && _loggedState.Add(sender)) GD.Print($"[MPTEST] first drone-state from peer {sender} at {pos}");
    }

    private void OnPeerLeft(long id)
    {
        if (_remotes.Remove(id, out var rd)) rd.QueueFree();
    }

    private void ClearRemotes()
    {
        foreach (var rd in _remotes.Values) rd.QueueFree();
        _remotes.Clear();
    }

    // --- battle mode ---

    private void StartBattle()
    {
        _osd.ShowBattle = true;
        _osd.Banner = "";
        BattleRespawn();       // scatter off the shared start point
        RefreshBattleHud();
    }

    private void OnBattleChanged() => RefreshBattleHud();
    private void OnLocalDied() => BattleRespawn();

    private void OnMatchWon(long winnerId)
    {
        string name = Net.I.Players.TryGetValue(winnerId, out var p) ? p.Name : $"P{winnerId}";
        _osd.Banner = $"{name.ToUpper()} WINS";
    }

    private void RefreshBattleHud()
    {
        var b = Net.I.Battle;
        var players = new System.Collections.Generic.List<Net.PlayerInfo>(Net.I.Players.Values);
        players.Sort((x, y) => b.KillsOf(y.Id).CompareTo(b.KillsOf(x.Id)));
        var sb = new System.Text.StringBuilder();
        foreach (var p in players)
        {
            string me = p.Id == Net.I.SelfId ? "▸ " : "  ";
            sb.Append($"{me}{p.Name}   {b.KillsOf(p.Id)} / {b.DeathsOf(p.Id)}\n");
        }
        _osd.Scoreboard = sb.ToString().TrimEnd();
        _osd.Health = b.HealthOf(Net.I.SelfId);
    }

    // Respawn my own drone at a spawn point scattered around the start gate (host-independent - each
    // peer places itself; the host only decided the score).
    private void BattleRespawn()
    {
        Transform3D st = _arena.StartTransform;
        var ids = new System.Collections.Generic.List<long>(Net.I.Players.Keys);
        ids.Sort();
        int i = Mathf.Max(0, ids.IndexOf(Net.I.SelfId));
        float ang = i * Mathf.Tau / Mathf.Max(1, ids.Count);
        Vector3 p = st.Origin + new Vector3(Mathf.Cos(ang), 0, Mathf.Sin(ang)) * 6f + new Vector3(0, 3f, 0);
        _fm.Pos = new NVec(p.X, p.Y, -p.Z);   // Godot -> model (Z flip)
        _fm.Vel = NVec.Zero;
        _fm.Rot = NQuat.Identity;
        ApplyTransform(_fm.Pos, _fm.Rot);
        _drone.ResetPhysicsInterpolation();
    }

    // --- single-player battle vs AI ---

    // Entered from the main-menu mode picker. Loads the current level in Battle mode and spawns bots.
    public void StartBattleSP()
    {
        _mode = GameMode.Battle;
        _spBattle = true;
        _coord.PlayLevel(_levelIndex < 0 ? 0 : _levelIndex);   // load level (StartRace no-ops for Battle) + unpause
        BeginSpBattle();
    }

    private void BeginSpBattle()
    {
        EndSpBattle(clearFlag: false);   // clear any prior bots/hitbox first
        _localBattle = new BattleState();
        _localBattle.Ensure(PlayerId);

        // a hitbox on the (invisible) player drone so enemy balls can strike us
        _playerHitArea = new Area3D { CollisionLayer = 0, CollisionMask = 0b0100, Monitoring = true, Monitorable = false };
        _playerHitArea.AddChild(new CollisionShape3D { Shape = new SphereShape3D { Radius = 0.45f } });
        _playerHitArea.BodyEntered += b => { if (b is Ball ball && ball.OwnerId != PlayerId) { LocalHit(ball.OwnerId, PlayerId); ball.QueueFree(); } };
        _drone.AddChild(_playerHitArea);

        for (int i = 0; i < BotCount; i++)
        {
            long id = 100 + i;
            _localBattle.Ensure(id);
            var bot = new AiDrone();
            bot.Setup(id, BotCount > 1 ? $"Bot {i + 1}" : "Bot", BotDifficulty,
                () => (_drone.GlobalPosition, new Vector3(_fm.Vel.X, _fm.Vel.Y, -_fm.Vel.Z)),
                (pos, fwd, vel, owner) => SpawnBall(pos, fwd, vel, owner), MuzzleSpeed);
            AddChild(bot);
            if (_spTest) ApplyAiTestTuning(bot.Pilot);
            long capId = id;
            bot.Hit += shooter => LocalHit(shooter, capId);
            bot.Spawn(SpBattleSpawn(i + 1));
            _aiDrones.Add(bot);
        }

        _osd.ShowBattle = true;
        _osd.Banner = "";
        BattleSpawnPlayerSP();
        RefreshSpBattleHud();
    }

    // Tear down the SP battle (called on leaving to menu, or starting a fresh session/battle).
    private void EndSpBattle(bool clearFlag = true)
    {
        foreach (var b in _aiDrones) b.QueueFree();
        _aiDrones.Clear();
        if (_playerHitArea != null) { _playerHitArea.QueueFree(); _playerHitArea = null!; }
        if (clearFlag)
        {
            _spBattle = false;
            _osd.ShowBattle = false; _osd.Banner = ""; _osd.Health = -1; _osd.ShowRadar = false;
        }
    }

    // Dev sign/throttle sweep: OPENDRONE_AIP/AIR/AIY = 1|-1, OPENDRONE_AITB = hover throttle.
    private static void ApplyAiTestTuning(AiPilot p)
    {
        string P = OS.GetEnvironment("OPENDRONE_AIP"), R = OS.GetEnvironment("OPENDRONE_AIR"),
               Y = OS.GetEnvironment("OPENDRONE_AIY"), TB = OS.GetEnvironment("OPENDRONE_AITB");
        if (P.Length > 0) p.PitchSign = P.ToFloat();
        if (R.Length > 0) p.RollSign = R.ToFloat();
        if (Y.Length > 0) p.YawSign = Y.ToFloat();
        if (TB.Length > 0) p.ThrottleBase = TB.ToFloat();
    }

    private int _aiDbgTick;
    private void TickAiDrones(double delta)
    {
        foreach (var b in _aiDrones) b.Tick(delta);
        if (_spTest && _aiDrones.Count > 0 && ++_aiDbgTick % 250 == 0)   // ~1 Hz
        {
            var b = _aiDrones[0];
            GD.Print($"[SPTEST] botPos={b.DebugPos} playerPos={_drone.GlobalPosition} dist={b.DebugPos.DistanceTo(_drone.GlobalPosition):0.0} fired={b.FiredCount}");
        }
    }

    // Resolve a hit locally (no network): damage, score, respawn the dead, check for a winner.
    private void LocalHit(long shooter, long target)
    {
        if (shooter == target) return;
        bool killed = _localBattle.ApplyHit(shooter, target);
        if (_spTest) GD.Print($"[SPTEST] hit shooter={shooter} target={target} hp={_localBattle.HealthOf(target)} killed={killed}");
        if (killed)
        {
            _localBattle.Respawn(target);
            if (target == PlayerId) BattleSpawnPlayerSP();
            else RespawnAi(target);
            if (_localBattle.KillsOf(shooter) >= BattleState.KillTarget)
                _osd.Banner = shooter == PlayerId ? "YOU WIN" : "BOT WINS";
        }
        RefreshSpBattleHud();
    }

    private void RespawnAi(long id)
    {
        for (int i = 0; i < _aiDrones.Count; i++)
            if (_aiDrones[i].PeerId == id) { _aiDrones[i].Spawn(SpBattleSpawn(i + 1)); return; }
    }

    private void BattleSpawnPlayerSP()
    {
        Vector3 p = SpBattleSpawn(0);
        _fm.Pos = new NVec(p.X, p.Y, -p.Z);
        _fm.Vel = NVec.Zero;
        _fm.Rot = NQuat.Identity;
        ApplyTransform(_fm.Pos, _fm.Rot);
        _drone.ResetPhysicsInterpolation();
    }

    // A spawn point scattered around the start gate (index 0 = player, 1.. = bots).
    private Vector3 SpBattleSpawn(int index)
    {
        Vector3 st = _arena.StartTransform.Origin;
        float ang = index * Mathf.Tau / (BotCount + 1);
        return st + new Vector3(Mathf.Cos(ang), 0, Mathf.Sin(ang)) * 7f + new Vector3(0, 4f, 0);
    }

    private void RefreshSpBattleHud()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"▸ You   {_localBattle.KillsOf(PlayerId)} / {_localBattle.DeathsOf(PlayerId)}\n");
        foreach (var b in _aiDrones)
            sb.Append($"  Bot   {_localBattle.KillsOf(b.PeerId)} / {_localBattle.DeathsOf(b.PeerId)}\n");
        _osd.Scoreboard = sb.ToString().TrimEnd();
        _osd.Health = _localBattle.HealthOf(PlayerId);
    }

    // --- race mode (multiplayer) ---

    private void StartRaceMp()
    {
        _lapCount = 0;
        _countdown = 4f;                       // 3 - 2 - 1 - GO banner (cosmetic; clock still starts on input)
        _osd.ShowStandings = true;
        Net.I.SendRaceProgress(0, 0, 0f);      // appear in everyone's standings immediately
        RefreshRaceHud();
    }

    private void OnRaceChanged() => RefreshRaceHud();

    private void RefreshRaceHud()
    {
        if (_mode != GameMode.Race) return;
        var rows = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<long, (int lap, int gate, float best)>>(Net.I.Standings);
        // rank by laps, then gate progress, then best lap time (0 = none, sorts last)
        rows.Sort((a, b) =>
        {
            if (a.Value.lap != b.Value.lap) return b.Value.lap.CompareTo(a.Value.lap);
            if (a.Value.gate != b.Value.gate) return b.Value.gate.CompareTo(a.Value.gate);
            float ba = a.Value.best <= 0 ? float.MaxValue : a.Value.best;
            float bb = b.Value.best <= 0 ? float.MaxValue : b.Value.best;
            return ba.CompareTo(bb);
        });
        var sb = new System.Text.StringBuilder();
        int pos = 1;
        foreach (var r in rows)
        {
            string me = r.Key == Net.I.SelfId ? "▸ " : "  ";
            string name = Net.I.Players.TryGetValue(r.Key, out var p) ? p.Name : $"P{r.Key}";
            string best = r.Value.best > 0 ? Format.Time(r.Value.best) : "-";
            sb.Append($"{me}{pos}. {name}   L{r.Value.lap} g{r.Value.gate}   {best}\n");
            pos++;
        }
        _osd.Standings = sb.ToString().TrimEnd();
        if (_mpTest) GD.Print($"[MPTEST] standings entries={Net.I.Standings.Count}");
    }

    // Broadcast my own drone's Godot-frame pose to the other peers (~31 Hz). Called every physics tick.
    private void BroadcastState()
    {
        if (++_netSendTick < SendEvery) return;
        _netSendTick = 0;
        var vel = new Vector3(_fm.Vel.X, _fm.Vel.Y, -_fm.Vel.Z);   // model -> Godot (Z flip)
        Net.I.SendDroneState(_drone.GlobalPosition, _drone.GlobalBasis.GetRotationQuaternion(), vel, _firedSinceSend);
        _firedSinceSend = false;
    }

    // The world + the drone body and its nose-mounted FPV camera.
    private void BuildWorld()
    {
        _arena = new Arena();
        _arena.GatesChanged += WireGates;   // re-wire pass-through triggers whenever gates rebuild
        AddChild(_arena);   // builds the world; a level is loaded below

        _drone = new CharacterBody3D();
        AddChild(_drone);
        _drone.AddChild(new CollisionShape3D { Shape = new SphereShape3D { Radius = DroneRadius } });
        _cam = new Camera3D { Fov = CameraFovDeg };
        _drone.AddChild(_cam);
        _cam.Position = new Vector3(0f, CameraUp, CameraForward);   // nose mount (drone local frame)
        _cam.RotationDegrees = new Vector3(Config.CameraTilt, 180f, 0f);   // uptilt (Settings > Drone)

        _startPad = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.9f, 0.06f, 0.9f) },   // small, thin launch pad
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.24f, 0.80f, 0.96f, 0.85f),
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                EmissionEnabled = true,
                Emission = new Color(0.24f, 0.80f, 0.96f),
                EmissionEnergyMultiplier = 1.4f,
            },
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        AddChild(_startPad);
    }

    // HUD, audio, the ghost/lap recorder + its HUD presenter, and the replay theatre.
    private void BuildOverlays()
    {
        var layer = new CanvasLayer();
        AddChild(layer);
        _osd = new Hud();
        layer.AddChild(_osd);

        _audio = new MotorAudio();
        AddChild(_audio);

        _sound = new SoundMenu();
        _sound.Setup(_audio);   // set before AddChild: AddChild runs _Ready synchronously
        AddChild(_sound);       // M opens/closes the dev sound test

        _recorder = new LapRecorder();
        AddChild(_recorder);   // owns the ghost + trail + best-lap board, loads on _Ready

        _hud = new HudPresenter(_osd, _drone, _fm, _cam, _audio, _race, _recorder, _arena);

        _playback = new PlaybackController();
        _playback.Setup(_recorder, _cam);
        AddChild(_playback);

        BuildFireSound();   // pooled "bop" voices for the ball launcher
    }

    // The full-screen menu system (orbit camera, blur backdrop, screens + coordinator) and the editor.
    private void BuildMenus()
    {
        _menuCam = new MenuCamera();
        AddChild(_menuCam);    // orbits the arena behind the full-screen menus
        _backdrop = new MenuBackdrop();
        AddChild(_backdrop);   // frosted blur behind those menus

        _mainMenu = new MainMenu();
        _mainMenu.Setup(this);
        AddChild(_mainMenu);
        _levelSelect = new LevelSelect();
        _levelSelect.Setup(this);
        AddChild(_levelSelect);
        _settings = new SettingsMenu();
        _settings.Setup(this, _audio, _sound);
        AddChild(_settings);
        _help = new HelpOverlay();
        _help.Setup(this);
        AddChild(_help);
        _pause = new PauseMenu();
        _pause.Setup(this);
        AddChild(_pause);
        _multiplayerMenu = new MultiplayerMenu();
        _multiplayerMenu.Setup(this);
        AddChild(_multiplayerMenu);
        _lobbyScreen = new LobbyScreen();
        _lobbyScreen.Setup(this);
        AddChild(_lobbyScreen);

        _coord = new ScreenCoordinator(this, GetTree(), GetViewport(), _cam,
            _mainMenu, _levelSelect, _settings, _pause, _help, _multiplayerMenu, _lobbyScreen,
            _backdrop, _menuCam, _osd);
        _coord.ApplyAA();   // MSAA + FXAA (fixes edge/checker shimmer)

        AddChild(new CursorAutoHide());   // hide the menu cursor until the mouse moves, then after idle
        AddChild(new WindowModeToggle());   // F12 toggles borderless fullscreen <-> maximized window

        _edit = new EditController();
        _edit.Setup(this, _cam, _audio, _arena);   // E toggles a Minecraft-style free-fly camera (pauses the game)
        AddChild(_edit);
    }

    // A dev rebuild+relaunch (debug R) drops straight back into the level it was on; otherwise
    // load the first level behind the title screen.
    private void BootIntoLevelOrMenu()
    {
        string devLevel = DevReload.Consume();
        if (devLevel.Length > 0 && devLevel != "MAIN")   // reload into a level
        {
            SetLevelIndex(LevelStore.IndexOf(devLevel));
            PrewarmShaders();
            _coord.ResumeGame();
        }
        else                                             // fresh boot, or reload to the title screen
        {
            SetLevelIndex(0);
            PrewarmShaders();
            _coord.OpenMain();   // the engine boot splash (boot.png) covers load; straight to the title
        }
    }

    // Compile the gameplay scene's render pipelines NOW - behind the boot splash - instead of on the first
    // gameplay frame, where D3D12's first-use PSO compilation shows up as a hitch when you Start a level.
    // Renders the drone-camera view (ground / sky / gates / drone) a few times synchronously. No-op headless.
    private void PrewarmShaders()
    {
        if (DisplayServer.GetName() == "headless") return;
        _cam.MakeCurrent();
        for (int i = 0; i < 4; i++) RenderingServer.ForceDraw();
    }

    public override void _Input(InputEvent ev)
    {
        if (ev is InputEventJoypadMotion m) _input.FeedAxis((int)m.Axis, m.AxisValue);
    }

    public override void _UnhandledInput(InputEvent ev)
    {
        // Only reached while playing (menus pause the tree + handle their own input).
        // Esc opens the pause menu, R restarts, H shows the controls.
        if (ev is InputEventKey { Pressed: true, Keycode: Key.Escape })
        {
            OpenPause();
        }
        else if (ev is InputEventKey { Pressed: true, Keycode: Key.R } && !Net.I.Active)   // R disabled in MP
        {
            if (_showDebug && _devSupervised) DevReload.Request(GetTree(), LevelStore.IdAt(_levelIndex));   // hot-reload this level
            else { _sessionLog.Mark("race start"); StartRace(); }
        }
        else if (ev is InputEventKey { Pressed: true, Keycode: Key.H })
        {
            OpenHelp();
        }
    }

    // Alt-tab / focus loss also kills all sound. Both pause-mute and focus-mute funnel through the same
    // rule in ScreenCoordinator: audio plays ONLY during active, focused gameplay.
    public override void _Notification(int what)
    {
        if (what == NotificationApplicationFocusOut) _coord?.SetWindowFocused(false);
        else if (what == NotificationApplicationFocusIn) _coord?.SetWindowFocused(true);
        else if (what == NotificationWMCloseRequest) _arena?.SilenceTriggers();   // clean gate-trigger teardown on quit

    }

    public override void _Process(double delta)
    {
        _bench?.Frame(delta, GetTree());   // record this frame's time; ends the run when the window closes
        _bench?.ProcessBegin();
        // ghost replay is a single-player aid; hide it in multiplayer (remote drones fill the world)
        if (_race.Running && !Net.I.Active) _recorder.UpdateVisuals(_race.LapTime, true, _drone.GlobalPosition);
        else _recorder.HideGhost();
        UpdateBallLauncher((float)delta);
        if (_countdown > 0f) TickCountdown((float)delta);
        UpdateRadar();
        _bench?.ProcessEnd();
    }

    // Fill the HUD radar with other drones' positions in player-local, heading-up space (x=right,
    // y=forward), normalised to the radar range and clamped to the rim when out of range.
    private void UpdateRadar()
    {
        System.Collections.Generic.List<Vector3>? others = null;
        if (_spBattle && _aiDrones.Count > 0)
        {
            others = new();
            foreach (var b in _aiDrones) others.Add(b.GlobalPosition);
        }
        else if (Net.I.Active && Net.I.MatchStarted && _remotes.Count > 0)
        {
            others = new();
            foreach (var rd in _remotes.Values) others.Add(rd.GlobalPosition);
        }
        if (others == null) { _osd.ShowRadar = false; return; }

        // world-fixed (north-up): map offsets straight onto screen axes (x=east, y=south) - the radar
        // does NOT rotate with the drone. Heading is shown separately by the facing line.
        Vector3 pp = _drone.GlobalPosition;
        const float Range = 60f;
        var blips = new Vector2[others.Count];
        for (int i = 0; i < others.Count; i++)
        {
            var b = new Vector2(others[i].X - pp.X, others[i].Z - pp.Z) / Range;
            if (b.Length() > 1f) b = b.Normalized();
            blips[i] = b;
        }
        _osd.Radar = blips;

        Vector3 fwd = _drone.GlobalBasis.Z;
        var fH = new Vector2(fwd.X, fwd.Z);
        _osd.RadarForward = fH.LengthSquared() < 1e-4f ? new Vector2(0, -1) : fH.Normalized();
        _osd.ShowRadar = true;
    }

    // Cosmetic 3-2-1-GO banner at the start of a networked race (StartMatch fires near-simultaneously
    // on the LAN, so the banners line up closely enough without gating input).
    private void TickCountdown(float delta)
    {
        _countdown -= delta;
        _osd.Countdown = _countdown > 3f ? "3" : _countdown > 2f ? "2" : _countdown > 1f ? "1" : _countdown > 0f ? "GO" : "";
    }

    private float _fireCooldown;
    private AudioStreamPlayer[] _firePool = null!;   // pooled "bop" voices so rapid fire overlaps
    private int _fireVoice;
    private int _ammo = -1;                           // rounds left; -1 = not yet initialised (set from MaxAmmo)
    private bool _fireArmed;                           // require the trigger seen released once before the first
                                                       // shot, so a switch resting in its fire detent can't
                                                       // auto-fire at spawn (shooting starts at zero)
    private int _firePad = -1;                         // cached first-joypad id for the fire trigger, refreshed
    private int _firePadPoll;                          // occasionally so we don't alloc a Godot array every frame

    // Fire balls out of the nose while a trigger is held: the gamepad axis-7 switch at its -1 detent,
    // or the foot pedal (which the OS sees as the "1" key). Auto-repeats on a cooldown while held,
    // and stops once ammo runs out.
    private void UpdateBallLauncher(float delta)
    {
        if (_ammo < 0) _ammo = MaxAmmo;
        _fireCooldown -= delta;

        bool held = Input.IsKeyPressed(Key.Key1);
        if (_firePadPoll++ % 15 == 0)   // refresh joypad presence ~every 15 frames instead of allocating an array every frame
        {
            Godot.Collections.Array<int> pads = Input.GetConnectedJoypads();
            _firePad = pads.Count > 0 ? pads[0] : -1;
        }
        if (_firePad >= 0 && Input.GetJoyAxis(_firePad, (JoyAxis)7) < -0.5f) held = true;

        if (!held) _fireArmed = true;   // trigger released at least once -> firing is now allowed

        if (_fireArmed && held && _ammo > 0 && _fireCooldown <= 0f)
        {
            FireBall();
            _ammo--;
            _fireCooldown = 0.06f;
        }
        _osd.Ammo = _mode == GameMode.Race ? -1 : _ammo;   // race is a clean-HUD mode: no ammo readout
    }

    private void FireBall()
    {
        Vector3 fwd = -_cam.GlobalBasis.Z;                       // where the nose camera looks
        var droneVel = new Vector3(_fm.Vel.X, _fm.Vel.Y, -_fm.Vel.Z);   // model -> Godot (Z flip)
        SpawnBall(_drone.GlobalPosition + fwd * 0.35f, fwd, droneVel, PlayerId, exceptBody: _drone);
        _firedSinceSend = true;   // let remote peers know we fired this window (remote SFX in Phase 3)
    }

    public const long PlayerId = 1;   // owner id for the local human's shots (matches host peer id)

    // Launch a ball from any drone (player or AI). Owner tags the shot so hitboxes ignore self-fire.
    public void SpawnBall(Vector3 pos, Vector3 fwd, Vector3 baseVel, long owner, Node3D? exceptBody = null)
    {
        var ball = new Ball { OwnerId = owner };
        AddChild(ball);
        ball.GlobalPosition = pos;
        ball.LinearVelocity = baseVel + fwd * MuzzleSpeed;
        if (exceptBody != null) ball.AddCollisionExceptionWith(exceptBody);

        _firePool[_fireVoice].PitchScale = 0.9f + GD.Randf() * 0.2f;   // slight variation per shot
        _firePool[_fireVoice].Play();
        _fireVoice = (_fireVoice + 1) % _firePool.Length;
    }

    // A short, dry machine-gun "crack", generated procedurally (no asset files): a snappy noise burst
    // for the report plus a low sine thump for body, both under a fast-decaying envelope so it reads
    // as a percussive gunshot rather than a soft blip. Pooled into several voices so back-to-back
    // rapid fire overlaps cleanly.
    private void BuildFireSound()
    {
        const int rate = 22050;
        int n = (int)(0.06f * rate);
        var data = new byte[n * 2];
        for (int i = 0; i < n; i++)
        {
            float t = (float)i / rate;
            float env = Mathf.Exp(-t * 90f);                 // very fast decay = sharp crack
            float noise = GD.Randf() * 2f - 1f;              // broadband report
            float body = Mathf.Sin(Mathf.Tau * (150f * Mathf.Exp(-t * 70f) + 60f) * t);  // low thump
            float s = (noise * 0.6f + body * 0.5f) * env * 0.85f;
            short v = (short)(Mathf.Clamp(s, -1f, 1f) * 32767f);
            data[i * 2] = (byte)(v & 0xff);
            data[i * 2 + 1] = (byte)((v >> 8) & 0xff);
        }
        var wav = new AudioStreamWav { Format = AudioStreamWav.FormatEnum.Format16Bits, MixRate = rate, Stereo = false, Data = data };
        _firePool = new AudioStreamPlayer[4];
        for (int i = 0; i < _firePool.Length; i++)
        {
            _firePool[i] = new AudioStreamPlayer { Stream = wav, VolumeDb = -5f };
            AddChild(_firePool[i]);
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        if (_bench == null) { PhysicsStep(delta); return; }
        _bench.PhysicsBegin(delta);   // wrap so early returns in PhysicsStep are still timed
        PhysicsStep(delta);
        _bench.PhysicsEnd();
    }

    private void PhysicsStep(double delta)
    {
        if (Net.I.Active && Net.I.MatchStarted) BroadcastState();
        Sticks s = _bench != null ? _bench.Sticks(_fm.Pos.Y) : _input.Sample(delta);
        if (_mode != GameMode.Race)                       // free fly / battle: just fly, no clock/resets
        {
            StepFlight(delta, s);
            if (_spBattle) TickAiDrones(delta);           // enemy bots chase + shoot (single-player battle)
            DriveAudio(s);
            ApplyHud("FREE");
            return;
        }
        if (_race.Armed)
        {
            float dt0 = (float)delta;
            _armSettle += dt0;

            // rest on the launch pad: tip it with the sticks (controllable up to ~90 deg) and it falls
            // back to level when you release.
            _fm.StepGround(s.Roll, s.Pitch, s.Yaw, s.Throttle, dt0, _padRestY);
            ApplyTransform(_fm.Pos, _fm.Rot);

            // leave the pad + start the clock: rise clear of it (throttle up), OR lean past 90 deg
            // (up-vector below horizontal) so an over-lean falls forward instead of flipping.
            float upY = NVec.Transform(NVec.UnitY, _fm.Rot).Y;
            if (_armSettle >= 0.4f && (_fm.Pos.Y > _padRestY + 0.05f || upY < 0f))
            {
                _startPad.Visible = false;
                _race.Launch();
                _recorder.BeginLap();
            }

            if (_race.Armed)
            {
                _curThrottle = s.Throttle;
                _recorder.HideGhost();
                DriveAudio(s);
                ApplyHud("LIVE");
                return;
            }
        }

        StepFlight(delta, s);
        if (CheckRaceEvents(delta)) return;               // restarted this tick
        if (AutoResetIdle(delta, s)) return;              // reset after a spell of no input
        DriveAudio(s);
        ApplyHud("LIVE");
    }

    // In a running race, if auto-reset is on and the pilot gives no input for the configured time
    // (e.g. after a crash), respawn at the start line. Returns true if it reset this tick.
    private bool AutoResetIdle(double delta, Sticks s)
    {
        // never auto-teleport in a networked match - it would yank the drone mid-race for everyone watching
        if (Net.I.Active || !Config.AutoReset || !_race.Running) { _idleTime = 0f; _prevThrottle = s.Throttle; return false; }
        bool active = Mathf.Abs(s.Roll) > 0.06f || Mathf.Abs(s.Pitch) > 0.06f || Mathf.Abs(s.Yaw) > 0.06f
                   || Mathf.Abs(s.Throttle - _prevThrottle) > 0.02f;
        _prevThrottle = s.Throttle;
        if (active) { _idleTime = 0f; return false; }
        _idleTime += (float)delta;
        if (_idleTime >= Config.AutoResetSeconds) { StartRace(); return true; }
        return false;
    }

    // Integrate the flight model (substepped) and move the body, bouncing off gate bars.
    private void StepFlight(double delta, Sticks s)
    {
        float dt = (float)delta / Substeps;
        for (int i = 0; i < Substeps; i++)
            _fm.Step(s.Roll, s.Pitch, s.Yaw, s.Throttle, dt);

        MoveDroneWithBounce();
        _curThrottle = s.Throttle;
        _flightTime += (float)delta;
    }

    // Advance the lap clock + recording, and restart on a fatal event (touch a bar / fly past a
    // gate / hit the ground -> back to the start line, same as R). Returns true if it restarted.
    private bool CheckRaceEvents(double delta)
    {
        if (!_race.Running) return false;
        _race.Tick((float)delta);
        _recorder.Record((float)delta, _race.LapTime, _drone.GlobalPosition, _drone.GlobalTransform.Basis.GetRotationQuaternion());
        if (_gateHit || MissedGate() || _drone.GlobalPosition.Y < 0.5f) { StartRace(); return true; }
        return false;
    }

    // Drive motor audio from throttle AND stick activity, so rolls/pitches/yaws audibly rev the
    // motors (the thrust proxy saturates and would hide that). Silent at rest.
    private void DriveAudio(Sticks s)
    {
        float stick = Mathf.Min(1f, (Mathf.Abs(s.Roll) + Mathf.Abs(s.Pitch) + Mathf.Abs(s.Yaw)) / 2f);
        _audio.SetEffort(Mathf.Clamp(s.Throttle * 0.9f + stick * 0.5f, 0f, 1f));
    }

    // --- the single verified model(LH, Y up, +Z fwd) -> Godot(RH, Y up, -Z fwd) conversion ---
    public static void ToGodot(NVec pU, NQuat qU, out Vector3 pos, out Basis basis)
    {
        pos = new Vector3(pU.X, pU.Y, -pU.Z);                 // flip Z (LH->RH)
        NVec fU = NVec.Transform(new NVec(0, 0, 1), qU);      // body forward (model frame)
        NVec uU = NVec.Transform(new NVec(0, 1, 0), qU);      // body up (model frame)
        Vector3 f = new Vector3(fU.X, fU.Y, -fU.Z).Normalized();
        Vector3 u = new Vector3(uU.X, uU.Y, -uU.Z).Normalized();
        Vector3 r = u.Cross(f).Normalized();
        u = f.Cross(r).Normalized();
        basis = new Basis(r, u, f);                            // local X=right, Y=up, Z=forward
    }

    private void ApplyTransform(NVec pU, NQuat qU)
    {
        ToGodot(pU, qU, out Vector3 pos, out Basis basis);
        _drone.GlobalTransform = new Transform3D(basis, pos);
    }

    // Move the drone toward the model's new pose using MoveAndCollide, so it bounces off
    // gate bars. On contact: reflect the model velocity about the surface normal (scaled by
    // Restitution) and sync the model position to where the body actually ended up.
    // Model frame <-> Godot frame is just a Z flip (see ToGodot), for both position and velocity.
    private void MoveDroneWithBounce()
    {
        ToGodot(_fm.Pos, _fm.Rot, out Vector3 target, out Basis basis);
        _drone.GlobalBasis = basis;                         // orientation (sphere shape: rotation is moot)
        KinematicCollision3D col = _drone.MoveAndCollide(target - _drone.GlobalPosition);
        _gateHit = col != null;                             // touched a gate bar
        if (col != null)
        {
            // reflect the model velocity about the bar normal in Godot space (Z-flipped from the
            // model frame), then flip back. Bounce.Respond no-ops on a departing contact.
            var vG = new Vector3(_fm.Vel.X, _fm.Vel.Y, -_fm.Vel.Z);
            vG = Bounce.Respond(vG, col.GetNormal(), Restitution, HitFriction);
            _fm.Vel = new NVec(vG.X, vG.Y, -vG.Z);
        }
        Vector3 gp = _drone.GlobalPosition;                 // keep the model in sync with the real position
        _fm.Pos = new NVec(gp.X, gp.Y, -gp.Z);
    }

    private void ResetDrone()
    {
        _fm.Reset();
        _flightTime = 0f;
        // spawn in the centre of the start/finish gate, level, facing OUT toward gate 1
        Vector3 pos = _arena.StartTransform.Origin;
        Vector3 look = _arena.Gates.Count > 1
            ? _arena.Gates[1].GlobalPosition - pos
            : -_arena.StartTransform.Basis.Z;
        look.Y = 0f;
        if (look.LengthSquared() < 1e-4f) look = Vector3.Forward;
        look = look.Normalized();
        // benchmark: start just PAST the start gate (same altitude, so the rendered view stays
        // representative) so the scripted flight doesn't repeatedly bounce off the gate frame.
        if (_bench != null) pos += look * 8f + Vector3.Up * 1.5f;
        _fm.Pos = new NVec(pos.X, pos.Y, -pos.Z);
        float yawModel = Mathf.Atan2(look.X, -look.Z);          // Godot dir -> model yaw (+Z fwd, Z flip)
        _fm.Rot = NQuat.CreateFromAxisAngle(NVec.UnitY, yawModel);
        ApplyTransform(_fm.Pos, _fm.Rot);
        _drone.ResetPhysicsInterpolation();   // teleport: don't sweep from the old pose

        _startPad.Visible = false;             // no visible platform
        if (_mode == GameMode.Race) _padRestY = pos.Y;   // hold the CG here on an invisible launch pad
    }

    // (Re)connect each gate's pass-through trigger. Called on launch and after a track rebuild,
    // since LoadTrack frees the old gates (and their signals) and creates fresh ones.
    private void WireGates()
    {
        for (int i = 0; i < _arena.GateTriggers.Count; i++)
        {
            int idx = i;
            _arena.GateTriggers[i].BodyEntered += body => OnGatePassed(idx, body);
        }
    }

    private int _levelIndex;
    public string LevelName => _arena.LevelName;
    public int LevelIndex => _levelIndex;
    public int LevelCount => LevelStore.Count;
    public string LevelNameAt(int i) => LevelStore.NameAt(i);
    public float BestLapAt(int i) => LapRecorder.BestLapFor(LevelStore.IdAt(i));
    public float[] TopLapsAt(int i) => LapRecorder.TopLapsFor(LevelStore.IdAt(i));
    public bool IsBuiltInLevel(int i) => LevelStore.IsBuiltIn(i);
    public Level PreviewLevel(int i) => LevelStore.Load(LevelStore.IdAt(i));   // for the map preview

    // Main-menu Create: make a fresh user level (starter loop) and drop into the builder on it.
    public void CreateLevel()
    {
        SetLevelIndex(LevelStore.Create());
        _coord.ResumeGame();   // leave the menus, gameplay camera, unpause
        _edit.Open();          // ...and open the free-fly builder
    }

    // Delete a user level (built-ins are protected); if it was active, fall back to the first level.
    public void DeleteLevel(int index)
    {
        if (LevelStore.IsBuiltIn(index)) return;
        string delId = LevelStore.IdAt(index);
        string curId = LevelStore.IdAt(_levelIndex);
        LevelStore.Delete(delId);
        if (curId == delId) SetLevelIndex(0);
        else _levelIndex = LevelStore.IndexOf(curId);
    }

    // --- menu navigation: thin delegators to the ScreenCoordinator (called by the menu screens) ---

    // Main-menu Start: resume the last session - same track and mode as last time, and in Free Fly
    // pick up at the position/orientation you left off.
    public void StartGame()
    {
        if (_spBattle) EndSpBattle();   // leaving a bot battle for a normal race/free-fly session
        _mode = Config.LastMode == 1 ? GameMode.FreeFly : GameMode.Race;
        int idx = LevelStore.IndexOf(Config.LastLevelId);
        _coord.PlayLevel(idx < 0 ? 0 : idx);          // load the level (mode-aware start) + unpause
        if (_mode == GameMode.FreeFly) RestoreFreePose();
    }

    public void OpenMain() { if (_spBattle) EndSpBattle(); if (!Net.I.Active) SaveSession(); _coord.OpenMain(); }
    public void ResumeGame() => _coord.ResumeGame();
    public void OpenPause() { if (!Net.I.Active) SaveSession(); _coord.OpenPause(); }   // don't clobber SP resume mid-match

    // Remember the current track + mode (+ the live Free-Fly pose) so Start can resume it.
    private void SaveSession()
    {
        Config.LastLevelId = LevelStore.IdAt(_levelIndex);
        Config.LastMode = _mode == GameMode.FreeFly ? 1 : 0;
        if (_mode == GameMode.FreeFly)
        {
            Config.HasFreePose = true;
            Config.FreePoseLevel = Config.LastLevelId;
            Config.FreePose = new[] { _fm.Pos.X, _fm.Pos.Y, _fm.Pos.Z, _fm.Rot.X, _fm.Rot.Y, _fm.Rot.Z, _fm.Rot.W };
        }
        else Config.HasFreePose = false;
        Config.Save();
    }

    // Free Fly: drop the drone back at the saved model pose (only if it's for this level).
    private void RestoreFreePose()
    {
        if (!Config.HasFreePose || Config.FreePoseLevel != LevelStore.IdAt(_levelIndex)) return;
        float[] f = Config.FreePose;
        _fm.Pos = new NVec(f[0], f[1], f[2]);
        _fm.Rot = NQuat.Normalize(new NQuat(f[3], f[4], f[5], f[6]));
        _fm.Vel = NVec.Zero;
        ApplyTransform(_fm.Pos, _fm.Rot);
        _drone.ResetPhysicsInterpolation();
    }
    public void OpenHelp() => _coord.OpenHelp();
    public void CloseHelp() => _coord.CloseHelp();
    public void OpenLevels(bool fromPause) => _coord.OpenLevels(fromPause);
    public void OpenMultiplayer() => _coord.OpenMultiplayer();
    public void OpenLobby() => _coord.OpenLobby();
    public void LeaveNet() => _coord.LeaveNet();
    public void OpenSettings(bool fromPause) => _coord.OpenSettings(fromPause);
    public void MenuBack() => _coord.MenuBack();
    public void RestartRace() => _coord.RestartRace();
    public void PlayLevel(int index) => _coord.PlayLevel(index);
    public void WatchBest(int index) => _coord.WatchBest(index);
    public void ApplyAA() => _coord.ApplyAA();
    public void RefreshSsaa() => _coord.RefreshSsaa();

    // ScreenCoordinator.IGame: the level/replay/race verbs the coordinator hands back to the game.
    void ScreenCoordinator.IGame.LoadLevel(int index) => SetLevelIndex(index);
    void ScreenCoordinator.IGame.StartPlayback() => _playback.Start();
    void ScreenCoordinator.IGame.StartRace() => StartRace();

    // Load a level (by catalogue index), re-wire its gates, load that level's records, restart.
    private void SetLevelIndex(int index)
    {
        _levelIndex = LevelStore.Wrap(index);
        string id = LevelStore.IdAt(_levelIndex);
        _arena.LoadLevel(LevelStore.Load(id));   // fires GatesChanged -> WireGates
        _recorder.SetLevel(id);
        StartRace();
    }

    // Main-menu R (under the supervisor): hot-reload and come back on the title screen.
    public void RequestMainReload() { if (_showDebug && _devSupervised) DevReload.Request(GetTree(), "MAIN"); }

    private void StartRace()
    {
        ResetDrone();          // spawn fixed in the start/finish gate
        _idleTime = 0f;
        _gateHit = false;
        _recorder.HideGhost();
        if (_mode != GameMode.Race) return;   // free fly / battle: fly immediately, no clock/ghost
        _race.Arm();           // clock starts on first input
        _armSettle = 0f;
        _recorder.BeginLap();
    }

    // --- game mode (Race / Free Fly), switched from the pause menu ---
    public string GameModeName => _mode == GameMode.FreeFly ? "Free Fly" : "Race";

    // Main-menu mode toggle (no respawn - Start applies it): flips the mode and persists it.
    public void ToggleMenuMode()
    {
        _mode = _mode == GameMode.Race ? GameMode.FreeFly : GameMode.Race;
        Config.LastMode = _mode == GameMode.FreeFly ? 1 : 0;
        Config.Save();
    }

    public void CycleGameMode(int dir)
    {
        _mode = _mode == GameMode.Race ? GameMode.FreeFly : GameMode.Race;   // two modes: toggle
        Config.LastMode = _mode == GameMode.FreeFly ? 1 : 0;
        Config.Save();
        StartRace();   // respawn for the new mode (armed for Race, free for Free Fly)
    }

    // --- heavy scene effects (Settings > Graphics) ---
    public bool GlowOn => Config.Glow;
    public bool ShadowsOn => Config.Shadows;
    public void ApplyGlow(bool on) { Config.Glow = on; Config.Save(); _arena.SetGlow(on); }
    public void ApplyShadows(bool on) { Config.Shadows = on; Config.Save(); _arena.SetShadows(on); }

    public float RenderScale => Config.RenderScale;
    public void ApplyRenderScale(float s) { Config.RenderScale = Mathf.Clamp(s, 0.5f, 1.0f); Config.Save(); _coord.RefreshSsaa(); }

    // --- drone FPV camera uptilt (Settings > Drone) ---
    public float CameraTilt => Config.CameraTilt;

    public void ApplyCameraTilt(float deg)
    {
        Config.CameraTilt = Mathf.Clamp(deg, 0f, 60f);
        _cam.RotationDegrees = new Vector3(Config.CameraTilt, 180f, 0f);
        Config.Save();
    }

    // True if the drone flew forward THROUGH the next expected gate's plane but outside its
    // opening (i.e. flew past it) - which can never be completed, so restart.
    private bool MissedGate()
    {
        int regular = _arena.GateTriggers.Count - 1;
        int nextIdx = _race.NextGate(regular);
        if (nextIdx >= _arena.Gates.Count) return false;
        Vector3 local = _arena.Gates[nextIdx].GlobalTransform.AffineInverse() * _drone.GlobalPosition;
        return _race.UpdateMiss(nextIdx, local.X, local.Y, local.Z);
    }

    // Fired by a gate's Area3D when a body enters it. Regular gates (1..n-1) advance the lap in
    // order; crossing the start/finish (gate 0) records the lap if all gates were cleared and
    // (re)starts the timer for the next lap.
    private void OnGatePassed(int index, Node3D body)
    {
        if (!_race.Running || body != _drone) return;
        int regular = _arena.GateTriggers.Count - 1;    // gates 1..n-1
        float lap = _race.LapTime;                       // captured before RegisterGate resets it
        GateResult result = _race.RegisterGate(index, regular);
        if (result == GateResult.FinishValid) _recorder.CompleteLap(lap);   // records the lap + best ghost
        if (result is GateResult.FinishValid or GateResult.FinishInvalid) _recorder.BeginLap();
        if (Net.I.Active)   // multiplayer: publish progress for the standings panel
        {
            if (result == GateResult.FinishValid) _lapCount++;
            Net.I.SendRaceProgress(_lapCount, _race.GatePassed, _recorder.BestLap);
        }
    }

    public void SetShowDebug(bool on) => _showDebug = on;
    public bool ShowDebug => _showDebug;

    public float UiScale => Config.UiScale;
    public void ApplyUiScale(float scale)
    {
        Config.UiScale = Mathf.Clamp(scale, 0.7f, 1.6f);
        GetTree().Root.ContentScaleFactor = Config.UiScale;
        Config.Save();
    }

    // Wipe one track's saved records (from the Levels screen); reload if it's the active track.
    public void ClearRecords(int index)
    {
        string id = LevelStore.IdAt(index);
        LapRecorder.ClearRecords(id);
        if (index == _levelIndex) _recorder.SetLevel(id);
    }

    // Editing changes the layout, so the current level's saved runs no longer match - the editor
    // warns before entering and clears them on confirm.
    public bool CurrentLevelHasRecords() => LapRecorder.TopLapsFor(LevelStore.IdAt(_levelIndex)).Length > 0;

    public void ClearCurrentLevelRecords()
    {
        string id = LevelStore.IdAt(_levelIndex);
        LapRecorder.ClearRecords(id);
        _recorder.SetLevel(id);
    }


    private void ApplyHud(string mode) => _hud.Update(mode, _curThrottle, _flightTime, _showDebug, _devSupervised);
}
