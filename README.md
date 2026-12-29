# Plasma Multiplayer

Plugin BepInEx 5 ajoutant le multijoueur (salon Steam, protocole 10) au jeu Plasma.
Contient aussi le bouton DEBUG et le correctif du fond de l'écran de chargement.

## Compiler

    dotnet build -c Release -p:Original=<Plasma_Data/Managed d'origine> -p:Core=<BepInEx/core>

## Installer

BepInEx 5 (x64), `Assembly-CSharp.dll` d'origine, puis copier `PlasmaMultiplayer.dll` dans `BepInEx/plugins`.

## En jeu

F9 héberger, F10 inviter, F11 quitter, maintenir ² pour la liste des joueurs.
L'invité doit être dans un monde avant de rejoindre. Option de lancement : `-mphost`.
