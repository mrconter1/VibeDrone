using System;
using System.Collections.Generic;
using Godot;

// LAN multiplayer singleton (autoload at /root/Net, stable path so RPCs resolve on every peer).
// Owns the ENet peer and the lobby state, and is the single host for all lobby/match RPCs. Dormant
// (Offline) until the player hosts or joins, so the entire single-player path is unaffected - every
// multiplayer code path elsewhere is gated behind Net.I.Active.
//
// Topology: a star. The host (peer id 1) is authoritative for the lobby; clients send their
// name/ready to the host, and the host broadcasts a full LobbySnapshot that everyone applies. Match
// start and (later) battle/race authority also live on the host.
public partial class Net : Node
{
    public static Net I { get; private set; } = null!;

    public enum NetMode { Offline, Host, Client }
    public NetMode Mode { get; private set; } = NetMode.Offline;
    public bool Active => Mode != NetMode.Offline;
    public bool IsHost => Mode == NetMode.Host;
    public long SelfId => Multiplayer.GetUniqueId();

    public const int DefaultPort = 24545;
    public const int MaxPlayers = 4;

    public sealed class PlayerInfo
    {
        public long Id;
        public string Name = "";
        public bool Ready;
    }

    // Lobby state: authoritative on the host, mirrored on clients from each LobbySnapshot.
    public readonly Dictionary<long, PlayerInfo> Players = new();
    public string LevelId = "";
    public int ModeSel;            // 0 Race, 1 Free Fly, 2 Battle
    public bool MatchStarted;

    // Events the UI + game subscribe to (all fired on the main thread - ENet is polled there).
    public event Action? LobbyChanged;             // player list / ready / map / mode changed
    public event Action? Connected;                // client: handshake done, open the lobby
    public event Action<string, int>? MatchStarting;   // (levelId, modeSel) -> build the game
    public event Action<long>? PeerLeft;           // a peer disconnected mid-session
    public event Action<string>? Disconnected;     // connection failed / host went away (reason)
    // (sender id, pos, rot, vel, firing) - a remote peer's per-tick drone pose (Godot world frame)
    public event Action<long, Vector3, Quaternion, Vector3, bool>? DroneStateReceived;

    // Battle mode: host-authoritative scoring, mirrored on every peer for the HUD.
    public readonly BattleState Battle = new();
    public event Action? BattleChanged;      // score/health changed -> refresh HUD
    public event Action? LocalDied;          // this peer was killed -> self-respawn
    public event Action<long>? MatchWon;     // someone reached the kill target (winner id)

    // Race mode: each peer broadcasts its own progress; everyone mirrors it for the standings panel.
    public readonly Dictionary<long, (int lap, int gate, float best)> Standings = new();
    public event Action? RaceChanged;

    private string _pendingName = "Player";

    public override void _Ready()
    {
        I = this;
        ProcessMode = ProcessModeEnum.Always;
    }

    // ---- transport ------------------------------------------------------------------------------

    public Error Host(string name, int port = DefaultPort)
    {
        var peer = new ENetMultiplayerPeer();
        Error e = peer.CreateServer(port, MaxPlayers);
        if (e != Error.Ok) return e;
        Multiplayer.MultiplayerPeer = peer;
        Mode = NetMode.Host;
        Players.Clear();
        Players[1] = new PlayerInfo { Id = 1, Name = name };   // the host is always peer id 1
        WireSignals();
        LobbyChanged?.Invoke();
        return Error.Ok;
    }

    public Error Join(string address, string name, int port = DefaultPort)
    {
        var peer = new ENetMultiplayerPeer();
        Error e = peer.CreateClient(address, port);
        if (e != Error.Ok) return e;
        Multiplayer.MultiplayerPeer = peer;
        Mode = NetMode.Client;
        _pendingName = name;
        WireSignals();
        return Error.Ok;   // the lobby opens once Connected fires (OnConnectedToServer)
    }

