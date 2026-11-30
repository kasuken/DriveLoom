# What DriveLoom can change

**A scan is read-only.** Checking **Find duplicates** adds content reads for eligible same-size files. It does not create hard links, pick a file to delete or authorize a later action. “Review” means the name and location matched a preliminary rule. Each operation rechecks the file.

### Save space without moving a file

Select **Choose folder** and open `%USERPROFILE%\.nuget\packages`. In **Findings**, filter for `NuGet assembly`. DLLs of at least 1 MiB under the standard `id\version\lib\framework` layout can appear, but not every DLL will pass the checks.

**Compress with NTFS** verifies the package identity, local archive and installed managed assembly before changing the filesystem compression flag on the existing file. Compression requires a cold file (at least 30 days), exclusive access and a supported local NTFS volume. Nonstandard caches, modified assemblies, links, Git worktrees and unsupported file attributes are not eligible. The verifier bounds assembly and archive sizes to 256 and 512 MiB respectively.

The status line reports the change in *actual allocation*. The logical length in the map is unchanged. Choose **Remove compression** on the same row to reverse it; this needs adequate free disk space. Neither operation runs code from the package.

### Stage and restore generated output

For the first release, vault staging is deliberately limited to exact SDK-generated `obj\Debug\net10.0\*.GlobalUsings.g.cs` or `obj\Release\net10.0\*.GlobalUsings.g.cs` output from a simple, inactive, non-Git project under `%USERPROFILE%\source`, `dev` or `projects`. Scan the project or an enclosing folder **within one of those workspaces**. Project and manifest checks, regeneration proof, activity, file identity, volume and sharing checks can still veto a move. This is not a bulk `bin`/`obj` cleaner.

Select a finding, read its explanation, then choose **Review move to vault**. The confirm dialog shows the exact file and size. **Recovery** records the original path and lets you restore only when the original directory still matches and the path is vacant. If a build recreated the file, the vault retains its copy and reports a conflict. Interrupted moves are journaled; there is no timed deletion. Do not edit the recovery directory by hand.

### Preview, back up or restore an agent session

Individual `.jsonl` files in `.claude\projects`, `.codex\sessions` and `.copilot\session-state` have two distinct actions:

- **Preview session outline** counts recognized roles in up to 64 KiB. Message bodies, paths inside messages and user-supplied role strings are never displayed.
- **Back up session** explicitly includes the **complete raw transcript, which may contain secrets**, up to 16 MiB. It creates a new gzip-compressed, DPAPI current-user-protected `.dlbackup` in `%LOCALAPPDATA%\DriveLoom\SessionBackups`. It does not alter the source or save space by itself.

Use **Recovery → Restore session backup** to decrypt a selected backup, verify its length and SHA-256, then write a **new plaintext** `.restored.jsonl` beside the archive. This is not a portable password-protected backup; another machine or Windows account may not be able to decrypt it. Neither the archive nor a restore overwrites the original.

### Local state

The vault, backups, aggregate growth records and the MCP request ledger are separate. The scanner excludes DriveLoom's local data. Other software running as your Windows account can potentially access your files: no local app can offer isolation from a compromised account. DriveLoom has no cloud service to recover a missing journal or decryption key.
