using System.Buffers.Binary;
using System.IO.Compression;
using POE2Overlay.App.Diagnostics;
using Xunit;

namespace POE2Overlay.Tests;

public sealed class DiagnosticsTests
{
    [Fact]
    public void Timings_keep_the_area_and_the_last_half_minute_apart()
    {
        long now = 0; var t = new Timings(() => now);
        t.Add("Atlas", 100);
        now += Timings.WindowMs + 1; t.Add("Atlas", 2);
        now += Timings.WindowMs + 1; t.Add("Atlas", 4);
        var r = t["Atlas"]!.Value;
        Assert.Equal(3, r.Times); Assert.Equal(100, r.Worst); Assert.Equal(3, r.RecentAverage); Assert.Equal(4, r.RecentWorst);
        now += Timings.WindowMs * 3;
        Assert.Equal(0, t.Rows().Single().RecentWorst);         // a part that stopped has nothing recent
        t.Clear(); Assert.Empty(t.Rows());
    }

    [Fact]
    public void Slowest_speaks_of_the_current_pass_only()
    {
        var t = new Timings(() => 0);
        t.Add("Terrain", 90); t.NewPass(); t.Add("Atlas", 5); t.Add("Loot", 0.2); t.Add("Ritual", 8);
        Assert.Equal("Ritual 8, Atlas 5", t.Slowest(4));
    }

    [Fact]
    public void Parts_are_timed_even_when_they_fail()
    {
        var t = new Timings(() => 0); var steps = new StepGuard(clock: () => 0, timings: t);
        steps.Run("Atlas", () => { }); steps.Run("Atlas", () => throw new InvalidOperationException("test"));
        Assert.Equal(2, t["Atlas"]!.Value.Times);
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data) { c ^= b; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; }
        return ~c;
    }

    [Fact]
    public void Picture_reads_back_the_same()
    {
        const int w = 7, h = 5; var bgra = new byte[w * h * 4];
        new Random(1).NextBytes(bgra);
        using var file = new MemoryStream(); PngWriter.Write(file, bgra, w, h);
        var png = file.ToArray(); byte[]? packed = null;
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 13, 10, 26, 10], png[..8]);
        for (var at = 8; at < png.Length;)
        {
            var n = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at)); var kind = System.Text.Encoding.ASCII.GetString(png, at + 4, 4);
            Assert.Equal(Crc(png.AsSpan(at + 4, n + 4)), BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8 + n)));
            if (kind == "IHDR") Assert.Equal((w, h), (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at + 8)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at + 12))));
            if (kind == "IDAT") packed = png[(at + 8)..(at + 8 + n)];
            at += n + 12;
        }
        using var z = new ZLibStream(new MemoryStream(packed!), CompressionMode.Decompress); using var raw = new MemoryStream(); z.CopyTo(raw);
        var rows = raw.ToArray(); Assert.Equal(h * (1 + w * 3), rows.Length);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                for (var c = 0; c < 3; c++)
                {
                    byte sum = 0; for (var k = 0; k <= x; k++) sum += rows[y * (1 + w * 3) + 1 + k * 3 + c];
                    Assert.Equal(bgra[(y * w + x) * 4 + 2 - c], sum);
                }
    }

    [Fact]
    public void Reports_get_a_folder_each_and_only_the_old_ones_go()
    {
        var root = Path.Combine(Path.GetTempPath(), "poe2overlay-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "mine"));
            for (var i = 0; i < BugReport.Keep + 3; i++) Directory.CreateDirectory(Path.Combine(root, BugReport.FolderName(new DateTime(2026, 1, 1).AddMinutes(i), "G1_town")));
            var folder = BugReport.Write("Map../Seven", "summary", "{}", new BugReport.Picture(new byte[16], 2, 2), root);
            Assert.EndsWith("-MapSeven", folder);
            Assert.Equal(["log.txt", "report.json", "screen.png", "summary.txt"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
            var left = Directory.GetDirectories(root).Select(Path.GetFileName).ToArray();
            Assert.Contains("mine", left); Assert.Equal(BugReport.Keep + 1, left.Length); Assert.DoesNotContain("20260101-000000-000-G1_town", left);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
