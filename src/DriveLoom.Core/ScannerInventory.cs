namespace DriveLoom.Core;

/// <summary>Inventory labels are hints based on names, never evidence that something is safe to remove.</summary>
internal static class ScannerInventory
{
    internal sealed record Group(string Label, string Explanation, int Priority = 1);
    internal readonly record struct Context(Group? Group, bool MetadataOnly, bool Downloads);

    private static readonly Group Build = new(".NET build output", "Build directory; may contain hand-authored files.");
    private static readonly Group Vs = new("Visual Studio", "Visual Studio workspace, component cache, or build database.", 2);
    private static readonly Group NuGet = new("NuGet", "Local NuGet package or download cache.", 2);
    private static readonly Group Js = new("JavaScript", "JavaScript dependencies, package store, or build output.", 2);
    private static readonly Group Rust = new("Rust", "Cargo build output, package store, or Rust toolchain.");
    private static readonly Group Python = new("Python", "Python bytecode, environment, or package cache.", 2);
    private static readonly Group Ide = new("IDE storage", "Editor workspace, extensions, or IDE caches.", 2);
    private static readonly Group Container = new("Docker / WSL", "Container or Linux subsystem storage; metadata only.", 3);
    private static readonly Group Models = new("Local LLM weights", "Local model weights or model store.", 3);
    private static readonly Group Sessions = new("AI session footprint", "Agent storage footprint; contents are never inspected.", 4);
    private static readonly Group Logs = new("Logs", "Log storage; retention needs depend on the application.");
    private static readonly Group Cache = new("Caches", "Application cache; review in the owning application.");
    private static readonly Group Crashes = new("Crash inventory", "Crash dump or Windows error report; metadata only.", 3);

