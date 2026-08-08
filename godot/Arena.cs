using System.Collections.Generic;
using Godot;

// The flying environment: sun, procedural sky, grid ground, plus the level's gates and props.
// Self-contained - add it to the scene and it builds the world. A Level (data) is then loaded to
// populate gates + props + ground colour; edits are captured back into the Level and saved.
public partial class Arena : Node3D
{
    private readonly List<Node3D> _gates = new();
    private readonly List<Area3D> _triggers = new();
    private readonly List<PropNode> _props = new();
    private Level _level = null!;
    private ShaderMaterial _groundMat = null!;
    private DirectionalLight3D _sun = null!;         // kept so Settings can toggle its shadow live
    private Godot.Environment _env = null!;          // kept so Settings can toggle glow live

    public Level CurrentLevel => _level;
    public string LevelName => _level?.Name ?? "";
    public IReadOnlyList<Node3D> Gates => _gates;
    public IReadOnlyList<Area3D> GateTriggers => _triggers;
    public IReadOnlyList<PropNode> Props => _props;
    public Transform3D StartTransform => _gates[0].GlobalTransform;   // gate 0 = start/finish

    // Fired whenever the gates are rebuilt (load / add / remove) so the controller can re-wire the
    // pass-through triggers.
    public event System.Action? GatesChanged;

    public int GateIndexOf(Node3D n) => _gates.IndexOf(n);

    public override void _Ready()
    {
        BuildWorld();   // world only; a Level is loaded next by the controller
    }

    // Tear down the current gates/props and build the given level (gates + props + ground colour).
    public void LoadLevel(Level lvl)
    {
        _level = lvl;
        SilenceTriggers();   // clean disconnect before the mass free (see below)
        foreach (Node3D g in _gates) g.QueueFree();
        foreach (PropNode p in _props) p.QueueFree();
        _gates.Clear();
        _triggers.Clear();
        _props.Clear();

        BuildGates(lvl.Gates);
        foreach (Prop prop in lvl.Props)
        {
            PropNode node = PropTypes.Build(prop);
            AddChild(node);
            _props.Add(node);
        }
        _groundMat.SetShaderParameter("base_color", lvl.Ground.Color);
        GatesChanged?.Invoke();
    }

    // Capture the current gate + prop transforms into the Level (no file write).
    private void CaptureToLevel()
    {
        if (_level == null) return;
        _level.Gates.Clear();
        foreach (Node3D g in _gates)
        {
            Transform3D t = g.GlobalTransform;
            _level.Gates.Add(new Pose { Pos = t.Origin, Rot = t.Basis.GetRotationQuaternion() });
        }
        _level.Props.Clear();
        foreach (PropNode p in _props) { p.CaptureTransform(); _level.Props.Add(p.Data); }
    }

    // Capture the current edits into the Level and persist it (from edit mode).
    public void SaveEdits()
    {
        CaptureToLevel();
        if (_level != null) LevelStore.Save(_level);
    }

    // JSON snapshot of the current state (for the undo history).
    public string SnapshotJson()
    {
        CaptureToLevel();
        return _level.ToJson();
    }

    // Restore a snapshot: rebuild everything from it (re-wires triggers) and persist.
    public void RestoreJson(string json)
    {
        Level lvl = Level.FromJson(json);
        LoadLevel(lvl);
        LevelStore.Save(lvl);
    }

    // Spawn a new prop at a position (edit mode); returns the node so the caller can select it.
    public PropNode AddProp(Vector3 pos)
    {
        var data = new Prop { Type = "rock", Pos = pos, Scale = new Vector3(3f, 2.5f, 3f) };
        PropNode node = PropTypes.Build(data);
        AddChild(node);
        _props.Add(node);
        return node;
    }

    // Add a copy of an existing prop (for cloning); returns the new node.
    public PropNode AddProp(Prop data)
    {
        PropNode node = PropTypes.Build(data.Clone());
        AddChild(node);
        _props.Add(node);
        return node;
    }

    public void RemoveProp(PropNode node)
    {
        _props.Remove(node);
        node.QueueFree();
    }

    // Append a new gate (becomes the last regular gate before the finish) and rebuild. Returns the
    // new gate node. Rebuilding renumbers labels + re-wires triggers via GatesChanged.
    public Node3D AddGate(Vector3 pos, Quaternion rot)
    {
        CaptureToLevel();
        _level.Gates.Add(new Pose { Pos = pos, Rot = rot });
        LoadLevel(_level);
        SaveEdits();
        return _gates[^1];
    }

    // Remove a gate by index (never gate 0, and keep at least 2). Returns true if removed.
    public bool RemoveGate(int index)
    {
        CaptureToLevel();
        if (index <= 0 || index >= _level.Gates.Count || _level.Gates.Count <= 2) return false;
        _level.Gates.RemoveAt(index);
        LoadLevel(_level);
        SaveEdits();
        return true;
    }

