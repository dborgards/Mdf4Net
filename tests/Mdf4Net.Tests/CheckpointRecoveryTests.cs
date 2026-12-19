using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.Internal;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class CheckpointRecoveryTests
{
    [Theory]
    [InlineData("##HD", 0, true)]
    [InlineData("##HD", 3, true)]
    [InlineData("##HD", 4, true)]
    [InlineData("##HD", 5, false)]
    [InlineData("##CN", 5, true)]
    [InlineData("##CN", 0, false)]
    [InlineData("##CG", 0, true)]
    [InlineData("##CG", 4, true)]
    [InlineData("##CG", 1, false)]
    [InlineData("##HD", 2, true)]
    [InlineData("##CH", 0, true)]
    [InlineData("##CH", 1, false)]
    [InlineData("##SR", 0, true)]
    [InlineData("##SR", 1, true)]
    [InlineData("##SR", 2, false)]
    public void Pending_Marker_Is_Recognized_Only_On_Published_Links(string id, int index, bool pending)
    {
        const long address = 0x100;
        BlockReader.IsPendingLink(id, index, address | Mdf4Writer.PendingLinkMarker).Should().Be(pending);
        BlockReader.IsPendingLink(id, index, address).Should().BeFalse();
    }

    [Theory]
    [InlineData("##DT", 1)]
    [InlineData("##TX", 0)]
    public void A_Malformed_Leaf_Is_Not_Treated_As_A_Pending_Append(string id, int linkCount)
    {
        var raw = new RawMdf();
        var links = new object?[2];
        var fields = new byte[16];
        fields[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(fields.AsSpan(4), 1);
        PendingBlock list = raw.Block("##DL", links, fields);
        links[1] = raw.Block(id, new object?[linkCount], new byte[8]);
        byte[] bytes = raw.Build(null);
        using var stream = new MemoryStream(bytes, 0, bytes.Length - 1);
        var reader = new BlockReader(stream, Mdf4ReaderOptions.Default);

        ((Action)(() => DataChain.Enumerate(reader, RawMdf.OffsetOf(list), "##DT", mayHaveIncompleteTail: true).ToArray()))
            .Should().Throw<Mdf4FormatException>();
    }

    [Fact]
    public void An_Unchanged_Checkpoint_Can_Be_Flushed_Again()
    {
        using var stream = new MemoryStream();
        using Mdf4Writer writer = Mdf4Writer.Create(stream, leaveOpen: true);
        var definition = new Mdf4ChannelGroupDefinition("Checkpoint");
        definition.Add(Mdf4ChannelDefinition.UInt8("value"));
        writer.AddChannelGroup(definition).WriteRecord(new byte[] { 42 });
        writer.Flush();
        byte[] first = stream.ToArray();

        writer.Flush();
        stream.ToArray().Should().Equal(first);
        using Mdf4File file = MdfTestFile.Open(first);
        file.FindChannel("value")!.ReadDoubles().Should().Equal(42);
    }

    [Fact]
    public void A_Finalized_Path_Allows_Concurrent_Readers_And_Restricts_Writers()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, MdfTestFile.Write(_ => { }));
            using Mdf4File file = Mdf4File.Open(path);
            using Mdf4File second = Mdf4File.Open(path, new Mdf4ReaderOptions());
            file.IsFinalized.Should().BeTrue();
            second.IsFinalized.Should().BeTrue();

            if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
            {
                Action openWriter = () =>
                {
                    using FileStream writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.Read);
                };
                openWriter.Should().Throw<IOException>();
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(true, "*too short*")]
    [InlineData(false, "*does not point at a block*")]
    public void A_Malformed_Recording_Does_Not_Keep_Its_Path_Open(bool shortHeader, string message)
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] bytes = new RawMdf().Build(null, fileId: "UnFinMF ");
            bytes[64] = 0;
            File.WriteAllBytes(path, shortHeader ? bytes.Take(64).ToArray() : bytes);
            ((Action)(() => Mdf4File.Open(path))).Should().Throw<Mdf4FormatException>().WithMessage(message);
            using FileStream exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("##SR")]
    [InlineData("##CH")]
    public void Recovery_Unlinks_An_Unpublished_Sibling_Without_A_Stale_Reduction_Length(string id)
    {
        using var recording = new MemoryStream();
        using var writer = Mdf4Writer.Create(recording, leaveOpen: true);
        var definition = new Mdf4ChannelGroupDefinition("data");
        definition.AddTime();
        var group = writer.AddChannelGroup(definition);
        group.BeginRecord(1).Commit();
        writer.AddSampleReduction(group, 1);
        writer.AddHierarchy(new Mdf4HierarchyDefinition { Name = "first" });
        writer.Flush();
        if (id == "##SR") writer.AddSampleReduction(group, 2);
        else writer.AddHierarchy(new Mdf4HierarchyDefinition { Name = "second" });

        byte[] interrupted = recording.ToArray();
        interrupted[60].Should().Be(0x15);
        int offset = System.Text.Encoding.ASCII.GetString(interrupted).IndexOf(id, StringComparison.Ordinal);
        offset.Should().BeGreaterThan(0);
        int link = offset + BlockReader.HeaderSize;
        BinaryPrimitives.ReadInt64LittleEndian(interrupted.AsSpan(link)).Should().BePositive();
        interrupted[link] = Mdf4Writer.PendingLinkMarker;

        using var source = new MemoryStream(interrupted);
        using var result = new MemoryStream();
        Mdf4Finalizer.Finalize(source, result);
        byte[] bytes = result.ToArray();
        BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(link)).Should().Be(0);
        using var file = MdfTestFile.Open(bytes);
        file.IsFinalized.Should().BeTrue();
        file.Hierarchies.Single().Name.Should().Be("first");
        var level = file.ChannelGroups.Single().SampleReductions.Single();
        level.Read(file.FindChannel("t")!).Single().Mean.Should().Be(1);
    }
}
