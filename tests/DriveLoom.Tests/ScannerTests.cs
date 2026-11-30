using System.Diagnostics;
using System.IO;
using DriveLoom.Core;
using Xunit;

namespace DriveLoom.Tests;

public sealed class ScannerTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("DriveLoom-scanner-");
    private readonly DiskScanner _scanner = new();

    [Fact]
    public async Task Directory_bytes_sum_visible_descendants_and_count_only_files()
    {
        Put("one.txt", "1");
        Put(@"a\b\two.txt", "22");
        Directory.CreateDirectory(At(@"a\empty"));

        var result = await Scan();

        Assert.Equal(_fixture.FullName, result.Root);
        Assert.Equal(2, result.FileCount);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(3, result.Tree.Bytes);
        var a = Assert.Single(result.Tree.Children, n => n.Name == "a");
        Assert.True(a.IsDirectory);
        Assert.Equal(2, a.Bytes);
        var empty = Assert.Single(a.Children, n => n.Name == "empty");
        Assert.Empty(empty.Children);
        var leaf = Assert.Single(Assert.Single(a.Children, n => n.Name == "b").Children);
        Assert.Equal(At(@"a\b\two.txt"), leaf.FullPath);
        Assert.False(leaf.IsDirectory);
    }

    [Theory]
    [InlineData(@"app\bin\Debug", ".NET build output")]
    [InlineData(@"app\.vs", "Visual Studio")]
    [InlineData(@".nuget\packages", "NuGet")]
    [InlineData(@"app\node_modules", "JavaScript")]
    [InlineData(@"app\target", "Rust")]
    [InlineData(@"app\__pycache__", "Python")]
    [InlineData(@"app\.idea", "IDE storage")]
    [InlineData(@".ollama\models\blobs", "Local LLM weights")]
    [InlineData(@".codex\sessions", "AI session footprint")]
    [InlineData(@"app\logs", "Logs")]
    [InlineData(@"app\Cache", "Caches")]
    [InlineData(@"app\CrashDumps", "Crash inventory")]
    public async Task Known_folder_inventory_is_aggregated_not_repeated_per_file(string folder, string category)
    {
        Put(Path.Join(folder, "package", "one"), "123");
        Put(Path.Join(folder, "package", "two"), "45");

        var result = await Scan();

        var finding = Assert.Single(result.Findings);
        Assert.Equal(category, finding.Category);
        Assert.Equal(5, finding.Bytes);
        Assert.False(finding.CanReview);
    }

    [Fact]
    public async Task Generated_files_keep_individual_paths_without_marking_other_build_files_reviewable()
    {
        string generated = Put(@"src\obj\Debug\net10.0\Sample.GlobalUsings.g.cs", "generated fixture");
        string other = Put(@"src\obj\Debug\net10.0\hand-authored.cs", "fixture");

        var result = await Scan();

        var finding = Assert.Single(result.Findings, f => f.Path == generated);
        Assert.Equal(RecoveryPolicy.IsCandidate(result.Root, generated), finding.CanReview);
        Assert.DoesNotContain(result.Findings, f => f.Path == other || (f.Path != generated && f.CanReview));
    }

    [Fact]
    public async Task Large_file_threshold_is_strictly_greater_than_one_hundred_MiB()
    {
        const long boundary = 100L << 20;
        using (var file = File.Create(At("exact.file")))
            file.SetLength(boundary);
        using (var file = File.Create(At("greater.file")))
            file.SetLength(boundary + 1);

        var result = await Scan();

        var large = Assert.Single(result.Findings);
        Assert.Equal(At("greater.file"), large.Path);
        Assert.Equal(boundary + 1, large.Bytes);
        Assert.False(large.CanReview);
    }

    [Fact]
    public async Task Age_uses_last_write_and_only_archives_or_downloads_qualify()
    {
        var old = DateTime.UtcNow.AddDays(-31);
        var archive = Put("old.ZIP", "1");
        var download = Put(@"Downloads\nested\notes.txt", "22");
        File.SetLastWriteTimeUtc(archive, old);
        File.SetLastWriteTimeUtc(download, old);
        File.SetLastWriteTimeUtc(Put("other.txt", "3"), old);
        File.SetLastWriteTimeUtc(Put("recent.zip", "4"), DateTime.UtcNow.AddDays(-29));

        var result = await Scan();

        Assert.Equal(new[] { archive, download }.Order(), result.Findings.Select(f => f.Path).Order());
        Assert.All(result.Findings, f => Assert.False(f.CanReview));
    }

    [Fact]
    public async Task Optional_duplicates_require_equal_contents_and_identify_one_deterministic_keeper()
    {
        string a = Put("a", "123");
        string b = Put("b", "123");
        string c = Put(@"nested\c", "123");
        Put("same-size-only", "ABC");
        Put("prefix-only", "1234");

        Assert.Empty((await Scan()).Duplicates);
        var result = await Scan(duplicates: true);

        var set = Assert.Single(result.Duplicates);
        Assert.Equal(a, set.Keeper);
        Assert.Equal(new[] { b, c }, set.Copies);
        Assert.Equal(3, set.BytesPerFile);
    }

    [Fact]
    public async Task Matching_main_streams_with_additional_named_data_are_not_duplicate_copies()
    {
        var path = Put("a", "ordinary main stream");
        Put("b", "ordinary main stream");
        File.WriteAllText(path + ":synthetic-note", "distinct stream");

        var result = await Scan(duplicates: true);

        Assert.Equal(2, result.FileCount);
        Assert.Empty(result.Duplicates);
        Assert.Equal(1, result.Skipped);
    }

    [Fact]
    public async Task Unique_sizes_are_not_opened_and_incomplete_hash_reads_are_counted()
    {
        var unique = Put("unique", "1234");
        var locked = Put("locked", "123");
        Put("same", "123");
        using var heldUnique = File.Open(unique, FileMode.Open, FileAccess.Read, FileShare.None);
        using var heldSame = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = await Scan(duplicates: true);

        Assert.Empty(result.Duplicates);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(3, result.FileCount);
    }

    [Theory]
    [InlineData(@"Docker\wsl\data\ext4.vhdx", "Docker / WSL")]
    [InlineData("checkpoint.avhdx", "Docker / WSL")]
    [InlineData(@".copilot\session-state\one\events.db", "AI session footprint")]
    [InlineData(@".claude\projects\example\history.jsonl", "AI session footprint")]
    [InlineData(@".aider.input.history", "AI session footprint")]
    [InlineData("synthetic.dmp", "Crash inventory")]
    public async Task Managed_or_private_files_are_inventoried_without_opening_for_hash(string name, string category)
    {
        var path = Put(name, "same");
        Put("ordinary", "same");
        using var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = await Scan(duplicates: true);

        Assert.Equal(2, result.FileCount);
        Assert.Equal(0, result.Skipped);
        Assert.Empty(result.Duplicates);
        Assert.Contains(result.Findings, f => f.Category == category && !f.CanReview);
    }

    [Theory]
    [InlineData(@".claude\projects\fixture\history.jsonl")]
    [InlineData(@".codex\sessions\2026\session.jsonl")]
    [InlineData(@".copilot\session-state\example\events.jsonl")]
    public async Task Supported_transcripts_have_individual_rows_even_when_locked(string name)
    {
        var path = Put(name, "same");
        Put("peer", "same");
        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = await Scan(duplicates: true);

        var row = Assert.Single(result.Findings, f => f.Path == path);
        Assert.False(row.CanReview);
        Assert.Equal(4, row.Bytes);
        Assert.Contains("redacted outline", row.Explanation);
        Assert.Empty(result.Duplicates);
        Assert.Equal(0, result.Skipped);
    }

    [Fact]
    public async Task A_lookalike_package_cache_does_not_offer_NTFS_compression()
    {
        var path = Put(@".nuget\packages\demo\1.0.0\lib\net10.0\demo.dll", "");
        using (var file = File.OpenWrite(path))
            file.SetLength(1024 * 1024);

        var result = await Scan();

        Assert.Single(result.Findings, f => f.Category == "NuGet");
        Assert.DoesNotContain(result.Findings, f => f.Category == "NuGet assembly");
    }

    [Fact]
    public async Task Selection_inside_an_agent_store_inherits_the_no_content_rule()
    {
        Put(@".codex\deep\one.dat", "same");
        Put(@".codex\deep\two.dat", "same");
        var result = await _scanner.ScanAsync(At(@".codex\deep"), new(true));
        Assert.Equal(2, result.FileCount);
        Assert.Empty(result.Duplicates);
        Assert.Equal("AI session footprint", Assert.Single(result.Findings).Category);
    }

    [Theory]
    [InlineData(".git")]
    [InlineData(@"AppData\Local\DriveLoom")]
    [InlineData("System Volume Information")]
    public async Task Protected_subtrees_are_excluded_even_when_a_descendant_is_picked(string excluded)
    {
        Put(Path.Join(excluded, "private", "data.txt"), "not inventoried");
        Put("visible.txt", "1");

        var all = await Scan();
        var nested = await _scanner.ScanAsync(At(Path.Join(excluded, "private")), new());

        Assert.Equal(1, all.FileCount);
        Assert.Equal(1, all.Skipped);
        Assert.Equal(1, all.Tree.Bytes);
        Assert.Empty(nested.Tree.Children);
        Assert.Equal(1, nested.Skipped);
    }

    [Fact]
    public async Task Offline_and_system_entries_are_skipped_not_opened()
    {
        var offline = Put("offline", "same");
        var system = Put("system", "same");
        try
        {
            File.SetAttributes(offline, FileAttributes.Offline);
            File.SetAttributes(system, FileAttributes.System);
            var result = await Scan(duplicates: true);
            Assert.Empty(result.Tree.Children);
            Assert.Empty(result.Duplicates);
            Assert.Equal(2, result.Skipped);
        }
        finally
        {
            File.SetAttributes(offline, FileAttributes.Normal);
            File.SetAttributes(system, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task Junctions_are_not_followed_during_recursion_or_from_a_selected_child()
    {
        Directory.CreateDirectory(At("picked"));
        Put(@"target\sub\sentinel.txt", "outside picked");
        // Junctions on NTFS don't require developer mode or CreateSymbolicLink privilege.
        using var command = Process.Start(new ProcessStartInfo("cmd.exe", @"/d /c mklink /J picked\junction target")
        {
            WorkingDirectory = _fixture.FullName, UseShellExecute = false, CreateNoWindow = true
        });
        Assert.NotNull(command);
        await command.WaitForExitAsync();
        Assert.Equal(0, command.ExitCode);
        try
        {
            var contents = await _scanner.ScanAsync(At("picked"), new(true));
            var nested = await _scanner.ScanAsync(At(@"picked\junction\sub"), new(true));

            Assert.Equal(0, contents.FileCount);
            Assert.Equal(1, contents.Skipped);
            Assert.Equal(0, nested.FileCount);
            Assert.Equal(1, nested.Skipped);
        }
        finally { Directory.Delete(At(@"picked\junction")); }
    }

    [Fact]
    public async Task Cancelled_scan_does_not_return_a_partial_result()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _scanner.ScanAsync(_fixture.FullName, new(true), cancelled.Token));
    }

    [Theory]
    [InlineData(@"\\server\share")]
    [InlineData(@"\\?\C:\")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"C:\example.txt:stream")]
    [InlineData("relative")]
    public async Task Non_local_device_and_stream_selectors_are_rejected_without_scanning(string selector)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _scanner.ScanAsync(selector, new()));
    }

    private Task<ScanResult> Scan(bool duplicates = false) => _scanner.ScanAsync(_fixture.FullName, new(duplicates));
    private string At(string relative) => Path.Combine(_fixture.FullName, relative);
    private string Put(string relative, string data)
    {
        string path = At(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException());
        File.WriteAllText(path, data);
        return path;
    }
    public void Dispose() => _fixture.Delete(recursive: true);
}
