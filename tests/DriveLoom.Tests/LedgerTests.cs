using System.IO;
using DriveLoom.Local;

namespace DriveLoom.Tests;

public class LedgerTests
{
    [Fact]
    public void Inbox_RefusesOverwrite_AndReviewOnlyResolvesTheRequest()
    {
        var dir = Directory.CreateTempSubdirectory("driveloom-inbox-");
        try
        {
            var store = new LocalLedger(dir.FullName);
            var first = store.Propose(1024);
            Assert.Throws<IOException>(() => store.Propose(2048));
            Assert.Equal(first, store.Pending());
            store.Resolve(first, true);
            Assert.Null(store.Pending());
            Assert.Single(dir.GetFiles("*.reviewed.json"));
            Assert.NotEqual(first.Id, store.Propose(1024).Id);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Growth_KeepsSeparateBoundedBaselinesWithoutStoringPaths()
    {
        var dir = Directory.CreateTempSubdirectory("driveloom-growth-");
        try
        {
            var store = new LocalLedger(dir.FullName);
            string root = Path.Combine(dir.FullName, "private-example");
            for (int i = 0; i < 13; i++) store.Measure(root, i, 1);
            var samples = store.Measure(root, 13, 1);
            Assert.Equal(12, samples.Count);
            Assert.Equal(2, samples[0].Bytes);
            Assert.Single(store.Measure(root + "-two", 42, 2));
            Assert.All(dir.GetFiles("*.json"), file => Assert.DoesNotContain("private-example", File.ReadAllText(file.FullName)));
        }
        finally { dir.Delete(true); }
    }
}