    // Stop the gate triggers monitoring. An Area3D freed in the same frame as the bodies it's actively
    // overlapping (its own StaticBody3D gate bars, and the drone sitting in the start gate) spams
    // "_body_exit_tree" / "disconnect a nonexistent connection" errors. Call this before a mass free
    // (level change) or on quit, so each area disconnects cleanly while the bodies are still alive.
    public void SilenceTriggers() { foreach (Area3D t in _triggers) if (IsInstanceValid(t)) t.Monitoring = false; }

    // Settings toggles (applied live to the already-built world; also read from Config at build time).
    public void SetGlow(bool on) { if (_env != null) _env.GlowEnabled = on; }
    public void SetShadows(bool on) { if (_sun != null) _sun.ShadowEnabled = on; }

    private void BuildWorld()
    {
        // sun; its shadow is a Settings toggle (Config.Shadows, default off = fastest)
        _sun = new DirectionalLight3D
        {
            RotationDegrees = new Vector3(-50, -50, 0),
            ShadowEnabled = Config.Shadows,
            // Cheap shadows for low-end GPUs: a single orthogonal split over a short distance instead of
            // the default 4-split PSSM (4 shadow renders -> 1). Keeps the ground shadow (a real altitude
            // cue when flying) at a fraction of the GPU cost.
            DirectionalShadowMode = DirectionalLight3D.ShadowMode.Orthogonal,
            DirectionalShadowMaxDistance = 60f,
            LightEnergy = 1.1f,
        };
        AddChild(_sun);

        // Cheap 3-colour gradient sky (custom sky shader) instead of ProceduralSkyMaterial: the procedural
        // sky's per-pixel sun-disk + horizon math costs ~0.7 ms/frame on the 740M for what is, here, just a
        // blue gradient. This looks the same and is a fraction of the cost. Still feeds sky-based ambient.
        var sky = new Sky { SkyMaterial = new ShaderMaterial { Shader = new Shader { Code = SkyShaderCode } } };
        _env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = sky,
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            AmbientLightEnergy = 0.6f,
            TonemapMode = Godot.Environment.ToneMapper.Aces,
            // SSAO off: costly on an integrated GPU and adds nothing on a flat grid scene
            SsaoEnabled = false,
            // Glow is a Settings toggle (Config.Glow, default off). The bloom post-process is a full-screen
            // multi-pass blur - the single most expensive effect on a low-end iGPU (~3 ms/frame here) for
            // pure eye-candy. Off is the biggest GPU win; the trail/ghost still read fine.
            GlowEnabled = Config.Glow,
            GlowHdrThreshold = 1.5f,
            GlowIntensity = 0.9f,
            GlowStrength = 1.1f,
            GlowBloom = 0.05f,
        };
        AddChild(new WorldEnvironment { Environment = _env });

        // crisp anti-aliased grid ground via shader (great motion/altitude reference)
        var ground = new MeshInstance3D { Mesh = new PlaneMesh { Size = new Vector2(1000, 1000) } };
        _groundMat = new ShaderMaterial { Shader = new Shader { Code = GridShaderCode } };
        ground.MaterialOverride = _groundMat;
        AddChild(ground);

        // ball-only floor (collision layer 2): fired balls bounce on it, but the drone (mask = layer 1)
        // ignores it, so the flight model is unaffected.
        var ballFloor = new StaticBody3D { Position = new Vector3(0f, -0.5f, 0f), CollisionLayer = 0b0010, CollisionMask = 0 };
        ballFloor.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(2000f, 1f, 2000f) } });
        AddChild(ballFloor);
    }

    private void BuildGates(List<Pose> poses)
    {
        var green = GateMaterial(new Color(0.10f, 1.0f, 0.30f));
        var red = GateMaterial(new Color(1.0f, 0.15f, 0.20f));
        for (int i = 0; i < poses.Count; i++)
        {
            var gate = new Node3D { Transform = new Transform3D(new Basis(poses[i].Rot), poses[i].Pos) };
            gate.AddChild(SquareFrame(green, -0.18f));     // fly THROUGH the green side
            gate.AddChild(SquareFrame(red, 0.18f));        // red = wrong side

            bool startFinish = i == 0;
            if (startFinish) BuildFlag(gate);              // checkered start/finish flag above it
            gate.AddChild(new Label3D
            {
                Text = startFinish ? "START / FINISH" : i.ToString(),
                Position = new Vector3(0f, 4.6f, 0f),
                Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
                FontSize = startFinish ? 48 : 96, PixelSize = 0.02f,
                Modulate = Colors.White, OutlineSize = 16, OutlineModulate = Colors.Black,
            });

            var trigger = new Area3D();                    // pass-through detector in the opening
            trigger.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(6f, 6f, 1f) } });
            gate.AddChild(trigger);
            _triggers.Add(trigger);

            gate.AddToGroup("movable");                    // edit mode can grab it
            AddChild(gate);
            _gates.Add(gate);
        }
    }

    // A checkered racing flag on a pole, mounted above the start/finish gate.
    private static void BuildFlag(Node3D gate)
    {
        gate.AddChild(new MeshInstance3D
        {
            Mesh = new CylinderMesh { TopRadius = 0.1f, BottomRadius = 0.1f, Height = 4f },
            Position = new Vector3(0f, 5.5f, 0f),
            MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.1f, 0.1f, 0.1f) },
        });
        gate.AddChild(new MeshInstance3D
        {
            Mesh = new QuadMesh { Size = new Vector2(3f, 2f) },
            Position = new Vector3(1.6f, 6.4f, 0f),
            MaterialOverride = new ShaderMaterial { Shader = new Shader { Code = CheckerShaderCode } },
        });
    }

    private const string CheckerShaderCode = @"
