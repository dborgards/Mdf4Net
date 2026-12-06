using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class AttachmentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Embedded_Content_And_External_References_Round_Trip(bool compress)
    {
        var bytes = Enumerable.Range(0, 1000).Select(i => (byte)(i % 5)).ToArray();
        byte[] recording = MdfTestFile.Write(writer =>
        {
            writer.AddAttachment(new Mdf4AttachmentDefinition("device.xml", "application/xml", bytes) { Compress = compress, Comment = "Setup" });
            writer.AddAttachment(new Mdf4AttachmentDefinition("path/settings.txt", "text/plain"));
            writer.AddAttachment(new Mdf4AttachmentDefinition("empty.bin", "application/octet-stream", Array.Empty<byte>()) { Compress = compress });
        });

        using Mdf4File file = MdfTestFile.Open(recording);
        file.Attachments.Should().HaveCount(3);
        Mdf4Attachment attachment = file.Attachments[0];
        attachment.IsEmbedded.Should().BeTrue();
        attachment.IsCompressed.Should().Be(compress);
        attachment.FileName.Should().Be("device.xml");
        attachment.Comment.Should().Be("Setup");
        attachment.MimeType.Should().Be("application/xml");
        attachment.Checksum.Should().HaveLength(32);
        using Stream content = attachment.Open();
        using var buffer = new MemoryStream();
        content.CopyTo(buffer);
        buffer.ToArray().Should().Equal(bytes);
        file.Attachments[1].IsEmbedded.Should().BeFalse();
        file.Attachments[1].FileName.Should().Be("path/settings.txt");
        ((Action)(() => file.Attachments[1].Open())).Should().Throw<InvalidOperationException>();
        using Stream empty = file.Attachments[2].Open();
        empty.Length.Should().Be(0);
    }

    [Fact]
    public void An_Attachment_Size_Or_Checksum_Error_Is_Rejected()
    {
        byte[] recording = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Device");
            definition.Add(Mdf4ChannelDefinition.UInt8("value"));
            writer.AddChannelGroup(definition).WriteRecord(new byte[] { 42 });
            writer.AddAttachment(new Mdf4AttachmentDefinition("configuration", "text/plain", new byte[40]));
        });
        using (Mdf4File limited = MdfTestFile.Open(recording, new Mdf4ReaderOptions { MaxAttachmentSize = 39 }))
        {
            limited.FindChannel("value")!.ReadDoubles().Should().Equal(42);
            ((Action)(() => limited.Attachments.Single().Open())).Should().Throw<Mdf4FormatException>().WithMessage("*MaxAttachmentSize*");
        }

        int block = (int)BinaryPrimitives.ReadInt64LittleEndian(recording.AsSpan(64 + 24 + (3 * 8), 8));
        recording[block + 24 + (4 * 8) + 8] ^= 1;
        using Mdf4File file = MdfTestFile.Open(recording);
        ((Action)(() => file.Attachments.Single().Open())).Should().Throw<Mdf4FormatException>().WithMessage("*checksum*");
    }

    [Fact]
    public void An_Attachment_Definition_Requires_A_Path_And_Content_For_Compression()
    {
        ((Action)(() => new Mdf4AttachmentDefinition(" ", "text/plain"))).Should()
            .Throw<ArgumentException>().WithParameterName("path");
        ((Action)(() => new Mdf4AttachmentDefinition("file.txt", null!))).Should()
            .Throw<ArgumentNullException>().WithParameterName("mimeType");
        MdfTestFile.Write(writer =>
        {
            ((Action)(() => writer.AddAttachment(null!))).Should()
                .Throw<ArgumentNullException>().WithParameterName("definition");
            ((Action)(() => writer.AddAttachment(new Mdf4AttachmentDefinition("external.txt", "text/plain") { Compress = true })))
                .Should().Throw<ArgumentException>().WithMessage("*requires embedded content*");
        });
    }

    [Theory]
    [InlineData(4, 39)]
    [InlineData(3, 40)]
    public void An_Attachment_Must_Contain_Its_Required_Links_And_Fields(int links, int fields)
    {
        var raw = new RawMdf();
        raw.Header.Links[3] = raw.Block("##AT", new object?[links], new byte[fields]);

        ((Action)(() => MdfTestFile.Open(raw.Build(null)))).Should().Throw<Mdf4FormatException>().WithMessage("*Invalid AT block*");
    }

    [Theory]
    [InlineData(1, 2, 2, "*exceeds its block*")]
    [InlineData(0, 1, 1, "*external reference*")]
    [InlineData(1, 2, 1, "*differs from the stored size*")]
    public void Inconsistent_Attachment_Sizes_Are_Rejected(ushort flags, ulong size, ulong stored, string message)
    {
        ((Action)(() => MdfTestFile.Open(AttachmentWithFields(flags, size, stored)))).Should()
            .Throw<Mdf4FormatException>().WithMessage(message);
    }

    [Fact]
    public void General_Compression_Can_Be_Identified_Without_Opening_The_Attachment()
    {
        using Mdf4File file = MdfTestFile.Open(AttachmentWithFields(flags: 9, size: 2, stored: 1));
        Mdf4Attachment attachment = file.Attachments.Single();
        attachment.IsCompressed.Should().BeTrue();
        ((Action)(() => attachment.Open())).Should().Throw<NotSupportedException>().WithMessage("*General compression*");
    }

    [Fact]
    public void An_Interrupted_Attachment_Link_Leaves_The_Previous_Attachment_Readable_And_Can_Be_Retried()
    {
        using var stream = new FailingStream { PartialWriteBytes = 1 };
        using Mdf4Writer writer = Mdf4Writer.Create(stream, leaveOpen: true);
        writer.AddAttachment(new Mdf4AttachmentDefinition("first.txt", "text/plain"));
        using (Mdf4File unfinalized = MdfTestFile.Open(stream.ToArray()))
        {
            unfinalized.Attachments.Single().FileName.Should().Be("first.txt");
        }

        writer.Flush();

        var next = new Mdf4AttachmentDefinition("next.txt", "text/plain");
        stream.FailForWriteLength = 1;
        ((Action)(() => writer.AddAttachment(next))).Should().Throw<IOException>();
        using (Mdf4File interrupted = MdfTestFile.Open(stream.ToArray()))
        {
            interrupted.Attachments.Select(item => item.FileName).Should().Equal("first.txt");
        }

        writer.AddAttachment(next);
        writer.Complete();

        using Mdf4File complete = MdfTestFile.Open(stream.ToArray());
        complete.Attachments.Select(item => item.FileName).Should().Equal("first.txt", "next.txt");
    }

    private static byte[] AttachmentWithFields(ushort flags, ulong size, ulong stored)
    {
        var raw = new RawMdf();
        var fields = new byte[41];
        BinaryPrimitives.WriteUInt16LittleEndian(fields, flags);
        BinaryPrimitives.WriteUInt64LittleEndian(fields.AsSpan(24), size);
        BinaryPrimitives.WriteUInt64LittleEndian(fields.AsSpan(32), stored);
        raw.Header.Links[3] = raw.Block("##AT", new object?[4], fields);
        return raw.Build(null);
    }

}
