using Dpt.Index.Scan;

namespace Dpt.Index.Tests;

public sealed class DirectoryScannerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("dpt-scan-").FullName;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Throttled_walk_preserves_entries_and_sizes(bool useWorkBudget)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "photos"));
        var path = Path.Combine(folder.FullName, "hidden.bin");
        File.WriteAllBytes(path, new byte[5000]);
        File.SetAttributes(path, FileAttributes.Hidden);
        var index = new VolumeIndex(_root, 0, "NTFS", "");

        new DirectoryScanner(4096).ScanInto(index, null, CancellationToken.None, CatalogScanPolicy.VolumeWalkPause,
            useWorkBudget ? CatalogScanPolicy.VolumeWalkBudget : TimeSpan.Zero);

        Assert.Equal(3, index.LiveCount);
        var entry = index.Find(path);
        Assert.NotEqual(VolumeIndex.NoEntry, entry);
        Assert.Equal(index.Find(folder.FullName), index.Parent(entry));
        Assert.Equal((uint)File.GetAttributes(path), index.Attributes(entry));
        Assert.Equal(File.GetLastWriteTimeUtc(path), index.ModifiedUtc(entry));
        Assert.Equal(5000, index.Size(index.RootIndex));
        Assert.Equal(8192, index.SizeOnDisk(index.RootIndex));
    }

    [Fact]
    public void Cancellation_after_root_listing_aborts_the_scan()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "photos"));
        File.WriteAllText(Path.Combine(folder.FullName, "example.txt"), "example");
        var index = new VolumeIndex(_root, 0, "NTFS", "");
        using var cts = new CancellationTokenSource();

        Assert.Throws<OperationCanceledException>(() => new DirectoryScanner(4096).ScanInto(index,
            _ => cts.Cancel(), cts.Token, CatalogScanPolicy.VolumeWalkPause, CatalogScanPolicy.VolumeWalkBudget));
        Assert.Equal(VolumeIndex.NoEntry, index.RootIndex);
    }

    [Fact]
    public void Item_count_advances_inside_one_top_level_folder()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "photos", "2026"));
        File.WriteAllText(Path.Combine(folder.FullName, "example.txt"), "example");
        var index = new VolumeIndex(_root, 0, "NTFS", "");
        var reported = new List<long>();

        new DirectoryScanner(4096).ScanInto(index, reported.Add, CancellationToken.None);

        Assert.Equal(new long[] { 1, 2, 3 }, reported);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
