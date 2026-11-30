using DriveLoom.Core;

namespace DriveLoom.App;

internal static class Display
{
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
    internal static string Bytes(long bytes)
    {
        double n = bytes;
        int unit = 0;
        while (Math.Abs(n) >= 1024 && unit < Units.Length - 1) { n /= 1024; unit++; }
        return $"{n:0.##} {Units[unit]}";
    }
}

internal sealed record FindingRow(Finding Item, string Relative, bool Reviewable)
{
    public string Category => Item.Category;
    public long Bytes => Item.Bytes;
    public string Size => Display.Bytes(Bytes);
    public bool CanCompress => Bytes >= 1024 * 1024 && PackageCompression.IsPackageAsset(Item.Path);
    public string Action => Reviewable ? "Vault review" : CanCompress ? "NTFS" : "Inspect";
}

internal sealed record RecoveryRow(RecoveryEntry Entry)
{
    public string Size => Display.Bytes(Entry.Bytes);
    public string State => Entry.Restored ? "Restored" : "In vault";
    public string Time => Entry.StagedAt.LocalDateTime.ToString("g");
}
