namespace TriagePlus.Core.Lookups;

public static class BugChecks
{
    private static readonly Dictionary<long, string> Names = new()
    {
        [0x0A] = "IRQL_NOT_LESS_OR_EQUAL",
        [0x19] = "BAD_POOL_HEADER",
        [0x1A] = "MEMORY_MANAGEMENT",
        [0x1E] = "KMODE_EXCEPTION_NOT_HANDLED",
        [0x24] = "NTFS_FILE_SYSTEM",
        [0x3B] = "SYSTEM_SERVICE_EXCEPTION",
        [0x3D] = "INTERRUPT_EXCEPTION_NOT_HANDLED",
        [0x4E] = "PFN_LIST_CORRUPT",
        [0x50] = "PAGE_FAULT_IN_NONPAGED_AREA",
        [0x7A] = "KERNEL_DATA_INPAGE_ERROR",
        [0x7B] = "INACCESSIBLE_BOOT_DEVICE",
        [0x7E] = "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED",
        [0x7F] = "UNEXPECTED_KERNEL_MODE_TRAP",
        [0x77] = "KERNEL_STACK_INPAGE_ERROR",
        [0x9C] = "MACHINE_CHECK_EXCEPTION",
        [0x9F] = "DRIVER_POWER_STATE_FAILURE",
        [0xA0] = "INTERNAL_POWER_ERROR",
        [0xBE] = "ATTEMPTED_WRITE_TO_READONLY_MEMORY",
        [0xC2] = "BAD_POOL_CALLER",
        [0xC4] = "DRIVER_VERIFIER_DETECTED_VIOLATION",
        [0xC5] = "DRIVER_CORRUPTED_EXPOOL",
        [0xD1] = "DRIVER_IRQL_NOT_LESS_OR_EQUAL",
        [0xEA] = "THREAD_STUCK_IN_DEVICE_DRIVER",
        [0xED] = "UNMOUNTABLE_BOOT_VOLUME",
        [0xEF] = "CRITICAL_PROCESS_DIED",
        [0xF4] = "CRITICAL_OBJECT_TERMINATION",
        [0xFC] = "ATTEMPTED_EXECUTE_OF_NOEXECUTE_MEMORY",
        [0x101] = "CLOCK_WATCHDOG_TIMEOUT",
        [0x109] = "CRITICAL_STRUCTURE_CORRUPTION",
        [0x116] = "VIDEO_TDR_FAILURE",
        [0x117] = "VIDEO_TDR_TIMEOUT_DETECTED",
        [0x119] = "VIDEO_SCHEDULER_INTERNAL_ERROR",
        [0x124] = "WHEA_UNCORRECTABLE_ERROR",
        [0x12B] = "FAULTY_HARDWARE_CORRUPTED_PAGE",
        [0x133] = "DPC_WATCHDOG_VIOLATION",
        [0x139] = "KERNEL_SECURITY_CHECK_FAILURE",
        [0x13A] = "KERNEL_MODE_HEAP_CORRUPTION",
        [0x14F] = "PDC_WATCHDOG_TIMEOUT",
        [0x154] = "UNEXPECTED_STORE_EXCEPTION",
        [0x15F] = "CONNECTED_STANDBY_WATCHDOG_TIMEOUT_LIVEDUMP",
        [0x18B] = "SECURE_KERNEL_ERROR",
        [0x1C8] = "MANUALLY_INITIATED_POWER_BUTTON_HOLD",
        [0xC000021A] = "STATUS_SYSTEM_PROCESS_TERMINATED",
    };

    public static string Name(long code) => Names.TryGetValue(code, out var name) ? name : string.Empty;
}

