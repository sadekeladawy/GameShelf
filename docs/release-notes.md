## GameShelf 2.5.0 Preview 1

Pick a session length, launch your preferred copy and keep a note for the next time you play.

### Download and run

Download **GameShelf-2.5.0-win-x64.zip** from the assets below. Extract the whole folder and run `GameShelf.exe`. The Windows x64 runtime is included. The build is unsigned. The source archives are for developers.

> [!IMPORTANT]
> Quit older versions, including the tray icon, and back up `%LOCALAPPDATA%\GameShelf` and any custom vault before opening this preview. The Default profile reuses the existing library.

### Try these first

- Choose **40 min** on Home. Enable **Strict time limit** to exclude longer estimates.
- Open a game’s **Journal** to leave a note. Use **Play via** to select a store or executable.
- Create a snapshot under **Saves**. New backups are verified before older ones are pruned.
- Open **Settings → Library health** to find a missing executable, artwork or an outdated backup.
- Transfer a library to a new profile with optional verified snapshots. Check folder mappings before restoring.

### Known limitations

The serial Windows test run passed 132 of 135 tests. Foreground focus and idle CPU passed on retry. Windows denied the global shortcut test. Use the main window if a hotkey fails. Live store accounts, controller hardware, phone pairing and transfers between physical PCs still need verification.

### Verify the Windows ZIP

Run `Get-FileHash .\GameShelf-2.5.0-win-x64.zip -Algorithm SHA256` in PowerShell and compare the result with the attached `SHA256SUMS.txt`.
