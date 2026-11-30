using System.IO;
using DriveLoom.Core;

namespace DriveLoom.App;

internal static class SampleMap
{
    internal static ScanResult Create()
    {
        // A small, navigable specimen. Never read or write any of these paths.
        const string root = @"X:\Sample workspace";
        const long mib = 1024L * 1024;
        var findings = new List<Finding>();
        StorageNode Group(string folder, string category, params (string Name, int MiB)[] files)
        {
            var path = Path.Combine(root, folder);
            var items = files.Select(f =>
            {
                string file = Path.Combine(path, f.Name);
                findings.Add(new Finding(file, category, f.MiB * mib, "Illustrative, read-only sample item. This is not a file on your computer.", false));
                return new StorageNode(f.Name, file, f.MiB * mib, false, []);
            }).ToArray();
            return new StorageNode(folder, path, items.Sum(x => x.Bytes), true, items);
        }
        StorageNode[] folders =
        [
            Group("Model library", "Local models", ("inference-q4.gguf", 5620), ("embeddings.gguf", 960)),
            Group("Build outputs", ".NET build", ("symbols.pdb", 2130), ("release.binlog", 870)),
            Group("Packages", "Dependencies", ("toolchain.nupkg", 1320), ("assets.tgz", 560)),
            Group("Downloads", "Archive", ("dataset.zip", 1200), ("samples.zip", 290)),
            Group("Agent sessions", "Agent inventory", ("winter.jsonl", 610), ("spring.jsonl", 150)),
            Group("Diagnostics", "Logs", ("compile.log", 380), ("trace.log", 140))
        ];
        return new ScanResult(root, new StorageNode("Sample workspace", root, folders.Sum(x => x.Bytes), true, folders),
            findings, [], findings.Count, 0);
    }
}
