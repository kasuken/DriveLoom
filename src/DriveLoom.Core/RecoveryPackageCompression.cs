using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace DriveLoom.Core;

/// <summary>Changes NTFS compression in place on verified managed libraries in the default NuGet cache.</summary>
public static partial class PackageCompression
{
    private static readonly string Cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".nuget", "packages");
    private const int MaxDll = 256 * 1024 * 1024, MaxArchive = 512 * 1024 * 1024;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_.-]{0,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageId();
    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?(?:-[a-z0-9][a-z0-9.-]*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageVersion();
    [GeneratedRegex(@"^net(?:standard|coreapp)?[0-9]+(?:\.[0-9]+)*(?:-[a-z][a-z0-9.]*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Framework();

    /// <summary>A lexical prefilter; a matching name alone is not sufficient to change any file.</summary>
    public static bool IsPackageAsset(string path)
    {
        if (!OperatingSystem.IsWindows() || !RecoveryPolicy.PlainPath(path) || !RecoveryPolicy.Within(path, Cache)) return false;
        var parts = path[(Cache.Length + 1)..].Split('\\');
        return parts.Length == 5 && PackageId().IsMatch(parts[0]) && PackageVersion().IsMatch(parts[1]) &&
            parts[2] == "lib" && Framework().IsMatch(parts[3]) && parts[4].Length > 4 &&
            !parts[4].StartsWith('.') && parts[4].EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Sets or clears native compression and returns the signed reduction in physical allocation.
    /// Compression requires a cold file; decompression still verifies identity and bytes, but not age.</summary>
    public static Task<long> SetAsync(string path, long expectedBytes, bool compress, CancellationToken token = default) =>
        Task.Run(() =>
        {
            if (!IsPackageAsset(path) || expectedBytes is <= 0 or > MaxDll) throw new IOException("Not a supported NuGet library.");
            var parts = path[(Cache.Length + 1)..].Split('\\');
            var versionDirectory = Path.Combine(Cache, parts[0], parts[1]);
            using var pins = new RecoveryDirectories();
            pins.Pin(RecoveryPolicy.Parent(path));
            RecoveryPolicy.CheckAncestors(RecoveryPolicy.Parent(path), checkBuild: false);
            using var file = RecoveryFile.OpenCompress(path);
            if (RandomAccess.GetLength(file) != expectedBytes) throw new IOException("Library size changed.");
            if (compress) RecoveryFile.CheckOld(file, DateTime.UtcNow.AddDays(-30), includeAccess: true);
            var metadata = pins.PinFile(Path.Combine(versionDirectory, ".nupkg.metadata"));
            var nuspec = pins.PinFile(Path.Combine(versionDirectory, parts[0] + ".nuspec"));
            CheckMetadata(metadata);
            CheckManifest(RecoveryFile.ReadSmall(nuspec, 256 * 1024), parts[0], parts[1]);

            var package = Path.Combine(versionDirectory, $"{parts[0]}.{parts[1]}.nupkg");
            using var archiveFile = RecoveryFile.OpenRead(package);
            if (RandomAccess.GetLength(archiveFile) is <= 0 or > MaxArchive) throw new IOException("Unsupported package archive size.");
            using var archiveStream = new FileStream(archiveFile, FileAccess.Read);
            var sidecar = pins.PinFile(package + ".sha512");
            var digest = Encoding.ASCII.GetString(RecoveryFile.ReadSmall(sidecar, 128)).Trim();
            if (Convert.ToBase64String(Hash(archiveStream, HashAlgorithmName.SHA512, MaxArchive, token)) != digest)
                throw new IOException("Local package archive differs from its stored digest.");

            using var stream = new FileStream(file, FileAccess.Read);
            ValidateAssembly(stream);
            stream.Position = 0;
            CheckArchiveBounds(archiveStream);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);
            var specEntry = Entry(archive, parts[0] + ".nuspec");
            if (specEntry.Length is <= 0 or > 256 * 1024) throw new IOException("Unsupported package manifest size.");
            using (var spec = specEntry.Open())
            {
                var bytes = new byte[(int)specEntry.Length];
                spec.ReadExactly(bytes);
                if (spec.ReadByte() != -1) throw new IOException("Invalid archived manifest length.");
                CheckManifest(bytes, parts[0], parts[1]);
            }
            var asset = Entry(archive, string.Join('/', parts[2..]));
            if (asset.Length != expectedBytes) throw new IOException("Archived assembly length does not match.");
            using var archived = asset.Open();
            if (!Hash(stream, HashAlgorithmName.SHA256, expectedBytes, token)
                    .AsSpan().SequenceEqual(Hash(archived, HashAlgorithmName.SHA256, expectedBytes, token)))
                throw new IOException("Installed assembly differs from its package.");

            token.ThrowIfCancellationRequested();
            RecoveryPolicy.CheckAncestors(RecoveryPolicy.Parent(path), checkBuild: false);
            var before = RecoveryFile.Allocation(file);
            RecoveryFile.SetCompression(file, compress);
            return before - RecoveryFile.Allocation(file);
        }, token);

    private static void CheckArchiveBounds(Stream stream)
    {
        // Ordinary NuGet archives have a single-disk EOCD and no ZIP comment. Bound
        // the central directory before letting ZipArchive materialize its entries.
        Span<byte> end = stackalloc byte[22];
        if (stream.Length < end.Length) throw new IOException("Incomplete package archive.");
        stream.Position = stream.Length - end.Length;
        stream.ReadExactly(end);
        uint bytes = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        uint start = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(end) != 0x06054b50 ||
            BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) != 0 || !end[8..10].SequenceEqual(end[10..12]) ||
            BinaryPrimitives.ReadUInt16LittleEndian(end[10..]) is 0 or > 8192 || bytes > 4 * 1024 * 1024 ||
            (long)start + bytes != stream.Length - end.Length || BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != 0)
            throw new IOException("Unsupported or oversized NuGet archive directory.");
        stream.Position = 0;
    }

    private static ZipArchiveEntry Entry(ZipArchive archive, string name)
    {
        var matches = archive.Entries.Where(e => name.Equals(e.FullName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : throw new IOException("No unique matching package entry.");
    }

    private static void CheckMetadata(SafeFileHandle metadata)
    {
        try
        {
            using var json = JsonDocument.Parse(RecoveryFile.ReadSmall(metadata, 16 * 1024));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var v) ||
                v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int format) || format != 2 ||
                !root.TryGetProperty("contentHash", out var hash) || hash.ValueKind != JsonValueKind.String ||
                !Convert.TryFromBase64String(hash.GetString() ?? "", new byte[64], out var size) || size != 64)
                throw new IOException("Unrecognized NuGet installation metadata.");

        }
        catch (JsonException ex) { throw new IOException("Invalid NuGet installation metadata.", ex); }
    }

    private static void CheckManifest(byte[] bytes, string id, string version)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(bytes),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 256 * 1024 });
            var document = XDocument.Load(reader);
            if (document.Root is not { Name.LocalName: "package" } spec) throw new IOException("Invalid NuGet manifest.");
            XNamespace ns = spec.Name.Namespace;
            var groups = spec.Elements(ns + "metadata").ToArray();
            if (groups.Length != 1 || !Matches(groups[0], ns + "id", id) || !Matches(groups[0], ns + "version", version))
                throw new IOException("Package identity does not match the cache path.");
        }
        catch (XmlException ex) { throw new IOException("Invalid NuGet manifest.", ex); }

        static bool Matches(XElement parent, XName name, string expected) =>
            parent.Elements(name).Select(e => e.Value).SequenceEqual([expected], StringComparer.OrdinalIgnoreCase);
    }

    private static void ValidateAssembly(Stream stream)
    {
        try
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (!pe.PEHeaders.IsDll || !pe.HasMetadata || pe.PEHeaders.CorHeader is null || !pe.GetMetadataReader().IsAssembly)
                throw new IOException("Not a managed assembly.");
        }
        catch (BadImageFormatException ex) { throw new IOException("Not a valid managed assembly.", ex); }
    }

    private static byte[] Hash(Stream stream, HashAlgorithmName algorithm, long limit, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(algorithm);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int n = stream.Read(buffer);
                if (n == 0) break;
                if ((limit -= n) < 0) throw new IOException("Package entry exceeds verification limits.");
                hash.AppendData(buffer, 0, n);
            }
            return hash.GetHashAndReset();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
