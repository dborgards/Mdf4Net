using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>Defines an attachment to add to a recording.</summary>
public sealed class Mdf4AttachmentDefinition
{
    /// <summary>Creates a reference to an external path. Adding it does not open that path.</summary>
    public Mdf4AttachmentDefinition(string path, string mimeType)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("An attachment requires a file name or path.", nameof(path));
        }

        FileName = path;
        MimeType = mimeType ?? throw new ArgumentNullException(nameof(mimeType));
    }

    /// <summary>Creates an embedded attachment using the supplied content.</summary>
    public Mdf4AttachmentDefinition(string fileName, string mimeType, ReadOnlyMemory<byte> content)
        : this(fileName, mimeType)
    {
        Content = content;
    }

    /// <summary>The embedded file name or external path as stored in the recording.</summary>
    public string FileName { get; }
    /// <summary>The content type.</summary>
    public string MimeType { get; }
    /// <summary>Description of the attachment.</summary>
    public string? Comment { get; init; }
    /// <summary>Structured MD comment. Takes precedence over plain text.</summary>
    public Mdf4AttachmentComment? Metadata { get; init; }
    /// <summary>Compress the content of an embedded attachment.</summary>
    public bool Compress { get; init; }

    internal ReadOnlyMemory<byte>? Content { get; }
}

/// <summary>An embedded file or an external reference recorded in an MDF file.</summary>
public sealed class Mdf4Attachment
{
    internal const ushort EmbeddedFlag = 1;
    internal const ushort CompressedFlag = 2;
    internal const ushort ChecksumFlag = 4;
    private const ushort GeneralCompressionFlag = 8;
    private const int LinkBytes = 4 * sizeof(long);
    internal const int FieldsSize = 40;

    private readonly Mdf4File _file;
    private readonly BlockHeader _header;
    private readonly byte[]? _checksum;
    private readonly ulong _storedSize;
    private readonly bool _usesGeneralCompression;

    internal static async ValueTask<Mdf4Attachment> ReadAsync(ReadMode mode, Mdf4File file, long offset)
    {
        BlockReader reader = file.Reader;
        var header = await reader.ReadHeaderAsync(mode, offset).ConfigureAwait(false);
        if (header.Id != "##AT" || header.LinkCount < 4 || header.DataLength < FieldsSize)
        {
            throw Mdf4FormatException.At(offset, "Invalid AT block");
        }

        byte[] links = await reader.ReadBytesAsync(mode, offset + BlockReader.HeaderSize, LinkBytes).ConfigureAwait(false);
        long next = BinaryPrimitives.ReadInt64LittleEndian(links);
        if (reader.MayHaveIncompleteDataTail && BlockReader.IsPendingLink("##AT", 0, next))
        {
            next = 0;
        }

        string? name = await TextBlocks.ReadTextAsync(mode, reader, BinaryPrimitives.ReadInt64LittleEndian(links.AsSpan(8, 8))).ConfigureAwait(false);
        string? mime = await TextBlocks.ReadTextAsync(mode, reader, BinaryPrimitives.ReadInt64LittleEndian(links.AsSpan(16, 8))).ConfigureAwait(false);
        var comment = await TextBlocks.ReadAsync(mode, reader, BinaryPrimitives.ReadInt64LittleEndian(links.AsSpan(24, 8))).ConfigureAwait(false);
        byte[] fields = await reader.ReadBytesAsync(mode, header.DataOffset, FieldsSize).ConfigureAwait(false);
        return new Mdf4Attachment(file, header, next, name, mime, comment, fields);
    }

    private Mdf4Attachment(Mdf4File file, BlockHeader header, long next, string? name, string? mime, TextContent comment, byte[] fields)
    {
        _file = file;
        _header = header;
        long offset = header.Offset;
        Next = next;
        FileName = name;
        MimeType = mime;
        Comment = comment.Text;
        Metadata = comment.Metadata as Mdf4AttachmentComment;
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(fields);
        IsEmbedded = (flags & EmbeddedFlag) != 0;
        IsCompressed = (flags & (CompressedFlag | GeneralCompressionFlag)) != 0;
        _usesGeneralCompression = (flags & GeneralCompressionFlag) != 0;
        Size = BinaryPrimitives.ReadUInt64LittleEndian(fields.AsSpan(24, 8));
        _storedSize = BinaryPrimitives.ReadUInt64LittleEndian(fields.AsSpan(32, 8));
        if (_storedSize > (ulong)(_header.DataLength - FieldsSize) || (!IsEmbedded && _storedSize != 0))
        {
            throw Mdf4FormatException.At(offset, "AT embedded size exceeds its block or is present in an external reference");
        }

        if (IsEmbedded && !IsCompressed && _storedSize != Size)
        {
            throw Mdf4FormatException.At(offset, "AT declared size differs from the stored size");
        }

        if ((flags & ChecksumFlag) != 0)
        {
            _checksum = fields.AsSpan(8, 16).ToArray();
            Checksum = BitConverter.ToString(_checksum).Replace("-", string.Empty);
        }
    }

    /// <summary>The embedded file name or external path as stored in the recording.</summary>
    public string? FileName { get; }
    /// <summary>The content type, if recorded.</summary>
    public string? MimeType { get; }
    /// <summary>Description of the attachment.</summary>
    public string? Comment { get; }
    /// <summary>Structured comment, if the file carries a recognized MD block.</summary>
    public Mdf4AttachmentComment? Metadata { get; internal set; }
    /// <summary>Whether the content is stored in this file.</summary>
    public bool IsEmbedded { get; }
    /// <summary>Whether embedded content is compressed.</summary>
    public bool IsCompressed { get; }
    /// <summary>The declared uncompressed size in bytes.</summary>
    public ulong Size { get; }
    /// <summary>The hexadecimal MD5 checksum of the uncompressed content, if recorded.</summary>
    public string? Checksum { get; }

    internal long Offset => _header.Offset;
    internal long Next { get; }

    /// <summary>Opens embedded content as a read-only stream and verifies any recorded checksum.</summary>
    /// <exception cref="InvalidOperationException">The attachment is an external reference.</exception>
    /// <exception cref="Mdf4FormatException">The content is malformed, exceeds the configured limit, or fails its checksum.</exception>
    /// <exception cref="NotSupportedException">The embedded content uses an unsupported compression method.</exception>
    public Stream Open()
    {
        _file.ThrowIfDisposed();
        if (!IsEmbedded)
        {
            throw new InvalidOperationException("External MDF attachments are references to files.");
        }

        ulong limit = (ulong)_file.Reader.Options.MaxAttachmentSize;
        if (Size > limit || _storedSize > limit)
        {
            throw Mdf4FormatException.At(_header.Offset, "AT sizes exceed MaxAttachmentSize");
        }

        if (_usesGeneralCompression)
        {
            throw new NotSupportedException("General compression of an embedded MDF attachment is not supported.");
        }

        byte[] stored = _file.Reader.ReadBytes(_header.DataOffset + FieldsSize, (int)_storedSize);
        byte[] payload = IsCompressed ? Zlib.Decompress(stored, (int)Size, _header.Offset) : stored;
        if (_checksum is not null)
        {
            using MD5 md5 = MD5.Create();
            if (!md5.ComputeHash(payload).AsSpan().SequenceEqual(_checksum))
            {
                throw Mdf4FormatException.At(_header.Offset, "AT content fails its MD5 checksum");
            }
        }

        return new MemoryStream(payload, writable: false);
    }
}
