# Really Good Robocopy

A Windows background backup app for keeping selected folders up to date. It keeps the original script’s multiple folder pairs, folder exclusions, optional mirroring, junction handling, and adjustable timing. The app uses its own verified copy engine and inherits the Windows light or dark Fluent theme.

## Getting started

1. Open `ReallyGoodRobocopy.exe` or double-click `Auto_Backup.bat` from a checkout with a published build.
2. In **Job setup**, add a source and a dedicated destination folder. For a fresh backup, use an empty folder. The app can create the destination if its drive is online. Enter exact excluded folder names separated by commas. They match case-insensitively at any depth.
3. Save the job. When monitoring is on, it starts with an initial check. **Run selected job** checks the selected enabled job, and **Run all jobs** checks every enabled job. Select a completed run in **Activity** to see the files it copied, updated, or removed, and any issues it encountered. **Show live file changes** displays the latest completed change during a run.
4. To start monitoring at sign-in, enable **Start at Windows sign-in** in **Settings** and save. Closing the window keeps the app in the notification area. The tray menu can reopen it, pause it, request a backup, or exit.

To keep a job saved without running it, clear **Enable this job** in **Job setup** and save. Inactive jobs are skipped by automatic monitoring and manual backup requests.

**Fast comparison** is a per-job option. It treats files with matching size and modification time as unchanged, including on the first check of an existing backup. It can miss changes that preserve both values until the next scheduled SHA-256 verification. Use **Verify selected job with SHA-256** to request a full content check at any time. Changed and missing files are still staged and verified before publication.

In **Keep extra files in the destination** mode, the app automatically reuses a populated backup folder. When first adopting a populated folder, the app uses SHA-256 unless Fast comparison is enabled. Matching files stay in place and backup-only entries are kept. For a changed file at the same relative path, the app verifies a staged copy of the current source and then replaces the destination copy.

The legacy PowerShell entry point launches the app in the notification area so existing Task Scheduler arguments still work once pointed to this checkout. Use either Task Scheduler or the app’s sign-in option. The launcher requires ordinary user permissions.

## How automatic backups work

- The app watches both folders. It groups filesystem notifications into a short window, keeps source changes that arrive during a pass, and performs periodic checks to recover from missed notifications, changes below junctions, and temporary errors.
- Routine checks compare file sizes and timestamps. Files reported as changed, files with ambiguous metadata, and scheduled integrity passes use SHA-256. A matching file is left in place. A missing file or one with different content is copied to a temporary file, checked against the source, then published into the backup folder in one rename.
- The defaults are a 3-second change delay, a 60-second wait between periodic checks, and a full content verification every six hours. One engine processes one job at a time. The full verification interval can be reduced for smaller or higher-priority archives.
- A manual run that encounters an error can retry once. If the retry also fails, Activity shows **Needs attention** and the issues to resolve.
- The default keeps backup copies of files removed from the source. Mirror mode removes destination-only entries after a successful copy and scan. Excluded folders stay untouched, and a source or destination error prevents the pass from starting mirror cleanup.

## Source protection and scope

The engine opens sources for reading. It resolves local Windows volume paths and refuses a destination that overlaps any configured source or another destination. Mirror mode can adopt a populated destination directly. RGR records and protects entries that exist only in the destination at adoption, and later runs can prune other entries normally. The ownership marker binds the destination to the job and the physical source and destination directories. A newly created folder at an old source path cannot trigger pruning of the prior backup. Keep the marker in place and reserve the destination for the app, especially in mirror mode.

Destination reparse points are blocked. Source junctions are skipped by default. When enabled, they are copied as regular folders, and loops and any overlap with a configured destination are blocked. File symlinks, cloud placeholders, and encrypted EFS files require a different backup method. Hard-linked destination entries are left untouched when replacement or pruning would be required.

Use local Windows drive paths. UNC and mapped network paths cannot be checked with the same local-volume safeguards. The app copies file contents, supported NTFS alternate data streams, and creation and modification times. It does not take a volume snapshot or preserve Windows ACLs. Locked files are reported and retried. Applications should close or flush important files for a consistent backup. A file that changes during a pass is picked up by a following check.

## Audit of the original script

| Finding | Fix |
| --- | --- |
| The first copy waited for a source event. Changes inside the throttle window were dropped. | Initial reconciliation, queued events, and an independent periodic check. |
| The destination could change or be corrupted without scheduling a source event. | Both folders are watched, with periodic comparison and SHA-256 verification. |
| Detached Robocopy processes could overlap, and the script reported a launch without checking the result. | One background worker, verified staged copies, and reported per-job results and retries. |
| Substring filtering could exclude similarly named directories. | Exact, case-insensitive folder-name exclusions at every depth. |
| Arbitrary path pairs and junction traversal were passed to Robocopy without physical separation checks. | Physical path and ownership checks, reparse restrictions, and destination-only mirror cleanup. |
| The batch launcher requested elevation for ordinary file copying. | Standard user launch, sign-in option, and a tray menu. |

## Build and test

Use the .NET 10 SDK on Windows. Publish to an empty folder to get one self-contained Windows x64 executable. At launch, .NET extracts the bundled native libraries to a temporary cache.

```powershell
dotnet publish .\Backup.App\Backup.App.csproj -c Release -r win-x64 --self-contained true -o .\artifacts\app
dotnet run --project .\Backup.Tests\Backup.Tests.csproj -c Release
```

Settings and window position are stored together in `settings.json` next to the executable. The app creates this file on first launch. Keep it when replacing the executable.

If you are upgrading from GUI v1.0.1 or earlier, copy `settings.json` from `%LOCALAPPDATA%\ReallyGoodRobocopy` next to the new executable before opening it. You can also copy `window-position.json` from the same folder to carry over the saved placement. The new app reads that placement and saves it in `settings.json`.

The test harness creates its own disposable fixtures under its build output. It covers content and hashes across file types, filters, file locks and retries, source and destination watchers, missed-event recovery, mirror behavior, and source-alias safeguards. In the GUI, `--settings <folder>\settings.json` opens a separate test profile with the Windows sign-in option disabled.
