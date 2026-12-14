# VibeDrone

An FPV drone racing sim for Windows, built in Godot 4 with C# and its own flight model instead of the engine's physics.

The flight model (`godot/FlightModel.cs`) is a compact grey-box model fitted from flight logs: acro-style rate curves, a mixer-aware thrust proxy, and gravity, thrust and drag on a rigid body. It is plain C# on `System.Numerics` with no engine types, so it can be unit-tested without Godot and reused elsewhere. Godot's `RigidBody` is not used for the drone; the model is authoritative and the game only applies the resulting transform.

**Site and download:** https://vibedrone.vercel.app

> About the name: the game is called VibeDrone (logo, launcher, installer, site). The code started
> out as OpenDrone, and that name is still used internally: the Godot project, the C# namespace,
> the game executable `OpenDrone.exe` and the save-data folder.

## Status

- Latest release: [v0.3.0](https://github.com/mrconter1/VibeDrone/releases/latest), published 2026-07-15. Windows only.
- Model fit, as recorded in `godot/FlightModel.cs`: R2 0.94 on linear acceleration and 4.2% position drift after 0.5 s. The flight logs and the fitting scripts are not part of this repository.
- 90 unit tests cover the engine-independent logic (flight model, race rules, collision bounce, level format, track builder, edit history).

## What is in the game

- **Race mode**: gate-to-gate laps against the clock, with last and best times, a ranked lap board per level and a ghost of your fastest lap.
- **Free Fly mode**: no clock and no gates to clear.
- **Five built-in levels**: Circuit, Big Oval, Technical, Serpentine and Maelstrom. The last two are generated from a seed and have gates that climb, roll and pitch with the track.
- **Level editor**: create your own levels or edit the built-in ones. Place, move, rotate, resize, recolour and clone gates and rocks, with undo and redo. Levels are saved as JSON.
- **Replay**: watch your best lap from a chase camera.
- **Procedural motor sound**: four detuned oscillators that follow thrust, no sound files. A sound-test menu lets you pick a variant and shape the tone.
- **Launcher with auto-update**: the installer sets up a small launcher that downloads the latest game build from GitHub Releases, verifies its SHA-256 checksum and keeps it up to date. The game also shows a badge in the menu when a newer release exists.

## Install (players)

1. Download the installer `VibeDrone-Setup-v<version>.exe` from the [latest release](https://github.com/mrconter1/VibeDrone/releases/latest) and run it. It installs the launcher.
2. Start VibeDrone from the Start menu. The launcher downloads the game and keeps it updated.
3. Without the launcher: download `OpenDrone-v<version>-windows.zip` from the same release, extract it and run `OpenDrone.exe`. You then update manually.

An FPV radio transmitter or gamepad gives the intended feel. Keyboard also works.

## Controls

| Action | Keys |
|---|---|
| Throttle | W / S, or gamepad |
| Roll | Left / Right, or gamepad |
| Pitch | Up / Down, or gamepad |
| Yaw | Q / C, or gamepad |
| Restart race | R |
| Pause menu | Esc |
| Controls help | H |
| Edit mode | E |
| Sound test | M |

In edit mode you fly freely with WASD and the mouse. C carries the object you aim at, G adds a rock, T adds a gate, K clones, V recolours, `[` and `]` resize, Del deletes, and Ctrl+Z / Ctrl+Y undo and redo.

## Run from source

You need the **Godot 4.3 .NET edition** and the **.NET 8 SDK**. The scripts look for `Godot_v*_mono_win64.exe` under `%USERPROFILE%\tools\godot` (and `StartGame.ps1` also under Downloads); otherwise pass the path with `-Godot`.

```powershell
.\StartGame.ps1           # build the C# and run from source (Debug)
.\StartGame.ps1 -Editor   # open the Godot editor instead
.\StartRelease.ps1        # export an optimized standalone build to build\ and run it
.\StartDebug.ps1          # dev loop: R in game rebuilds and relaunches on the same level
```

`fly.cmd` is a wrapper around `StartGame.ps1`. `StartRelease.ps1` downloads the Godot export templates on first use (about 1 GB, one time).

Run the unit tests (no Godot runtime needed):

```powershell
dotnet test tests\OpenDrone.Tests.csproj
```

## Releases

Pushing a tag `v*` runs `.github/workflows/release.yml`. It exports the Windows build, zips it with a SHA-256 checksum, publishes the launcher, wraps the launcher in an Inno Setup installer and attaches everything to a GitHub Release.

## Layout

| Path | What |
|---|---|
| `godot/` | the game: Godot project and C# source |
| `godot/FlightModel.cs` | the portable flight model (pure `System.Numerics`) |
| `godot/DroneController.cs` | input, integration, camera and game loop around the model |
| `godot/RaceLogic.cs`, `godot/RaceState.cs`, `godot/LapRecorder.cs` | race rules, lap board and ghost |
| `godot/Level.cs`, `godot/LevelStore.cs`, `godot/TrackBuilder.cs` | level data, the built-in levels, gate placement along a track |
| `godot/EditController.cs` | the level editor |
| `godot/MotorAudio.cs`, `godot/SoundMenu.cs` | procedural motor sound and the sound-test menu |
| `tests/` | xUnit tests for the engine-independent code |
| `launcher/` | the Avalonia launcher that installs and updates the game |
| `installer/` | Inno Setup script for the launcher installer |
| `web/` | the Astro landing page (https://vibedrone.vercel.app) |
| `.github/workflows/release.yml` | the release build |

`godot/README.md` has notes on the Godot project itself, including the coordinate conventions.