public static class DeviceErrors
{
    /// <summary>Device Manager error codes (Win32_PnPEntity.ConfigManagerErrorCode).</summary>
    public static string Describe(int code) => code switch
    {
        0 => "Working properly",
        1 => "Not configured correctly (Code 1)",
        3 => "Driver may be corrupted or the system is low on memory (Code 3)",
        10 => "Device cannot start (Code 10)",
        12 => "Not enough free resources (Code 12)",
        14 => "Needs a restart to work (Code 14)",
        16 => "Windows can't identify all resources (Code 16)",
        18 => "Drivers need reinstalling (Code 18)",
        19 => "Registry configuration is damaged (Code 19)",
        21 => "Windows is removing the device (Code 21)",
        22 => "Device is disabled (Code 22)",
        24 => "Device not present, not working or missing drivers (Code 24)",
        28 => "Drivers are not installed (Code 28)",
        29 => "Disabled in firmware (Code 29)",
        31 => "Windows can't load the drivers (Code 31)",
        32 => "Driver service is disabled (Code 32)",
        33 => "Can't determine required resources (Code 33)",
        34 => "Needs manual configuration (Code 34)",
        35 => "Firmware is missing information for this device (Code 35)",
        37 => "Driver returned a failure when loading (Code 37)",
        38 => "Previous driver instance still in memory (Code 38)",
        39 => "Driver is corrupted or missing (Code 39)",
        40 => "Service key information is missing (Code 40)",
        41 => "Driver loaded but can't find the hardware (Code 41)",
        42 => "Duplicate device (Code 42)",
        43 => "Device reported a problem and was stopped (Code 43)",
        44 => "An application or service shut the device down (Code 44)",
        45 => "Device is not connected (Code 45)",
        46 => "Windows is shutting down (Code 46)",
        47 => "Prepared for safe removal (Code 47)",
        48 => "Driver blocked from starting (Code 48)",
        49 => "Registry size limit exceeded (Code 49)",
        50 => "Can't apply all properties (Code 50)",
        51 => "Waiting on another device (Code 51)",
        52 => "Driver signature can't be verified (Code 52)",
        53 => "Reserved for the kernel debugger (Code 53)",
        54 => "Failed and is being reset (Code 54)",
        56 => "Still setting up the device (Code 56)",
        _ => $"Problem code {code}",
    };

    /// <summary>Codes that are normal states rather than faults.</summary>
    public static bool IsBenign(int code) => code is 0 or 22 or 45 or 47;
}

public static class StorageNames
{
    public static string Media(int value) => value switch
    {
        3 => "HDD",
        4 => "SSD",
        5 => "SCM",
        _ => "Unspecified",
    };

    public static string Bus(int value) => value switch
    {
        1 => "SCSI",
        2 => "ATAPI",
        3 => "ATA",
        4 => "1394",
        5 => "SSA",
        6 => "Fibre Channel",
        7 => "USB",
        8 => "RAID",
        9 => "iSCSI",
        10 => "SAS",
        11 => "SATA",
        12 => "SD",
        13 => "MMC",
        14 => "Virtual",
        15 => "File-backed virtual",
        16 => "Storage Spaces",
        17 => "NVMe",
        18 => "SCM",
        19 => "UFS",
        _ => "Unknown",
    };

    public static string Health(int value) => value switch
    {
        0 => "Healthy",
        1 => "Warning",
        2 => "Unhealthy",
        _ => "Unknown",
    };

    public static string PartitionStyle(int value) => value switch
    {
        1 => "MBR",
        2 => "GPT",
        _ => "Raw",
    };
}

public static class WindowsNames
{
    public static string UpdateResult(int code) => code switch
    {
        0 => "Not started",
        1 => "In progress",
        2 => "Succeeded",
        3 => "Succeeded with errors",
        4 => "Failed",
        5 => "Aborted",
        _ => $"Result {code}",
    };

    public static string BitLockerProtection(int value) => value switch
    {
        0 => "Off",
        1 => "On",
        _ => "Unknown (locked?)",
    };

    public static string BitLockerConversion(int value) => value switch
    {
        0 => "Fully decrypted",
        1 => "Fully encrypted",
        2 => "Encrypting",
        3 => "Decrypting",
        4 => "Encryption paused",
        5 => "Decryption paused",
        _ => $"Status {value}",
    };

