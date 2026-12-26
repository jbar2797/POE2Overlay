using Microsoft.Win32;
using System.Text.Json;

namespace POE2Overlay.Hwid;

/// <summary>
/// A snapshot of every hardware ID PoE2 (and the server) can read off this machine.
///
/// BIOS serial and the motherboard/BIOS-version serial live in
/// <c>HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System</c> (<c>SerialNumber</c> and
/// <c>SystemBiosVersion</c> - the HWID-Spoofer convention). Disk serials live in the
/// <c>Enum</c> <c>0</c> values of disk services, the primary disk serial in
/// <c>SYSTEM\CurrentControlSet\Control\ID</c>, the machine UUID in
/// <c>SOFTWARE\Microsoft\Cryptography</c> (<c>MachineGuid</c>), and adapter MACs in
/// <c>NetworkAddress</c> values. All of it is registry - no game memory, no injection -
/// so it spoofs before the game ever starts.
/// </summary>
public sealed class HwidInfo
{
    /// <summary>BIOS serial: <c>HARDWARE\DESCRIPTION\System</c> / <c>SerialNumber</c>.</summary>
    public string? BiosSerial { get; set; }
    /// <summary>Motherboard/BIOS-version serial: <c>HARDWARE\DESCRIPTION\System</c> / <c>SystemBiosVersion</c>.</summary>
    public string? MotherboardSerial { get; set; }
    /// <summary>Primary disk serial: <c>SYSTEM\CurrentControlSet\Control\ID</c> / <c>DeviceSerialNumber</c>.</summary>
    public string? PrimaryDiskSerial { get; set; }
    /// <summary>Disk serials by service name: the <c>Enum</c> <c>0</c> device-path value of each disk service.</summary>
    public Dictionary<string, string> DiskSerials { get; set; } = new();
    /// <summary>Machine UUID: <c>SOFTWARE\Microsoft\Cryptography</c> / <c>MachineGuid</c>.</summary>
    public string? MachineGuid { get; set; }
    /// <summary>Adapter MACs by service name: the <c>NetworkAddress</c> value of each adapter.</summary>
    public Dictionary<string, string> MacAddresses { get; set; } = new();
}

/// <summary>Reads the current hardware IDs from the registry.</summary>
public static class HwidReader
{
    public const string SystemSubKey = @"HARDWARE\DESCRIPTION\System";
    public const string ControlIdSubKey = @"SYSTEM\CurrentControlSet\Control\ID";
    public const string CryptographySubKey = @"SOFTWARE\Microsoft\Cryptography";
    public const string ServicesSubKey = @"SYSTEM\CurrentControlSet\Services";

    /// <summary>Every hardware ID currently on this machine.</summary>
    public static HwidInfo Read()
    {
        var info = new HwidInfo
        {
            BiosSerial = ReadValue(SystemSubKey, "SerialNumber"),
            MotherboardSerial = ReadValue(SystemSubKey, "SystemBiosVersion"),
            PrimaryDiskSerial = ReadValue(ControlIdSubKey, "DeviceSerialNumber"),
            MachineGuid = ReadValue(CryptographySubKey, "MachineGuid"),
        };
        try
        {
            using var services = Registry.LocalMachine.OpenSubKey(ServicesSubKey);
            foreach (var name in services?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                try
                {
                    using var svc = services!.OpenSubKey(name);
                    if (svc == null) continue;
                    var devicePath = svc.GetValue("0") as string;
                    if (!string.IsNullOrEmpty(devicePath) && IsDiskDevice(devicePath)) info.DiskSerials[name] = devicePath!;
                    var mac = svc.GetValue("NetworkAddress") as string;
                    if (!string.IsNullOrEmpty(mac)) info.MacAddresses[name] = mac;
                }
                catch { /* a service that won't open is skipped, not fatal */ }
            }
        }
        catch { /* no Services key: no disk serials or MACs to read */ }
        return info;
    }

