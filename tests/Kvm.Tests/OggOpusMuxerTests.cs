using System.Buffers.Binary;
using System.Text;
using Kvm.Audio;

namespace Kvm.Tests;

public class OggOpusMuxerTests
{
    private sealed record Page(byte Flags, long Granule, uint Serial, uint Sequence, byte[] Lacing, byte[] Body);

    /// <summary>Parses pages and verifies each CRC, failing the test on corruption.</summary>
    private static List<Page> ParsePages(byte[] data)
    {
        var pages = new List<Page>();
        var offset = 0;
        while (offset < data.Length)
        {
            Assert.Equal("OggS", Encoding.ASCII.GetString(data, offset, 4));
            Assert.Equal(0, data[offset + 4]);
            int segments = data[offset + 26];
            var lacing = data.AsSpan(offset + 27, segments).ToArray();
            var bodyLength = lacing.Sum(b => b);
            var pageLength = 27 + segments + bodyLength;
            var page = data.AsSpan(offset, pageLength).ToArray();
            var storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(22));
            page.AsSpan(22, 4).Clear();
            Assert.Equal(OggOpusMuxer.Crc(page), storedCrc);

            pages.Add(new Page(
                data[offset + 5],
                BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(offset + 6)),
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 14)),
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 18)),
                lacing,
                data.AsSpan(offset + 27 + segments, bodyLength).ToArray()));
            offset += pageLength;
        }

        return pages;
    }

    [Fact]
    public void CrcMatchesTheOggCheckValue()
    {
        // CRC-32 with poly 0x04C11DB7, init 0, no reflection, no xorout ("123456789" check value).
        Assert.Equal(0x89A1897Fu, OggOpusMuxer.Crc("123456789"u8));
    }

    [Fact]
    public void WritesOpusHeadAndOpusTagsOnTheirOwnPages()
    {
        var output = new MemoryStream();

        _ = new OggOpusMuxer(output, 1234, 48000, 2);

        var pages = ParsePages(output.ToArray());
        Assert.Equal(2, pages.Count);
        Assert.Equal(0x02, pages[0].Flags); // BOS
        Assert.Equal(0, pages[1].Flags);
        Assert.All(pages, p => Assert.Equal(1234u, p.Serial));
        Assert.All(pages, p => Assert.Equal(0, p.Granule));
        Assert.Equal([0u, 1u], pages.Select(p => p.Sequence));

        var head = pages[0].Body;
        Assert.Equal(19, head.Length);
        Assert.Equal("OpusHead", Encoding.ASCII.GetString(head, 0, 8));
        Assert.Equal(1, head[8]);
        Assert.Equal(2, head[9]);
        Assert.Equal(48000u, BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12)));

        var tags = pages[1].Body;
        Assert.Equal("OpusTags", Encoding.ASCII.GetString(tags, 0, 8));
        var vendorLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(tags.AsSpan(8));
        Assert.Equal(OggOpusMuxer.Vendor, Encoding.UTF8.GetString(tags, 12, vendorLength));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(tags.AsSpan(12 + vendorLength)));
    }

    [Theory]
    [InlineData(100, new byte[] { 100 })]
    [InlineData(600, new byte[] { 255, 255, 90 })]
    [InlineData(510, new byte[] { 255, 255, 0 })]
    [InlineData(0, new byte[] { 0 })]
    public void LacesAudioPacketsWithGranulePosition(int size, byte[] expectedLacing)
    {
        var output = new MemoryStream();
        var muxer = new OggOpusMuxer(output, 7, 48000, 2);
        var packet = Enumerable.Range(0, size).Select(i => (byte)i).ToArray();

        muxer.WritePacket(packet, 960);

        var audio = ParsePages(output.ToArray())[2];
        Assert.Equal(expectedLacing, audio.Lacing);
        Assert.Equal(packet, audio.Body);
        Assert.Equal(960, audio.Granule);
        Assert.Equal(2u, audio.Sequence);
    }

    [Fact]
    public void SplitsHugePacketsAcrossContinuedPages()
    {
        var output = new MemoryStream();
        var muxer = new OggOpusMuxer(output, 7, 48000, 2);
        var packet = new byte[255 * 255 + 10];
        Random.Shared.NextBytes(packet);

        muxer.WritePacket(packet, 1920);

        var pages = ParsePages(output.ToArray()).Skip(2).ToList();
        Assert.Equal(2, pages.Count);
        Assert.Equal(255, pages[0].Lacing.Length);
        Assert.Equal(-1, pages[0].Granule);
        Assert.Equal(0, pages[0].Flags);
        Assert.Equal(0x01, pages[1].Flags); // continued packet
        Assert.Equal(1920, pages[1].Granule);
        Assert.Equal(packet, pages[0].Body.Concat(pages[1].Body).ToArray());
    }

    [Fact]
    public void CloseWritesAnEndOfStreamPage()
    {
        var output = new MemoryStream();
        var muxer = new OggOpusMuxer(output, 7, 48000, 1);

        muxer.Close(4800);

        var last = ParsePages(output.ToArray())[^1];
        Assert.Equal(0x04, last.Flags);
        Assert.Equal(4800, last.Granule);
        Assert.Throws<InvalidOperationException>(() => muxer.WritePacket([1], 1));
    }
}