shader_type spatial;
render_mode unshaded, cull_disabled;
void fragment() {
    vec2 p = UV * 8.0;
    vec2 g = floor(p);
    float c = mod(g.x + g.y, 2.0);
    // analytic anti-alias: when a checker cell shrinks below ~1 pixel (far / oblique), fade to the
    // average grey instead of letting the black/white alternate and shimmer.
    float texel = max(fwidth(p).x, fwidth(p).y);
    float aa = clamp(texel - 0.5, 0.0, 1.0);
    ALBEDO = mix(mix(vec3(0.02), vec3(0.95), c), vec3(0.485), aa);
}
";

    // moderate emission (no glow) so the colour stays true instead of blowing out
    private static StandardMaterial3D GateMaterial(Color c) => new()
    {
        AlbedoColor = c, EmissionEnabled = true, Emission = c, EmissionEnergyMultiplier = 1.0f,
    };

    // A square gate frame (4 emissive, collidable bars) in the XY plane, offset along local Z.
    // Every bar spans the FULL outer square, so they overlap at the corners into solid, fused
    // joints (one continuous welded frame; 6 m opening).
    private static Node3D SquareFrame(Material mat, float z)
    {
        var frame = new Node3D { Position = new Vector3(0f, 0f, z) };
        const float half = 3.0f, t = 0.3f;      // 6 m opening, 0.3 m bars
        const float full = half * 2f + 2f * t, off = half + t * 0.5f;   // full outer side, corner-to-corner
        (Vector3 size, Vector3 pos)[] bars =
        {
            (new Vector3(full, t, t), new Vector3(0f, off, 0f)),    // top
            (new Vector3(full, t, t), new Vector3(0f, -off, 0f)),   // bottom
            (new Vector3(t, full, t), new Vector3(-off, 0f, 0f)),   // left  (overlaps top/bottom at corners)
            (new Vector3(t, full, t), new Vector3(off, 0f, 0f)),    // right
        };
        foreach (var (size, pos) in bars)
        {
            var body = new StaticBody3D { Position = pos };
            body.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = size }, MaterialOverride = mat });
            body.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = size } });
            frame.AddChild(body);
        }
        return frame;
    }

    // The ground grid covers most of the screen at low altitude. 'unshaded' skips ALL per-pixel lighting
    // + light-cluster work on it (Forward+'s dominant per-fragment cost) - the flat grid never needed
    // dynamic lighting. Colours are pre-brightened slightly to match the previously-lit look. Lines also
    // fade out with distance, which cuts far-horizon shimmer at grazing (low) angles.
    // A flat, per-pixel-cheap gradient sky: horizon -> top above, horizon -> dark below. No sun disk,
    // no scattering - a fraction of ProceduralSkyMaterial's cost, visually the same for this blue sky.
    private const string SkyShaderCode = @"
shader_type sky;
void sky() {
    float y = clamp(EYEDIR.y, -1.0, 1.0);
    vec3 top     = vec3(0.30, 0.55, 0.90);
    vec3 horizon = vec3(0.70, 0.80, 0.92);
    vec3 bottom  = vec3(0.20, 0.23, 0.28);
    COLOR = (y > 0.0) ? mix(horizon, top, sqrt(y)) : mix(horizon, bottom, sqrt(-y));
}
";

    private const string GridShaderCode = @"
shader_type spatial;
render_mode unshaded, cull_disabled;
uniform vec3 base_color : source_color = vec3(0.15, 0.185, 0.235);
uniform vec3 line_color : source_color = vec3(0.35, 0.42, 0.52);
uniform vec3 major_color : source_color = vec3(0.55, 0.65, 0.78);
varying vec3 wpos;
void vertex() { wpos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz; }
float gridline(vec2 p, float step) {
    vec2 g = abs(fract(p / step - 0.5) - 0.5) / fwidth(p / step);
    return 1.0 - min(min(g.x, g.y), 1.0);
}
void fragment() {
    float fade = clamp(1.0 - length(wpos.xz - CAMERA_POSITION_WORLD.xz) / 320.0, 0.0, 1.0);
    float minor = gridline(wpos.xz, 2.0) * fade;
    float major = gridline(wpos.xz, 20.0) * fade;
    vec3 col = mix(base_color, line_color, minor);
    col = mix(col, major_color, major);
    ALBEDO = col;
}
";
}
