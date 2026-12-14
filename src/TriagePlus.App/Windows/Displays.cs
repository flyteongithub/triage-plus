using System.Runtime.InteropServices;

namespace TriagePlus.App.Windows;

/// <summary>One active display output: which graphics adapter drives it and at what mode.</summary>
internal sealed record DisplayInfo(
    string Device,
    string Adapter,
    string? Monitor,
    bool Primary,
    int Width,
    int Height,
    int Hz,
    int MaxHzAtThisResolution,
    int MaxHz,
    int MaxWidth,
    int MaxHeight);

/// <summary>Reads display modes with EnumDisplayDevices / EnumDisplaySettings (read-only).</summary>
internal static unsafe partial class Displays
{
    private const uint AttachedToDesktop = 0x1;
    private const uint PrimaryDevice = 0x4;
    private const int EnumCurrentSettings = -1;

    public static List<DisplayInfo> Read()
    {
        var result = new List<DisplayInfo>();
        for (uint i = 0; i < 32; i++)
        {
            var adapter = new DisplayDevice { Cb = (uint)sizeof(DisplayDevice) };
            if (!EnumDisplayDevices(null, i, ref adapter, 0))
            {
                break;
            }

            if ((adapter.StateFlags & AttachedToDesktop) == 0)
            {
                continue;
            }

            var device = Str(adapter.DeviceName, 32);
            var current = new DevMode { DmSize = (ushort)sizeof(DevMode) };
            if (!EnumDisplaySettings(device, EnumCurrentSettings, ref current))
            {
                continue;
            }

            int maxHzHere = 0, maxHz = 0, maxW = 0, maxH = 0;
            for (var m = 0; m < 2000; m++)
            {
                var mode = new DevMode { DmSize = (ushort)sizeof(DevMode) };
                if (!EnumDisplaySettings(device, m, ref mode))
                {
                    break;
                }

                var hz = (int)mode.DmDisplayFrequency;
                if (hz <= 1)
                {
                    continue;
                }

                maxHz = Math.Max(maxHz, hz);
                if (mode.DmPelsWidth == current.DmPelsWidth && mode.DmPelsHeight == current.DmPelsHeight)
                {
                    maxHzHere = Math.Max(maxHzHere, hz);
                }

                if ((long)mode.DmPelsWidth * mode.DmPelsHeight > (long)maxW * maxH)
                {
                    maxW = (int)mode.DmPelsWidth;
                    maxH = (int)mode.DmPelsHeight;
                }
            }

            string? monitor = null;
            var mon = new DisplayDevice { Cb = (uint)sizeof(DisplayDevice) };
            if (EnumDisplayDevices(device, 0, ref mon, 0))
            {
                monitor = Str(mon.DeviceString, 128);
            }

            result.Add(new DisplayInfo(
                device.Replace(@"\\.\", string.Empty),
                Str(adapter.DeviceString, 128),
                monitor,
                (adapter.StateFlags & PrimaryDevice) != 0,
                (int)current.DmPelsWidth,
                (int)current.DmPelsHeight,
                (int)current.DmDisplayFrequency,
                maxHzHere,
                maxHz,
                maxW,
                maxH));
        }

        return result;
    }

    /// <summary>The system timer resolution in milliseconds: (current, finest possible).</summary>
    public static (double Current, double Finest)? TimerResolution() =>
        NtQueryTimerResolution(out _, out var finest, out var current) == 0
            ? (current / 10000.0, finest / 10000.0)
            : null;

    private static string Str(char* chars, int length)
    {
        var span = new ReadOnlySpan<char>(chars, length);
        var end = span.IndexOf('\0');
        return (end >= 0 ? span[..end] : span).ToString().Trim();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayDevice
    {
        public uint Cb;
        public fixed char DeviceName[32];
        public fixed char DeviceString[128];
        public uint StateFlags;
        public fixed char DeviceId[128];
        public fixed char DeviceKey[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevMode
    {
        public fixed char DmDeviceName[32];
        public ushort DmSpecVersion;
        public ushort DmDriverVersion;
        public ushort DmSize;
        public ushort DmDriverExtra;
        public uint DmFields;
        public int DmPositionX;
        public int DmPositionY;
        public uint DmDisplayOrientation;
        public uint DmDisplayFixedOutput;
        public short DmColor;
        public short DmDuplex;
        public short DmYResolution;
        public short DmTTOption;
        public short DmCollate;
        public fixed char DmFormName[32];
        public ushort DmLogPixels;
        public uint DmBitsPerPel;
        public uint DmPelsWidth;
        public uint DmPelsHeight;
        public uint DmDisplayFlags;
        public uint DmDisplayFrequency;
        public uint DmIcmMethod;
        public uint DmIcmIntent;
        public uint DmMediaType;
        public uint DmDitherType;
        public uint DmReserved1;
        public uint DmReserved2;
        public uint DmPanningWidth;
        public uint DmPanningHeight;
    }

    [LibraryImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice info, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumDisplaySettings(string device, int mode, ref DevMode devMode);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryTimerResolution(out uint coarsest, out uint finest, out uint current);
}
