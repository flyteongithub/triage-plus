using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace TriagePlus.App.Windows;

internal static partial class Native
{
    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static string CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.Name;
    }

    /// <summary>"UEFI" or "Legacy BIOS".</summary>
    public static string? FirmwareType() =>
        GetFirmwareType(out var type) ? type switch { 1 => "Legacy BIOS", 2 => "UEFI", _ => null } : null;

    public static (ulong Total, ulong Available, ulong CommitLimit, ulong CommitAvailable, uint Load)? Memory()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status)
            ? (status.TotalPhys, status.AvailPhys, status.TotalPageFile, status.AvailPageFile, status.MemoryLoad)
            : null;
    }

    /// <summary>Whole-system CPU busy fraction over the sample period.</summary>
    public static async Task<double?> CpuLoadAsync(TimeSpan sample, CancellationToken ct)
    {
        if (!GetSystemTimes(out var idle1, out var kernel1, out var user1))
        {
            return null;
        }

        await Task.Delay(sample, ct);
        if (!GetSystemTimes(out var idle2, out var kernel2, out var user2))
        {
            return null;
        }

        // Kernel time includes idle time.
        var idle = idle2 - idle1;
        var total = (kernel2 - kernel1) + (user2 - user1);
        return total <= 0 ? null : Math.Clamp(1.0 - ((double)idle / total), 0, 1);
    }

    /// <summary>The console code page native tools write their output in.</summary>
    public static int OemCodePage() => (int)GetOEMCP();

    /// <summary>
    /// Reads the NVMe SMART / health log (log page 02h) through IOCTL_STORAGE_QUERY_PROPERTY.
    /// Read-only: this is the same query CrystalDiskInfo and Windows' own storage stack use.
    /// </summary>
    public static byte[] ReadNvmeHealthLog(int diskNumber)
    {
        const uint IoctlStorageQueryProperty = 0x002D1400;
        const int StorageDeviceProtocolSpecificProperty = 50;
        const int ProtocolTypeNvme = 3;
        const int NvmeDataTypeLogPage = 2;
        const int NvmeLogPageHealthInfo = 2;
        const int ProtocolDataLength = 512;
        const int SpecificDataSize = 40; // STORAGE_PROTOCOL_SPECIFIC_DATA
        const int QueryHeaderSize = 8;    // PropertyId + QueryType

        using var handle = OpenDisk(diskNumber);

        var buffer = new byte[QueryHeaderSize + SpecificDataSize + ProtocolDataLength];
        void Put(int offset, int value) => BitConverter.GetBytes(value).CopyTo(buffer, offset);
        Put(0, StorageDeviceProtocolSpecificProperty);
        Put(4, 0); // PropertyStandardQuery
        Put(8, ProtocolTypeNvme);
        Put(12, NvmeDataTypeLogPage);
        Put(16, NvmeLogPageHealthInfo);
        Put(20, 0); // sub value
        Put(24, SpecificDataSize); // data offset, relative to the specific data block
        Put(28, ProtocolDataLength);

        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, buffer, buffer.Length, buffer, buffer.Length, out _, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        // Output is STORAGE_PROTOCOL_DATA_DESCRIPTOR: Version, Size, then the specific data block.
        var dataOffset = BitConverter.ToInt32(buffer, 8 + 16);
        var dataLength = BitConverter.ToInt32(buffer, 8 + 20);
        var start = 8 + dataOffset;
        if (dataLength < 200 || start + Math.Min(dataLength, ProtocolDataLength) > buffer.Length)
        {
            throw new InvalidOperationException($"Drive returned an unexpected health log ({dataLength} bytes).");
        }

        return buffer.AsSpan(start, Math.Min(dataLength, ProtocolDataLength)).ToArray();
    }

    private static SafeFileHandle OpenDisk(int diskNumber)
    {
        const uint GenericRead = 0x80000000;
        const uint GenericWrite = 0x40000000;
        const uint ShareReadWrite = 0x3;
        const uint OpenExisting = 3;

        var path = $@"\\.\PhysicalDrive{diskNumber}";

        // Some NVMe drivers only answer protocol queries on a read/write handle. Nothing is written.
        var handle = CreateFile(path, GenericRead | GenericWrite, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            handle = CreateFile(path, 0, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        }

        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        return handle;
    }

    public static object? Registry(string path, string name, RegistryHive hive = RegistryHive.LocalMachine)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.OpenSubKey(path);
            return key?.GetValue(name);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    public static long? RegistryNumber(string path, string name, RegistryHive hive = RegistryHive.LocalMachine) =>
        Registry(path, name, hive) switch
        {
            int i => i,
            long l => l,
            byte[] { Length: >= 4 } b => BitConverter.ToInt32(b, 0),
            string s when long.TryParse(s, out var l) => l,
            _ => null,
        };

    public static bool RegistryKeyExists(string path, RegistryHive hive = RegistryHive.LocalMachine)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.OpenSubKey(path);
            return key is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFirmwareType(out int firmwareType);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetOEMCP();

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, byte[] inBuffer, int inSize, byte[] outBuffer, int outSize, out int returned, IntPtr overlapped);

    /// <summary>
    /// Lets "--cli" print to the terminal it was started from. Skipped when output is already
    /// redirected (a pipe or file), because attaching would take the output away from it.
    /// </summary>
    public static void AttachParentConsoleIfNeeded()
    {
        var handle = GetStdHandle(-11);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            AttachConsole(-1);
        }
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int processId);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetStdHandle(int handle);
}
