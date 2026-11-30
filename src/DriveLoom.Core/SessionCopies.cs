namespace DriveLoom.Core;

/// <summary>Bounded local I/O for explicit session backups. Never replaces or moves the source.</summary>
public static class SessionCopies
{
    public const int MaxSessionBytes = 16 * 1024 * 1024;
    public const int MaxArchiveBytes = MaxSessionBytes + 1024 * 1024;

    public static byte[] ReadSession(string root, string path)
    {
        using var input = SessionOutline.OpenSession(root, path);
        if (input.Length > MaxSessionBytes) throw new IOException("Session backups are limited to 16 MiB per file.");
        var raw = new byte[(int)input.Length];
        input.ReadExactly(raw);
        return raw;
    }

    public static byte[] ReadArchive(string directory, string path)
    {
        CheckStore(directory);
        if (!string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(path) != ".dlbackup" || !RecoveryPolicy.PlainPath(path))
            throw new IOException("Choose a DriveLoom backup inside the local session backup directory.");
        using var pins = new RecoveryDirectories();
        pins.Pin(directory);
        using var input = RecoveryFile.OpenRead(path);
        return RecoveryFile.ReadSmall(input, MaxArchiveBytes);
    }

    public static string WriteNew(string directory, byte[] bytes, bool encrypted)
    {
        CheckStore(directory);
        if (bytes.Length > (encrypted ? MaxArchiveBytes : MaxSessionBytes)) throw new IOException("Session data exceeds the limit.");
        using var pins = new RecoveryDirectories();
        pins.Pin(directory, create: true);
        string prefix = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        string path = Path.Combine(directory, prefix + (encrypted ? ".dlbackup" : ".restored.jsonl"));
        using var handle = RecoveryFile.CreateJournal(path + ".partial");
        RandomAccess.Write(handle, bytes, 0);
        RandomAccess.FlushToDisk(handle);
        RecoveryFile.Move(handle, path);
        return path;
    }

    private static void CheckStore(string directory)
    {
        if (!RecoveryPolicy.PlainPath(directory) || !RecoveryPolicy.Within(directory, RecoveryPolicy.StoreBase))
            throw new IOException("Session backups require a local NTFS directory inside DriveLoom application data.");
    }
}
