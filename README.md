<p align="center"><img src="assets/banner.svg" alt="DriveLoom — a field guide to your Windows disk" width="100%"></p>

# DriveLoom

**Find out which developer tools are using your disk before deciding what to do about it.** DriveLoom is a local-first .NET 10 / WPF workbench for Windows. Start with one folder, follow the largest tile, and see why a file was flagged. Scanning never moves files.

[**Download for Windows x64 →**](https://github.com/kasuken/DriveLoom/releases/latest) · [Feature comparison](docs/feature-map.md) · [Local MCP setup](docs/mcp.md)

[![Windows build](https://github.com/kasuken/DriveLoom/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/kasuken/DriveLoom/actions/workflows/build.yml)
[![Release](https://img.shields.io/github/v/release/kasuken/DriveLoom?color=22695e)](https://github.com/kasuken/DriveLoom/releases)

![DriveLoom running on Windows: an interactive map of a synthetic workspace, with model weights, build output and packages sized by their footprint.](assets/workspace.png)

*The shipped sample map is shown above. No real filenames or user paths were used.*

## First scan

1. Download the ZIP from [GitHub Releases](https://github.com/kasuken/DriveLoom/releases/latest), extract it, and start **`DriveLoom.exe`**. No separate .NET runtime, account or administrator privileges are required. The executable is unsigned; verify its origin and archive checksum before running it.
2. Select **Choose folder** and pick a workspace. Start small; a full-drive map keeps file metadata in memory. Enable **Find duplicates** before scanning if you want to compare contents as well as sizes.
3. Click a tile to drill down; **Up** takes you back. Open **Findings**, filter by category or path, and select a row for its explanation. **Show in Explorer** selects the item without opening it.

| For this question | Open |
|---|---|
| Is it build output, packages, models or a virtual disk? | **Storage map** and **Findings**. Docker/WSL disk images are measured, never mounted or pruned. |
| Are those two large files really the same? | **Duplicates**. Eligible nonempty files are grouped by size first, then SHA-256. One path is labeled as the keeper. Matches are never automatically removed. |
| Has this folder grown since yesterday? | **Growth**. Compare the last 12 measurements of the same root, including the number of skipped reads. |
| Can I save space without deleting a package? | Scan the default NuGet global-packages folder and filter **Findings** for `NuGet assembly`. Eligible cold DLLs can use reversible NTFS compression. Savings vary; DriveLoom reports the measured change. |
| What moved, and how do I undo it? | **Recovery**. Restore a staged file to its original location, without overwriting a replacement. |
| What's inside an agent session? | In **Findings**, choose a supported JSONL transcript for a content-free outline. An optional encrypted backup preserves the whole session without moving the original. |
| Can an agent ask if a build will fit? | **Assistant** and the optional [stdio bridge](docs/mcp.md). An agent can request a byte target, not a file operation. |

> [!IMPORTANT]
> A large file, an old download and a duplicate are **observations**, not permission to remove anything. The vault accepts only a narrowly verified kind of old generated .NET output, not entire dependency trees. Staging is a same-volume move: **it does not free drive space**. There is no purge button or automatic expiry. Read the [exact eligibility and recovery rules](docs/safety.md).

## Privacy and platform boundaries

DriveLoom scans locally, with no telemetry, cloud lookup or automatic update check. The scan tree and hashes live in process memory. Growth records, the request inbox and the recovery journal live under `%LOCALAPPDATA%\DriveLoom`. The journal contains original paths so restoration works; don't remove it while files are staged. Session previews are opt-in and show counts, not transcript text. Full session backups are a separate, explicit action protected by Windows DPAPI.

The portable release targets **Windows x64**. WPF is Windows-only; recovery and space-saving operations require an eligible local NTFS volume. Reparse points, offline placeholders and protected system locations are skipped. [See the feature map](docs/feature-map.md) for precise differences from SpaceWise, including unported features.

## Build and run

On Windows with the **.NET 10 SDK** and Git:

```powershell
git clone https://github.com/kasuken/DriveLoom.git
cd DriveLoom
dotnet test DriveLoom.slnx -c Release
dotnet run --project .\src\DriveLoom.App
```

`DriveLoom.Core` owns filesystem analysis and recovery; `DriveLoom.App` is the WPF desktop; `DriveLoom.Bridge` is the optional MCP process. Tests use disposable fixtures. The screenshot comes from the actual desktop rendering its built-in sample.

## Ship a version

The [Windows workflow](.github/workflows/build.yml) tests pull requests and `main`. For a release, update `VersionPrefix` in `Directory.Build.props` and add a matching [changelog](CHANGELOG.md) entry. Tag the committed version `vMAJOR.MINOR.PATCH` and push the tag. A Windows runner tests, packages both self-contained executables, checks the ZIP, starts and closes the desktop, and probes the bridge **before** publishing the ZIP and SHA-256 file to GitHub Releases.

To exercise the same packaging path locally:

```powershell
.\tools\Package.ps1
$zip = Get-ChildItem .\artifacts\DriveLoom-*-win-x64.zip | Sort-Object LastWriteTime -Descending | Select-Object -First 1
.\tools\Test-Package.ps1 -Zip $zip.FullName
```
