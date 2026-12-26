using POE2Overlay.Hwid;
using Xunit;

namespace POE2Overlay.Tests;

/// <summary>
/// The HWID spoofer's randomizers: every new ID keeps its original's length, separators
/// and case pattern, so a spoofed BIOS/disk serial still looks like a real one.
/// </summary>
public class HwidTests
{
    private static bool IsHexUpper(char c) => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F');
    private static bool IsHexLower(char c) => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
    [Fact]
    public void RandomizeSerial_PreservesLength()
    {
        var result = HwidGenerator.RandomizeSerial("1234567890ABCDEF", new Random(42));
        Assert.Equal(16, result.Length);
        Assert.All(result.ToCharArray(), c => Assert.True((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')));
    }

    [Fact]
    public void RandomizeSerial_PreservesSeparators()
    {
        var result = HwidGenerator.RandomizeSerial("SN-1234-ABCD-5678", new Random(42));
        Assert.Equal(17, result.Length);
        Assert.Equal('-', result[2]);
        Assert.Equal('-', result[7]);
        Assert.Equal('-', result[12]);
    }

    [Fact]
    public void RandomizeSerial_PreservesCasePattern()
    {
        var result = HwidGenerator.RandomizeSerial("AbCdEfGh", new Random(42));
        Assert.Equal("AbCdEfGh".Length, result.Length);
        Assert.True(IsHexUpper(result[0]) && IsHexLower(result[1]) && IsHexUpper(result[2]) && IsHexLower(result[3]));
    }

    [Fact]
    public void RandomizeSerial_DeterministicWithSeed()
    {
        var a = HwidGenerator.RandomizeSerial("1234567890ABCDEF", new Random(42));
        var b = HwidGenerator.RandomizeSerial("1234567890ABCDEF", new Random(42));
        Assert.Equal(a, b);
    }

    [Fact]
    public void RandomizeSerial_ChangesValue()
    {
        var result = HwidGenerator.RandomizeSerial("1234567890ABCDEF", new Random(42));
        Assert.NotEqual("1234567890ABCDEF", result);
    }

    [Fact]
    public void RandomizeSerial_NullGenerates16Hex()
    {
        var result = HwidGenerator.RandomizeSerial(null, new Random(42));
        Assert.Equal(16, result.Length);
        Assert.All(result.ToCharArray(), c => Assert.True((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')));
    }

    [Fact]
    public void RandomizeSerial_DigitsOnlyStayDigits()
    {
        var result = HwidGenerator.RandomizeSerial("12345678", new Random(42));
        Assert.All(result.ToCharArray(), c => Assert.True(c >= '0' && c <= '9'));
    }

    [Fact]
    public void RandomizeMac_PreservesDashes()
    {
        var result = HwidGenerator.RandomizeMac("AA-BB-CC-DD-EE-FF", new Random(42));
        Assert.Equal(17, result.Length);
        Assert.Equal('-', result[2]);
        Assert.Equal('-', result[5]);
        Assert.Equal('-', result[8]);
        Assert.Equal('-', result[11]);
        Assert.Equal('-', result[14]);
    }

    [Fact]
    public void RandomizeMac_PreservesColons()
    {
        var result = HwidGenerator.RandomizeMac("AA:BB:CC:DD:EE:FF", new Random(42));
        Assert.Equal(17, result.Length);
        Assert.Equal(':', result[2]);
        Assert.Equal(':', result[5]);
        Assert.Equal(':', result[8]);
        Assert.Equal(':', result[11]);
        Assert.Equal(':', result[14]);
    }

    [Fact]
    public void RandomizeMac_NullGeneratesDashedHex()
    {
        var result = HwidGenerator.RandomizeMac(null, new Random(42));
        Assert.Equal(17, result.Length);
        Assert.Equal('-', result[2]);
        Assert.Equal('-', result[14]);
    }

    [Fact]
    public void RandomDiskSerial_PreservesPrefix()
    {
        var result = HwidGenerator.RandomDiskSerial(@"SCSI\Disk&Ven_SAMSUNG&Prod_SSD", new Random(42));
        Assert.StartsWith(@"SCSI\", result);
    }

    [Fact]
    public void RandomDiskSerial_PreservesSeparators()
    {
        var result = HwidGenerator.RandomDiskSerial(@"STORAGE\Volume&Ven_MS", new Random(42));
        Assert.StartsWith(@"STORAGE\", result);
        Assert.Contains('\\', result);
        Assert.Contains('&', result);
        Assert.Contains('_', result);
    }

    [Theory]
    [InlineData(@"SCSI\Disk&Ven_X")]
    [InlineData(@"STORAGE\Volume&Ven_X")]
    [InlineData(@"IDE\CdRom&Ven_X")]
    [InlineData(@"ATA\Disk&Ven_X")]
    [InlineData(@"NVMe\Disk&Ven_X")]
    [InlineData(@"WPD\Volume&Ven_X")]
    public void IsDiskDevice_TrueForDiskPrefixes(string devicePath)
        => Assert.True(HwidReader.IsDiskDevice(devicePath));

    [Theory]
    [InlineData(@"PCI\VEN_8086&DEV_1234")]
    [InlineData(@"USB\Root_Hub&Ven_X")]
    [InlineData(@"ACPI\FixedButton&Ven_X")]
    [InlineData(null)]
    [InlineData("")]
    public void IsDiskDevice_FalseForNonDisks(string? devicePath)
        => Assert.False(HwidReader.IsDiskDevice(devicePath));

    [Fact]
    public void RandomGuid_HasGuidShape()
    {
        var result = HwidGenerator.RandomGuid(new Random(42));
        Assert.Equal(36, result.Length);
        Assert.Equal('-', result[8]);
        Assert.Equal('-', result[13]);
        Assert.Equal('-', result[18]);
        Assert.Equal('-', result[23]);
        Assert.Equal(result, result.ToLowerInvariant());
    }

    [Fact]
    public void Backup_RoundTrip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hwid_backup_{Guid.NewGuid():N}.json");
        try
        {
            var info = new HwidInfo
            {
                BiosSerial = "1234567890ABCDEF",
                MotherboardSerial = "ABCDEF1234567890",
                PrimaryDiskSerial = "9876543210FEDCBA",
                MachineGuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                DiskSerials = new() { ["storahci"] = @"SCSI\Disk&Ven_SAMSUNG" },
                MacAddresses = new() { ["ethernet_0"] = "AA-BB-CC-DD-EE-FF" },
            };
            HwidBackup.Save(info, path);
            var loaded = HwidBackup.Load(path);
            Assert.NotNull(loaded);
            Assert.Equal(info.BiosSerial, loaded!.BiosSerial);
            Assert.Equal(info.MotherboardSerial, loaded.MotherboardSerial);
            Assert.Equal(info.PrimaryDiskSerial, loaded.PrimaryDiskSerial);
            Assert.Equal(info.MachineGuid, loaded.MachineGuid);
            Assert.Equal(info.DiskSerials["storahci"], loaded.DiskSerials["storahci"]);
            Assert.Equal(info.MacAddresses["ethernet_0"], loaded.MacAddresses["ethernet_0"]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Backup_ExistsAfterSave()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hwid_backup_{Guid.NewGuid():N}.json");
        try
        {
            Assert.False(HwidBackup.Exists(path));
            HwidBackup.Save(new HwidInfo { BiosSerial = "1234567890ABCDEF" }, path);
            Assert.True(HwidBackup.Exists(path));
        }
        finally { File.Delete(path); }
    }
}