    // Tear everything down and return to Offline (used on leave, disconnect, or failure).
    public void Leave()
    {
        if (Mode == NetMode.Offline) return;
        UnwireSignals();
        Multiplayer.MultiplayerPeer?.Close();
        Multiplayer.MultiplayerPeer = null;
        Mode = NetMode.Offline;
        Players.Clear();
        LevelId = "";
        ModeSel = 0;
        MatchStarted = false;
    }

    private void WireSignals()
    {
        Multiplayer.PeerConnected += OnPeerConnected;
        Multiplayer.PeerDisconnected += OnPeerDisconnected;
        Multiplayer.ConnectedToServer += OnConnectedToServer;
        Multiplayer.ConnectionFailed += OnConnectionFailed;
        Multiplayer.ServerDisconnected += OnServerDisconnected;
    }

    private void UnwireSignals()
    {
        Multiplayer.PeerConnected -= OnPeerConnected;
        Multiplayer.PeerDisconnected -= OnPeerDisconnected;
        Multiplayer.ConnectedToServer -= OnConnectedToServer;
        Multiplayer.ConnectionFailed -= OnConnectionFailed;
        Multiplayer.ServerDisconnected -= OnServerDisconnected;
    }

    private void OnPeerConnected(long id)
    {
        // Host waits for the joiner's RegisterPlayer before adding them to the lobby (we need a name).
    }

    private void OnPeerDisconnected(long id)
    {
        if (IsHost && Players.Remove(id))
            BroadcastLobby();
        PeerLeft?.Invoke(id);
    }

    private void OnConnectedToServer()
    {
        RpcId(1, MethodName.RegisterPlayer, _pendingName);
        Connected?.Invoke();
    }

    private void OnConnectionFailed()
    {
        Leave();
        Disconnected?.Invoke("Could not reach host.");
    }

    private void OnServerDisconnected()
    {
        Leave();
        Disconnected?.Invoke("Host disconnected.");
    }

    // ---- lobby RPCs -----------------------------------------------------------------------------

    // Client -> host: announce my name on connect. Host records me and rebroadcasts the lobby.
    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = false, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    public void RegisterPlayer(string name)
    {
        if (!IsHost) return;
        long sender = Multiplayer.GetRemoteSenderId();
        Players[sender] = new PlayerInfo { Id = sender, Name = name };
        BroadcastLobby();
    }

    // Client -> host: toggle my ready flag.
    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = false, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    public void SetReadyRpc(bool ready)
    {
        if (!IsHost) return;
        long sender = Multiplayer.GetRemoteSenderId();
        if (Players.TryGetValue(sender, out var p)) { p.Ready = ready; BroadcastLobby(); }
    }

    // Host -> everyone: the authoritative lobby snapshot. Parallel arrays because C# structs/dicts do
    // not marshal over RPC; ready is int (0/1) since there is no packed bool array.
    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    public void LobbySnapshot(long[] ids, string[] names, int[] ready, string levelId, int modeSel)
    {
        Players.Clear();
        for (int i = 0; i < ids.Length; i++)
            Players[ids[i]] = new PlayerInfo { Id = ids[i], Name = names[i], Ready = ready[i] != 0 };
        LevelId = levelId;
        ModeSel = modeSel;
        LobbyChanged?.Invoke();
    }

    // Host -> everyone: begin the match. Everyone loads the map by id and builds the game.
    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    public void StartMatch(string levelId, int modeSel)
    {
        LevelId = levelId;
        ModeSel = modeSel;
        MatchStarted = true;
        Battle.Reset();
        Standings.Clear();
        MatchStarting?.Invoke(levelId, modeSel);
    }

    // ---- per-tick drone state (client-authoritative over own drone) ------------------------------

