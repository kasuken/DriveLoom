using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DriveLoom.Core;

internal readonly record struct ScanEntry(
    string Name, FileAttributes Attributes, long Length, long LastWrite, long Id);

/// <summary>
/// Windows does not provide a managed no-follow open for a path with multiple components.
/// Anchor opens at a directory handle and tell the object manager to reject reparsing anywhere
/// in the remaining path. Enumerate that same handle rather than checking then reopening by name.
/// </summary>
internal static partial class ScannerFileSystem
{
    private const int ListDirectoryOrReadData = 1, ReadAttributes = 0x80, Synchronize = 0x100000;
    private const int NonDirectoryFile = 0x40, SynchronousIo = 0x20, OpenNoRecall = 0x400000;
    private const int DontReparse = 0x1000, CaseInsensitive = 0x40;
    private const int FileIdBothDirectoryInfo = 10, ErrorNoMoreFiles = 18;
    private const FileAttributes UnsafeAttributes = FileAttributes.System | FileAttributes.Device |
        FileAttributes.Offline | FileAttributes.ReparsePoint | (FileAttributes)(0x10000 | 0x40000 | 0x400000);

    internal static bool IsSpecial(FileAttributes attributes) => (attributes & UnsafeAttributes) != 0;

    internal static SafeFileHandle OpenDrive(string drive)
    {
        var target = new StringBuilder(1024);
        if (QueryDosDeviceW(drive[..2], target, target.Capacity) == 0)
            throw LastError();
        if (!target.ToString().StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(drive).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new ArgumentException("Choose a local folder, not a mapped or substituted drive.");

        var handle = CreateFileW(@"\\?\" + drive, ListDirectoryOrReadData | ReadAttributes,
            FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, 0x02000000 | 0x00200000, 0);
        if (!handle.IsInvalid)
            return handle;
        var error = LastError();
        handle.Dispose();
        throw error;
    }

    internal static unsafe SafeFileHandle OpenRelative(
        SafeFileHandle parent, string relative, bool directory, bool ignoreCase = false)
    {
        if (relative.Length > short.MaxValue)
            throw new PathTooLongException();

        fixed (char* chars = relative)
        {
            var name = new UnicodeString
            {
                Buffer = (nint)chars, Length = (ushort)(relative.Length * 2), MaximumLength = (ushort)(relative.Length * 2)
            };
            var attrs = new ObjectAttributes
            {
                Length = sizeof(ObjectAttributes), RootDirectory = parent.DangerousGetHandle(), Name = (nint)(&name),
                Attributes = DontReparse | (ignoreCase ? CaseInsensitive : 0)
            };
            // No write/delete sharing while hashing: never report a partial or changing stream as a match.
            int status = NtOpenFile(out var file, ListDirectoryOrReadData | ReadAttributes | Synchronize,
                in attrs, out _, directory ? FileShare.ReadWrite : FileShare.Read,
                // FILE_DIRECTORY_FILE cannot be combined with FILE_OPEN_NO_RECALL. The caller
                // checks the directory entry before opening, then validates this handle's type and ID.
                SynchronousIo | OpenNoRecall | (directory ? 0 : NonDirectoryFile));
            GC.KeepAlive(parent);
            if (status >= 0)
                return file;
            file.Dispose();
            throw new Win32Exception(RtlNtStatusToDosError(status));
        }
    }

    internal static string CanonicalName(SafeFileHandle handle)
    {
        var name = new StringBuilder(512);
        uint count = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, 0);
        if (count >= name.Capacity)
        {
            name.EnsureCapacity(checked((int)count + 1));
            count = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, 0);
        }
        if (count == 0)
            throw LastError();
        if (count >= name.Capacity || !name.ToString().StartsWith(@"\\?\", StringComparison.Ordinal))
            throw new IOException("Unable to resolve the selected directory.");
        return name.ToString(4, (int)count - 4);
    }

    internal static HandleInfo Inspect(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw LastError();
        return info;
    }

    // RECALL_ON_OPEN is only visible in directory enumeration, not in post-open HandleInfo.
    // Ask for exactly one component; don't enumerate the drive or siblings outside the chosen root.
    // The parent is fresh for each lookup (NT keeps the first search expression on the handle).
    internal static unsafe (string Name, FileAttributes Attributes, long Id) LookupDirectory(SafeFileHandle parent, string part)
    {
        Span<byte> record = stackalloc byte[1024];
        fixed (char* chars = part)
        fixed (byte* buffer = record)
        {
            var name = new UnicodeString
            {
                Buffer = (nint)chars, Length = checked((ushort)(part.Length * 2)), MaximumLength = checked((ushort)(part.Length * 2))
            };
            const int ntFileIdBothDirectoryInformation = 37;
            int status = NtQueryDirectoryFile(parent, 0, 0, 0, out var io, (nint)buffer, record.Length,
                ntFileIdBothDirectoryInformation, 1, in name, 1);
            if (status != 0)
                throw new Win32Exception(RtlNtStatusToDosError(status));
            int length = BinaryPrimitives.ReadInt32LittleEndian(record[60..]);
            if (io.Information < 104 || io.Information > record.Length || length <= 0 ||
                (length & 1) != 0 || length > io.Information - 104)
                throw new IOException("Unable to confirm the selected directory's long name.");
            return (new string(MemoryMarshal.Cast<byte, char>(record.Slice(104, length))),
                (FileAttributes)BinaryPrimitives.ReadInt32LittleEndian(record[56..]),
                BinaryPrimitives.ReadInt64LittleEndian(record[96..]));
        }
    }

    // Two unnamed streams can match while their named streams hold different data. Don't open
    // those streams: require metadata proving the ordinary stream is the only one.
    internal static bool MayHaveNamedStreams(SafeFileHandle directory)
    {
        const uint fileNamedStreams = 0x40000;
        return !GetVolumeInformationByHandleW(directory, 0, 0, out _, out _, out uint flags, 0, 0) ||
            (flags & fileNamedStreams) != 0;
    }

    internal static unsafe bool HasOnlyDefaultStream(SafeFileHandle file)
    {
        Span<byte> record = stackalloc byte[128];
        fixed (byte* buffer = record)
        {
            const int fileStreamInfo = 7;
            if (!GetFileInformationByHandleEx(file, fileStreamInfo, (nint)buffer, record.Length))
                return false;
        }
        return BinaryPrimitives.ReadUInt32LittleEndian(record) == 0 &&
            BinaryPrimitives.ReadUInt32LittleEndian(record[4..]) == 14 &&
            MemoryMarshal.Cast<byte, char>(record.Slice(24, 14)).SequenceEqual("::$DATA");
    }

    // FILE_ID_BOTH_DIR_INFO records are eight-byte aligned. FileName begins at byte 104.
    // Only read within the caller's buffer, including on an unfamiliar file-system driver.
    internal static void Enumerate(SafeFileHandle directory, byte[] buffer, Action<ScanEntry> visit, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!GetFileInformationByHandleEx(directory, FileIdBothDirectoryInfo, buffer, buffer.Length))
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == ErrorNoMoreFiles)
                    return;
                throw new Win32Exception(error);
            }

            var record = buffer.AsSpan();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (record.Length < 104)
                    throw new IOException("Incomplete directory entry.");
                int next = BinaryPrimitives.ReadInt32LittleEndian(record);
                int nameBytes = BinaryPrimitives.ReadInt32LittleEndian(record[60..]);
                if (nameBytes <= 0 || (nameBytes & 1) != 0 || nameBytes > record.Length - 104 ||
                    (next != 0 && (next < 104 + nameBytes || next > record.Length)))
                    throw new IOException("Invalid directory entry.");
                var name = new string(MemoryMarshal.Cast<byte, char>(record.Slice(104, nameBytes)));
                if (name is not ("." or ".."))
                    visit(new(name, (FileAttributes)BinaryPrimitives.ReadInt32LittleEndian(record[56..]),
                        BinaryPrimitives.ReadInt64LittleEndian(record[40..]),
                        BinaryPrimitives.ReadInt64LittleEndian(record[24..]),
                        BinaryPrimitives.ReadInt64LittleEndian(record[96..])));
                if (next == 0)
                    break;
                record = record[next..];
            }
        }
    }

    // BY_HANDLE_FILE_INFORMATION uses DWORD pairs (including FILETIME), not aligned Int64s.
    [StructLayout(LayoutKind.Sequential)]
    internal struct HandleInfo
    {
        public FileAttributes Attributes;
        private uint _createdLo, _createdHi, _accessLo, _accessHi, _writtenLo, _writtenHi, _volume, _sizeHi, _sizeLo;
        public uint Links;
        private uint _idHi, _idLo;
        internal readonly long Length => ((long)_sizeHi << 32) | _sizeLo;
        internal readonly long LastWrite => ((long)_writtenHi << 32) | _writtenLo;
        internal readonly long Id => ((long)_idHi << 32) | _idLo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public nint Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public nint RootDirectory, Name;
        public int Attributes;
        public nint SecurityDescriptor, SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public nint Status, Information; }

    private static Win32Exception LastError() => new(Marshal.GetLastPInvokeError());

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string device, StringBuilder target, int length);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, int access, FileShare share,
        nint security, FileMode mode, int flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, int flags);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out HandleInfo info);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        [Out] byte[] buffer, int length);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, nint buffer, int length);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationByHandleW(SafeFileHandle file, nint volume, int volumeLength,
        out uint serial, out uint componentLength, out uint flags, nint fileSystem, int fileSystemLength);
    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryDirectoryFile(SafeFileHandle directory, nint signal, nint routine, nint context,
        out IoStatusBlock status, nint buffer, int bytes, int infoClass, byte singleEntry, in UnicodeString fileName, byte restart);
    [LibraryImport("ntdll.dll")]
    private static partial int NtOpenFile(out SafeFileHandle file, int access, in ObjectAttributes attributes,
        out IoStatusBlock status, FileShare share, int options);
    [LibraryImport("ntdll.dll")]
    private static partial int RtlNtStatusToDosError(int status);
}
