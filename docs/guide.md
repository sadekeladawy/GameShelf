# Using GameShelf on Windows

## Install

Run GameShelf-Setup.exe. If you use the .zip instead, extract all of it to its own folder and open GameShelf.exe from there. Both include the desktop runtime. The app is unsigned.

Quit older versions first, including the tray icon. To keep a rollback copy before the first launch, close GameShelf and copy %LOCALAPPDATA%\GameShelf and any custom Save Vault directory to a different location. The Default profile reuses existing library data. Launching a newer version can migrate the database and stored preferences.

## Explore the library

* Open Settings and look under Library tools. Reorder Home, switch local profiles, inspect Library health, or transfer a library. You can also search for a setting or choose a category.
* On Home, choose a duration. Strict time limit hides estimates above the selected time. Estimates are predictions. Your own typical session override takes priority. Use the note on Spotlight to open the journal.
* In Library, choose a collection and a status together. Clear them from the summary. The Play via menu chooses a preferred copy or launch method. Copies have independent progress, notes and save paths. Identical titles share a cover by default. Turn on separate covers in Home layout to distinguish unrelated games that have the same name.
* Overview holds percentage, completion date and milestones. Use Journal for notes and wiki, Saves for the vault and Launch for executable repair and launch options. Steam status is a reading of the local manifest when you open details or run a health check.
* Store launches wait for a matching process. If detection times out, check the store, retry or locate the executable. If Windows denies the tray icon, the app stays available from the taskbar.
* Focus Sweep is optional. Review its preview and enter a list of allowed process names before enabling it. A blank list keeps the existing sweep rules. Closing apps can interrupt work. The app cannot recreate unsaved documents.
* With a controller on Home, X opens the Spotlight journal when no grid item is selected and the game has a note. With details open use LB and RB to change tabs.

## Use mods

1. Close the game. Open it in GameShelf and choose **Mods**.
2. Leave **Install new mods in** on **Choose for me**, or pick the folder the mod's instructions name.
3. Choose **Add .zip** or **Add folder**. The mod is copied into GameShelf and starts switched off.
4. Turn it on. GameShelf backs up each original file it replaces. Turn it off to restore them.

Turn mods off before you verify or uninstall a game in its store. Mod copies and backups live in `%LOCALAPPDATA%\GameShelf\mods`. Do not delete that folder while a mod is on. Library transfer does not include it.

Only add mods you trust. They can run code inside the game, and some online games ban players who use them.

## Move to another PC

1. Close games. In Settings, choose Transfer library. Enable verified snapshots if wanted. Export to a new .gshelf file.
2. Move the file privately. It can include personal notes, file paths, screenshots, artwork, launch arguments and saves. The archive is unencrypted. Only import files from a source you trust.
3. Choose Preview transfer. Remap missing folder prefixes with one pair per line, for example D:\Games=E:\Library. Add save-folder mappings too when user folders differ.
4. Import into a new profile. Select it in Local profiles and switch. Inspect Library health and confirm save folders before restoring. The game installers and store clients must be installed separately. Transferred snapshots remain in the vault until you explicitly restore one.

App credentials, elevation and launch rituals are excluded. A profile separates GameShelf records under the same Windows account. Profiles can use the same installed games and live save folders. They do not provide access control or automatic save switching.


## Find a setting

Search for a feature or choose a category. For example, search for **Focus sweep** and choose **Preview all apps** to review what could close before a launch.

![Settings search filtered to Focus sweep](images/settings.png)

[Back to GameShelf](../README.md)
