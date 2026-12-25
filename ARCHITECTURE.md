# GameShelf 2.6.1 architecture

## UI and orchestration

GameShelf.App is a WPF host. App.xaml.cs builds the service container, enforces a single instance and activates the main window. MainViewModel holds the current library and navigation. The partial files split out library preferences, launch, session events, playtime, recommendations, journal, gallery and saves. They share the same instance and dispatcher. This is an incremental separation. Further extraction can move domain work behind injected services.

SettingsView filters section headings and labels. LibraryTools manages layout, health, profiles and transfer. GameDetailsPanel retains the action header when changing tabs. A library row identifies one installation. Matching display titles can share a cover without collapsing their database identities. User choices and progress are stored as LibraryPreferences per profile. LibraryHealth runs file and snapshot checks on demand.

The initial home session cache covers 180 days. Statistics and game details query history separately. SqliteGameRepository selects one latest note per game. Settings changes compare the scan and search options before refreshing watchers or rebuilding search. The virtualized cover panel remains in place.

## Launch lifecycle

GameDiscoveryOrchestrator resolves provider identities before heuristics. Launch preflight checks for duplicate starts, missing targets and busy saves. The pre-launch snapshot and GameRitualService run after those checks. Focus Sweep has a per-app allowlist in addition to existing protection rules.

GameLauncherService distinguishes a pending URI from a running process. A confirmed process starts tracking and presence. A missing process produces a timeout event. MainViewModel.Sessions handles cleanup. WindowTrayService verifies tray availability before hiding. External tracking excludes pending and running games. Matching is heuristic for multi-process store clients.

## Mods, updates and controllers

ModManagerService keeps each mod in a store under mods, keyed by the installation folder and shared by all profiles. mods.json records the plan before the first game file changes, so an interrupted switch can be reversed. Originals are copied and hashed before replacement. When a mod is turned off, checksums decide whether a file is restored, removed or left alone. Paths that leave the game folder, linked folders and shared Windows folders are refused.

UpdateService reads the public GitHub release list at most once a day and compares versions. It opens the release page in the browser and never downloads a build. Its state is one settings row, separate from AppSettings.

XInputControllerService polls four XInput slots and one PlayStation slot while the window is in front and no game is running. PlayStationControllerReader reads HID input reports, writes nothing to the device and closes it when polling stops.

## Persistence and recovery

Default uses %LOCALAPPDATA%\GameShelf. Other profiles use profiles\NAME below that root. active-profile.txt is replaced before relaunch. Each profile has a SQLite database, media, log directory and default vault. SettingsService protects the Steam Web API key through Windows DPAPI for the current user. It migrates the legacy settings field on load. Old independent copies of a database may retain the legacy key. Library transfer only copies the LibraryPreferences settings row.

SaveVaultService hashes relative paths and file bytes, creates a temporary ZIP, rereads it and compares the source manifest before publishing. Unchanged backups require a verified previous archive. Retention excludes pinned and pre-restore copies. A snapshot is limited to 2 GiB of source files. Linked folders and overlapping vault and save trees are refused.

Restore validates the selected game, file count, archive size, paths and checksums, stages files next to the live directory, saves existing data, and checks the live manifest before replacement. Extra live files are preserved. pending-restore.json tracks staged replacements. Startup attempts rollback for interrupted restores. Keep the journal and sibling .gameshelf-restore-* folder intact if recovery reports an error. Legacy snapshots lack the new content checksums. Back up current files independently before using legacy data.

LibraryTransfer writes explicit tables as JSON plus assets. Import initializes a fresh database, validates field names, binds parameters, applies folder mappings and rechecks included snapshots. It then publishes the new profile directory. No SQL from an archive is run. Transfer has size limits and assumes trusted user-created input. A missing required attachment stops export. Backups without verifiable integrity are left out.

## Verification

GameShelf.Tests uses disposable profiles and an STA dispatcher for WPF. GameShelf.TestGame is a time-limited child process for real launch and external tracking checks. Tests simulate store process discovery and shell notifications where deterministic state transitions are needed. Windows global hotkeys and foreground focus remain environment-dependent checks.
