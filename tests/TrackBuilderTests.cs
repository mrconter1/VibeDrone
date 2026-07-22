using Godot;
using Xunit;

// TrackBuilder.Flat is the authored-track gate placement (Generated uses Curve3D, which needs the
// engine, so it isn't covered here). Verify gate count, positions and travel-aligned orientation.
public class TrackBuilderTests
{
    [Fact]
    public void One_gate_per_point_at_the_given_height()
    {
        var pts = new Vector2[] { new(0, 20), new(30, 40), new(20, 80), new(-20, 80), new(-30, 40) };
        Transform3D[] g = TrackBuilder.Flat(pts, 8f);

        Assert.Equal(pts.Length, g.Length);
        for (int i = 0; i < pts.Length; i++)
        {
            Assert.Equal(pts[i].X, g[i].Origin.X, 3);
            Assert.Equal(8f, g[i].Origin.Y, 3);
            Assert.Equal(pts[i].Y, g[i].Origin.Z, 3);   // Vector2.Y maps to world Z
        }
    }

    [Fact]
    public void Height_is_configurable()
    {
        Transform3D[] g = TrackBuilder.Flat(new Vector2[] { new(0, 0), new(0, 10) }, 12f);
        Assert.Equal(12f, g[0].Origin.Y, 3);
    }

    [Fact]
    public void Gate_forward_points_along_travel_toward_the_next_gate()
    {
        // straight north then a right-angle east; each gate's local +Z should follow travel (XZ)
        var pts = new Vector2[] { new(0, 0), new(0, 10), new(10, 10) };
        Transform3D[] g = TrackBuilder.Flat(pts);

        Vector3 fwd0 = g[0].Basis.Z.Normalized();   // travel 0->1 is +Z
        Assert.Equal(0f, fwd0.X, 2);
        Assert.Equal(1f, fwd0.Z, 2);

        Vector3 fwd1 = g[1].Basis.Z.Normalized();   // travel 1->2 is +X
        Assert.Equal(1f, fwd1.X, 2);
        Assert.Equal(0f, fwd1.Z, 2);
    }

    [Fact]
    public void Last_gate_orients_back_toward_the_first_closing_the_loop()
    {
        var pts = new Vector2[] { new(0, 0), new(10, 0), new(10, 10) };
        Transform3D[] g = TrackBuilder.Flat(pts);
        // last point (10,10) travels back to first (0,0): direction (-1,-1) normalized
        Vector3 fwd = g[2].Basis.Z.Normalized();
        Assert.Equal(-0.7071f, fwd.X, 2);
        Assert.Equal(-0.7071f, fwd.Z, 2);
    }

    [Fact]
    public void Gates_stay_upright()
    {
        var pts = new Vector2[] { new(0, 0), new(20, 5), new(-10, 30) };
        foreach (Transform3D t in TrackBuilder.Flat(pts))
            Assert.Equal(1f, t.Basis.Y.Normalized().Y, 3);   // up axis stays world-up (yaw only)
    }
}

// The parametric designers' point loops are pure math (the Curve3D interpolation they feed is
// engine-only, like Generated). Verify each loop's shape guarantees: safe altitude, the figure-eight's
// over/under crossover, the corkscrew's ring separation, and the slalom's smooth weave-to-turn blend.
public class ParametricTrackTests
{
    private const float MinAltitude = 3f;   // ClosedCurveThrough's floor clamp; loops should clear it by design

    [Fact]
    public void All_designed_loops_stay_above_the_altitude_floor()
    {
        foreach (Vector3[] loop in new[]
                 { TrackBuilder.FigureEightPoints(), TrackBuilder.CorkscrewPoints(), TrackBuilder.SlalomPoints() })
            foreach (Vector3 p in loop)
                Assert.True(p.Y >= MinAltitude, $"point at y={p.Y} is below the altitude floor");
    }

