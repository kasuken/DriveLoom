using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DriveLoom.Local;

internal sealed record SpaceRequest(Guid Id, long Bytes, DateTimeOffset Created);
internal sealed record Measurement(long Bytes, int Files, DateTimeOffset Time, int Skipped = 0);

internal sealed class LocalLedger(string directory)
{
    internal static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveLoom");
    internal string DirectoryPath { get; } = Path.GetFullPath(directory);
    private string Inbox => Path.Combine(DirectoryPath, "pending.json");

    internal SpaceRequest? Pending() => Read<SpaceRequest>(Inbox);

    internal SpaceRequest Propose(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        using var gate = Lock();
        var request = new SpaceRequest(Guid.NewGuid(), bytes, DateTimeOffset.UtcNow);
        Write(Inbox, request, replace: false);
        return request;
    }

    internal void Resolve(SpaceRequest request, bool reviewed)
    {
        using var gate = Lock();
        if (Pending()?.Id != request.Id)
            throw new IOException("The request has changed. Refresh the inbox before continuing.");
        File.Move(Inbox, Path.Combine(DirectoryPath, $"{request.Id:N}.{(reviewed ? "reviewed" : "dismissed")}.json"));
    }

    internal IReadOnlyList<Measurement> Measure(string root, long bytes, int files, int skipped = 0)
    {
        using var gate = Lock();
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant();
        var file = Path.Combine(DirectoryPath, "growth-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
        var series = (Read<Measurement[]>(file) ?? []).TakeLast(11)
            .Append(new Measurement(bytes, files, DateTimeOffset.UtcNow, skipped)).ToArray();
        Write(file, series, replace: true);
        return series;
    }

    private FileStream Lock()
    {
        var path = Path.Combine(DirectoryPath, "ledger.lock");
        CheckLinks(path);
        Directory.CreateDirectory(DirectoryPath);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static T? Read<T>(string file) where T : class
    {
        CheckLinks(file);
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 64 * 1024) throw new InvalidDataException("Local state exceeds its size limit.");
            return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException("Empty local state.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private void Write<T>(string file, T value, bool replace)
    {
        CheckLinks(file);
        Directory.CreateDirectory(DirectoryPath);
        var temp = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + ".writing");
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value);
            stream.Flush(flushToDisk: true);
        }
        try
        {
            // Windows indexers can briefly hold either name without delete sharing.
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(temp, file, replace); break; }
                catch (Exception ex) when (attempt < 4 && ex is IOException or UnauthorizedAccessException &&
                    (ex.HResult & 0xFFFF) is 5 or 32 or 33)
                { Thread.Sleep(25 << attempt); }
            }
        }
        finally { File.Delete(temp); } // Only our unpublished metadata, never a scanned file.
    }

    private static void CheckLinks(string file)
    {
        for (string? p = file; p != null; p = Path.GetDirectoryName(p))
        {
            try
            {
                if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("DriveLoom state cannot be accessed through a link.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
