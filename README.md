# ARK Optimizer — Singleplayer Storage Manager

A native Windows desktop utility (C# / .NET 10 / WPF) designed to reduce the disk footprint of **ARK: Survival Evolved (Steam)** for singleplayer play without breaking the game.

## Features

1. **Multi-threaded Native NTFS WOF Compression (`wofutil.dll`)**
   - Supports `LZX` (maximum compression, ~40–50% savings), `XPRESS16K` (balanced), `XPRESS8K`, and `XPRESS4K`.
   - Deduplicates by NTFS `FileIndex` so hardlinked files are compressed only once.
   - Configurable CPU thread limit, skips already-compressed files and incompressible formats (`.mp4`, `.ogg`, `.bik`, `.zip`, `.png`, `.jpg`), and includes **Decompress All (Restore)**.

2. **NTFS Hardlink Deduplication (`ShooterGame\Content`)**
   - Strictly scoped to read-only game assets under `ShooterGame\Content` (never touches `Saved` or `.ini` files).
   - 3-stage pipeline: Size & NTFS `FileIndex` grouping → 64 KB Head+Tail BLAKE3 pre-hash → Full parallel BLAKE3 verification.
   - Atomic replacement (`CreateHardLinkW` to temp link + `MoveFileExW`).

3. **Safe Stripping (Singleplayer)**
   - **Unused Maps:** Detects maps in `SeekFreeContent\Maps`, `Content\Maps`, and `SeekFreeContent\Mods` with exact sizes and a safety warning badge on `TheIsland`.
   - **Localizations:** Choose which languages to keep (`en` is always protected; `pl` kept by default if detected).
   - **Movies (`.mp4`):** Toggle all or individual videos under `ShooterGame\Content\Movies`.
   - **Old Save Backups:** Cleans `.bak`, `.profilebak`, `.tribebak`, and dated `.ark` snapshots while **never touching active `.ark` saves** and protecting the newest 1 backup per map by default.
   - **Logs & Crash Dumps:** Cleans `Saved\Logs`, `Saved\Crashes`, and `*.dmp`.
   - Always shows a full confirmation dialog before removing files; supports Windows Recycle Bin for smaller files and permanent delete for large map folders.

4. **Singleplayer Conveniences**
   - Auto-detects Steam ARK installations via Windows Registry + `libraryfolders.vdf`.
   - Guards against running while `ShooterGame.exe` is active and warns if a Steam download is in progress.
   - Includes a one-click **`Launch ARK (-NoBattlEye)`** button.

## Building & Testing

```powershell
dotnet test ArkOptimizer.sln --configuration Release
dotnet build ArkOptimizer.sln --configuration Release
dotnet publish src\ArkOptimizer.App\ArkOptimizer.App.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish\win-x64
```
