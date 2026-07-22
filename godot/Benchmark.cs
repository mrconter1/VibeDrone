using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using Godot;

// Automated performance benchmark. Flies a fixed, deterministic scripted flight around a level and
// reports the CPU-side cost: achievable frame rate (frame-time distribution) and flight-model
// physics-tick time. Enabled by OPENDRONE_BENCH=1; the run self-quits when the window elapses.
//
// IMPORTANT: under --headless Godot uses the dummy renderer, so this measures SIMULATION + SCRIPT +
// scene-tree cost only. It does NOT measure GPU shading / draw-call cost. If the headless frame rate
// is high yet the game still lags on-screen, the bottleneck is the GPU/render path, which needs a
// windowed profile (run the same benchmark WITHOUT --headless to include it).
//
// Env knobs:
//   OPENDRONE_BENCH=1                 enable
//   OPENDRONE_BENCH_LEVEL=maelstrom   built-in level id to fly
//   OPENDRONE_BENCH_MODE=race|free    game mode (default race)
//   OPENDRONE_BENCH_SECONDS=15        measured window length (seconds)
//   OPENDRONE_BENCH_WARMUP=3          seconds skipped before measuring (JIT + scene warm-up)
//   OPENDRONE_BENCH_FPS=0             cap the loop (0 = uncapped); a cap makes the frame distribution
//                                     reflect vsync-paced play instead of uncapped present-queue stalls
public sealed class Benchmark
{
    public string LevelId { get; }
    public bool Race { get; }
    public bool Done { get; private set; }

    private readonly double _warmupSecs;
    private readonly double _windowSecs;

    private double _wall;                 // wall seconds since the first frame (resets when measuring starts)
    private bool _measuring;
    private float _simClock;              // advances per physics tick; drives the scripted sticks

    private readonly List<double> _frameMs = new(256_000);
    private readonly Stopwatch _phys = new();
    private double _physMsTotal, _physMsMax;
    private long _physTicks;

    // coarse buckets to localize the per-frame cost: the game's own _Process logic vs. "everything
    // else" in a frame (other nodes' _Process + engine idle step + the dummy/real render walk)
    private readonly Stopwatch _proc = new();
    private double _procMsTotal;

    // GPU render time of the main viewport (windowed runs only; ~0 under the headless dummy renderer)
    private bool _rtInit;
    private double _gpuMsTotal, _gpuMsMax;
    private long _gpuSamples;

    // the 3 slowest frames over the whole run, each with WHEN (s into the window) + the drone's altitude
    // at that moment - so we can see whether the worst hitches cluster low (grazing ground) or are one-offs
    private readonly (double ms, double at, float alt)[] _worst3 = { (0, 0, 0), (0, 0, 0), (0, 0, 0) };
    private float _lastAlt;

    // GC pressure over the run: how many collections per generation, and the managed allocation rate.
    // The worst frames coincide with GC pauses, so this is the direct signal for the allocation hunt.
    private int _gc0, _gc1, _gc2;
    private long _allocStart;

    public Benchmark()
    {
        LevelId = Env("OPENDRONE_BENCH_LEVEL", "maelstrom");
        Race = Env("OPENDRONE_BENCH_MODE", "race") != "free";
        _windowSecs = EnvF("OPENDRONE_BENCH_SECONDS", 15.0);
        _warmupSecs = EnvF("OPENDRONE_BENCH_WARMUP", 3.0);
        // Uncapped by default (measure raw throughput). OPENDRONE_BENCH_FPS>0 caps the loop so the frame
        // distribution reflects vsync-paced play instead of the uncapped present-queue stalls a weak GPU
        // hits when the CPU races ahead. NOTE: under a cap the GPU idles between frames and its measured
        // render time inflates from downclocking - read the frame distribution, not gpu_ms, in capped runs.
        Engine.MaxFps = (int)EnvF("OPENDRONE_BENCH_FPS", 0);
        if (DisplayServer.GetName() != "headless")
        {
            // Accurate GPU timing needs vsync OFF: when vsync caps the frame, this iGPU downclocks during
            // the idle wait and each render measures ~2x longer - a power-management artifact, not real cost.
            // Off = full clock = true cost, but the window tears (harmless for a measurement tool; normal
            // gameplay keeps vsync, so it never tears). OPENDRONE_BENCH_VSYNC=mailbox trades accuracy for a
            // tear-free window when you just want to watch.
            bool mailbox = Env("OPENDRONE_BENCH_VSYNC", "off") == "mailbox";
            DisplayServer.WindowSetVsyncMode(mailbox ? DisplayServer.VSyncMode.Mailbox : DisplayServer.VSyncMode.Disabled);
        }
    }

