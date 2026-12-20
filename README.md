<p align="center">
  <img src="docs/images/gameshelf.png" width="88" height="88" alt="">
</p>
<h1 align="center">GameShelf</h1>
<p align="center"><strong>A Windows game launcher that remembers where you left off.</strong></p>
<p align="center">
  <a href="https://github.com/sadekeladawy/GameShelf/releases/download/v2.5.0-preview.1/GameShelf-2.5.0-win-x64.zip"><strong>Download for Windows x64</strong></a> &nbsp; · &nbsp;
  <a href="https://github.com/sadekeladawy/GameShelf/releases/tag/v2.5.0-preview.1">Release notes</a> &nbsp; · &nbsp;
  <a href="docs/guide.md">Player guide</a> &nbsp; · &nbsp;
  <a href="docs/build.md">Build from source</a>
</p>

Have 40 minutes to play? Pick a time, see which games fit, and read the last note you left yourself before pressing **Play**. GameShelf brings games from Steam, Epic, GOG and local folders into one library on your PC.

![GameShelf Home showing a 40-minute time option, the last journal note and a row of recent games](docs/images/home.png)

## Get started

1. Download the [2.5.0 preview for Windows x64](https://github.com/sadekeladawy/GameShelf/releases/download/v2.5.0-preview.1/GameShelf-2.5.0-win-x64.zip). The ZIP is about 63 MiB and includes the .NET desktop runtime. [Verify the SHA-256 checksum](docs/SHA256SUMS.txt).
2. Extract the **entire ZIP** into a new folder and open `GameShelf.exe`. This preview is unsigned.
3. Let GameShelf scan your library. Open **Settings → Library health** to review missing games, covers or backups.
4. Open a game and choose **Play via**. If you own two copies, you can pick the store or executable for each one.

> [!IMPORTANT]
> **Upgrading?** Quit GameShelf from the tray first. Back up `%LOCALAPPDATA%\GameShelf` and any custom Save Vault folder. The Default profile opens your existing library and can migrate its settings.

## One shelf, several ways to play

| Find your next game | Pick up an old save |
| --- | --- |
| [![Library showing a collection row and status filters](docs/images/library.png)](docs/images/library.png) | [![Game details with Overview, Journal, Saves and Launch](docs/images/details.png)](docs/images/details.png) |
| Combine collections with **Never played**, **Installed** or **Recently played**. Try **Strict time limit** to hide sessions estimated above your budget. | Record a milestone, add a screenshot or leave a note like “Get the key before going upstairs.” Your latest note appears on Home. |

- **Quick Launch** — Press <kbd>Ctrl</kbd> + <kbd>Alt</kbd> + <kbd>G</kbd> and type a title, `#collection` or `30m`. Press <kbd>Enter</kbd> to play.
- **Couch Mode** — Press <kbd>Ctrl</kbd> + <kbd>Alt</kbd> + <kbd>C</kbd> for a full-screen library with controller navigation.
- **Save Vault** — Select a game’s save folder and create a snapshot. GameShelf checks new archives against the original files and backs up existing saves before a restore.
- **Library transfer** — Move collections, play history, notes, artwork and optional verified snapshots. Preview missing folders and remap paths on the new PC.

<details>
<summary><strong>See Quick Launch, Save Vault and library tools</strong></summary>

### Launch from the keyboard

![Quick Launch with recent games and keyboard shortcuts](docs/images/quick-launch.png)

### Review your snapshots

![Saves tab with Save Vault controls](docs/images/vault.png)

| Library health | Transfer library |
| --- | --- |
| ![An installation that needs an executable choice](docs/images/health.png) | ![Transfer options including verified snapshots](docs/images/transfer.png) |

</details>

## Where your data goes

Your library lives in SQLite under `%LOCALAPPDATA%\GameShelf`. GameShelf can look up artwork and game information online. Local profiles keep separate library records but share installed games and their live save folders.

Keep independent copies of important saves. Only import trusted `.gshelf` files. They can contain private notes, screenshots, save data, file paths and launch arguments. [Read the transfer guide](docs/guide.md#move-to-another-pc).

## Preview status

The [Windows test report](docs/verification.md) covers backup recovery, store handoffs, library transfer and desktop integration. Windows denied global hotkey registration in the test environment. If a shortcut fails, open the main window to launch your game.

[Report a bug](https://github.com/sadekeladawy/GameShelf/issues/new?template=bug_report.yml) · [Suggest a feature](https://github.com/sadekeladawy/GameShelf/issues/new?template=feature_request.md) · [See what changed](CHANGELOG.md)

## For developers

GameShelf uses **C#**, **WPF**, **.NET 10** and **SQLite**. On Windows with the .NET 10 SDK installed, run these commands from the repository root.

```powershell
dotnet restore GameShelf.sln
dotnet run --project src/GameShelf.App -c Release
```

[Build and test](docs/build.md) · [Architecture](ARCHITECTURE.md) · [Contributing](CONTRIBUTING.md) · [Optional artwork proxy](tools/artwork-proxy/README.md)

Screenshots use a sample library and placeholder covers. Games and store clients are installed separately.
