using System;
using Godot;

// A visual stand-in for another player's drone. The local drone is invisible (you fly through its
// nose cam), so remote drones are the only solid quads in the world. Fed ~30 Hz pose packets over the
// network; renders at full frame rate by dead-reckoning from the last packet's velocity and smoothing
// toward it, so motion stays fluid between updates. Not simulated locally - purely a mirror of the
// owning peer's authoritative pose. In Battle it also carries a hittable Area3D (added in Phase 3).
public partial class RemoteDrone : Node3D
{
    private const float Smooth = 14f;     // exponential follow rate toward the predicted pose
    private const float MaxExtrap = 0.12f; // cap dead-reckoning so a stalled feed doesn't fling the drone

    private Vector3 _targetPos, _vel;
    private Quaternion _targetRot = Quaternion.Identity;
    private float _sincePacket;           // seconds since the last packet (for extrapolation)
    private bool _seeded;                 // snap to the first packet instead of sliding in from origin

    private Label3D _label = null!;

    public long PeerId;                          // which player this drone belongs to
    public event Action<long>? BallHit;          // a local ball struck this drone (Battle only)

    public override void _Ready()
    {
        AddChild(new DroneModel { Ghost = false });   // solid carbon quad
        _label = new Label3D
        {
            Position = new Vector3(0, 0.22f, 0),
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            FontSize = 48,
            PixelSize = 0.0016f,
            Modulate = UiTheme.Accent,
            NoDepthTest = true,
        };
        AddChild(_label);
    }

    public void SetLabel(string name) => _label.Text = name;

    // Battle: attach a hitbox that detects this peer's local balls (layer 3). Detection is done on the
    // shooter's own machine - its balls fly here and enter this area - so a hit is unambiguously "me
    // shooting this opponent". The area doesn't collide physically; we free the ball and report the hit.
    public void EnableHitbox()
    {
        var area = new Area3D { CollisionLayer = 0, CollisionMask = 0b0100, Monitoring = true, Monitorable = false };
        area.AddChild(new CollisionShape3D { Shape = new SphereShape3D { Radius = 0.28f } });
        area.BodyEntered += OnBodyEntered;
        AddChild(area);
    }

    private void OnBodyEntered(Node3D body)
    {
        if (body is Ball ball)
        {
            BallHit?.Invoke(PeerId);
            ball.QueueFree();
        }
    }

    // A fresh pose packet from the owning peer (Godot world frame).
    public void Receive(Vector3 pos, Quaternion rot, Vector3 vel)
    {
        _targetPos = pos;
        _targetRot = rot;
        _vel = vel;
        _sincePacket = 0f;
        if (!_seeded)
        {
            _seeded = true;
            GlobalPosition = pos;
            GlobalBasis = new Basis(rot);
            ResetPhysicsInterpolation();
        }
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        _sincePacket += dt;
        Vector3 predicted = _targetPos + _vel * Mathf.Min(_sincePacket, MaxExtrap);
        float k = 1f - Mathf.Exp(-Smooth * dt);
        GlobalPosition = GlobalPosition.Lerp(predicted, k);
        GlobalBasis = new Basis(GlobalBasis.GetRotationQuaternion().Slerp(_targetRot, k));
    }
}
