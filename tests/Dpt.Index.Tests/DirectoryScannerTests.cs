using System.Runtime.InteropServices;
using Dpt.Index.Scan;
using Dpt.Ipc;
using Microsoft.Win32.SafeHandles;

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

    [Fact]
    public void Sparse_file_uses_allocated_size_and_ranks_by_disk_usage()
    {
        var sparse = CreateSparseFile();
        var regular = Path.Combine(_root, "regular.bin");
        File.WriteAllBytes(regular, new byte[1024 * 1024]);
        var index = new VolumeIndex(_root, 0, "NTFS", "");
        var scanner = new DirectoryScanner(4096);

        scanner.ScanInto(index, null, CancellationToken.None);

        var entry = index.Find(sparse);
        Assert.Equal(SparseLength, index.Size(entry));
        var allocated = index.SizeOnDisk(entry);
        Assert.InRange(allocated, 1L, (1024 * 1024) - 1L);
        Assert.Equal(1024 * 1024 + allocated, index.SizeOnDisk(index.RootIndex));
        Assert.Equal("regular.bin", Assert.Single(SearchExecutor.Largest([index], new LargestRequest { Count = 1 })).Name);
    }

    [Fact]
    public void Saved_sparse_estimate_can_be_repaired_without_walking_the_drive()
    {
        var sparse = CreateSparseFile();
        var index = new VolumeIndex(_root, 0, "NTFS", "");
        index.BeginBulk(2);
        index.BulkAdd(1, 1, "", true, (uint)FileAttributes.Directory, 0, 0, 0);
        index.BulkAdd(2, 1, Path.GetFileName(sparse), false, (uint)File.GetAttributes(sparse), SparseLength, SparseLength, 0);
        index.SetRoot(1);
        index.EndBulk();
        using var snapshot = new MemoryStream();
        index.Save(snapshot);
        snapshot.Position = sizeof(uint);
        using (var writer = new BinaryWriter(snapshot, System.Text.Encoding.Unicode, leaveOpen: true)) writer.Write(3);
        snapshot.Position = 0;
        var restored = new VolumeIndex(_root, 0, "NTFS", "");
        Assert.True(restored.Load(snapshot));

        Assert.True(DirectoryScanner.RefreshSavedAllocations(restored, CancellationToken.None));

        Assert.Equal(SparseLength, restored.Size(restored.RootIndex));
        var allocated = restored.SizeOnDisk(restored.Find(sparse));
        Assert.InRange(allocated, 1L, (1024 * 1024) - 1L);
        Assert.Equal(allocated, restored.SizeOnDisk(restored.RootIndex));
    }

    private const long SparseLength = 8L * 1024 * 1024 * 1024;

    private string CreateSparseFile()
    {
        var path = Path.Combine(_root, "sparse.img");
        using var file = File.Create(path);
        const uint setSparse = 0x000900C4;
        Assert.True(DeviceIoControl(file.SafeFileHandle, setSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero),
            $"Could not mark the temporary fixture sparse (Win32 error {Marshal.GetLastPInvokeError()}).");
        file.SetLength(SparseLength);
        file.Position = SparseLength / 2;
        file.WriteByte(42);
        file.Flush(flushToDisk: true);
        return path;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, uint inputLength,
        IntPtr output, uint outputLength, out uint bytesReturned, IntPtr overlapped);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
