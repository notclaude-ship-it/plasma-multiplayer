# Plasma Multiplayer

BepInEx 5 plugin adding multiplayer (Steam lobby, protocol 18) to the game Plasma.
Also includes the DEBUG button and the loading screen background fix.

## Build

    dotnet build -c Release -p:Original=<original Plasma_Data/Managed> -p:Core=<BepInEx/core>

Tests of the network logic (no game needed): `dotnet run --project tests`

## Install

BepInEx 5 (x64) and the original `Assembly-CSharp.dll`, then copy `PlasmaMultiplayer.dll` into `BepInEx/plugins`. Every player needs the same protocol.

## In game

Pause menu > MULTIPLAYER: server list, lobby creation (player limit, password, public / hidden / friends only) and join by code, proximity voice on or off (the host can change it at any time). Enter opens the chat. Hold V to talk (voice settings are in the game Settings window).
F9 host, F10 invite, F11 leave, hold the key below Escape for the player list.
The guest must be in a world before joining. Launch option: `-mphost`.