    [Fact]
    public void All_designed_loops_have_no_duplicate_adjacent_points()
    {
        // duplicate neighbours would give the Catmull-Rom a zero tangent (degenerate gate orientation)
        foreach (Vector3[] loop in new[]
                 { TrackBuilder.FigureEightPoints(), TrackBuilder.CorkscrewPoints(), TrackBuilder.SlalomPoints() })
            for (int i = 0; i < loop.Length; i++)
                Assert.True(loop[i].DistanceTo(loop[(i + 1) % loop.Length]) > 1f,
                    $"points {i} and {(i + 1) % loop.Length} are nearly coincident");
    }

    [Fact]
    public void FigureEight_crosses_at_two_heights()
    {
        Vector3[] pts = TrackBuilder.FigureEightPoints(samples: 26);
        Vector3 high = pts[0], low = pts[13];   // t = 0 and t = pi: both at the lemniscate's crossing

        Assert.Equal(0f, high.X, 2); Assert.Equal(0f, high.Z, 2);
        Assert.Equal(0f, low.X, 2); Assert.Equal(0f, low.Z, 2);
        Assert.True(high.Y - low.Y > 8f, "crossover passes need a real vertical gap to fly through");
    }

    [Fact]
    public void FigureEight_spans_its_long_axis_symmetrically()
    {
        Vector3[] pts = TrackBuilder.FigureEightPoints(length: 75f);
        float minX = float.MaxValue, maxX = float.MinValue;
        foreach (Vector3 p in pts) { minX = Mathf.Min(minX, p.X); maxX = Mathf.Max(maxX, p.X); }
        Assert.True(maxX > 70f && minX < -70f, "both lobes should reach near the design length");
        Assert.Equal(0f, maxX + minX, 1);   // symmetric about the crossover
    }

    [Fact]
    public void Corkscrew_rings_never_collide_at_the_same_angle()
    {
        // sample i and its second-revolution partner share a heading angle; the height gap and the
        // radius wobble together must keep the two passes a safe flying distance apart everywhere
        Vector3[] pts = TrackBuilder.CorkscrewPoints(samples: 28);
        for (int i = 0; i < 14; i++)
            Assert.True(pts[i].DistanceTo(pts[i + 14]) > 10f,
                $"revolutions pass within gate distance at sample {i}");
    }

    [Fact]
    public void Corkscrew_climbs_a_full_lap_then_dives_home()
    {
        Vector3[] pts = TrackBuilder.CorkscrewPoints(baseHeight: 6f, climb: 18f, samples: 28);
        Assert.Equal(6f, pts[0].Y, 1);            // starts at base
        Assert.Equal(24f, pts[14].Y, 1);          // full climb after revolution one
        for (int i = 1; i <= 14; i++) Assert.True(pts[i].Y >= pts[i - 1].Y - 0.01f, "first lap climbs");
        for (int i = 15; i < 28; i++) Assert.True(pts[i].Y <= pts[i - 1].Y + 0.01f, "second lap dives");
    }

    [Fact]
    public void Slalom_weave_fades_out_where_the_legs_meet_the_turns()
    {
        Vector3[] pts = TrackBuilder.SlalomPoints(halfLength: 70f, halfWidth: 40f);
        // leg ends (first/last sample of each straight) sit exactly on the stadium rail, weave = 0
        Assert.Equal(-40f, pts[0].X, 2); Assert.Equal(-70f, pts[0].Z, 2);
        Assert.Equal(-40f, pts[8].X, 2); Assert.Equal(70f, pts[8].Z, 2);
        Assert.Equal(40f, pts[14].X, 2); Assert.Equal(70f, pts[14].Z, 2);
        Assert.Equal(40f, pts[22].X, 2); Assert.Equal(-70f, pts[22].Z, 2);
    }

    [Fact]
    public void Slalom_straights_keep_a_wide_corridor_between_them()
    {
        Vector3[] pts = TrackBuilder.SlalomPoints(halfWidth: 40f, weave: 14f);
        for (int i = 0; i < 9; i++)             // leg 1 samples vs every leg 2 sample
            for (int j = 14; j < 23; j++)
                Assert.True(pts[i].DistanceTo(pts[j]) > 40f, "opposing straights must not converge");
    }
}
