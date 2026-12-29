# Plasma Multiplayer

BepInEx 5 plugin adding multiplayer (Steam lobby, protocol 10) to the game Plasma.
Also includes the DEBUG button and the loading screen background fix.

## Build

    dotnet build -c Release -p:Original=<original Plasma_Data/Managed> -p:Core=<BepInEx/core>

## Install

BepInEx 5 (x64) and the original `Assembly-CSharp.dll`, then copy `PlasmaMultiplayer.dll` into `BepInEx/plugins`.

## In game

F9 host, F10 invite, F11 leave, hold the key below Escape for the player list.
The guest must be in a world before joining. Launch option: `-mphost`.
