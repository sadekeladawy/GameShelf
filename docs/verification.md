# Windows verification

## 2.6.1

All 176 tests ran on Windows 11 with the 2.6.1 source, and 175 passed the first time. The focus test described under 2.6.0 failed because another window held the focus. It passed when its group was run again.

Only the logo changed, so the 2.6.0 notes below still apply.

## 2.6.0

All 173 tests ran on Windows 11 with the 2.6.0 source, and 172 passed the first time. The other one checks that a launched game keeps keyboard focus. It passed when its group was run again, as it did for 2.5.0.

Physical PlayStation controllers have not been tested. Their input was checked with simulated reports. The build is unsigned.

The rest of this page describes the 2.5.0 preview.

## Automated verification

The release suite passed 132 of 135 tests in a single serial run, including all 14 V25ReliabilityTests and the new grouped-copy and tray-fallback tests. The three failing cases were run again as a separate group.

* The 600-game virtualization case realized 54 containers and scrolled 12 steps in 314 ms. Idle CPU was 125 ms over a 600 ms window, exceeding the 80 ms limit. The test passed on retry.
* A directly launched child process initially missed foreground focus. It passed on retry. Treat the two intermittent results as unresolved variability.
* Windows denied registration of Ctrl + Alt + Shift + F11 with Win32 error 5 in both runs. Confirm shortcut registration in an interactive desktop session. The main window remains usable without that shortcut.

Release compilation completed with zero warnings and errors using RunAnalyzers=false. That result covers compilation only. The dependency restore used NuGet. The ZIP contains native SQLite 3.55.0, confirmed by loading the published DLL and querying the database. The runtime is .NET 10.0.15. No developer API keys, application databases, build caches or private settings are included. [Compare the Windows ZIP checksum](https://github.com/sadekeladawy/GameShelf/releases/download/v2.5.0-preview.1/SHA256SUMS.txt).

The new tests exercise a locked source, an incomplete pre-restore copy, rollback after a late replacement failure, simulated interruption, corruption, cross-game restore, legitimate empty files, changes to larger saves, duplicate store installs, missing and delayed URI processes, profiles and transfers, DPAPI migration, SQLite version, time ranking, Steam manifests, launch method selection, progress and unavailable tray fallback.

The tray state tests use a simulated Windows notification transport. Store handoff tests use a process finder fixture. Direct and external launches use an actual time-limited local Windows executable built by the test project. The visual idle test includes a 1.5 s settling interval after the final scroll and keeps its original CPU limit. The suite includes optional live-provider tests that return early without credentials.

## Repeatable commands

~~~powershell
dotnet restore GameShelf.sln
dotnet build GameShelf.sln -c Release --no-restore -m:1 -p:RunAnalyzers=false
$env:GAMESHELF_V162_CAPTURE_DIR = (New-Item -Force -ItemType Directory .\captures).FullName
$env:GAMESHELF_V200_SCREENSHOT_DIR = $env:GAMESHELF_V162_CAPTURE_DIR
dotnet test tests/GameShelf.Tests/GameShelf.Tests.csproj -c Release --no-build --no-restore -- xunit.parallelizeTestCollections=false
~~~

The UI harness creates disposable libraries, opens windows and starts a test process. Use an interactive Windows desktop. To run the focused reliability cases, add the filter --filter FullyQualifiedName~V25ReliabilityTests before the test runner separator.

## Database sample

A separate synthetic profile had 600 games, 30,000 notes and 50,000 sessions over roughly 5.7 years. Reopening the repository and fetching all games, 600 latest notes and 4,319 recent sessions took 121 ms in one run with the published libraries. Reading all 30,000 notes and 50,000 sessions in a subsequent query took 394 ms. The operating system could cache the database and the operations differed. These numbers describe a single repository exercise. They exclude WPF rendering, discovery and networking.

## Before wider deployment

1. Use a normal Windows x64 desktop with Explorer. Verify foreground focus and global shortcuts. Check restoring from the tray after Explorer restarts. Repeat idle CPU measurements without a debugger or capture tools.
2. Use disposable saves to rehearse a failed restore, restart recovery, a full destination and a cloud-sync conflict. Confirm that the recovery copy and originals are readable. Leave independent copies of important saves outside the vault.
3. Open two store copies of a test title and verify detection with their actual clients. Test delayed starts, cancellation, updates and changes to drive letters. Store process matching and Steam status depend on local client behavior.
4. Inspect the Focus Sweep preview using test apps with no unsaved data. Confirm exclusions and the allowlist. Preview with the intended game selected.
5. Transfer to a separate Windows account and another PC. Check missing-folder mapping, linked images and manual snapshot restore. Never import an unknown library. A profile shares the Windows user's privileges.
6. Verify Couch Mode on a TV, controller navigation, phone pairing on a private network and any optional provider credentials. These hardware, network and live-account checks were outside the automated run.
7. Make a clean build with analyzers and sign the binaries and installer before a public release. No public release or hosting was performed.
