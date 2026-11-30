using System.IO;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DriveLoom.Core;
using Xunit;

namespace DriveLoom.Tests;

public sealed class PackageCompressionTests : IDisposable
{
    private readonly string _id = "driveloom-test-" + Guid.NewGuid().ToString("N");
    private readonly string _root, _directory, _dll;
    private readonly byte[] _assembly;

    public PackageCompressionTests()
    {
        _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", _id);
        _directory = Path.Combine(_root, "1.0.0");
        _dll = Path.Combine(_directory, "lib", "net10.0", "Fixture.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(_dll)!);
        var image = File.ReadAllBytes(typeof(RecoveryVault).Assembly.Location);
        // An ordinary managed PE with a compressible overlay and cluster-aligned length.
        _assembly = new byte[((image.Length / 65536) + 10) * 65536];
        image.CopyTo(_assembly, 0);
        WritePackage(_assembly);
    }

    private string Spec => Path.Combine(_directory, _id + ".nuspec");
    private void WritePackage(byte[] contents)
    {
        string manifest = $"<package><metadata><id>{_id}</id><version>1.0.0</version></metadata></package>";
        File.WriteAllText(Spec, manifest);
        File.WriteAllBytes(_dll, contents);
        var package = Path.Combine(_directory, _id + ".1.0.0.nupkg");
        using (var stream = File.Create(package))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            using (var entry = archive.CreateEntry("lib/net10.0/Fixture.dll").Open()) entry.Write(contents);
            using var spec = archive.CreateEntry(_id + ".nuspec").Open();
            spec.Write(Encoding.UTF8.GetBytes(manifest));
        }
        var hash = Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(package)));
        File.WriteAllText(package + ".sha512", hash);
        File.WriteAllText(Path.Combine(_directory, ".nupkg.metadata"), JsonSerializer.Serialize(new { version = 2, contentHash = hash }));
        MakeCold();
    }

    private void MakeCold()
    {
        var old = DateTime.UtcNow.AddDays(-60);
        File.SetCreationTimeUtc(_dll, old);
        File.SetLastWriteTimeUtc(_dll, old);
        File.SetLastAccessTimeUtc(_dll, old);
    }

    [DllImport("kernel32.dll", EntryPoint = "GetCompressedFileSizeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint CompressedSize(string path, out uint high);

    [Fact]
    public async Task SetAsync_reports_measured_allocation_and_reverses_even_after_recent_use()
    {
        Assert.True(PackageCompression.IsPackageAsset(_dll));
        long saved = await PackageCompression.SetAsync(_dll, _assembly.Length, true);
        uint size = CompressedSize(_dll, out uint high);
        Assert.Equal(0u, high);
        Assert.Equal(_assembly.Length - size, saved);
        Assert.True(saved > 0);
        Assert.True(File.GetAttributes(_dll).HasFlag(FileAttributes.Compressed));
        Assert.Equal(_assembly, File.ReadAllBytes(_dll));
        File.SetLastWriteTimeUtc(_dll, DateTime.UtcNow);
        Assert.Equal(-saved, await PackageCompression.SetAsync(_dll, _assembly.Length, false));
        Assert.False(File.GetAttributes(_dll).HasFlag(FileAttributes.Compressed));
        Assert.Equal(_assembly, File.ReadAllBytes(_dll));
    }

    [Theory]
    [InlineData("runtimes\\win\\lib\\net10.0\\Fixture.dll")]
    [InlineData("lib\\net10.0\\Fixture.dll:notes")]
    [InlineData("lib\\net10.0\\Fixture.exe")]
    [InlineData("lib\\net10.0\\..\\net10.0\\Fixture.dll")]
    public void IsPackageAsset_rejects_noncanonical_asset_locations(string relative) =>
        Assert.False(PackageCompression.IsPackageAsset(Path.Combine(_directory, relative)));

    [Fact]
    public async Task Wrong_package_identity_prevents_compression()
    {
        File.WriteAllText(Spec, "<package><metadata><id>other</id><version>1.0.0</version></metadata></package>");
        await Assert.ThrowsAsync<IOException>(() => PackageCompression.SetAsync(_dll, _assembly.Length, true));
        Assert.False(File.GetAttributes(_dll).HasFlag(FileAttributes.Compressed));
    }

    [Fact]
    public async Task Installed_bytes_that_differ_from_the_archive_are_untouched()
    {
        var different = (byte[])_assembly.Clone();
        different[^1] = 123;
        File.WriteAllBytes(_dll, different);
        MakeCold();
        await Assert.ThrowsAsync<IOException>(() => PackageCompression.SetAsync(_dll, _assembly.Length, true));
        Assert.Equal(different, File.ReadAllBytes(_dll));
    }

    [Fact]
    public async Task A_genuine_package_entry_that_is_not_managed_code_is_untouched()
    {
        byte[] text = "This is not a PE."u8.ToArray();
        WritePackage(text);
        await Assert.ThrowsAsync<IOException>(() => PackageCompression.SetAsync(_dll, text.Length, true));
        Assert.Equal(text, File.ReadAllBytes(_dll));
    }

    [Fact]
    public async Task A_named_stream_on_a_managed_package_asset_vetoes_compression()
    {
        File.WriteAllText(_dll + ":notes", "preserve");
        MakeCold();
        await Assert.ThrowsAsync<IOException>(() => PackageCompression.SetAsync(_dll, _assembly.Length, true));
        Assert.Equal("preserve", File.ReadAllText(_dll + ":notes"));
    }

    [Fact]
    public async Task An_open_package_asset_vetoes_compression()
    {
        using var reader = File.OpenRead(_dll);
        await Assert.ThrowsAsync<IOException>(() => PackageCompression.SetAsync(_dll, _assembly.Length, true));
        Assert.False(File.GetAttributes(_dll).HasFlag(FileAttributes.Compressed));
    }

    [Fact]
    public async Task A_recently_accessed_assembly_is_not_compressed()
    {
        File.SetLastAccessTimeUtc(_dll, DateTime.UtcNow);
        await Assert.ThrowsAsync<IOException>(() => PackageCompression.SetAsync(_dll, _assembly.Length, true));
        Assert.False(File.GetAttributes(_dll).HasFlag(FileAttributes.Compressed));
    }

    [Fact]
    public async Task A_git_worktree_marker_inside_the_cache_disables_compression()
    {
        File.WriteAllText(Path.Combine(_directory, ".git"), "gitdir: missing");
        await Assert.ThrowsAsync<IOException>(() => PackageCompression.SetAsync(_dll, _assembly.Length, true));
        Assert.False(File.GetAttributes(_dll).HasFlag(FileAttributes.Compressed));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

public sealed class RecoveryTests : IDisposable
{
    private const string Manifest = """
        <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
        <TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>
        </PropertyGroup></Project>
        """;
    private static readonly byte[] Output = Encoding.UTF8.GetBytes(string.Join("\r\n",
        "// <auto-generated/>", "global using System;", "global using System.Collections.Generic;",
        "global using System.IO;", "global using System.Linq;", "global using System.Net.Http;",
        "global using System.Threading;", "global using System.Threading.Tasks;", ""));
    private readonly string _project;
    private readonly string _store;
    private readonly string _output;
    private readonly RecoveryVault _vault;

    public RecoveryTests()
    {
        var fixture = $"DriveLoomTests-{Guid.NewGuid():N}";
        _project = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "source", fixture);
        _store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveLoom", fixture);
        _output = Path.Combine(_project, "obj", "Debug", "net10.0", "Example.GlobalUsings.g.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(_output)!);
        File.WriteAllText(Path.Combine(_project, "Example.csproj"), Manifest);
        File.WriteAllBytes(_output, Output);
        AgeProject();
        _vault = new(_store);
    }

    private void AgeProject()
    {
        var old = DateTime.UtcNow.AddDays(-60);
        foreach (var file in Directory.GetFiles(_project, "*", SearchOption.AllDirectories))
        {
            File.SetCreationTimeUtc(file, old);
            File.SetLastWriteTimeUtc(file, old);
            File.SetLastAccessTimeUtc(file, old);
        }
        foreach (var dir in Directory.GetDirectories(_project, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length).Append(_project))
        {
            Directory.SetCreationTimeUtc(dir, old);
            Directory.SetLastWriteTimeUtc(dir, old);
        }
    }

    private Task Stage() => _vault.StageAsync(_project, _output, Output.Length);
    private string Stored(Guid id, string kind) => Path.Combine(_store, $"{id:N}.{kind}");

    [Fact]
    public async Task A_junction_in_the_source_path_vetoes_the_move()
    {
        var obj = Path.Combine(_project, "obj");
        var actual = Path.Combine(_project, "actual");
        Directory.Move(obj, actual);
        // Directory junctions don't require the symlink privilege. The command only
        // references fixed relative names in this test's private synthetic directory.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c mklink /J obj actual")
        { WorkingDirectory = _project, UseShellExecute = false, CreateNoWindow = true };
        using var process = Process.Start(start) ?? throw new IOException("Unable to create the fixture junction.");
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        try
        {
            await Assert.ThrowsAsync<IOException>(Stage);
            Assert.Equal(Output, File.ReadAllBytes(Path.Combine(actual, "Debug", "net10.0", "Example.GlobalUsings.g.cs")));
        }
        finally { Directory.Delete(obj); }
    }

    [Fact]
    public async Task Automatic_obj_imports_cannot_redefine_the_candidate()
    {
        File.WriteAllText(Path.Combine(_project, "obj", "Example.csproj.extra.targets"),
            "<Project><PropertyGroup><ImplicitUsings>disable</ImplicitUsings></PropertyGroup></Project>");
        AgeProject();
        await Assert.ThrowsAsync<IOException>(Stage);
        Assert.Equal(Output, File.ReadAllBytes(_output));
    }

    [Fact]
    public async Task A_conflicting_store_does_not_accept_new_files()
    {
        Directory.CreateDirectory(_store);
        File.WriteAllText(Path.Combine(_store, "notes.txt"), "preserve");
        await Assert.ThrowsAsync<IOException>(Stage);
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(_store, "notes.txt")));
        Assert.True(File.Exists(_output));
    }

    [Fact]
    public async Task Old_standard_output_round_trips_across_vault_instances()
    {
        Assert.True(RecoveryPolicy.IsCandidate(_project, _output));
        await Stage();
        Assert.False(File.Exists(_output));
        var reopened = new RecoveryVault(_store);
        var staged = Assert.Single(reopened.List());
        Assert.False(staged.Restored);
        Assert.Equal(_output, staged.OriginalPath);
        Assert.Equal(Output.Length, staged.Bytes);

        await reopened.RestoreAsync(staged.Id);
        Assert.Equal(Output, File.ReadAllBytes(_output));
        Assert.True(Assert.Single(_vault.List()).Restored);
    }

    [Fact]
    public async Task Ntfs_compression_only_operates_on_committed_payload_and_preserves_restore()
    {
        await Stage();
        var id = Assert.Single(_vault.List()).Id;
        File.WriteAllText(_output, "replacement");
        await _vault.CompressAsync(id);
        Assert.True(File.GetAttributes(Stored(id, "blob")).HasFlag(FileAttributes.Compressed));
        Assert.Equal("replacement", File.ReadAllText(_output));
        File.Delete(_output); // remove our synthetic conflict, not a vault operation
        await _vault.RestoreAsync(id);
        Assert.Equal(Output, File.ReadAllBytes(_output));
        await Assert.ThrowsAsync<IOException>(() => _vault.CompressAsync(id));
    }

    [Fact]
    public async Task Restore_never_overwrites_a_recreated_file()
    {
        await Stage();
        var id = Assert.Single(_vault.List()).Id;
        File.WriteAllText(_output, "new work");
        await Assert.ThrowsAsync<IOException>(() => _vault.RestoreAsync(id));
        Assert.Equal("new work", File.ReadAllText(_output));
        Assert.False(Assert.Single(_vault.List()).Restored);
    }

    [Theory]
    [InlineData("obj\\Debug\\net10.0\\notes.cs")]
    [InlineData("obj\\Debug\\net10.0\\Example.GlobalUsings.g.cs:notes")]
    [InlineData("obj\\Debug\\net10.0\\Example.GlobalUsings.g.cs.")]
    [InlineData("obj\\Debug\\net10.0\\..\\net10.0\\Example.GlobalUsings.g.cs")]
    [InlineData("obj\\Debug\\net10.0\\disk.vhdx")]
    [InlineData("cache\\__pycache__\\thing.pyc")]
    [InlineData(".git\\obj\\Debug\\net10.0\\Example.GlobalUsings.g.cs")]
    [InlineData("SAMPLE~1\\obj\\Debug\\net10.0\\Example.GlobalUsings.g.cs")]
    public void Preliminary_rule_excludes_unsafe_or_unproved_names(string relative)
    {
        Assert.False(RecoveryPolicy.IsCandidate(_project, Path.Combine(_project, relative)));
    }

    [Fact]
    public void Profile_volume_and_application_data_are_not_scan_roots_for_recovery()
    {
        Assert.False(RecoveryPolicy.IsCandidate(Path.GetPathRoot(_project)!, _output));
        Assert.False(RecoveryPolicy.IsCandidate(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), _output));
        Assert.False(RecoveryPolicy.IsCandidate(_store, Path.Combine(_store, @"Proj\obj\Debug\net10.0\Proj.GlobalUsings.g.cs")));
        Assert.Throws<ArgumentException>(() => new RecoveryVault(_project));
    }

    [Theory]
    [InlineData(".git", true)]
    [InlineData(".git", false)]
    [InlineData("HEAD", false)]
    [InlineData("Directory.Build.props", false)]
    public async Task Repository_or_build_override_vetoes_even_an_old_exact_output(string marker, bool directory)
    {
        var target = Path.Combine(_project, marker);
        if (directory) Directory.CreateDirectory(target);
        else File.WriteAllText(target, "synthetic marker; never executed");
        AgeProject();
        await Assert.ThrowsAsync<IOException>(Stage);
        Assert.Equal(Output, File.ReadAllBytes(_output));
        Assert.Empty(_vault.List());
    }

    [Fact]
    public async Task A_same_size_edit_is_not_generated_output()
    {
        byte[] edited = (byte[])Output.Clone();
        edited[^4] = (byte)'X';
        File.WriteAllBytes(_output, edited);
        AgeProject();
        await Assert.ThrowsAsync<IOException>(Stage);
        Assert.Equal(edited, File.ReadAllBytes(_output));
    }

    [Fact]
    public async Task A_scan_size_mismatch_vetoes_stage()
    {
        await Assert.ThrowsAsync<IOException>(() => _vault.StageAsync(_project, _output, Output.Length - 1));
        Assert.True(File.Exists(_output));
    }

    [Fact]
    public async Task A_recent_sibling_edit_vetoes_stage()
    {
        var sibling = Path.Combine(_project, "Program.cs");
        File.WriteAllText(sibling, "// draft");
        AgeProject();
        File.SetLastWriteTimeUtc(sibling, DateTime.UtcNow);
        await Assert.ThrowsAsync<IOException>(Stage);
        Assert.True(File.Exists(_output));
    }

    [Fact]
    public async Task A_recent_replacement_with_identical_bytes_vetoes_stage()
    {
        File.SetCreationTimeUtc(_output, DateTime.UtcNow);
        await Assert.ThrowsAsync<IOException>(Stage);
        Assert.True(File.Exists(_output));
    }

    [Fact]
    public async Task Another_reader_prevents_the_exclusive_move()
    {
        using var reader = File.OpenRead(_output);
        await Assert.ThrowsAsync<IOException>(Stage);
        Assert.True(File.Exists(_output));
    }

    [Fact]
    public async Task A_concurrent_vault_lease_blocks_stage()
    {
        Assert.Empty(_vault.List());
        using var lease = File.Open(Path.Combine(_store, "vault.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await Assert.ThrowsAsync<IOException>(Stage);
        Assert.True(File.Exists(_output));
    }

    [Fact]
    public async Task A_named_stream_on_an_otherwise_valid_file_vetoes_stage()
    {
        File.WriteAllText(_output + ":notes", "personal data");
        AgeProject();
        await Assert.ThrowsAsync<IOException>(Stage);
        Assert.Equal("personal data", File.ReadAllText(_output + ":notes"));
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    [Fact]
    public async Task A_hard_link_to_the_generated_file_vetoes_stage()
    {
        Assert.True(CreateHardLink(Path.Combine(_project, "alias.cs"), _output, IntPtr.Zero));
        AgeProject();
        await Assert.ThrowsAsync<IOException>(Stage);
        Assert.True(File.Exists(_output));
    }

    [Fact]
    public async Task Restore_rejects_replaced_parent_even_if_path_is_free()
    {
        await Stage();
        var id = Assert.Single(_vault.List()).Id;
        var parent = Path.GetDirectoryName(_output)!;
        Directory.Move(parent, parent + "-saved");
        Directory.CreateDirectory(parent);
        await Assert.ThrowsAsync<IOException>(() => _vault.RestoreAsync(id));
        Assert.True(File.Exists(Stored(id, "blob")));
        Assert.False(File.Exists(_output));
    }

    [Theory]
    [InlineData("staging", false, false)]
    [InlineData("staging", true, null)]
    [InlineData("restoring", false, false)]
    [InlineData("restoring", true, true)]
    public async Task Reopening_reconciles_either_side_of_an_interrupted_move(string intent, bool atSource, bool? restored)
    {
        await Stage();
        var id = Assert.Single(_vault.List()).Id;
        File.Move(Stored(id, "staged"), Stored(id, intent));
        if (atSource) File.Move(Stored(id, "blob"), _output);
        var entries = new RecoveryVault(_store).List();
        if (restored.HasValue) Assert.Equal(restored.Value, Assert.Single(entries).Restored);
        else Assert.Empty(entries);
        Assert.Equal(Output, File.ReadAllBytes(atSource ? _output : Stored(id, "blob")));
    }

    [Fact]
    public async Task A_substituted_blob_with_identical_bytes_cannot_be_restored_or_compressed()
    {
        await Stage();
        var id = Assert.Single(_vault.List()).Id;
        var blob = Stored(id, "blob");
        File.Move(blob, blob + ".saved");
        File.WriteAllBytes(blob, Output);
        await Assert.ThrowsAsync<IOException>(() => _vault.RestoreAsync(id));
        await Assert.ThrowsAsync<IOException>(() => _vault.CompressAsync(id));
        Assert.False(File.Exists(_output));
    }

    public void Dispose()
    {
        if (Directory.Exists(_project)) Directory.Delete(_project, recursive: true);
        if (Directory.Exists(_store)) Directory.Delete(_store, recursive: true);
    }
}
