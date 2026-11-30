using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DriveLoom.Core;

// Keep ancestor directories open without delete sharing, from the volume root down.
// Never create a directory through an unchecked ancestor.
internal sealed class RecoveryDirectories : IDisposable
{
    private readonly Dictionary<string, SafeFileHandle> _pinned = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SafeFileHandle> _files = [];

    internal SafeFileHandle Pin(string path, bool create = false)
    {
        if (_pinned.TryGetValue(path, out var existing)) return existing;
        if (Path.GetDirectoryName(path) is { } parent) Pin(parent, create);
        else
        {
            var drive = new DriveInfo(path);
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
                throw new IOException("Recovery requires a fixed local NTFS volume.");
        }
        if (create && !RecoveryFile.Exists(path)) Directory.CreateDirectory(path);
        var directory = RecoveryFile.OpenDirectory(path);
        _pinned.Add(path, directory);
        return directory;
    }

    internal SafeFileHandle PinFile(string path, bool allowCompressed = false)
    {
        var file = RecoveryFile.OpenRead(path, allowCompressed);
        _files.Add(file);
        return file;
    }

    public void Dispose()
    {
        foreach (var file in _files) file.Dispose();
        foreach (var dir in _pinned.Values) dir.Dispose();
    }
}

internal static class RecoveryFile
{
    private const uint Read = 0x80000000, Write = 0x40000000, Delete = 0x10000, Attributes = 0x80;
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private const uint OpenExisting = 3, OpenAlways = 4, CreateNew = 1;
    private const int FileRenameInfo = 3, FileStreamInfo = 7, FileCaseSensitiveInfo = 23;
    internal readonly record struct Identity(uint Volume, ulong Index);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfo info);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathName(SafeFileHandle file, [Out] char[] buffer, uint size, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, [Out] byte[] info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint control, ref ushort input,
        uint inputBytes, IntPtr output, uint outputBytes, out uint returned, IntPtr overlapped);

    private static IOException NativeError(string action) =>
        new($"Recovery could not {action}.", new Win32Exception(Marshal.GetLastPInvokeError()));

    internal static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        // A missing parent, permission failure or sharing error is not evidence of absence.
    }

    private static FileInfo Info(SafeFileHandle file)
    {
        if (!GetFileInformationByHandle(file, out var info)) throw NativeError("inspect file identity");
        return info;
    }

    internal static void CheckAttributes(FileAttributes value, bool directory, bool allowCompressed = false)
    {
        var allowed = FileAttributes.Normal | FileAttributes.Archive | FileAttributes.NotContentIndexed;
        if (directory) allowed |= FileAttributes.Directory | FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
        if (allowCompressed) allowed |= FileAttributes.Compressed;
        if (directory != value.HasFlag(FileAttributes.Directory) || (value & ~allowed) != 0)
            throw new IOException("Unsupported file attributes or reparse point.");
    }

    internal static Identity Id(SafeFileHandle file)
    {
        var info = Info(file);
        var index = ((ulong)info.IndexHigh << 32) | info.IndexLow;
        if (index == 0) throw new IOException("Missing stable file identity.");
        return new(info.Volume, index);
    }

    internal static void CheckOld(SafeFileHandle file, DateTime cutoff, bool includeAccess = false)
    {
        var info = Info(file);
        static DateTime Time(System.Runtime.InteropServices.ComTypes.FILETIME ft) =>
            DateTime.FromFileTimeUtc(((long)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime);
        if (Time(info.Creation) > cutoff || Time(info.Write) > cutoff || (includeAccess && Time(info.Access) > cutoff))
            throw new IOException("File or project was recently created or modified.");
    }

    internal static SafeFileHandle OpenDirectory(string path) => Open(path, Attributes | 0x20 /* FILE_TRAVERSE */,
        FileShare.ReadWrite, OpenExisting, true);
    internal static SafeFileHandle OpenRead(string path, bool allowCompressed = false) =>
        Open(path, Read, FileShare.Read, OpenExisting, allowCompressed: allowCompressed);
    internal static SafeFileHandle OpenMove(string path, bool allowCompressed = false) =>
        Open(path, Read | Delete, FileShare.None, OpenExisting, allowCompressed: allowCompressed);
    internal static SafeFileHandle OpenCompress(string path) =>
        Open(path, Read | Write, FileShare.None, OpenExisting, allowCompressed: true);
    internal static SafeFileHandle CreateJournal(string path) => Open(path, Read | Write | Delete, FileShare.None, CreateNew);
    internal static SafeFileHandle Lock(string path) => Open(path, Read | Write, FileShare.None, OpenAlways);

    private static SafeFileHandle Open(string path, uint access, FileShare share, uint creation,
        bool directory = false, bool allowCompressed = false)
    {
        var file = CreateFile(path, access, share, IntPtr.Zero, creation,
            OpenReparsePoint | (directory ? BackupSemantics : 0), IntPtr.Zero);
        if (file.IsInvalid)
        {
            var error = NativeError("open the file or directory");
            file.Dispose();
            throw error;
        }
        try
        {
            var info = Info(file);
            CheckAttributes(info.Attributes, directory, allowCompressed);
            var buffer = new char[512];
            uint size = GetFinalPathName(file, buffer, (uint)buffer.Length, 0);
            if (size == 0 || size >= buffer.Length) throw NativeError("resolve the canonical path");
            if (!new string(buffer, 0, (int)size).Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Aliased path is not supported.");
            if (directory)
            {
                var flags = new byte[4];
                if (!GetFileInformationByHandleEx(file, FileCaseSensitiveInfo, flags, 4))
                    throw NativeError("check directory case sensitivity");
                if (BitConverter.ToUInt32(flags) != 0) throw new IOException("Case-sensitive directories are not supported.");
            }
            else
            {
                if (info.Links != 1) throw new IOException("Hard-linked files are not supported.");
                // FILE_STREAM_INFO: require exactly one record, named ::$DATA. An undersized
                // buffer (many/large named streams) also fails closed.
                var streams = new byte[1024];
                if (!GetFileInformationByHandleEx(file, FileStreamInfo, streams, (uint)streams.Length))
                    throw NativeError("inspect file streams");
                if (BitConverter.ToUInt32(streams) != 0 || BitConverter.ToUInt32(streams, 4) != 14 ||
                    Encoding.Unicode.GetString(streams, 24, 14) != "::$DATA")
                    throw new IOException($"Unsupported NTFS stream layout on '{Path.GetFileName(path)}'.");
            }
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    internal static byte[] ReadSmall(SafeFileHandle file, int limit)
    {
        long length = RandomAccess.GetLength(file);
        if (length <= 0 || length > limit) throw new IOException("File length outside the supported range.");
        byte[] bytes = new byte[(int)length];
        for (int offset = 0; offset < bytes.Length;)
        {
            int count = RandomAccess.Read(file, bytes.AsSpan(offset), offset);
            if (count == 0) throw new EndOfStreamException();
            offset += count;
        }
        return bytes;
    }

    // The very handle verified and held exclusively is renamed. No close/reopen race,
    // no copy/delete fallback, and ReplaceIfExists is zero. Ancestors stay pinned.
    internal static void Move(SafeFileHandle file, string destination)
    {
        var name = Encoding.Unicode.GetBytes(destination);
        var lengthOffset = IntPtr.Size * 2;
        var buffer = new byte[lengthOffset + sizeof(int) + name.Length + sizeof(char)];
        BitConverter.TryWriteBytes(buffer.AsSpan(lengthOffset), name.Length);
        name.CopyTo(buffer, lengthOffset + sizeof(int));
        if (!SetFileInformationByHandle(file, FileRenameInfo, buffer, (uint)buffer.Length))
            throw NativeError("atomically rename without replacement");
    }

    internal static long Allocation(SafeFileHandle file)
    {
        // FILE_STANDARD_INFO.AllocationSize for ordinary files; compressed streams
        // report their physical cluster usage in FILE_COMPRESSION_INFO.CompressedFileSize.
        var kind = Info(file).Attributes.HasFlag(FileAttributes.Compressed) ? 8 : 1;
        var info = new byte[24];
        if (!GetFileInformationByHandleEx(file, kind, info, (uint)info.Length))
            throw NativeError("measure physical file allocation");
        long bytes = BitConverter.ToInt64(info);
        return bytes >= 0 ? bytes : throw new IOException("Invalid NTFS allocation.");
    }

    internal static void SetCompression(SafeFileHandle file, bool compress)
    {
        const uint fsctlSetCompression = 0x0009C040;
        ushort format = (ushort)(compress ? 1 : 0);
        if (!DeviceIoControl(file, fsctlSetCompression, ref format, sizeof(ushort),
                IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw NativeError("apply native NTFS compression");
    }
}
