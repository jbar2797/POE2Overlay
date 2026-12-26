using System.Diagnostics;
using System.Security.Principal;
using POE2Overlay.Hwid;

// HWID spoofer for POE2Overlay. Randomizes every hardware ID PoE2's server reads off this
// machine (BIOS + motherboard serials, disk serials, MachineGuid, adapter MACs), backs the
// originals up first, then (with --launch) starts PathOfExile_x64.exe. Pure registry work:
// no game memory, no injection - the game sees a different machine every session.
// See docs/HWID.md. Run --spoof, then the game, then POE2Overlay.exe.

if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("POE2Overlay.Hwid - hardware ID spoofer for Path of Exile 2");
    Console.WriteLine();
    Console.WriteLine("  --show                  show the current hardware IDs");
    Console.WriteLine("  --spoof [--seed N]     randomize them (backs the originals up first)");
    Console.WriteLine("  --launch [--seed N]    spoof, then launch PathOfExile_x64.exe");
    Console.WriteLine("  --restore              put the backed-up originals back");
    Console.WriteLine("  --force                spoof again even if already spoofed");
    Console.WriteLine();
    Console.WriteLine("  [path]                 game exe for --launch (default: POE2_GAME_PATH,");
    Console.WriteLine("                         then the Steam / Program Files install)");
    Console.WriteLine();
    Console.WriteLine("  --seed N makes the random IDs repeatable (for tests).");
    return 0;
}

var seed = int.TryParse(ArgValue(args, "--seed"), out var s) ? s : (int?)null;
var force = args.Contains("--force");
var mode = args.Contains("--restore") ? "restore" : args.Contains("--launch") ? "launch" : args.Contains("--spoof") ? "spoof" : args.Contains("--show") ? "show" : null;
if (mode == null)
{
    Console.Error.WriteLine("Usage: POE2Overlay.Hwid.exe --spoof | --launch | --restore | --show");
    return 1;
}

// Registry writes need administrator. Relaunch elevated once, like Program.cs does for the panel.
if (!IsAdmin() && Environment.GetEnvironmentVariable("POE2OVERLAY_HWID_ELEVATED") != "1")
{
    try
    {
        Environment.SetEnvironmentVariable("POE2OVERLAY_HWID_ELEVATED", "1");
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" })?.Dispose();
        return 0;
    }
    catch { /* no elevation - the writes still try */ }
}

if (mode == "show")
{
    Print(HwidReader.Read(), null);
    return 0;
}

if (mode == "restore")
{
    var backup = HwidBackup.Load();
    if (backup == null) { Console.Error.WriteLine("No backup found. Nothing to restore."); return 1; }
    HwidApplier.Restore(backup);
    Console.WriteLine("Restored:");
    Print(backup, null);
    return 0;
}

// --spoof or --launch: back up, then randomize.
var current = HwidReader.Read();
if (HwidBackup.Exists() && !force)
{
    Console.Error.WriteLine("Already spoofed. Use --restore to undo, or --force to spoof again.");
    return 1;
}
HwidBackup.Save(current);
var applied = HwidApplier.Apply(current, seed.HasValue ? new Random(seed.Value) : new Random());
Console.WriteLine("Spoofed:");
Print(current, applied);

if (mode == "launch")
{
    var game = FindGame(Positional(args));
    if (game == null)
    {
        Console.Error.WriteLine("No PathOfExile_x64.exe found. Set POE2_GAME_PATH, or pass the game path:");
        Console.Error.WriteLine("  POE2Overlay.Hwid.exe --launch C:\\Program Files (x86)\\Steam\\steamapps\\common\\Path of Exile 2\\PathOfExile_x64.exe");
        return 1;
    }
    Process.Start(new ProcessStartInfo(game) { UseShellExecute = true })?.Dispose();
    Console.WriteLine($"Launched {game}.");
}
return 0;

// The value after a flag, or null.
static string? ArgValue(string[] args, string flag)
{
    var i = Array.IndexOf(args, flag);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

// The first non-flag argument (the game path for --launch), or null.
static string? Positional(string[] args)
{
    foreach (var a in args) if (!a.StartsWith("-")) return a;
    return null;
}

static string? FindGame(string? explicitPath)
{
    if (!string.IsNullOrEmpty(explicitPath) && File.Exists(explicitPath)) return explicitPath;
    var env = Environment.GetEnvironmentVariable("POE2_GAME_PATH");
    if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
    foreach (var candidate in new[]
    {
        @"C:\Program Files (x86)\Steam\steamapps\common\Path of Exile 2\PathOfExile_x64.exe",
        @"C:\Program Files\Path of Exile 2\PathOfExile_x64.exe",
        @"C:\Games\Path of Exile 2\PathOfExile_x64.exe",
    })
        if (File.Exists(candidate)) return candidate;
    return null;
}

static bool IsAdmin()
{
    try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
    catch { return false; }
}

static void Print(HwidInfo current, HwidInfo? applied)
{
    void Row(string label, string? oldVal, string? newVal)
        => Console.WriteLine($"{label,-20} {oldVal ?? "(none)"}" + (applied == null ? "" : $"  ->  {newVal ?? "(none)"}"));
    Row("BIOS serial:", current.BiosSerial, applied?.BiosSerial);
    Row("Motherboard:", current.MotherboardSerial, applied?.MotherboardSerial);
    Row("Primary disk:", current.PrimaryDiskSerial, applied?.PrimaryDiskSerial);
    Row("MachineGuid:", current.MachineGuid, applied?.MachineGuid);
    foreach (var (name, devicePath) in current.DiskSerials)
        Row($"Disk [{name}]:", devicePath, applied?.DiskSerials.GetValueOrDefault(name));
    foreach (var (name, mac) in current.MacAddresses)
        Row($"MAC [{name}]:", mac, applied?.MacAddresses.GetValueOrDefault(name));
}
