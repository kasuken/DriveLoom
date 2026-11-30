using System.IO;
using System.Text.Json;

namespace DriveLoom.Core;

public sealed record SessionOutline(int User, int Assistant, int Tool, int Other, int Unreadable, bool Limited)
{
    private const int Limit = 64 * 1024;
    public static bool Supports(string file)
    {
        string normalized = file.Replace('/', '\\');
        return normalized.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            && new[] { @"\.claude\projects\", @"\.codex\sessions\", @"\.copilot\session-state\" }
                .Any(marker => normalized.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    public static Task<SessionOutline> ReadAsync(string root, string file) => Task.Run(() => Read(root, file));

    private static SessionOutline Read(string root, string file)
    {
        using var stream = OpenSession(root, file);
        var buffer = new byte[Limit + 1];
        int length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return Summarize(buffer, length);
    }

    internal static FileStream OpenSession(string root, string file)
    {
        string full = Path.GetFullPath(file);
        string relative = Path.GetRelativePath(root, full);
        if (!Supports(full) || !Path.IsPathFullyQualified(file) || full.StartsWith(@"\\", StringComparison.Ordinal)
            || full.AsSpan(2).Contains(':') || Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(@"..\", StringComparison.Ordinal))
            throw new InvalidOperationException("Only local session logs inside the scanned folder can be previewed.");
        using var drive = ScannerFileSystem.OpenDrive(full[..3]);
        var handle = ScannerFileSystem.OpenRelative(drive, full[3..], directory: false, ignoreCase: true);
        try
        {
            var info = ScannerFileSystem.Inspect(handle);
            if (info.Links != 1 || ScannerFileSystem.IsSpecial(info.Attributes) ||
                !full.Equals(ScannerFileSystem.CanonicalName(handle), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Linked or offline session files cannot be inspected.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    private static SessionOutline Summarize(byte[] buffer, int length)
    {
        bool limited = length > Limit;
        int user = 0, assistant = 0, tool = 0, other = 0, unreadable = 0, start = 0;
        for (int i = 0; i <= Math.Min(length, Limit); i++)
        {
            if (i < Math.Min(length, Limit) && buffer[i] != '\n') continue;
            if (i == Limit && limited) break;
            int count = i - start;
            if (count > 0 && buffer[i-1] == '\r') count--;
            if (count > 0)
            {
                try
                {
                    using var json = JsonDocument.Parse(buffer.AsMemory(start, count));
                    var item = json.RootElement;
                    string? role = Field(item, "role") ?? NestedRole(item, "message") ?? NestedRole(item, "payload") ?? Field(item, "type");
                    switch (role)
                    {
                        case "user": case "user.message": user++; break;
                        case "assistant": case "assistant.message": assistant++; break;
                        case "tool": case "tool_result": case "tool.execution_complete": tool++; break;
                        default: other++; break;
                    }
                }
                catch (JsonException) { unreadable++; }
            }
            start = i + 1;
        }
        return new(user, assistant, tool, other, unreadable, limited);
    }

    private static string? Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static string? NestedRole(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var child) ? Field(child, "role") : null;

    public override string ToString() =>
        $"User: {User:N0}   ·   Assistant: {Assistant:N0}   ·   Tool: {Tool:N0}   ·   Other: {Other:N0}\n" +
        $"{Unreadable:N0} unreadable records. {(Limited ? "First 64 KiB only." : "End of file reached.")} Message text and identifiers are withheld.";
}
