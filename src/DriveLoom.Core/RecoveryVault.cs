using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace DriveLoom.Core;

/// <summary>One reversible move. Restored entries remain in the journal indefinitely.</summary>
public sealed record RecoveryEntry(Guid Id, string OriginalPath, long Bytes, DateTimeOffset StagedAt, bool Restored);

/// <summary>Local NTFS recovery store. Use a dedicated subdirectory of %LOCALAPPDATA%\DriveLoom.</summary>
public sealed class RecoveryVault
{
    private readonly string _directory;

    /// <summary>Configures a dedicated vault. No file system work is performed by the constructor.</summary>
    public RecoveryVault(string storageDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageDirectory);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Recovery requires Windows NTFS.");
        if (!RecoveryPolicy.PlainPath(storageDirectory) || !RecoveryPolicy.Within(storageDirectory, RecoveryPolicy.StoreBase))
            throw new ArgumentException("Choose a dedicated subdirectory of local application data for DriveLoom.", nameof(storageDirectory));
        _directory = storageDirectory;
    }

    private sealed record Journal(int Version, Guid Id, string Root, string Path, long Bytes, DateTimeOffset At,
        RecoveryFile.Identity File, RecoveryFile.Identity Parent, string Sha256)
    {
        internal RecoveryEntry Entry(bool restored) => new(Id, Path, Bytes, At, restored);
    }

    /// <summary>Stages one unchanged, provably regenerable old file, or fails without overwriting anything.</summary>
    public Task StageAsync(string root, string path, long expectedBytes, CancellationToken token = default) =>
        Task.Run(() =>
        {
            if (!RecoveryPolicy.IsCandidate(root, path)) throw new IOException("Not an eligible generated file.");
            using var pins = new RecoveryDirectories();
            using var gate = Enter(pins);
            if (ReadEntries(pins).Any(entry => !entry.Restored && entry.OriginalPath.Equals(path, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("There is already a staged file for this path.");
            var parent = pins.Pin(RecoveryPolicy.Parent(path));
            var parentId = RecoveryFile.Id(parent);
            if (parentId.Volume != RecoveryFile.Id(gate).Volume)
                throw new IOException("The vault must be on the same volume as the file.");

            using var file = RecoveryFile.OpenMove(path, allowCompressed: true);
            var data = RecoveryPolicy.CheckOutput(file, expectedBytes);
            RecoveryPolicy.CheckProject(path, pins, token);
            var journal = new Journal(1, Guid.NewGuid(), root, path, data.Length, DateTimeOffset.UtcNow,
                RecoveryFile.Id(file), parentId, Convert.ToHexString(SHA256.HashData(data)));
            RecoveryPolicy.CheckAncestors(RecoveryPolicy.Parent(path), checkBuild: true);
            token.ThrowIfCancellationRequested();
            using var record = RecoveryFile.CreateJournal(Name(journal.Id, "writing"));
            RandomAccess.Write(record, JsonSerializer.SerializeToUtf8Bytes(journal), 0);
            RandomAccess.FlushToDisk(record);
            // After publishing intent, finish or roll back; do not interrupt a transaction for cancellation.
            RecoveryFile.Move(record, Name(journal.Id, "staging"));
            Transfer(record, file, path, Name(journal.Id, "blob"), Name(journal.Id, "staged"), Name(journal.Id, "aborted"));
        }, token);

    /// <summary>Lists journaled moves and reconciles interrupted transactions. Call off the UI thread.</summary>
    public IReadOnlyList<RecoveryEntry> List()
    {
        using var pins = new RecoveryDirectories();
        using var gate = Enter(pins);
        return ReadEntries(pins);
    }

    private IReadOnlyList<RecoveryEntry> ReadEntries(RecoveryDirectories pins)
    {
        var records = new Dictionary<Guid, string>();
        var blobs = new HashSet<Guid>();
        foreach (var item in Directory.EnumerateFileSystemEntries(_directory))
        {
            var name = Path.GetFileName(item);
            if (name == "vault.lock") continue;
            if (name.Length <= 33 || name[32] != '.' || !Guid.TryParseExact(name[..32], "N", out var id))
                throw new IOException("Unexpected entry in the dedicated recovery store.");
            var kind = name[33..];
            switch (kind)
            {
                case "writing": break; // unpublished scratch journal; never associated with a move
                case "blob": blobs.Add(id); break;
                case "staging" or "staged" or "restoring" or "restored" or "aborted":
                    if (!records.TryAdd(id, kind)) throw new IOException("Conflicting recovery journals.");
                    break;
                default: throw new IOException("Unknown recovery store format.");
            }
        }
        if (blobs.Any(id => !records.ContainsKey(id))) throw new IOException("Payload without a journal; retained for inspection.");
        var entries = new List<RecoveryEntry>(records.Count);
        foreach (var (id, kind) in records)
        {
            using var record = RecoveryFile.OpenMove(Name(id, kind));
            var journal = ReadJournal(record, id);
            var state = Reconcile(journal, record, kind, pins);
            if (state != "aborted") entries.Add(journal.Entry(state == "restored"));
        }
        return entries.OrderByDescending(entry => entry.StagedAt).ToArray();
    }

    /// <summary>Restores to the original, still-existing directory only; never overwrites a regenerated file.</summary>
    public Task RestoreAsync(Guid id, CancellationToken token = default) => Task.Run(() =>
    {
        using var pins = new RecoveryDirectories();
        using var gate = Enter(pins);
        var states = new[] { "staging", "staged", "restoring", "restored", "aborted" }
            .Where(s => RecoveryFile.Exists(Name(id, s))).ToArray();
        if (states.Length != 1) throw new IOException("Missing or conflicting recovery journal.");
        using var record = RecoveryFile.OpenMove(Name(id, states[0]));
        var journal = ReadJournal(record, id);
        var state = Reconcile(journal, record, states[0], pins);
        if (state == "restored") return;
        if (state != "staged") throw new IOException("This file was not staged.");
        var parent = RecoveryPolicy.Parent(journal.Path);
        if (RecoveryFile.Id(pins.Pin(parent)) != journal.Parent) throw new IOException("Original directory identity changed.");
        RecoveryPolicy.CheckAncestors(parent, checkBuild: false);
        if (RecoveryFile.Exists(journal.Path)) throw new IOException("Original path is occupied; the staged file was retained.");
        var blob = Name(id, "blob");
        using var file = RecoveryFile.OpenMove(blob, allowCompressed: true);
        VerifyPayload(file, journal);
        token.ThrowIfCancellationRequested();
        RecoveryFile.Move(record, Name(id, "restoring"));
        Transfer(record, file, blob, journal.Path, Name(id, "restored"), Name(id, "staged"));
    }, token);

    /// <summary>Asks NTFS to compress an authenticated, already-staged payload in place.
    /// Space savings are not guaranteed. The restored file may remain compressed.</summary>
    public Task CompressAsync(Guid id, CancellationToken token = default) => Task.Run(() =>
    {
        using var pins = new RecoveryDirectories();
        using var gate = Enter(pins);
        // Do not infer this state from a blob alone or try to compress an original path.
        if (new[] { "aborted", "staging", "restoring", "restored" }.Any(s => RecoveryFile.Exists(Name(id, s))))
            throw new IOException("Only a committed staged payload can be compressed.");
        using var record = RecoveryFile.OpenRead(Name(id, "staged"));
        var journal = ReadJournal(record, id);
        using var file = RecoveryFile.OpenCompress(Name(id, "blob"));
        VerifyPayload(file, journal);
        token.ThrowIfCancellationRequested();
        RecoveryFile.SetCompression(file, true);
    }, token);

    private SafeFileHandle Enter(RecoveryDirectories pins)
    {
        pins.Pin(RecoveryPolicy.Parent(RecoveryPolicy.StoreBase));
        pins.Pin(_directory, create: true);
        // An exclusive NTFS lease is process-wide and released even on termination.
        // Contention is reported as an I/O failure; callers can retry later.
        return RecoveryFile.Lock(Path.Combine(_directory, "vault.lock"));
    }

    private string Name(Guid id, string kind) => Path.Combine(_directory, $"{id:N}.{kind}");

    private static Journal ReadJournal(SafeFileHandle record, Guid id)
    {
        Journal? journal;
        try { journal = JsonSerializer.Deserialize<Journal>(RecoveryFile.ReadSmall(record, 8192)); }
        catch (JsonException ex) { throw new IOException("Invalid recovery journal; no files moved.", ex); }
        if (journal is not { Version: 1, Bytes: > 0 and <= 1024, Sha256.Length: 64 } ||
            journal.Id != id || !RecoveryPolicy.IsCandidate(journal.Root, journal.Path) ||
            journal.File.Index == 0 || journal.Parent.Index == 0 || journal.File.Volume != journal.Parent.Volume)
            throw new IOException("Invalid recovery journal; no files moved.");
        return journal;
    }

    private static void VerifyPayload(SafeFileHandle file, Journal journal)
    {
        var bytes = RecoveryFile.ReadSmall(file, 1024);
        if (RecoveryFile.Id(file) != journal.File || bytes.Length != journal.Bytes ||
            !RecoveryPolicy.IsGenerated(bytes) || Convert.ToHexString(SHA256.HashData(bytes)) != journal.Sha256)
            throw new IOException("Payload identity or contents changed; no files moved.");
    }

    // Reconciliation changes metadata only. Never infer a completed restore merely
    // from a missing blob or a path occupied by a different file.
    private string Reconcile(Journal journal, SafeFileHandle record, string kind, RecoveryDirectories pins)
    {
        var blob = Name(journal.Id, "blob");
        var exists = RecoveryFile.Exists(blob);
        if (kind is "aborted" or "restored")
        {
            if (exists) throw new IOException("Unexpected payload for a terminal recovery entry.");
            return kind;
        }
        string resolved;
        if (exists)
        {
            using var file = RecoveryFile.OpenRead(blob, allowCompressed: true);
            VerifyPayload(file, journal);
            resolved = "staged";
        }
        else
        {
            if (kind == "staged") throw new IOException("Staged payload is missing; journal retained.");
            if (RecoveryFile.Id(pins.Pin(RecoveryPolicy.Parent(journal.Path))) != journal.Parent)
                throw new IOException("Original directory changed during transaction.");
            using var file = RecoveryFile.OpenRead(journal.Path, allowCompressed: true);
            VerifyPayload(file, journal);
            resolved = kind == "staging" ? "aborted" : "restored";
        }
        if (kind != resolved) RecoveryFile.Move(record, Name(journal.Id, resolved));
        return resolved;
    }

    private static void Transfer(SafeFileHandle record, SafeFileHandle file, string source, string destination,
        string committed, string rolledBack)
    {
        bool moved = false;
        try
        {
            RecoveryFile.Move(file, destination);
            moved = true;
            RecoveryFile.Move(record, committed);
        }
        catch (IOException failure)
        {
            try
            {
                if (moved) RecoveryFile.Move(file, source);
                RecoveryFile.Move(record, rolledBack);
            }
            catch (IOException rollback)
            {
                throw new IOException("Move and rollback could not finish. Intent and data retained for recovery.",
                    new AggregateException(failure, rollback));
            }
            throw;
        }
    }
}