    /// <summary>One string value under a <c>HKEY_LOCAL_MACHINE</c> subkey, or null.</summary>
    public static string? ReadValue(string subKey, string valueName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey);
            return key?.GetValue(valueName) as string;
        }
        catch { return null; }
    }

    /// <summary>True for a disk device-path (<c>SCSI\</c>, <c>STORAGE\</c>, <c>IDE\</c>, <c>ATA\</c>, <c>NVMe\</c>, <c>WPD\</c>).</summary>
    public static bool IsDiskDevice(string? devicePath)
    {
        if (string.IsNullOrEmpty(devicePath)) return false;
        return devicePath.StartsWith("SCSI\\", StringComparison.OrdinalIgnoreCase)
            || devicePath.StartsWith("STORAGE\\", StringComparison.OrdinalIgnoreCase)
            || devicePath.StartsWith("IDE\\", StringComparison.OrdinalIgnoreCase)
            || devicePath.StartsWith("ATA\\", StringComparison.OrdinalIgnoreCase)
            || devicePath.StartsWith("NVMe\\", StringComparison.OrdinalIgnoreCase)
            || devicePath.StartsWith("WPD\\", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Generates plausible random hardware IDs, preserving each original's format.</summary>
public static class HwidGenerator
{
    /// <summary>
    /// A new serial with the same length, separators and case pattern as <paramref name="original"/>
    /// (hex digits stay hex, digits stay digits, letters stay letters). Null/empty gives a 16-char hex serial.
    /// </summary>
    public static string RandomizeSerial(string? original, Random rng)
    {
        if (string.IsNullOrEmpty(original)) return RandomHex(16, rng);
        var chars = original.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (IsHexDigit(c)) chars[i] = RandomHexDigit(c, rng);
            else if (char.IsDigit(c)) chars[i] = (char)('0' + rng.Next(10));
            else if (char.IsUpper(c)) chars[i] = (char)('A' + rng.Next(26));
            else if (char.IsLower(c)) chars[i] = (char)('a' + rng.Next(26));
            // else: a separator (-, space, ...) - kept as-is
        }
        return new string(chars);
    }

    /// <summary>
    /// A new MAC with the same separators and case pattern as <paramref name="original"/>
    /// (dashes or colons, hex digits). Null/empty gives <c>XX-XX-XX-XX-XX-XX</c>.
    /// </summary>
    public static string RandomizeMac(string? original, Random rng)
    {
        if (string.IsNullOrEmpty(original))
            return $"{RandomHex(2, rng)}-{RandomHex(2, rng)}-{RandomHex(2, rng)}-{RandomHex(2, rng)}-{RandomHex(2, rng)}-{RandomHex(2, rng)}";
        var chars = original.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (IsHexDigit(chars[i])) chars[i] = RandomHexDigit(chars[i], rng);
        return new string(chars);
    }

    /// <summary>
    /// A new disk device-path for a disk service: the <c>SCSI\</c> / <c>STORAGE\</c> prefix is kept
    /// (the device type), the rest is randomized preserving separators. Null/empty gives <c>SCSI\Disk&Ven_</c>.
    /// </summary>
    public static string RandomDiskSerial(string? devicePath, Random rng)
    {
        if (string.IsNullOrEmpty(devicePath)) return @"SCSI\Disk&Ven_" + RandomHex(8, rng);
        var slash = devicePath.IndexOf('\\');
        if (slash < 0) return RandomizeSerial(devicePath, rng);
        return devicePath.Substring(0, slash + 1) + RandomizeSerial(devicePath.Substring(slash + 1), rng);
    }

    /// <summary>A fresh machine UUID (<c>XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX</c>, lowercase hex).</summary>
    public static string RandomGuid(Random rng)
        => $"{RandomHex(8, rng)}-{RandomHex(4, rng)}-{RandomHex(4, rng)}-{RandomHex(4, rng)}-{RandomHex(12, rng)}".ToLowerInvariant();

    /// <summary><paramref name="length"/> random uppercase hex digits.</summary>
    public static string RandomHex(int length, Random rng)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++) chars[i] = "0123456789ABCDEF"[rng.Next(16)];
        return new string(chars);
    }

    private static bool IsHexDigit(char c)
        => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    private static char RandomHexDigit(char template, Random rng)
    {
        if (char.IsUpper(template)) return "0123456789ABCDEF"[rng.Next(16)];
        if (char.IsLower(template)) return "0123456789abcdef"[rng.Next(16)];
        return (char)('0' + rng.Next(10));
    }
}

