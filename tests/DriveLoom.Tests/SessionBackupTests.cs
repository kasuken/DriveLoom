using System.IO;
using System.Security.Cryptography;
using DriveLoom.App;

namespace DriveLoom.Tests;

public class SessionBackupTests
{
    [Fact]
    public void Backup_RestoresVerifiedCopyWithoutChangingOriginal_AndRejectsTampering()
    {
        var root = Directory.CreateTempSubdirectory("driveloom-transcript-");
        var store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveLoom", $"BackupTest-{Guid.NewGuid():N}");
        try
        {
            var dir = root.CreateSubdirectory(@".claude\projects\example");
            string source = Path.Combine(dir.FullName, "session.jsonl");
            const string text = "{\"role\":\"user\",\"text\":\"synthetic private message\"}\n";
            File.WriteAllText(source, text);
            var backup = new SessionBackup(store);
            var path = backup.Create(root.FullName, source);
            Assert.Equal(text, File.ReadAllText(source));
            Assert.DoesNotContain("synthetic private message", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path)));
            File.WriteAllText(source, "new fixture content");
            Assert.Equal(text, File.ReadAllText(backup.RestoreCopy(path)));
            Assert.Equal("new fixture content", File.ReadAllText(source));
            File.WriteAllBytes(path, new byte[300]);
            Assert.Throws<CryptographicException>(() => backup.RestoreCopy(path));
            Assert.Single(Directory.GetFiles(store, "*.restored.jsonl"));
        }
        finally { root.Delete(true); if (Directory.Exists(store)) Directory.Delete(store, true); }
    }
}