    private static readonly HashSet<string> DiskExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".vhd", ".vhdx", ".avhd", ".avhdx", ".vhds", ".vhdset", ".vhdpmem", ".vmdk", ".vdi",
        ".vfd", ".qcow", ".qcow2", ".qed", ".hdd", ".hds", ".img", ".iso", ".raw", ".dmg", ".sparseimage",
        ".wim", ".swm", ".esd", ".vsv", ".vmrs", ".vmgs", ".vmem", ".vmss", ".vmsn", ".rct", ".mrt"
    };
    private static readonly HashSet<string> Archives = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".cab", ".nupkg", ".whl"
    };

    internal static Context Enter(Context previous, string path)
    {
        string name = Path.GetFileName(path).ToLowerInvariant();
        string parent = Path.GetFileName(Path.GetDirectoryName(path))?.ToLowerInvariant() ?? "";
        Group? group = name switch
        {
            ".claude" or ".claude-desktop" or "claude" or ".codex" or ".copilot" or ".cursor" or "cursor" or
            ".gemini" or ".aider" or ".continue" or ".opencode" or "opencode" or ".windsurf" or "windsurf" or
            "github-copilot" or "github.copilot" or "github.copilot-chat" or "chatsessions" or "chattranscripts" or
            "agent-transcripts" or "transcripts" or "session-state" => Sessions,
            "sessions" or "conversations" or "chat-history" or "chathistory" => Sessions,
            ".vs" or "componentmodelcache" or "visualstudio" or "servicehub" => Vs,
            ".nuget" or "nuget" or "nugetfallbackfolder" => NuGet,
            "node_modules" or "npm-cache" or ".npm" or ".pnpm" or ".pnpm-store" or "pnpm-store" or
            ".yarn" or ".next" or ".parcel-cache" or ".turbo" => Js,
            "cache" or "store" when parent is "yarn" or "pnpm" => Js,
            ".cargo" or ".rustup" or "target" => Rust,
            "__pycache__" or ".venv" or "venv" or "site-packages" or ".pytest_cache" or ".ruff_cache" or
            ".mypy_cache" or ".tox" or "pip" or "uv-cache" => Python,
            "cache" when parent == "uv" => Python,
            ".idea" or ".vscode" or ".vscode-insiders" or "jetbrains" or "workspacestorage" or "globalstorage" => Ide,
            "code" or "code - insiders" when parent is "roaming" => Ide,
            ".docker" or "docker" or "dockerdesktop" or "wsl" or "lxss" => Container,
            ".ollama" or ".lmstudio" or "huggingface" or "lm-studio" => Models,
            "bin" or "obj" or "testresults" => Build,
            "crashdumps" or "crashpad" or "wer" => Crashes,
            "logs" => Logs,
            "cache" or ".cache" or "caches" or "gpucache" or "code cache" => Cache,
            _ => null
        };
        bool metadataOnly = previous.MetadataOnly || group == Sessions || group == Container || group == Crashes ||
            name is "workspacestorage" or "globalstorage";
        if (group is null || previous.Group?.Priority >= group.Priority)
            group = previous.Group;
        return new(group, metadataOnly, previous.Downloads || name == "downloads");
    }

    internal static void RecordFile(string root, string path, ScanEntry entry, Context context, long cutoff,
        List<Finding> findings, out bool mayHash)
    {
        string ext = Path.GetExtension(entry.Name).ToLowerInvariant();
        bool disk = DiskExtensions.Contains(ext);
        bool session = ext is ".jsonl" or ".ndjson" or ".vscdb" ||
            entry.Name.StartsWith(".aider.chat.history", StringComparison.OrdinalIgnoreCase) ||
            entry.Name.Equals(".aider.input.history", StringComparison.OrdinalIgnoreCase);
        bool package = ext == ".dll" && entry.Length >= 1024 * 1024 &&
            !context.MetadataOnly && PackageCompression.IsPackageAsset(path);
        Group? kind = disk ? Container : session ? Sessions : ext switch
        {
            ".gguf" or ".ggml" or ".safetensors" or ".onnx" or ".pth" or ".pt" => Models,
            ".bin" when entry.Name.StartsWith("pytorch_model", StringComparison.OrdinalIgnoreCase) => Models,
            ".dmp" or ".mdmp" or ".hdmp" or ".wer" => Crashes,
            ".pyc" or ".pyo" => Python,
            ".nupkg" or ".snupkg" => NuGet,
            ".suo" or ".ipch" => Vs,
            ".log" or ".etl" => Logs,
            _ => null
        };
        // JSONL alone is not evidence that a file is a transcript; still never hash it.
        if (kind == Sessions && context.Group != Sessions && ext is ".jsonl" or ".ndjson")
            kind = null;
        mayHash = !context.MetadataOnly && !session && !disk && !package && kind != Crashes &&
            (entry.Attributes & (FileAttributes.Encrypted | FileAttributes.SparseFile)) == 0;

        bool generated = entry.Name.EndsWith(".GlobalUsings.g.cs", StringComparison.OrdinalIgnoreCase) &&
            (path.Contains(@"\obj\Debug\net10.0\", StringComparison.OrdinalIgnoreCase) ||
             path.Contains(@"\obj\Release\net10.0\", StringComparison.OrdinalIgnoreCase));
        if (ext == ".jsonl" && SessionOutline.Supports(path))
        {
            findings.Add(new(path, Sessions.Label, entry.Length,
                "The scanner never opens this transcript. A redacted outline is available only if requested in the desktop app.", false));
        }
        else if (package)
        {
            findings.Add(new(path, "NuGet assembly", entry.Length,
                "Package asset eligible for optional reversible NTFS compression, not cleanup.", false));
        }
        else if (generated)
        {
            findings.Add(new(path, Build.Label, entry.Length, "SDK-generated global usings source.",
                !context.MetadataOnly && RecoveryPolicy.IsCandidate(root, path)));
        }
        else if (disk || (kind is not null && kind != context.Group && context.Group != Sessions &&
            (context.Group is null || kind.Priority > context.Group.Priority)))
        {
            kind ??= Container;
            findings.Add(new(path, kind.Label, entry.Length,
                disk ? "Virtual disk or disk image; measured by directory metadata, never opened." : kind.Explanation, false));
        }

        if (entry.Length > 100L * 1024 * 1024)
            findings.Add(new(path, "Large files", entry.Length, "Logical file size exceeds 100 MiB.", false));
        if (entry.LastWrite > 0 && entry.LastWrite < cutoff && (context.Downloads || Archives.Contains(ext)))
            findings.Add(new(path, "Old archives / downloads", entry.Length, "Last modified more than 30 days ago.", false));
    }
}