    public static string VideoOutput(long value) => value switch
    {
        -2 or 0xFFFFFFFE => "Uninitialised",
        -1 or 0xFFFFFFFF => "Other",
        0 => "VGA",
        1 => "S-Video",
        2 => "Composite",
        3 => "Component",
        4 => "DVI",
        5 => "HDMI",
        6 => "LVDS",
        8 => "D-Jpn",
        9 => "SDI",
        10 => "DisplayPort",
        11 => "Embedded DisplayPort",
        12 => "UDI",
        13 => "Embedded UDI",
        14 => "SDTV dongle",
        15 => "Miracast",
        16 => "Indirect wired",
        0x80000000 => "Internal",
        _ => $"Type {value}",
    };

    public static string Chassis(int value) => value switch
    {
        3 => "Desktop",
        4 => "Low-profile desktop",
        5 => "Pizza box",
        6 => "Mini tower",
        7 => "Tower",
        8 => "Portable",
        9 => "Laptop",
        10 => "Notebook",
        11 => "Handheld",
        12 => "Docking station",
        13 => "All-in-one",
        14 => "Sub-notebook",
        15 => "Space-saving",
        16 => "Lunch box",
        17 => "Main system chassis",
        23 => "Rack mount",
        24 => "Sealed-case PC",
        30 => "Tablet",
        31 => "Convertible",
        32 => "Detachable",
        33 => "IoT gateway",
        34 => "Embedded PC",
        35 => "Mini PC",
        36 => "Stick PC",
        _ => string.Empty,
    };

    public static string CrashDumpType(int value) => value switch
    {
        0 => "None (crash dumps disabled)",
        1 => "Complete memory dump",
        2 => "Kernel memory dump",
        3 => "Small memory dump (minidump)",
        7 => "Automatic memory dump",
        _ => $"Type {value}",
    };

    public static string MemoryType(int smbiosType) => smbiosType switch
    {
        20 => "DDR",
        21 => "DDR2",
        24 => "DDR3",
        26 => "DDR4",
        27 => "LPDDR",
        28 => "LPDDR2",
        29 => "LPDDR3",
        30 => "LPDDR4",
        34 => "DDR5",
        35 => "LPDDR5",
        _ => string.Empty,
    };

    public static string FormFactor(int value) => value switch
    {
        8 => "DIMM",
        12 => "SODIMM",
        13 => "SRIMM",
        _ => string.Empty,
    };
}

public static class ExceptionCodes
{
    /// <summary>Common exception codes in "Application Error" (event 1000) crashes.</summary>
    public static string Describe(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return string.Empty;
        }

        var normalised = code.Trim().ToLowerInvariant();
        if (!normalised.StartsWith("0x", StringComparison.Ordinal))
        {
            normalised = "0x" + normalised;
        }

        var name = normalised switch
        {
            "0xc0000005" => "access violation",
            "0xc0000409" => "stack buffer overrun / fail fast",
            "0xc0000374" => "heap corruption",
            "0xc0000006" => "in-page error (couldn't read from disk)",
            "0xc000001d" => "illegal instruction (unstable CPU or overclock?)",
            "0xc0000096" => "privileged instruction",
            "0xc00000fd" => "stack overflow",
            "0xc0000417" => "invalid C runtime parameter",
            "0xc0000142" => "DLL initialisation failed",
            "0xc0000135" => "DLL not found",
            "0xc000041d" => "unhandled exception in a callback",
            "0xe0434352" => ".NET exception",
            "0xe06d7363" => "C++ exception",
            "0x80000003" => "breakpoint",
            "0x40000015" => "abort() called",
            "0xcfffffff" => "app hang (store app)",
            _ => string.Empty,
        };

        return name.Length == 0 ? normalised : $"{normalised} {name}";
    }
}
