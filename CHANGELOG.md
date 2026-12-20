# Release notes

## 2.5.0 Preview 1

### Finding a game

- Combine a collection with a status filter. The summary clears both.
- Choose a preferred store or direct executable when two installations share a title.
- Hide longer estimates with **Strict time limit** and reorder Home sections in **Settings → Home layout**.
- Open a game’s journal from the last note on Home. Track completion dates, percentages and milestones in Overview.

### Launching and saving

- Store launches show a pending state while GameShelf waits for a game process. The window stays accessible if the tray icon fails.
- Focus Sweep checks launch targets first and accepts a list of processes it may close.
- Save Vault verifies new snapshots before cleaning up older ones. Staged restores can roll back interrupted file replacements.
- Library health checks installation paths, artwork, Steam download status and the latest configured backup.

### Moving a library

- Create separate profiles on one PC or import a trusted `.gshelf` archive into a new profile.
- Map old paths to new folders and choose whether to include verified snapshots.
- The Windows build includes SQLite 3.55.0. Steam Web API keys use Windows user-scoped protection.

### Preview limitations

- This build is unsigned. Back up existing data before the first launch.
- Global shortcut registration failed in the test environment. Focus and idle CPU checks passed on retry.
- Live store accounts, controller hardware, phone pairing and transfers between physical PCs still need verification.
- Older Save Vault archives lack the new file checksums. Keep an independent copy of important files.

See the [test report](docs/verification.md) for details.
