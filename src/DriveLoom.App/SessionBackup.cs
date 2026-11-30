using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using DriveLoom.Core;

namespace DriveLoom.App;

internal sealed class SessionBackup(string directory)
{
    private static ReadOnlySpan<byte> Magic => "DLS1"u8;

    internal string Create(string root, string path)
    {
        var raw = SessionCopies.ReadSession(root, path);
        try
        {
            using var payload = new MemoryStream();
            payload.Write(Magic);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, raw.Length);
            payload.Write(length);
            payload.Write(SHA256.HashData(raw));
            using (var gzip = new GZipStream(payload, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(raw);
            byte[] encrypted = ProtectedData.Protect(payload.ToArray(), null, DataProtectionScope.CurrentUser);
            return SessionCopies.WriteNew(directory, encrypted, encrypted: true);
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    internal string RestoreCopy(string file)
    {
        var encrypted = SessionCopies.ReadArchive(directory, file);
        var packed = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        try
        {
            if (packed.Length < 40 || !packed.AsSpan(0, 4).SequenceEqual(Magic)) throw new InvalidDataException("Unknown session backup format.");
            int length = BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(4, 4));
            if (length is < 0 or > SessionCopies.MaxSessionBytes) throw new InvalidDataException("Invalid session length.");
            using var gzip = new GZipStream(new MemoryStream(packed, 40, packed.Length - 40), CompressionMode.Decompress);
            var raw = new byte[length];
            try
            {
                gzip.ReadExactly(raw);
                if (gzip.ReadByte() != -1 || !SHA256.HashData(raw).AsSpan().SequenceEqual(packed.AsSpan(8, 32)))
                    throw new InvalidDataException("Backup integrity check failed. No restored file was written.");
                return SessionCopies.WriteNew(directory, raw, encrypted: false);
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        finally { CryptographicOperations.ZeroMemory(packed); }
    }
}