    // A lively, deterministic autopilot: weaving roll + yaw with a pitch bob, plus a SWEPT target
    // altitude so each run samples both the expensive low view (skimming the grazing grid ground - the
    // laggiest case) and high cruising. Throttle is a simple proportional track toward the target; the
    // exact hover point doesn't matter because the sweep keeps it moving. Deterministic (function of sim
    // time + current altitude) so a run stays repeatable for before/after comparisons.
    public Sticks Sticks(float altitude)
    {
        _lastAlt = altitude;
        float t = _simClock;
        float targetY = 3f + 22f * (1f - Mathf.Cos(t * 0.48f));            // ~3 m (ground-skim) .. ~47 m, ~13 s period
        float throttle = Mathf.Clamp(0.5f + 0.05f * (targetY - altitude), 0f, 1f);
        float roll = 0.45f * Mathf.Sin(t * 0.90f);
        float yaw = 0.40f * Mathf.Sin(t * 0.47f + 1.0f);
        float pitch = 0.18f * Mathf.Sin(t * 1.70f);
        return new Sticks(roll, pitch, yaw, throttle);
    }

    public void ProcessBegin() => _proc.Restart();
    public void ProcessEnd() { _proc.Stop(); if (_measuring) _procMsTotal += _proc.Elapsed.TotalMilliseconds; }

    public void PhysicsBegin(double dt) { _simClock += (float)dt; _phys.Restart(); }

    public void PhysicsEnd()
    {
        _phys.Stop();
        if (!_measuring) return;
        double ms = _phys.Elapsed.TotalMilliseconds;
        _physMsTotal += ms; _physTicks++;
        if (ms > _physMsMax) _physMsMax = ms;
    }

    // One rendered frame. delta = Godot's frame time (s). Records it, and ends the run (prints the
    // report + quits the tree) once the measured window closes.
    public void Frame(double delta, SceneTree tree)
    {
        if (Done) return;
        if (!_rtInit)   // enable GPU render-time measurement on the main viewport (near-0 under headless)
        {
            RenderingServer.ViewportSetMeasureRenderTime(tree.Root.GetViewportRid(), true);
            _rtInit = true;
        }
        _wall += delta;
        if (!_measuring)
        {
            if (_wall >= _warmupSecs)
            {
                _measuring = true; _wall = 0;
                _gc0 = GC.CollectionCount(0); _gc1 = GC.CollectionCount(1); _gc2 = GC.CollectionCount(2);
                _allocStart = GC.GetTotalAllocatedBytes(false);
            }
            return;
        }
        double ms = delta * 1000.0;
        _frameMs.Add(ms);
        if (ms > _worst3[2].ms)   // beats the smallest of the current top 3 -> insert + keep descending
        {
            _worst3[2] = (ms, _wall, _lastAlt);
            for (int i = 2; i > 0 && _worst3[i].ms > _worst3[i - 1].ms; i--)
                (_worst3[i - 1], _worst3[i]) = (_worst3[i], _worst3[i - 1]);
        }
        double gpu = RenderingServer.ViewportGetMeasuredRenderTimeGpu(tree.Root.GetViewportRid());
        if (gpu > 0) { _gpuMsTotal += gpu; _gpuSamples++; if (gpu > _gpuMsMax) _gpuMsMax = gpu; }
        if (_wall >= _windowSecs) { Report(); Done = true; tree.Quit(); }
    }

