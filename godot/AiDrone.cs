using System;
using Godot;
using OpenDrone;
using NVec = System.Numerics.Vector3;
using NQuat = System.Numerics.Quaternion;

// A single-player enemy drone. Owns its own FlightModel (simulated exactly like the player's), an
// AiPilot that produces its stick commands, a visible quad, and a hitbox that catches other drones'
// balls. Driven by DroneController each physics tick (not its own _PhysicsProcess) so ordering with
// the player is deterministic. Firing + hit resolution are delegated back to DroneController.
public partial class AiDrone : Node3D
{
    public long PeerId;                       // synthetic battle id
    public event Action<long>? Hit;           // struck by a ball owned by <shooterId>

    public int FiredCount;
    public Vector3 DebugPos => GlobalPosition;
    private readonly FlightModel _fm = new();
    private readonly AiPilot _pilot = new();
    public AiPilot Pilot => _pilot;   // exposed for live tuning
    private Func<(Vector3 pos, Vector3 vel)> _target = null!;
    private Action<Vector3, Vector3, Vector3, long> _spawnBall = null!;
    private float _ballSpeed;
    private string _name = "Bot";
    private Label3D _label = null!;

    public void Setup(long id, string name, float difficulty, Func<(Vector3, Vector3)> target,
                      Action<Vector3, Vector3, Vector3, long> spawnBall, float ballSpeed)
    {
        PeerId = id; _name = name; _target = target; _spawnBall = spawnBall; _ballSpeed = ballSpeed;
        _pilot.Configure(difficulty);
    }

    public override void _Ready()
    {
        AddChild(new DroneModel { Ghost = false });
        _label = new Label3D
        {
            Text = _name, Position = new Vector3(0, 0.22f, 0),
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            FontSize = 48, PixelSize = 0.0016f, NoDepthTest = true,
            Modulate = new Color(1f, 0.4f, 0.35f),
        };
        AddChild(_label);

        var area = new Area3D { CollisionLayer = 0, CollisionMask = 0b0100, Monitoring = true, Monitorable = false };
        area.AddChild(new CollisionShape3D { Shape = new SphereShape3D { Radius = 0.45f } });
        area.BodyEntered += OnBodyEntered;
        AddChild(area);
    }

    private void OnBodyEntered(Node3D body)
    {
        if (body is Ball ball && ball.OwnerId != PeerId) { Hit?.Invoke(ball.OwnerId); ball.QueueFree(); }
    }

    public void Spawn(Vector3 pos)
    {
        _fm.Reset();
        _fm.Pos = new NVec(pos.X, pos.Y, -pos.Z);
        _fm.Vel = NVec.Zero;
        _fm.Rot = NQuat.Identity;
        Apply();
        ResetPhysicsInterpolation();
    }

    public void Tick(double delta)
    {
        float dt = (float)delta;
        var (tp, tv) = _target();
        var selfVel = new Vector3(_fm.Vel.X, _fm.Vel.Y, -_fm.Vel.Z);   // model -> Godot
        DroneController.ToGodot(_fm.Pos, _fm.Rot, out Vector3 gp, out Basis gb);

        Sticks s = _pilot.Tick(gp, gb, selfVel, tp, tv, dt, _ballSpeed, out bool fire);
        _fm.Step(s.Roll, s.Pitch, s.Yaw, s.Throttle, dt);

        if (_fm.Pos.Y < 0.5f) { _fm.Pos.Y = 0.5f; if (_fm.Vel.Y < 0f) _fm.Vel.Y = 0f; }   // soft ground guard
        Apply();

        if (fire)
        {
            DroneController.ToGodot(_fm.Pos, _fm.Rot, out Vector3 np, out Basis nb);
            Vector3 fwd = nb.Z;
            _spawnBall(np + fwd * 0.35f, fwd, selfVel, PeerId);
            FiredCount++;
        }
    }

    private void Apply()
    {
        DroneController.ToGodot(_fm.Pos, _fm.Rot, out Vector3 p, out Basis b);
        GlobalTransform = new Transform3D(b, p);
    }
}
