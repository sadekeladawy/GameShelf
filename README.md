<p align="center">
  <img src="docs/images/gameshelf.png" width="96" height="96" alt="">
</p>

<h1 align="center">GameShelf</h1>

<p align="center">
  <strong>All your PC games on one shelf, with a note about where you left off.</strong><br>
  Free and open source, for Windows.
</p>

<p align="center">
  <a href="https://github.com/sadekeladawy/GameShelf/releases/latest/download/GameShelf-Setup.exe"><img src="https://img.shields.io/badge/Download_for_Windows-GameShelf--Setup.exe-FF8A5C?style=for-the-badge&labelColor=2A1710" alt="Download GameShelf-Setup.exe for Windows" height="44"></a>
</p>

<p align="center">
  <a href="https://github.com/sadekeladawy/GameShelf/releases/latest">What's new in 2.6</a> &nbsp;·&nbsp;
  <a href="docs/guide.md">Player guide</a> &nbsp;·&nbsp;
  <a href="https://github.com/sadekeladawy/GameShelf/issues/new/choose">Report a problem</a> &nbsp;·&nbsp;
  <a href="LICENSE">MIT license</a>
</p>

![GameShelf Home: the last game you played, your note about what to do next, and a Play button](docs/images/hero.webp)

GameShelf finds the games you installed from **Steam, Epic, GOG** and ordinary folders, and puts them in one library. When you stop playing, leave yourself a line like *"Get the key from the innkeeper before going upstairs."* Next time, it is waiting on Home, right above **Play**.

## Install

1. **[Download GameShelf-Setup.exe](https://github.com/sadekeladawy/GameShelf/releases/latest/download/GameShelf-Setup.exe)** (about 46 MB, 64-bit Windows 10 or 11).
2. Open it and follow the steps. You don't need an administrator account or anything else installed.
3. Let GameShelf scan your PC, then pick a game.

> [!NOTE]
> The app is not signed yet, so Windows may show a blue SmartScreen warning. If you downloaded the file from this page, choose **More info → Run anyway**. Every release lists its SHA-256 checksums.

## What it does

### One library for every store

Sort games into your own collections, then narrow them down to installed, recently played or never played.

![The library with twelve game covers, collections and status filters](docs/images/library.webp)

### Finds a game that fits your evening

Got 40 minutes? Choose a time and a mood, and GameShelf suggests games you can enjoy in one sitting. Can't decide? Press **Surprise me**.

![What fits 40 min: six suggested games with their usual session length](docs/images/time.webp)

### Notes, saves and mods, next to the game

| Journal | Save Vault | Mods <sup>new</sup> |
| :---: | :---: | :---: |
| ![Journal tab with three dated notes](docs/images/panel-journal.webp) | ![Saves tab with three named snapshots and Restore buttons](docs/images/panel-saves.webp) | ![Mods tab with two mods on and one off](docs/images/panel-mods.webp) |
| Write a line when you stop. Add screenshots if you like. | Keep named copies of your save files and go back to any of them. | Add a .zip, switch it on. Switch it off and the original files come back. |

### Couch Mode for the TV

A full-screen library you control with an Xbox, DualShock 4 or DualSense pad, with the right button shapes on screen. Press <kbd>Ctrl</kbd> + <kbd>Alt</kbd> + <kbd>C</kbd>.

![Couch Mode showing a large game picture, a row of covers and PlayStation button prompts](docs/images/couch.webp)

### Quick Launch from anywhere

Press <kbd>Ctrl</kbd> + <kbd>Alt</kbd> + <kbd>G</kbd>, type part of a name and press <kbd>Enter</kbd>. You can also type `#collection` or `30m`.

<p align="center"><img src="docs/images/quick-launch.webp" width="620" alt="Quick Launch listing recent games with their notes and playtime"></p>

### See where your time goes

Playtime by day, streaks, your most played games and how much disk space each one takes.

![Stats page with playtime by day, most played games and time by collection](docs/images/stats.webp)

## Your data stays on your PC

- There is no account. Your library is a database in `%LOCALAPPDATA%\GameShelf`.
- GameShelf goes online to find cover art and game details, and once a day to ask GitHub whether a new version exists. You can turn the update check off in **Settings → Storage & about**.
- Moving to a new PC? Export your library to a file and [import it there](docs/guide.md#move-to-another-pc).

Save Vault is a safety net, not a replacement for your own backups. Only add mods you trust, and check the rules of online games first.

## Build it yourself

GameShelf is written in **C#** with **WPF**, **.NET 10** and **SQLite**. With the .NET 10 SDK on Windows:

```powershell
git clone https://github.com/sadekeladawy/GameShelf.git
cd GameShelf
dotnet run --project src/GameShelf.App -c Release
```

[Build and test](docs/build.md) · [How it is put together](ARCHITECTURE.md) · [Contributing](CONTRIBUTING.md) · [Test report](docs/verification.md) · [Changelog](CHANGELOG.md)

## License

GameShelf is open source under the [MIT license](LICENSE). The libraries it includes keep [their own licenses](installer/Notices).

<sub>The games in these pictures are made up, and their covers were drawn for this page. GameShelf is not affiliated with Steam, Epic Games, GOG, Xbox or PlayStation.</sub>