    // Broadcast my drone's current pose to every other peer. Unreliable-ordered: a dropped packet is
    // superseded by the next one ~33 ms later, and ordering means we never apply a stale pose.
    public void SendDroneState(Vector3 pos, Quaternion rot, Vector3 vel, bool firing)
    {
        if (Active) Rpc(MethodName.DroneState, pos, rot, vel, firing);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = false, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    public void DroneState(Vector3 pos, Quaternion rot, Vector3 vel, bool firing)
    {
        DroneStateReceived?.Invoke(Multiplayer.GetRemoteSenderId(), pos, rot, vel, firing);
    }

    // ---- battle: hit reporting + scoring --------------------------------------------------------

    // Shooter side: my local ball struck the drone of `target`. Host applies it directly; clients send
    // it to the host to arbitrate.
    public void ReportLocalHit(long target)
    {
        if (IsHost) HostApplyHit(SelfId, target);
        else RpcId(1, MethodName.ReportHit, target);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = false, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    public void ReportHit(long target)
    {
        if (IsHost) HostApplyHit(Multiplayer.GetRemoteSenderId(), target);
    }

    private void HostApplyHit(long shooter, long target)
    {
        if (shooter == target) return;
        bool killed = Battle.ApplyHit(shooter, target);
        if (killed) Battle.Respawn(target);   // back to full health for the respawn
        Rpc(MethodName.HitConfirmed, shooter, target,
            Battle.HealthOf(target), Battle.KillsOf(shooter), Battle.DeathsOf(target), killed);
        if (killed && Battle.KillsOf(shooter) >= BattleState.KillTarget)
            Rpc(MethodName.MatchOver, shooter);
    }

    // Host -> everyone: absolute post-hit numbers (no drift). The killed peer self-respawns.
    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    public void HitConfirmed(long shooter, long target, int targetHp, int shooterKills, int targetDeaths, bool killed)
    {
        Battle.Set(target, targetHp, Battle.KillsOf(target), targetDeaths);
        Battle.Set(shooter, Battle.HealthOf(shooter), shooterKills, Battle.DeathsOf(shooter));
        BattleChanged?.Invoke();
        if (killed && target == SelfId) LocalDied?.Invoke();
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    public void MatchOver(long winnerId)
    {
        MatchWon?.Invoke(winnerId);
    }

    // ---- race: progress broadcast for the standings panel ---------------------------------------

    public void SendRaceProgress(int lap, int gate, float best)
    {
        if (Active) Rpc(MethodName.RaceProgress, SelfId, lap, gate, best);
    }

    // id is passed explicitly (not GetRemoteSenderId) so CallLocal stores the sender's own entry too -
    // every peer, including self, lands in one dict the HUD reads uniformly.
    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    public void RaceProgress(long id, int lap, int gate, float best)
    {
        Standings[id] = (lap, gate, best);
        RaceChanged?.Invoke();
    }

    // ---- host-side helpers (called locally by the lobby UI) -------------------------------------

    // Host sets the chosen map/mode and rebroadcasts so joiners preview the same thing.
    public void SetLobbyConfig(string levelId, int modeSel)
    {
        if (!IsHost) return;
        LevelId = levelId;
        ModeSel = modeSel;
        BroadcastLobby();
    }

    // Toggle my own ready flag (host toggles locally; client sends to host).
    public void ToggleReady()
    {
        if (IsHost)
        {
            if (Players.TryGetValue(1, out var p)) { p.Ready = !p.Ready; BroadcastLobby(); }
        }
        else
        {
            bool cur = Players.TryGetValue(SelfId, out var p) && p.Ready;
            RpcId(1, MethodName.SetReadyRpc, !cur);
        }
    }

    // Host only: launch the match for everyone.
    public void BeginMatch()
    {
        if (IsHost) Rpc(MethodName.StartMatch, LevelId, ModeSel);
    }

    private void BroadcastLobby()
    {
        if (!IsHost) return;
        int n = Players.Count;
        var ids = new long[n];
        var names = new string[n];
        var ready = new int[n];
        int i = 0;
        foreach (var p in Players.Values)
        {
            ids[i] = p.Id; names[i] = p.Name; ready[i] = p.Ready ? 1 : 0; i++;
        }
        Rpc(MethodName.LobbySnapshot, ids, names, ready, LevelId, ModeSel);
    }
}
