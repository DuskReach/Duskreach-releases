# Duskreach

<p align="center"><img src="branding/duskreach-icon-1024.png" width="160" alt="Duskreach"></p>

A dark fantasy action RPG. This repository holds the game's public builds and its launcher. The source code is private.

## Playing

1. Get the starter folder from cODY, or download `DuskreachLauncher.exe` from the [latest release](https://github.com/DuskReach/Duskreach-releases/releases/latest) into an empty folder. You need about 12 GB free.
2. Double-click `DuskreachLauncher.exe`. If Windows says "Windows protected your PC", click **More info**, then **Run anyway**.
3. The first start downloads the game (about 2.3 GB). After that, every start checks for an update, downloads only the parts that changed, shows the patch notes and starts the game.

Already have the old `Duskreach` folder from the playtest zip? Put the launcher into that folder. It reuses the files you have.

Your saves are kept in `%APPDATA%\Duskreach-Playtest`, and the launcher never touches them.

## How updates work

Each release has a `manifest.txt` that lists every game file and the chunks it's made of. Chunks are cut by content (a rolling hash), so a change to the game only changes the chunks around it. New chunks are gzipped into `pack-NN.bin` files. The launcher fetches only the chunks it's missing, using HTTP range requests, and copies the rest from the files you already have. It checks every chunk and every file against SHA-256, swaps the files in, then starts the game. If it can't reach GitHub, it starts the installed game as it is.

Older releases must stay up, because newer manifests point at chunks stored in them.

## For the developer

- `launcher/DuskreachLauncher.cs` is the launcher. Build it with the C# compiler that ships with Windows:
  `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /optimize+ /target:winexe /platform:x64 /win32icon:branding\duskreach.ico /out:launcher\DuskreachLauncher.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll launcher\DuskreachLauncher.cs`
- `publish_release.py --notes notes.md` publishes an exported build as a new release. It checks the build for secrets, uploads only new chunks and publishes the release with the patch notes.
- `publish_release.py --kit` builds the private starter zip for friends.
