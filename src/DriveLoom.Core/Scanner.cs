using System.Buffers;
using System.ComponentModel;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace DriveLoom.Core;

/// <summary>Controls the optional second pass over ordinary same-size files.</summary>
public sealed record ScanOptions(bool FindDuplicates = false);

/// <summary>A file or directory and its logical size, omitting skipped entries.</summary>
public sealed record StorageNode(string Name, string FullPath, long Bytes, bool IsDirectory, IReadOnlyList<StorageNode> Children);

/// <summary>A metadata-based inventory observation. Only individual policy-approved files can be reviewed.</summary>
public sealed record Finding(string Path, string Category, long Bytes, string Explanation, bool CanReview);

/// <summary>Distinct paths with identical length and SHA-256, with a deterministic path to keep.</summary>
public sealed record DuplicateSet(string Keeper, IReadOnlyList<string> Copies, long BytesPerFile);

/// <summary>A best-effort snapshot. Skipped counts excluded entries and incomplete reads, not their descendants.</summary>
public sealed record ScanResult(string Root, StorageNode Tree, IReadOnlyList<Finding> Findings,
    IReadOnlyList<DuplicateSet> Duplicates, int FileCount, int Skipped);

/// <summary>Read-only Windows scanner. Directory inventory uses metadata, not file contents.</summary>
public sealed class DiskScanner
{
    private static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".driveloom", "$Recycle.Bin", "System Volume Information", "WindowsApps", "WpSystem",
        "$Windows.~BT", "$Windows.~WS", "$WinREAgent", "Windows.old", "pagefile.sys", "swapfile.sys",
        "hiberfil.sys", "DumpStack.log.tmp"
    };
    private static readonly HashSet<string> DriveRootExclusions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "WinNT", "Program Files", "Program Files (x86)", "ProgramData", "Recovery",
        "Boot", "EFI", "Documents and Settings", "Config.Msi", "PerfLogs", "MSOCache"
    };
    private static readonly HashSet<string> ProtectedFolders = KnownProtectedFolders();
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    /// <summary>Scans an absolute local folder. Cancellation throws rather than returning an apparently complete result.</summary>
    public Task<ScanResult> ScanAsync(string root, ScanOptions options, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(options);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DriveLoom scans Windows local drives.");
        string normalized = root.Replace('/', '\\');
        if (normalized.Length < 3 || !char.IsAsciiLetter(normalized[0]) || normalized[1..3] != @":\" ||
            normalized[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Any(name => !IsUsableName(name)))
            throw new ArgumentException("Choose an absolute local drive path with ordinary file names.", nameof(root));

        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalized));
        // Windows provides synchronous directory enumeration. Never run that work on the caller's UI thread.
        return Task.Run(() => Scan(path, options.FindDuplicates, token), token);
    }

    private static ScanResult Scan(string root, bool duplicates, CancellationToken token)
    {
        ScanResult Excluded() => new(root, new Folder(root, default, true).Finish(), [], [], 0, 1);
        string drive = root[..3];
        var components = root[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            using var volume = ScannerFileSystem.OpenDrive(drive);
            SafeFileHandle? selected = null;
            string ancestor = drive;
            var context = new ScannerInventory.Context();
            try
            {
                foreach (string part in components)
                {
                    token.ThrowIfCancellationRequested();
                    // Fail closed on traverse-only ancestors: without an exact directory-entry
                    // lookup Windows cannot tell us whether opening the next component recalls it.
                    var entry = ScannerFileSystem.LookupDirectory(selected ?? volume, part);
                    ancestor = Path.Join(ancestor, entry.Name);
                    if (!IsUsableName(entry.Name) || IsExcluded(ancestor, entry.Name) ||
                        (entry.Attributes & FileAttributes.Directory) == 0 || ScannerFileSystem.IsSpecial(entry.Attributes))
                        return Excluded();
                    context = ScannerInventory.Enter(context, ancestor);
                    var next = ScannerFileSystem.OpenRelative(selected ?? volume, entry.Name, directory: true);
                    selected?.Dispose();
                    selected = next;
                    var info = ScannerFileSystem.Inspect(selected);
                    if ((info.Attributes & FileAttributes.Directory) == 0 || ScannerFileSystem.IsSpecial(info.Attributes) || info.Id != entry.Id)
                        return Excluded();
                }
                // Use canonical components, not user-supplied 8.3 aliases, for policy and privacy decisions.
                if (!Path.TrimEndingDirectorySeparator(ScannerFileSystem.CanonicalName(selected ?? volume))
                    .Equals(ancestor, StringComparison.OrdinalIgnoreCase))
                    return Excluded();
                return ScanTree(selected ?? volume, new Folder(ancestor, context, true), duplicates, token);
            }
            finally { selected?.Dispose(); }
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            return Excluded();
        }
    }

    private static ScanResult ScanTree(SafeFileHandle selected, Folder top, bool duplicates, CancellationToken token)
    {
        int files = 0, skipped = 0;
        long cutoff = DateTime.UtcNow.AddDays(-30).ToFileTimeUtc();
        List<Finding> findings = [];
        Dictionary<long, List<Candidate>>? candidates = duplicates ? [] : null;
        Stack<(Folder Folder, bool Finish)> work = new();
        work.Push((top, false));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (work.TryPop(out var item))
            {
                token.ThrowIfCancellationRequested();
                var (folder, finish) = item;
                if (finish)
                {
                    var node = folder.Finish();
                    folder.Parent?.Add(node);
                    if (folder.ReportGroup && folder.Context.Group is { } group)
                        findings.Add(new(folder.Path, group.Label, node.Bytes, group.Explanation, false));
                    continue;
                }

                work.Push((folder, true));
                try
                {
                    using var child = folder == top ? null :
                        ScannerFileSystem.OpenRelative(selected, Relative(top.Path, folder.Path), directory: true);
                    if (child is not null)
                    {
                        var info = ScannerFileSystem.Inspect(child);
                        if ((info.Attributes & FileAttributes.Directory) == 0 ||
                            ScannerFileSystem.IsSpecial(info.Attributes) || info.Id != folder.Id)
                        {
                            skipped++;
                            continue;
                        }
                    }
                    ScannerFileSystem.Enumerate(child ?? selected, buffer, Visit, token);
                }
                catch (Exception ex) when (IsReadFailure(ex))
                {
                    // Keep the entries obtained before an enumeration failed.
                    skipped++;
                }

                void Visit(ScanEntry entry)
                {
                    if (!IsUsableName(entry.Name) || ScannerFileSystem.IsSpecial(entry.Attributes))
                    {
                        skipped++;
                        return;
                    }
                    string path = Path.Join(folder.Path, entry.Name);
                    if (IsExcluded(path, entry.Name))
                    {
                        skipped++;
                        return;
                    }
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        var ctx = ScannerInventory.Enter(folder.Context, path);
                        work.Push((new(path, ctx, ctx.Group != folder.Context.Group, folder, entry.Id), false));
                        return;
                    }
                    if (entry.Length < 0)
                    {
                        skipped++;
                        return;
                    }
                    files++;
                    folder.Add(new(entry.Name, path, entry.Length, false, []));
                    ScannerInventory.RecordFile(top.Path, path, entry, folder.Context, cutoff, findings, out bool mayHash);
                    if (candidates is not null && mayHash && entry.Length > 0)
                    {
                        if (!candidates.TryGetValue(entry.Length, out var sameSize))
                            candidates.Add(entry.Length, sameSize = []);
                        sameSize.Add(new(path, entry.LastWrite, entry.Id));
                    }
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        List<DuplicateSet> sets = [];
        if (candidates is not null)
            FindDuplicates(selected, top.Path, candidates, sets, ref skipped, token);
        token.ThrowIfCancellationRequested();
        return new(top.Path, top.Finish(), findings.AsReadOnly(), sets.AsReadOnly(), files, skipped);
    }

    private sealed record Candidate(string Path, long LastWrite, long Id);

    private static void FindDuplicates(SafeFileHandle selected, string root, Dictionary<long, List<Candidate>> candidates,
        List<DuplicateSet> result, ref int skipped, CancellationToken token)
    {
        // Bound memory independently of file sizes. A locked/unavailable singleton never needs to be opened.
        bool checkStreams = ScannerFileSystem.MayHaveNamedStreams(selected);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            foreach (var (size, group) in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (group.Count < 2)
                    continue;
                Dictionary<string, List<string>> hashes = [];
                foreach (var file in group)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var handle = ScannerFileSystem.OpenRelative(selected, Relative(root, file.Path), directory: false);
                        var info = ScannerFileSystem.Inspect(handle);
                        if (info.Id != file.Id || info.Length != size || info.LastWrite != file.LastWrite || info.Links != 1 ||
                            ScannerFileSystem.IsSpecial(info.Attributes) ||
                            (info.Attributes & (FileAttributes.Directory | FileAttributes.SparseFile | FileAttributes.Encrypted)) != 0 ||
                            (checkStreams && !ScannerFileSystem.HasOnlyDefaultStream(handle)))
                        {
                            skipped++;
                            continue;
                        }
                        using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1);
                        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        long count = 0;
                        while (true)
                        {
                            token.ThrowIfCancellationRequested();
                            int read = stream.Read(buffer);
                            if (read == 0)
                                break;
                            sha.AppendData(buffer, 0, read);
                            count += read;
                        }
                        if (count != size)
                        {
                            skipped++;
                            continue;
                        }
                        string hash = Convert.ToHexString(sha.GetHashAndReset());
                        if (!hashes.TryGetValue(hash, out var matches))
                            hashes.Add(hash, matches = []);
                        matches.Add(file.Path);
                    }
                    catch (Exception ex) when (IsReadFailure(ex)) { skipped++; }
                }
                foreach (var matches in hashes.Values)
                {
                    if (matches.Count < 2)
                        continue;
                    matches.Sort(StringComparer.Ordinal);
                    result.Add(new(matches[0], matches.GetRange(1, matches.Count - 1).AsReadOnly(), size));
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private sealed class Folder(string path, ScannerInventory.Context context, bool reportGroup, Folder? parent = null, long id = 0)
    {
        private readonly List<StorageNode> _children = [];
        private long _bytes;
        internal string Path => path;
        internal ScannerInventory.Context Context => context;
        internal bool ReportGroup => reportGroup;
        internal Folder? Parent => parent;
        internal long Id => id;
        internal void Add(StorageNode node)
        {
            _children.Add(node);
            _bytes += node.Bytes;
        }
        internal StorageNode Finish()
        {
            string name = System.IO.Path.GetFileName(path);
            return new(name.Length == 0 ? path : name, path, _bytes, true, _children.AsReadOnly());
        }
    }

    private static bool IsReadFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or Win32Exception;
    private static string Relative(string root, string path) => path[(root.EndsWith('\\') ? root.Length : root.Length + 1)..];
    private static bool IsExcluded(string path, string name) =>
        ExcludedNames.Contains(name) || ProtectedFolders.Contains(path) ||
        (path.Length == name.Length + 3 && DriveRootExclusions.Contains(name)) ||
        path.EndsWith(@"\AppData\Local\DriveLoom", StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> KnownProtectedFolders()
    {
        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        // DoNotVerify: construction of a scanner must not create even a missing known folder.
        foreach (var folder in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData })
            paths.Add(Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify));
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (local.Length > 0)
            paths.Add(Path.Join(local, "DriveLoom"));
        return paths;
    }

    private static bool IsUsableName(string name)
    {
        if (name.Length is 0 or > 255 || name[^1] is ' ' or '.' || name.IndexOfAny(InvalidChars) >= 0)
            return false;
        var stem = name.AsSpan();
        int dot = stem.IndexOf('.');
        if (dot >= 0)
            stem = stem[..dot];
        stem = stem.TrimEnd(' ');
        return !(stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 && "0123456789¹²³".Contains(stem[3]) &&
             (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))));
    }
}
