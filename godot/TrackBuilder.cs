using System;
using System.Collections.Generic;
using Godot;

// Turns a set of waypoints into placed gates, and can generate a random waypoint loop from a
// seed. Path: convex hull -> displaced edge midpoints -> push-apart -> a closed Catmull-Rom
// Curve3D, sampled at even arc-length for gate positions. Gate orientation comes from the curve
// tangent (forward) plus the baked up-vector (a rotation-minimizing approximation), so gates roll
// and pitch with a 3D track. Seeded, so a given track always builds identically (records stay valid).
public static class TrackBuilder
{
    // --- authored flat track: one gate per point, yaw along travel, fixed height (the original path)
    public static Transform3D[] Flat(Vector2[] pts, float y = 8f)
    {
        var poses = new Transform3D[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            Vector2 dir = (pts[(i + 1) % pts.Length] - pts[i]).Normalized();
            float yaw = Mathf.Atan2(dir.X, dir.Y);
            var basis = Basis.Identity.Rotated(Vector3.Up, yaw);
            poses[i] = new Transform3D(basis, new Vector3(pts[i].X, y, pts[i].Y));
        }
        return poses;
    }

    // --- procedurally generated 3D loop ---
    public static Transform3D[] Generated(int seed, int gateCount = 10, float radius = 60f,
                                          float baseHeight = 10f, float heightAmp = 6f)
    {
        var rng = new Random(seed);
        List<Vector2> shape = GenerateLoop(rng, radius);
        Curve3D curve = BuildClosedCurve(shape, rng, baseHeight, heightAmp);
        return PlaceGates(curve, gateCount);
    }

    // --- parametric designers: each hands a characteristic 3D point loop to the same
    //     Catmull-Rom + even-arc-length pipeline, so gates always sit on a smooth interpolated line ---

    // Figure-eight (Gerono lemniscate): the two legs cross mid-track, split vertically so one pass
    // flies OVER the other. x sweeps the long axis, z = sin(2t) traces the twin lobes.
    public static Transform3D[] FigureEight(int gateCount = 12) =>
        FromPoints(FigureEightPoints(), gateCount);

    public static Vector3[] FigureEightPoints(float length = 75f, float width = 42f,
                                              float baseHeight = 11f, float crossGap = 5.5f,
                                              int samples = 26)
    {
        var pts = new Vector3[samples];
        for (int i = 0; i < samples; i++)
        {
            float t = Mathf.Tau * i / samples;
            float h = baseHeight + crossGap * Mathf.Cos(t);   // high pass at t=0, low pass at t=pi
            pts[i] = new Vector3(length * Mathf.Sin(t), h, width * Mathf.Sin(2f * t));
        }
        return pts;
    }

    // Corkscrew: two stacked revolutions around one cylinder - a full climb over the first lap and a
    // dive back over the second. A half-frequency radius wobble offsets the rings horizontally where
    // their heights meet, so the loop never self-intersects.
    public static Transform3D[] Corkscrew(int gateCount = 14) =>
        FromPoints(CorkscrewPoints(), gateCount);

    public static Vector3[] CorkscrewPoints(float radius = 55f, float baseHeight = 6f, float climb = 18f,
                                            float radiusWobble = 0.12f, int samples = 28)
    {
        var pts = new Vector3[samples];
        for (int i = 0; i < samples; i++)
        {
            float t = 2f * Mathf.Tau * i / samples;                            // two revolutions
            float r = radius * (1f + radiusWobble * Mathf.Sin(t * 0.5f));      // ring separation
            float h = baseHeight + climb * 0.5f * (1f - Mathf.Cos(t * 0.5f));  // 0 -> climb -> 0
            pts[i] = new Vector3(r * Mathf.Cos(t), h, r * Mathf.Sin(t));
        }
        return pts;
    }

    // Slalom stadium: two long weaving straights joined by semicircle turns, with a gentle altitude
    // roll. The sine weave fades to zero at the leg ends so it blends smoothly into each turn.
    public static Transform3D[] Slalom(int gateCount = 14) =>
        FromPoints(SlalomPoints(), gateCount);

