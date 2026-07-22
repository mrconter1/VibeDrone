using System.Collections.Generic;

// Battle-mode scoring, kept engine-free and unit-testable (mirrors RaceState's style). The host owns
// the authoritative instance and mutates it via ApplyHit; every peer keeps a mirror updated from the
// host's HitConfirmed broadcasts (absolute values, so mirrors never drift). Missing players default
// to full health / zero score, so the HUD can read any peer id safely.
public sealed class BattleState
{
    public const int MaxHealth = 100;
    public const int HitDamage = 25;
    public const int KillTarget = 10;

    public readonly Dictionary<long, int> Health = new();
    public readonly Dictionary<long, int> Kills = new();
    public readonly Dictionary<long, int> Deaths = new();

    public int HealthOf(long id) => Health.TryGetValue(id, out int h) ? h : MaxHealth;
    public int KillsOf(long id) => Kills.TryGetValue(id, out int k) ? k : 0;
    public int DeathsOf(long id) => Deaths.TryGetValue(id, out int d) ? d : 0;

    public void Ensure(long id)
    {
        if (!Health.ContainsKey(id)) Health[id] = MaxHealth;
        if (!Kills.ContainsKey(id)) Kills[id] = 0;
        if (!Deaths.ContainsKey(id)) Deaths[id] = 0;
    }

    // Host-side: apply one ball hit. Returns true if it was the killing blow.
    public bool ApplyHit(long shooter, long target)
    {
        Ensure(shooter);
        Ensure(target);
        if (Health[target] <= 0) return false;   // already dead, awaiting respawn
        Health[target] -= HitDamage;
        if (Health[target] <= 0)
        {
            Health[target] = 0;
            Kills[shooter]++;
            Deaths[target]++;
            return true;
        }
        return false;
    }

    public void Respawn(long id) { Ensure(id); Health[id] = MaxHealth; }

    // Absolute setters used by clients applying a HitConfirmed broadcast.
    public void Set(long id, int health, int kills, int deaths)
    {
        Health[id] = health;
        Kills[id] = kills;
        Deaths[id] = deaths;
    }

    public void Reset()
    {
        Health.Clear();
        Kills.Clear();
        Deaths.Clear();
    }
}
