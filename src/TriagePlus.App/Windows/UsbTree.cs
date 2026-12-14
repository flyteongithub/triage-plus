using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace TriagePlus.App.Windows;

/// <summary>One USB device as plugged in, with the controller and hub it hangs off.</summary>
internal sealed record UsbDevice(string Controller, string ControllerId, string Name, string Id, string? VidPid, int ErrorCode, bool IsHub);

/// <summary>A USB host controller, its root hub state and what is plugged into it.</summary>
internal sealed record UsbController(string Name, string Id, string Where, int ErrorCode, int RootHubError, List<UsbDevice> Devices);

/// <summary>Builds the USB tree from Device Manager's parent links (CM_Get_Parent). Read-only.</summary>
internal static unsafe partial class UsbTree
{
    private static readonly string[] Generic =
    [
        "USB Composite Device", "USB Input Device", "HID-compliant vendor-defined device", "HID-compliant consumer control device",
        "HID-compliant system controller", "HID-compliant device", "USB Root Hub (USB 3.0)", "USB Root Hub", "Generic USB Hub",
        "Generic SuperSpeed USB Hub", "USB Mass Storage Device", "HID-compliant game controller",
    ];

    public static List<UsbController> Read()
    {
        var entities = Wmi.Query("SELECT Name, PNPDeviceID, PNPClass, ConfigManagerErrorCode FROM Win32_PnPEntity")
            .Select(e => (Id: e.Str("PNPDeviceID") ?? string.Empty, Name: e.Str("Name") ?? "(unknown)", Class: e.Str("PNPClass") ?? string.Empty, Error: e.Int("ConfigManagerErrorCode") ?? 0))
            .Where(e => e.Id.Length > 0)
            .GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var parents = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? Parent(string id)
        {
            if (!parents.TryGetValue(id, out var p))
            {
                p = GetParent(id);
                parents[id] = p;
            }

            return p;
        }

        var controllers = entities.Values
            .Where(e => e.Class.Equals("USB", StringComparison.OrdinalIgnoreCase) && e.Id.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Id)
            .Select(e => new UsbController(e.Name, e.Id, Where(e.Id), e.Error, 0, []))
            .ToList();
        var byId = controllers.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);

        string? ControllerOf(string id)
        {
            var current = id;
            for (var depth = 0; depth < 16; depth++)
            {
                var p = Parent(current);
                if (p is null)
                {
                    return null;
                }

                if (byId.ContainsKey(p))
                {
                    return p;
                }

                current = p;
            }

            return null;
        }