    public static Vector3[] SlalomPoints(float halfLength = 70f, float halfWidth = 40f,
                                         float weave = 14f, int waves = 2,
                                         float baseHeight = 8f, float heightAmp = 3f)
    {
        const int legSamples = 9, arcSamples = 6;
        var pts = new List<Vector3>();

        for (int i = 0; i < legSamples; i++)              // leg 1: -z -> +z along x ~ -halfWidth
        {
            float u = (float)i / (legSamples - 1);
            pts.Add(new Vector3(-halfWidth + weave * Mathf.Sin(Mathf.Tau * waves * u), 0f,
                                -halfLength + 2f * halfLength * u));
        }
        for (int j = 1; j < arcSamples; j++)              // turn at +z (endpoints owned by the legs)
        {
            float a = Mathf.Pi * (1f - (float)j / arcSamples);
            pts.Add(new Vector3(halfWidth * Mathf.Cos(a), 0f, halfLength + halfWidth * Mathf.Sin(a)));
        }
        for (int i = 0; i < legSamples; i++)              // leg 2: +z -> -z along x ~ +halfWidth
        {
            float u = (float)i / (legSamples - 1);
            pts.Add(new Vector3(halfWidth - weave * Mathf.Sin(Mathf.Tau * waves * u), 0f,
                                halfLength - 2f * halfLength * u));
        }
        for (int j = 1; j < arcSamples; j++)              // turn at -z, back to the start
        {
            float a = Mathf.Pi * (float)j / arcSamples;
            pts.Add(new Vector3(halfWidth * Mathf.Cos(a), 0f, -halfLength - halfWidth * Mathf.Sin(a)));
        }

        var arr = pts.ToArray();                          // two full height periods -> seamless wrap
        for (int i = 0; i < arr.Length; i++)
            arr[i].Y = baseHeight + heightAmp * Mathf.Sin(Mathf.Tau * 2f * i / arr.Length);
        return arr;
    }

    // Closed Catmull-Rom through arbitrary 3D points + even arc-length gate placement.
    // The shared back half of every parametric designer above.
    public static Transform3D[] FromPoints(Vector3[] pts, int gateCount) =>
        PlaceGates(ClosedCurveThrough(pts), gateCount);

    private static Curve3D ClosedCurveThrough(Vector3[] pts)
    {
        int n = pts.Length;
        var curve = new Curve3D { UpVectorEnabled = true };
        for (int i = 0; i < n; i++)
        {
            Vector3 p = pts[i];
            p.Y = Mathf.Max(3f, p.Y);                     // same floor clamp as the seeded generator
            Vector3 prev = pts[(i - 1 + n) % n], next = pts[(i + 1) % n];
            Vector3 tangent = (next - prev) / 6f;         // Catmull-Rom -> cubic Bezier handles
            curve.AddPoint(p, -tangent, tangent);
        }
        curve.AddPoint(curve.GetPointPosition(0),
            -(pts[1] - pts[n - 1]) / 6f, (pts[1] - pts[n - 1]) / 6f);   // close the seam
        return curve;
    }

    // convex hull of random points, with each hull edge's midpoint displaced outward, then relaxed.
    private static List<Vector2> GenerateLoop(Random rng, float radius)
    {
        var pts = new List<Vector2>();
        for (int i = 0; i < 14; i++)
            pts.Add(new Vector2(Rand(rng, -radius, radius), Rand(rng, -radius, radius)));

        List<Vector2> hull = ConvexHull(pts);

        // insert a displaced midpoint on every hull edge -> concavities and interest
        var loop = new List<Vector2>();
        for (int i = 0; i < hull.Count; i++)
        {
            Vector2 a = hull[i], b = hull[(i + 1) % hull.Count];
            loop.Add(a);
            Vector2 mid = (a + b) * 0.5f;
            Vector2 outward = mid.Normalized();               // roughly away from centre
            float disp = Rand(rng, -0.15f, 0.35f) * (b - a).Length();
            loop.Add(mid + outward * disp);
        }

        PushApart(loop, minDist: radius * 0.35f, iterations: 3);
        return loop;
    }

