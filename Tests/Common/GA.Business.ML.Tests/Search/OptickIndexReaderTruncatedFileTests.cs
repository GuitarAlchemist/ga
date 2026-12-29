namespace GA.Business.ML.Tests.Search;

using System.Buffers.Binary;
using System.IO;
using GA.Business.ML.Embeddings;
using GA.Business.ML.Search;

/// <summary>
///     An OPTK file shorter than its header announces (interrupted copy, full disk) must be refused when it is
///     opened. Reading past the mapping raises an AccessViolationException, which no catch stops. These tests
///     only open the file and never read a missing vector, so a failure is an ordinary failed assertion.
/// </summary>
[TestFixture]
public class OptickIndexReaderTruncatedFileTests
{
    private const long Count = 3;
    private const int HeaderSize = 4096;
    private const int MetadataLength = 16;

    // Same section order as OptickIndexWriter: header, metadata index, vectors, metadata.
    private const long MetadataIndexOffset = HeaderSize;
    private const long VectorsOffset = MetadataIndexOffset + Count * sizeof(ulong);
    private static readonly long MetadataOffset = VectorsOffset + Count * OptickIndexReader.Dimension * sizeof(float);
    private static readonly long FullLength = MetadataOffset + MetadataLength;

    private string _path = null!;

    [SetUp]
    public void SetUp() => _path = Path.Combine(Path.GetTempPath(), $"optk-{Guid.NewGuid():N}.index");

    [TearDown]
    public void TearDown() => File.Delete(_path);

    [Test]
    public void CompleteFile_Opens_AndReadsItsLastVector()
    {
        Write(FullLength, (ulong)Count);

        using var reader = new OptickIndexReader(_path);

        Assert.That(reader.Count, Is.EqualTo(Count));
        Assert.That(reader.GetVector(Count - 1).Length, Is.EqualTo(OptickIndexReader.Dimension));
    }

    private static IEnumerable<TestCaseData> ShortLengths()
    {
        yield return new TestCaseData(FullLength - 1).SetArgDisplayNames("last byte missing");
        yield return new TestCaseData(MetadataOffset).SetArgDisplayNames("metadata missing");
        yield return new TestCaseData(MetadataOffset - 1).SetArgDisplayNames("last vector incomplete");
        yield return new TestCaseData(VectorsOffset).SetArgDisplayNames("vectors missing");
        yield return new TestCaseData(MetadataIndexOffset).SetArgDisplayNames("metadata index missing");
        yield return new TestCaseData(64L).SetArgDisplayNames("header incomplete");
        yield return new TestCaseData(0L).SetArgDisplayNames("empty file");
    }

    [TestCaseSource(nameof(ShortLengths))]
    public void ShortFile_IsRefusedOnOpen(long length)
    {
        Write(length, (ulong)Count);

        Assert.That(Open, Throws.InstanceOf<InvalidDataException>());
    }

    [Test]
    public void CountWhoseByteSizeWrapsAround_IsRefusedOnOpen()
    {
        // 2^61 vectors and 2^61 index entries both take a multiple of 2^64 bytes, so a check that multiplies
        // sees zero bytes and accepts the file.
        Write(FullLength, 1UL << 61);

        Assert.That(Open, Throws.InstanceOf<InvalidDataException>());
    }

    [Test]
    public void RefusedFile_IsReleased_SoItCanBeReplaced()
    {
        Write(FullLength - 1, (ulong)Count);
        Assert.That(Open, Throws.InstanceOf<InvalidDataException>());

        Assert.That(() => File.Open(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(), Throws.Nothing);
    }

    private void Open()
    {
        using var reader = new OptickIndexReader(_path);
    }

    private void Write(long length, ulong count)
    {
        var header = new byte[HeaderSize];
        "OPTK"u8.CopyTo(header);
        U32(4, 4);
        U32(8, HeaderSize);
        U32(12, EmbeddingSchema.SchemaHashV4);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(16), 0xFEFF);
        U32(20, (uint)OptickIndexReader.Dimension);
        U64(24, count);
        U64(40, VectorsOffset); // guitar holds every vector; bass and ukulele are empty
        U64(48, count);
        U64(56, (ulong)MetadataOffset);
        U64(72, (ulong)MetadataOffset);
        U64(88, MetadataIndexOffset);
        U64(96, VectorsOffset);
        U64(104, (ulong)MetadataOffset);
        U64(112, MetadataLength);

        using var file = File.Create(_path);
        file.Write(header);
        file.SetLength(length); // cuts the header too when length is shorter

        void U32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(offset), value);
        void U64(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(offset), value);
    }
}