        // Interface and HID children give better names than the parent device ("Razer BlackShark V3" vs "USB Composite Device").
        var childNames = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entities.Values.Where(e => !IsTopLevel(e.Id)))
        {
            if (!(e.Id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) || e.Id.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase) || e.Id.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var current = e.Id;
            for (var depth = 0; depth < 6; depth++)
            {
                var p = Parent(current);
                if (p is null)
                {
                    break;
                }

                if (IsTopLevel(p))
                {
                    (childNames.TryGetValue(p, out var list) ? list : childNames[p] = []).Add(e.Name);
                    break;
                }

                current = p;
            }
        }

        var result = new List<UsbController>();
        foreach (var c in controllers)
        {
            var rootHubError = 0;
            var devices = new List<UsbDevice>();
            foreach (var e in entities.Values)
            {
                if (e.Id.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase) && Parent(e.Id) is { } p && p.Equals(c.Id, StringComparison.OrdinalIgnoreCase))
                {
                    rootHubError = Math.Max(rootHubError, e.Error);
                    continue;
                }

                if (!IsTopLevel(e.Id) || ControllerOf(e.Id) is not { } owner || !owner.Equals(c.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = e.Name;
                if (Generic.Contains(name, StringComparer.OrdinalIgnoreCase) && childNames.TryGetValue(e.Id, out var kids))
                {
                    var better = kids.Distinct(StringComparer.OrdinalIgnoreCase).Where(k => !Generic.Contains(k, StringComparer.OrdinalIgnoreCase)).Take(3).ToList();
                    if (better.Count > 0)
                    {
                        name = string.Join(" / ", better);
                    }
                }

                var hub = e.Class.Equals("USB", StringComparison.OrdinalIgnoreCase) && e.Name.Contains("Hub", StringComparison.OrdinalIgnoreCase);
                devices.Add(new UsbDevice(c.Name, c.Id, name, e.Id, VidPid(e.Id), e.Error, hub));
            }

            result.Add(c with { RootHubError = rootHubError, Devices = devices });
        }

        return result;
    }

    /// <summary>A physical USB device (not one of its interfaces, not a root hub).</summary>
    private static bool IsTopLevel(string id) =>
        id.StartsWith(@"USB\VID_", StringComparison.OrdinalIgnoreCase) && !id.Contains("&MI_", StringComparison.OrdinalIgnoreCase);

    private static string? VidPid(string id)
    {
        var m = Regex.Match(id, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            return null;
        }

        var vendor = m.Groups[1].Value.ToUpperInvariant() switch
        {
            "046D" => "Logitech",
            "1532" => "Razer",
            "1B1C" => "Corsair",
            "1038" => "SteelSeries",
            "0951" or "03F0" => "HyperX/HP",
            "0B05" => "ASUS",
            "26CE" => "ASRock",
            "1462" => "MSI",
            "05AC" => "Apple",
            "0E8D" => "MediaTek",
            "8087" => "Intel",
            "0BDA" => "Realtek",
            "1A86" => "QinHeng (USB-serial)",
            "3434" => "Keychron",
            "0C45" => "Sonix",
            "045E" => "Microsoft",
            "054C" => "Sony",
            "057E" => "Nintendo",
            "2DC8" => "8BitDo",
            "28DE" => "Valve",
            "1E71" => "NZXT",
            "2516" => "Cooler Master",
            "320F" => "Glorious",
            "3367" => "Endgame Gear",
            "093A" => "Pixart (mouse sensor)",
            _ => null,
        };
        return $"{m.Groups[1].Value.ToUpperInvariant()}:{m.Groups[2].Value.ToUpperInvariant()}{(vendor is null ? string.Empty : $" ({vendor})")}";
    }

    /// <summary>Rough origin of an AMD/ASMedia/Intel USB controller from its PCI ID. Treat as a hint.</summary>
    private static string Where(string id)
    {
        var m = Regex.Match(id, @"VEN_([0-9A-F]{4})&DEV_([0-9A-F]{4})", RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            return string.Empty;
        }

        var ven = m.Groups[1].Value.ToUpperInvariant();
        var dev = m.Groups[2].Value.ToUpperInvariant();
        var hint = (ven, dev) switch
        {
            ("1022", "15B6" or "15B7") => "probably CPU USB 3",
            ("1022", "15B8") => "probably CPU USB 2.0",
            ("1022", "43F7" or "43EE" or "43EC" or "43D5" or "149C") => "probably chipset",
            ("1B21", _) => "ASMedia add-on controller",
            ("8086", _) => "Intel",
            _ => null,
        };
        return $"{ven}:{dev}{(hint is null ? string.Empty : $", {hint}")}";
    }

    private static string? GetParent(string deviceId)
    {
        if (CM_Locate_DevNodeW(out var node, deviceId, 0) != 0 || CM_Get_Parent(out var parent, node, 0) != 0)
        {
            return null;
        }

        const int Max = 512;
        var buffer = stackalloc char[Max];
        return CM_Get_Device_IDW(parent, buffer, Max, 0) == 0 ? new string(buffer) : null;
    }

    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Get_Parent(out uint parent, uint devInst, uint flags);

    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Get_Device_IDW(uint devInst, char* buffer, int length, uint flags);
}
