# Release notes

## 2.6.1

- New logo: two game cases on a shelf. It is drawn separately for small sizes, so it stays clear in the taskbar and tray.
- The title bar shows the logo without its dark tile, which used to disappear against the window.

## 2.6.0

### Mods

- Open a game and choose **Mods** to add a .zip or folder, then switch each mod on or off.
- GameShelf backs up every original file and checks the copy before a mod replaces it. Turning the mod off puts the originals back.
- An interrupted change can be undone after a restart. Files changed by a game update are left alone.
- Two mods that change the same file cannot be on together. .7z and .rar archives must be extracted first.

### PlayStation controllers

- DualShock 4 and DualSense pads work over USB or Bluetooth without Steam Input. Couch Mode shows the matching button shapes.

### Update notices

- GameShelf asks GitHub once a day whether a newer version exists. It never downloads or installs anything by itself.
- Turn this off or check by hand in **Settings → Storage & about**.

### Design

- Clearer artwork on Home and in game details, larger section headings and easier-to-read figures.
- Pages fade out behind the dock instead of being cut off above it.
- The date picker matches the dark theme, and text boxes are no longer too tall.
- Couch Mode no longer shows an empty note box.

### Still to verify

- Physical PlayStation controllers have not been tested. Their input was checked with simulated reports.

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