/// <summary>Writes hardware IDs to the registry (spoof or restore).</summary>
public static class HwidApplier
{
    /// <summary>Randomize every hardware ID in <paramref name="originals"/>, write them, and return what was written.</summary>
    public static HwidInfo Apply(HwidInfo originals, Random rng)
    {
        var applied = new HwidInfo
        {
            BiosSerial = HwidGenerator.RandomizeSerial(originals.BiosSerial, rng),
            MotherboardSerial = HwidGenerator.RandomizeSerial(originals.MotherboardSerial, rng),
            PrimaryDiskSerial = HwidGenerator.RandomizeSerial(originals.PrimaryDiskSerial, rng),
            MachineGuid = HwidGenerator.RandomGuid(rng),
        };
        foreach (var (name, devicePath) in originals.DiskSerials)
            applied.DiskSerials[name] = HwidGenerator.RandomDiskSerial(devicePath, rng);
        foreach (var (name, mac) in originals.MacAddresses)
            applied.MacAddresses[name] = HwidGenerator.RandomizeMac(mac, rng);
        Write(applied);
        return applied;
    }

    /// <summary>Write <paramref name="backup"/>'s values back, exactly as they were.</summary>
    public static void Restore(HwidInfo backup) => Write(backup);

    /// <summary>Write every value of <paramref name="info"/> to the registry.</summary>
    public static void Write(HwidInfo info)
    {
        if (info.BiosSerial != null) WriteValue(HwidReader.SystemSubKey, "SerialNumber", info.BiosSerial);
        if (info.MotherboardSerial != null) WriteValue(HwidReader.SystemSubKey, "SystemBiosVersion", info.MotherboardSerial);
        if (info.PrimaryDiskSerial != null) WriteValue(HwidReader.ControlIdSubKey, "DeviceSerialNumber", info.PrimaryDiskSerial);
        if (info.MachineGuid != null) WriteValue(HwidReader.CryptographySubKey, "MachineGuid", info.MachineGuid);
        foreach (var (name, devicePath) in info.DiskSerials)
            WriteValue(HwidReader.ServicesSubKey + "\\" + name + "\\Enum", "0", devicePath);
        foreach (var (name, mac) in info.MacAddresses)
            WriteValue(HwidReader.ServicesSubKey + "\\" + name, "NetworkAddress", mac);
    }

    private static void WriteValue(string subKey, string valueName, string value)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey, writable: true);
            key?.SetValue(valueName, value);
        }
        catch { /* a key that won't open is skipped - the caller already read it */ }
    }
}

/// <summary>
/// The original hardware IDs, saved before spoofing so <c>--restore</c> can put them back.
/// <c>config/hwid_backup.json</c> next to the executable, like <c>config/radar_settings.json</c>.
/// </summary>
public static class HwidBackup
{
    /// <summary>The backup file next to the executable.</summary>
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "config", "hwid_backup.json");

    /// <summary>Save <paramref name="info"/> as JSON.</summary>
    public static void Save(HwidInfo info, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>The saved backup, or null when there is none.</summary>
    public static HwidInfo? Load(string? path = null)
    {
        path ??= DefaultPath;
        return File.Exists(path) ? JsonSerializer.Deserialize<HwidInfo>(File.ReadAllText(path)) : null;
    }

    /// <summary>True when a backup file exists.</summary>
    public static bool Exists(string? path = null) => File.Exists(path ?? DefaultPath);
}
