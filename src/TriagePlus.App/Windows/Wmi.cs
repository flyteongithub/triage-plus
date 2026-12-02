using System.Management;

namespace TriagePlus.App.Windows;

/// <summary>Small helpers so collectors can read WMI without try/catch around every property.</summary>
internal static class Wmi
{
    public const string Cimv2 = @"root\cimv2";
    public const string Storage = @"root\Microsoft\Windows\Storage";
    public const string RootWmi = @"root\wmi";
    public const string SecurityCenter = @"root\SecurityCenter2";
    public const string Defender = @"root\Microsoft\Windows\Defender";
    public const string Tpm = @"root\cimv2\Security\MicrosoftTpm";
    public const string BitLocker = @"root\cimv2\Security\MicrosoftVolumeEncryption";

    public static List<ManagementBaseObject> Query(string wql, string scope = Cimv2, int timeoutSeconds = 60)
    {
        var options = new System.Management.EnumerationOptions
        {
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
            ReturnImmediately = true,
            Rewindable = false,
        };

        using var searcher = new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(wql), options);
        var list = new List<ManagementBaseObject>();
        foreach (var item in searcher.Get())
        {
            list.Add(item);
        }

        return list;
    }

    public static ManagementBaseObject? First(string wql, string scope = Cimv2) =>
        Query(wql, scope).FirstOrDefault();

    /// <summary>Like <see cref="Query"/> but returns nothing instead of throwing when a namespace or class is missing.</summary>
    public static List<ManagementBaseObject> TryQuery(string wql, string scope, out string? error)
    {
        try
        {
            error = null;
            return Query(wql, scope);
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            error = Describe(ex);
            return [];
        }
    }

    public static string Describe(Exception ex) => ex switch
    {
        ManagementException { ErrorCode: ManagementStatus.InvalidNamespace } => "not available on this PC (WMI namespace missing)",
        ManagementException { ErrorCode: ManagementStatus.InvalidClass } => "not available on this PC (WMI class missing)",
        ManagementException { ErrorCode: ManagementStatus.AccessDenied } or UnauthorizedAccessException => "access denied (needs administrator)",
        ManagementException { ErrorCode: ManagementStatus.NotSupported } => "not supported on this PC",
        ManagementException m => $"WMI error {m.ErrorCode}",
        _ => ex.Message,
    };

    public static object? Get(this ManagementBaseObject o, string name)
    {
        try
        {
            return o[name];
        }
        catch (ManagementException)
        {
            return null;
        }
    }

    public static string? Str(this ManagementBaseObject o, string name)
    {
        var value = o.Get(name)?.ToString()?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    public static long? Long(this ManagementBaseObject o, string name)
    {
        var value = o.Get(name);
        try
        {
            return value switch
            {
                null => null,
                ulong u => u > long.MaxValue ? long.MaxValue : (long)u,
                string s => long.TryParse(s, out var l) ? l : null,
                _ => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture),
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }

    public static int? Int(this ManagementBaseObject o, string name)
    {
        var value = o.Long(name);
        return value is null ? null : (int)Math.Clamp(value.Value, int.MinValue, int.MaxValue);
    }

    public static bool? Bool(this ManagementBaseObject o, string name) => o.Get(name) switch
    {
        bool b => b,
        null => null,
        var v => o.Long(name) is { } l ? l != 0 : bool.TryParse(v.ToString(), out var p) ? p : null,
    };

    /// <summary>Reads a DMTF date ("20261202101500.000000+000") or a real DateTime.</summary>
    public static DateTime? Date(this ManagementBaseObject o, string name)
    {
        var value = o.Get(name);
        try
        {
            return value switch
            {
                DateTime d => d,
                string s when s.Length >= 14 => ManagementDateTimeConverter.ToDateTime(s),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static string[] Strings(this ManagementBaseObject o, string name) => o.Get(name) switch
    {
        string[] a => a.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToArray(),
        string s => [s],
        _ => [],
    };

    /// <summary>Some WMI classes store text as arrays of UTF-16 code units padded with zeros (monitor names).</summary>
    public static string? Chars(this ManagementBaseObject o, string name)
    {
        var value = o.Get(name);
        IEnumerable<int>? codes = value switch
        {
            ushort[] u => u.Select(x => (int)x),
            byte[] b => b.Select(x => (int)x),
            _ => null,
        };

        if (codes is null)
        {
            return null;
        }

        var text = new string(codes.TakeWhile(c => c != 0).Select(c => (char)c).ToArray()).Trim();
        return text.Length == 0 ? null : text;
    }

    public static string ToDmtf(DateTime value) => ManagementDateTimeConverter.ToDmtfDateTime(value);
}