    // Andrew's monotone chain convex hull (counter-clockwise).
    private static List<Vector2> ConvexHull(List<Vector2> pts)
    {
        var p = new List<Vector2>(pts);
        p.Sort((u, v) => u.X != v.X ? u.X.CompareTo(v.X) : u.Y.CompareTo(v.Y));
        int n = p.Count;
        if (n < 3) return p;

        var hull = new List<Vector2>();
        for (int i = 0; i < n; i++)   // lower chain
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], p[i]) <= 0f) hull.RemoveAt(hull.Count - 1);
            hull.Add(p[i]);
        }
        int lower = hull.Count + 1;
        for (int i = n - 2; i >= 0; i--)   // upper chain
        {
            while (hull.Count >= lower && Cross(hull[^2], hull[^1], p[i]) <= 0f) hull.RemoveAt(hull.Count - 1);
            hull.Add(p[i]);
        }
        hull.RemoveAt(hull.Count - 1);   // last point == first
        return hull;
    }

    private static float Cross(Vector2 o, Vector2 a, Vector2 b) =>
        (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    // relax so no two adjacent points are closer than minDist (keeps gates from bunching)
    private static void PushApart(List<Vector2> pts, float minDist, int iterations)
    {
        float min2 = minDist * minDist;
        for (int it = 0; it < iterations; it++)
            for (int i = 0; i < pts.Count; i++)
                for (int j = i + 1; j < pts.Count; j++)
                {
                    Vector2 d = pts[j] - pts[i];
                    float dist2 = d.LengthSquared();
                    if (dist2 > 1e-4f && dist2 < min2)
                    {
                        float dist = Mathf.Sqrt(dist2);
                        Vector2 push = d / dist * ((minDist - dist) * 0.5f);
                        pts[i] -= push;
                        pts[j] += push;
                    }
                }
    }

    // closed Catmull-Rom through the (x,z) points, with a smooth sinusoidal height profile.
    private static Curve3D BuildClosedCurve(List<Vector2> shape, Random rng, float baseH, float amp)
    {
        int n = shape.Count;
        var pts = new Vector3[n];
        float phase = Rand(rng, 0f, Mathf.Tau);
        int harmonics = rng.Next(1, 3);   // 1 or 2 humps around the loop
        for (int i = 0; i < n; i++)
        {
            float t = (float)i / n;
            float h = baseH + amp * Mathf.Sin(Mathf.Tau * harmonics * t + phase);
            pts[i] = new Vector3(shape[i].X, h, shape[i].Y);
        }
        return ClosedCurveThrough(pts);
    }

    // sample the baked curve at even arc-length; orient each gate to the tangent + baked up-vector.
    private static Transform3D[] PlaceGates(Curve3D curve, int gateCount)
    {
        float len = curve.GetBakedLength();
        var poses = new Transform3D[gateCount];
        const float eps = 0.5f;
        for (int i = 0; i < gateCount; i++)
        {
            float d = len * i / gateCount;
            Vector3 pos = curve.SampleBaked(d);
            Vector3 ahead = curve.SampleBaked(Mathf.PosMod(d + eps, len));
            Vector3 fwd = (ahead - pos);
            if (fwd.LengthSquared() < 1e-6f) fwd = Vector3.Forward;
            fwd = fwd.Normalized();
            Vector3 up = curve.SampleBakedUpVector(d).Normalized();
            Vector3 right = up.Cross(fwd).Normalized();
            if (right.LengthSquared() < 1e-6f) right = Vector3.Right;
            up = fwd.Cross(right).Normalized();
            poses[i] = new Transform3D(new Basis(right, up, fwd), pos);
        }
        return poses;
    }

    private static float Rand(Random rng, float lo, float hi) => lo + (float)rng.NextDouble() * (hi - lo);
}
