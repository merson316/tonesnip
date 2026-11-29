using ToneSnip.Core.Config;
using ToneSnip.Core.Output;
using Xunit;

namespace ToneSnip.Core.Tests;

public class SnipFileTests
{
    [Theory]
    [InlineData(@"C:\Shots\a.jpg", true)]
    [InlineData(@"C:\Shots\a.JPEG", true)]
    [InlineData(@"C:\Shots\a.hdr.jpg", true)]   // the caller checks HdrOutput.FormatOf first
    [InlineData(@"C:\Shots\a.png", false)]
    [InlineData(@"C:\Shots\a.jpg.png", false)]
    [InlineData(@"C:\Shots\jpg", false)]
    [InlineData(null, false)]
    public void A_snip_is_written_as_jpeg_only_for_a_jpg_or_jpeg_name(string? path, bool jpeg)
        => Assert.Equal(jpeg, SnipFileFormat.IsJpeg(path));

    [Fact]
    public void Every_saved_extension_is_one_a_snip_file_may_carry()
    {
        Assert.All(SnipFileFormat.Saved, e => Assert.Contains(e, SnipFileFormat.All));
        Assert.Equal(new[] { ".jxr" }, SnipFileFormat.All.Except(SnipFileFormat.Saved));
    }

    [Fact]
    public void An_atomic_write_replaces_the_file_and_leaves_no_temporary()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "sub", "a.png");   // the folder is made
        AtomicFile.Write(path, s => s.Write("old"u8));
        AtomicFile.Write(path, s => s.Write("new"u8));
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void A_failed_atomic_write_leaves_the_old_file_whole_and_no_temporary()
    {
        using var dir = new TempDir();
        string path = dir.Child("a.png");
        File.WriteAllText(path, "old snip");
        Assert.Throws<IOException>(() => AtomicFile.Write(path, s => { s.Write("half"u8); throw new IOException("disk full"); }));
        Assert.Throws<IOException>(() => AtomicFile.Replace(path, tmp => { File.WriteAllText(tmp, "half"); throw new IOException("encoder failed"); }));
        Assert.Equal("old snip", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(dir.Path));
    }
}
