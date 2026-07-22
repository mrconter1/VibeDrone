using Godot;

// Produces the same four stick values a human would (roll/pitch/yaw/throttle), fed into the identical
// FlightModel - so an AI drone inherits the exact flight dynamics. A cascade of proportional
// controllers: yaw to point the nose (gun) at the player, pitch/roll to tilt toward a desired
// velocity (approach + orbit so it dogfights instead of tail-gating), throttle for altitude. Outputs
// are slew-limited for smooth, natural motion, with a little aim wobble + reaction lag for feel.
//
// All fields are safe to tweak live for feel. If an axis flies the wrong way, flip its *Sign.
public sealed class AiPilot
{
    public float CruiseSpeed = 11f;     // target airspeed
    public float Standoff = 9f;         // preferred distance from the player
    public float EngageRange = 22f;     // begin firing inside this
    public float FireConeDeg = 9f;      // nose must be within this angle of the target to fire
    public float FireInterval = 0.14f;  // seconds between shots
    public float SlewRate = 6f;         // max stick change per second (smoothness)
    public float PitchGain = 0.16f, RollGain = 0.16f, YawGain = 1.4f, ThrottleGain = 0.09f;
    public float PitchSign = -1f, RollSign = -1f, YawSign = 1f;   // matched to the flight model's stick convention
    public float ThrottleBase = 0.5f;   // hover throttle (raise if the bot sinks)
    public float AimWobbleDeg = 2.5f;   // deliberate aim imperfection (harder = less)
    public float ReactionLag = 0.10f;   // seconds of target-position lag (harder = less)

    private float _fireTimer, _wobble;
    private Vector3 _lagged;
    private bool _seeded;
    private float _r, _p, _y, _t = 0.5f;   // current slew-limited stick outputs

    // difficulty 0 (easy) .. 1 (hard): scales the feel dials.
    public void Configure(float d)
    {
        AimWobbleDeg = Mathf.Lerp(6f, 1f, d);
        ReactionLag  = Mathf.Lerp(0.28f, 0.04f, d);
        CruiseSpeed  = Mathf.Lerp(8f, 14f, d);
        FireConeDeg  = Mathf.Lerp(6f, 12f, d);
        SlewRate     = Mathf.Lerp(4f, 9f, d);
    }

    public Sticks Tick(Vector3 selfPos, Basis selfBasis, Vector3 selfVel,
                       Vector3 targetPos, Vector3 targetVel, float dt, float ballSpeed, out bool fire)
    {
        fire = false;
        if (!_seeded) { _lagged = targetPos; _seeded = true; }
        float la = ReactionLag > 0f ? 1f - Mathf.Exp(-dt / ReactionLag) : 1f;
        _lagged = _lagged.Lerp(targetPos, la);           // reaction lag
        _wobble += dt * 3.3f;

        Vector3 fwd = selfBasis.Z, right = selfBasis.X;

        // intercept: lead the target by the bullet's travel time
        Vector3 toT = _lagged - selfPos;
        float dist = toT.Length();
        float tHit = ballSpeed > 0.1f ? dist / ballSpeed : 0f;
        Vector3 aim = _lagged + targetVel * tHit;
        Vector3 toAim = aim - selfPos;
        Vector3 dirAim = toAim.LengthSquared() > 1e-6f ? toAim.Normalized() : fwd;

        // horizontal seek direction + an orbit component (circle rather than ram)
        Vector3 flat = new Vector3(dirAim.X, 0, dirAim.Z);
        flat = flat.LengthSquared() > 1e-4f ? flat.Normalized() : new Vector3(fwd.X, 0, fwd.Z).Normalized();
        float approach = Mathf.Clamp((dist - Standoff) / 6f, -1f, 1f);   // <0 = back off when too close
        Vector3 orbit = new Vector3(-flat.Z, 0, flat.X);
        Vector3 vDes = (flat * approach + orbit * 0.5f);
        vDes = (vDes.LengthSquared() > 1e-4f ? vDes.Normalized() : flat) * CruiseSpeed;
        float desVy = Mathf.Clamp((aim.Y - selfPos.Y) * 0.8f, -CruiseSpeed, CruiseSpeed);

        Vector3 vErr = vDes - selfVel;
        Vector3 fH = new Vector3(fwd.X, 0, fwd.Z).Normalized();
        Vector3 rH = new Vector3(right.X, 0, right.Z).Normalized();

        float wantPitch = Mathf.Clamp(PitchGain * vErr.Dot(fH), -1f, 1f) * PitchSign;
        float wantRoll  = Mathf.Clamp(RollGain  * vErr.Dot(rH), -1f, 1f) * RollSign;
        float wantThr   = Mathf.Clamp(ThrottleBase + ThrottleGain * (desVy - selfVel.Y), 0f, 1f);

        float wobble = Mathf.Sin(_wobble) * Mathf.DegToRad(AimWobbleDeg);
        float yawErr = Mathf.Atan2(rH.Dot(flat), fH.Dot(flat)) + wobble;   // + = target to the right
        float wantYaw = Mathf.Clamp(YawGain * yawErr, -1f, 1f) * YawSign;

        float step = SlewRate * dt;                       // slew-limit for smoothness
        _r = Approach(_r, wantRoll, step);
        _p = Approach(_p, wantPitch, step);
        _y = Approach(_y, wantYaw, step);
        _t = Approach(_t, wantThr, step);

        _fireTimer -= dt;
        float noseErr = Mathf.RadToDeg(fwd.AngleTo(dirAim));
        if (dist < EngageRange && noseErr < FireConeDeg && _fireTimer <= 0f) { fire = true; _fireTimer = FireInterval; }

        return new Sticks(_r, _p, _y, _t);
    }

    private static float Approach(float cur, float target, float step) =>
        cur + Mathf.Clamp(target - cur, -step, step);
}