    private void Report()
    {
        int n = _frameMs.Count;
        if (n == 0) { GD.Print("[BENCH] no frames recorded"); return; }
        _frameMs.Sort();
        double sum = 0; foreach (double x in _frameMs) sum += x;
        double avgMs = sum / n;
        double p50 = Pct(0.50), p95 = Pct(0.95), p99 = Pct(0.99);
        double bestMs = _frameMs[0], worstMs = _frameMs[n - 1];
        double physAvgUs = _physTicks > 0 ? _physMsTotal / _physTicks * 1000.0 : 0;
        double physLoad = _wall > 0 ? _physMsTotal / (_wall * 1000.0) * 100.0 : 0;

        GD.Print("\n========== OPENDRONE BENCHMARK ==========");
        GD.Print($"  renderer        : {DisplayServer.GetName()}   (\"headless\" => GPU cost NOT measured)");
        GD.Print($"  level / mode    : {LevelId} / {(Race ? "race" : "free")}");
        GD.Print($"  measured window : {_wall:0.0}s  ({n} frames, {_physTicks} physics ticks)");
        GD.Print( "  --- frame throughput (CPU-side) ---");
        GD.Print($"  avg frame       : {avgMs,7:0.000} ms   ->  {Fps(avgMs),6:0} fps");
        GD.Print($"  median (p50)    : {p50,7:0.000} ms   ->  {Fps(p50),6:0} fps");
        GD.Print($"  p95             : {p95,7:0.000} ms   ->  {Fps(p95),6:0} fps");
        GD.Print($"  p99  (1% low)   : {p99,7:0.000} ms   ->  {Fps(p99),6:0} fps");
        GD.Print($"  best frame      : {bestMs,7:0.000} ms   ->  {Fps(bestMs),6:0} fps");
        GD.Print( "  --- 3 slowest frames (whole run: ms @ time / altitude) ---");
        foreach (var w in _worst3)
            GD.Print($"  {w.ms,7:0.000} ms   @ {w.at,4:0.0}s   {w.alt,5:0.0} m alt");
        GD.Print( "  --- flight-model physics (250 Hz) ---");
        GD.Print($"  avg tick        : {physAvgUs,7:0.0} us/tick");
        GD.Print($"  worst tick      : {_physMsMax * 1000.0,7:0.0} us");
        GD.Print($"  physics CPU load: {physLoad,7:0.0} % of one core");
        double procPer = _procMsTotal / n, physPer = _physMsTotal / n;
        double restPer = avgMs - procPer - physPer;   // other nodes' _Process + engine idle + render walk
        GD.Print( "  --- where the frame goes (avg per frame) ---");
        GD.Print($"  game _Process   : {procPer,7:0.000} ms  ({procPer / avgMs * 100,4:0}%)");
        GD.Print($"  physics (/frame): {physPer,7:0.000} ms  ({physPer / avgMs * 100,4:0}%)");
        GD.Print($"  rest of frame   : {restPer,7:0.000} ms  ({restPer / avgMs * 100,4:0}%)   <- other nodes + engine + render");
        bool gpuMeasured = _gpuSamples > 0;
        double gpuAvg = gpuMeasured ? _gpuMsTotal / _gpuSamples : 0;
        GD.Print( "  --- GPU render time (main viewport) ---");
        if (gpuMeasured)
        {
            GD.Print($"  adapter         : {RenderingServer.GetVideoAdapterName()}");
            GD.Print($"  avg GPU / frame : {gpuAvg,7:0.000} ms");
            GD.Print($"  worst GPU/frame : {_gpuMsMax,7:0.000} ms");
        }
        else GD.Print("  (not measured - headless run. Drop --headless to include GPU cost.)");
        int g0 = GC.CollectionCount(0) - _gc0, g1 = GC.CollectionCount(1) - _gc1, g2 = GC.CollectionCount(2) - _gc2;
        double allocMb = (GC.GetTotalAllocatedBytes(false) - _allocStart) / 1048576.0;
        GD.Print( "  --- GC over the run (spikes = collections) ---");
        GD.Print($"  collections     : gen0 {g0}   gen1 {g1}   gen2 {g2}");
        GD.Print($"  allocated       : {allocMb,7:0.0} MB   ({(_wall > 0 ? allocMb / _wall : 0),6:0.0} MB/s)");
        GD.Print("=========================================\n");

        // machine-readable line for the results store (Benchmark.ps1 -> bench/results.json -> report.html)
        var rec = new Godot.Collections.Dictionary
        {
            { "pass", gpuMeasured ? "gpu" : "cpu" }, { "renderer", DisplayServer.GetName() },
            { "adapter", gpuMeasured ? RenderingServer.GetVideoAdapterName() : "" },
            { "level", LevelId }, { "mode", Race ? "race" : "free" },
            { "seconds", _wall }, { "frames", n }, { "physics_ticks", _physTicks },
            { "avg_ms", avgMs }, { "p50_ms", p50 }, { "p95_ms", p95 }, { "p99_ms", p99 },
            { "worst_ms", worstMs }, { "best_ms", bestMs }, { "fps_avg", Fps(avgMs) }, { "fps_p99", Fps(p99) },
            { "phys_us", physAvgUs }, { "phys_load_pct", physLoad }, { "proc_ms", procPer }, { "rest_ms", restPer },
            { "gpu_ms", gpuAvg }, { "gpu_worst_ms", _gpuMsMax }, { "gpu_measured", gpuMeasured },
            { "gc0", g0 }, { "gc1", g1 }, { "gc2", g2 }, { "alloc_mb_s", _wall > 0 ? allocMb / _wall : 0 },
            { "fps_cap", Engine.MaxFps },
        };
        var worst3 = new Godot.Collections.Array();
        foreach (var w in _worst3)
            worst3.Add(new Godot.Collections.Dictionary { { "ms", w.ms }, { "at", w.at }, { "alt", w.alt } });
        rec["worst3"] = worst3;
        GD.Print("[BENCH_JSON] " + Json.Stringify(rec));
    }

    private double Pct(double q) => _frameMs[Mathf.Clamp((int)(q * (_frameMs.Count - 1)), 0, _frameMs.Count - 1)];
    private static double Fps(double ms) => ms > 0 ? 1000.0 / ms : 0;

    private static string Env(string k, string d) { string v = OS.GetEnvironment(k); return v.Length > 0 ? v : d; }
    private static double EnvF(string k, double d) =>
        double.TryParse(OS.GetEnvironment(k), NumberStyles.Any, CultureInfo.InvariantCulture, out double r) ? r : d;
}
