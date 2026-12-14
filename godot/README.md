# VibeDrone: the Godot project

This folder is the game itself: a Godot 4.3 (.NET edition) project with its C# source. The
project and its assembly are still named OpenDrone, the name the code started out with.

How to install the game, run it from source, the controls and the file layout are in the
[root README](../README.md). The notes below are only about the Godot project.

## Flight model
The physics is `FlightModel.cs`, a pure C# (`System.Numerics`) module with its fitted
constants at the top of the file. `DroneController.cs` runs it each physics tick and applies
the resulting transform. Godot's RigidBody is not used for the drone: the model is
authoritative.

## Opening the project
Run `..\StartGame.ps1 -Editor`, or open this folder in the Godot 4.3 .NET editor (it reads
`project.godot`). The .NET 8 SDK is needed to build the C#.

## Renderer
On Windows the project defaults to the D3D12 backend (`project.godot`), because of a Vulkan
startup crash seen on an integrated AMD GPU. `StartGame.ps1` retries once on Vulkan if D3D12
fails at startup.

## Coordinate note
The model uses Y up, body +Z forward and +X right. Godot is right-handed with -Z forward, so
the camera is yawed 180 degrees (`DroneController.cs`) and each stick has a sign
(`SignRoll`, `SignPitch`, `SignYaw`, `SignThrottle` in `FlightInput.cs`). The camera uptilt is
set in the game, under Settings > Drone.
