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
}
