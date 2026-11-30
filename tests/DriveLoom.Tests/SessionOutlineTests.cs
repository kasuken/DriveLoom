using System.IO;
using DriveLoom.Core;

namespace DriveLoom.Tests;

public class SessionOutlineTests
{
    [Fact]
    public async Task Outline_ReturnsOnlyRoleCounts_AndBoundsInput()
    {
        var root = Directory.CreateTempSubdirectory("driveloom-outline-");
        try
        {
            var dir = root.CreateSubdirectory(@".codex\sessions");
            string file = Path.Combine(dir.FullName, "fixture.jsonl");
            await File.WriteAllTextAsync(file, "{\"payload\":{\"role\":\"assistant\",\"content\":\"sensitive fixture text\"}}\n" +
                "{\"type\":\"user\",\"text\":\"not for display\"}\ninvalid\n" + new string('a', 70 * 1024));
            var outline = await SessionOutline.ReadAsync(root.FullName, file);
            Assert.Equal(new SessionOutline(1, 1, 0, 0, 1, true), outline);
            Assert.DoesNotContain("sensitive", outline.ToString());
            await Assert.ThrowsAsync<InvalidOperationException>(() => SessionOutline.ReadAsync(Path.Combine(root.FullName, "elsewhere"), file));
        }
        finally { root.Delete(true); }
    }
}
