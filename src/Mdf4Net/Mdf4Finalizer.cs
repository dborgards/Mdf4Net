using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>Finalizes interrupted MDF recordings written with sorted data groups.</summary>
public static class Mdf4Finalizer
{
    private const ushort Supported = Mdf4Writer.StaleCycleCounters | Mdf4Writer.StaleDataBlockLength | Mdf4Writer.StaleDataList;

    /// <summary>Repairs a recording in place and returns the retained record counts in file order.</summary>
    /// <remarks>The original is replaced only after the repaired copy passes validation.</remarks>
    public static IReadOnlyList<long> Finalize(string path) => Finalize(path, options: null);

    /// <summary>Repairs a recording in place using the given reader limits.</summary>
    public static IReadOnlyList<long> Finalize(string path, Mdf4ReaderOptions? options)
    {
        options ??= Mdf4ReaderOptions.Default;
        options.Validate();
        string fullPath = Path.GetFullPath(path);
        string? temporary = null;
        try
        {
            IReadOnlyList<long> result;
            using (var source = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ushort? flags = ReadFlags(source);
                if (flags is null)
                {
                    return ExistingCounts(source, options);
                }

                temporary = TemporaryPath(Path.GetDirectoryName(fullPath)!, $".mdf-finalize-{Guid.NewGuid():N}.tmp");
                using var staged = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                result = Prepare(source, staged, flags.Value, options);
                staged.Flush(flushToDisk: true);
            }

            File.Replace(temporary, fullPath, destinationBackupFileName: null);
            return result;
        }
        finally
        {
            if (temporary is not null)
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>Writes a finalized copy and returns the retained record counts in file order.</summary>
    /// <remarks>The streams must be distinct and seekable. Malformed input leaves the destination untouched.</remarks>
    public static IReadOnlyList<long> Finalize(Stream source, Stream destination) => Finalize(source, destination, options: null);

    /// <summary>Writes a finalized copy using the given reader limits.</summary>
    public static IReadOnlyList<long> Finalize(Stream source, Stream destination, Mdf4ReaderOptions? options)
    {
        options ??= Mdf4ReaderOptions.Default;
        options.Validate();
        if (destination is null)
        {
            throw new ArgumentNullException(nameof(destination));
        }

        if (ReferenceEquals(source, destination) || !destination.CanWrite || !destination.CanSeek)
        {
            throw new ArgumentException("Use a separate writable, seekable destination stream.", nameof(destination));
        }

        ushort? flags = ReadFlags(source);
        if (flags is null)
        {
            IReadOnlyList<long> existing = ExistingCounts(source, options);
            Copy(source, destination);
            return existing;
        }

        string temporary = TemporaryPath(Path.GetTempPath(), $"mdf-finalize-{Guid.NewGuid():N}.tmp");
        using var staged = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);
        IReadOnlyList<long> result = Prepare(source, staged, flags.Value, options);
        Copy(staged, destination);
        return result;
    }

    // The name is generated here and never rooted, so plain concatenation is exact.
    private static string TemporaryPath(string directory, string name)
        => directory.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? directory + name
            : directory + Path.DirectorySeparatorChar + name;

    private static ushort? ReadFlags(Stream source)
    {
        if (source is null)
        {
            throw new ArgumentNullException(nameof(source));
        }

        if (!source.CanRead || !source.CanSeek)
        {
            throw new ArgumentException("The source must be readable and seekable.", nameof(source));
        }

        var reader = new BlockReader(source, Mdf4ReaderOptions.Default);
        byte[] id = reader.ReadBytes(0, BlockReader.IdentificationSize);
        string signature = Encoding.ASCII.GetString(id, 0, 8);
        if (signature == "MDF     ")
        {
            return null;
        }

        if (!BlockReader.IsUnfinalizedIdentification(signature))
        {
            throw new Mdf4FormatException("The file does not start with an MDF identification block.");
        }

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(id.AsSpan(60, 2));
        ushort custom = BinaryPrimitives.ReadUInt16LittleEndian(id.AsSpan(62, 2));
        int unsupported = flags & ~Supported;
        if (unsupported != 0 || custom != 0)
        {
            string[] names = { "cycle counters", "sample-reduction counters", "last DT length", "last RD length", "last data list", "VLSD byte counts", "VLSD offsets" };
            string unknown = string.Join(", ", names.Where((_, bit) => (unsupported & (1 << bit)) != 0));
            throw new NotSupportedException($"Unsupported MDF finalization flags 0x{unsupported:X4} ({unknown}), custom flags 0x{custom:X4}.");
        }

        return flags;
    }

    private static IReadOnlyList<long> ExistingCounts(Stream source, Mdf4ReaderOptions options)
    {
        using Mdf4File file = Mdf4File.Open(source, leaveOpen: true, options);
        return Array.AsReadOnly(file.ChannelGroups.Select(group => group.CountRecords()).ToArray());
    }

    private static IReadOnlyList<long> Prepare(Stream source, Stream staged, ushort flags, Mdf4ReaderOptions options)
    {
        Copy(source, staged);
        if ((flags & (Mdf4Writer.StaleDataBlockLength | Mdf4Writer.StaleDataList)) != 0)
        {
            new TailRepair(staged, flags, options).Repair();
        }

        var counts = new List<long>();
        using (Mdf4File file = Mdf4File.Open(staged, leaveOpen: true, options))
        {
            foreach (Mdf4ChannelGroup group in file.ChannelGroups)
            {
                if (group.DataGroup.IsUnsorted || group.IsVariableLengthSignalData || group.RecordSize == 0)
                {
                    throw new NotSupportedException("Finalization requires sorted groups with stored records.");
                }

                foreach (Mdf4Channel channel in group.AllChannels)
                {
                    channel.ValidateLayout();
                }

                long count = ValidateRecords(group);
                BlockHeader cg = file.Reader.ReadHeader(group.Offset);
                WriteNumber(staged, cg.DataOffset + 8, count);
                counts.Add(count);
            }
        }

        staged.Position = 60;
        staged.Write(new byte[4], 0, 4);
        staged.Position = 0;
        byte[] id = Encoding.ASCII.GetBytes("MDF     ");
        staged.Write(id, 0, id.Length);
        // Finalized sorted reads check beyond the declared cycle count. A retained fragment
        // from an earlier data block must fail validation before the staged copy is published.
        using (Mdf4File file = Mdf4File.Open(staged, leaveOpen: true, options))
        {
            foreach (Mdf4ChannelGroup group in file.ChannelGroups)
            {
                group.CountRecords();
            }
        }

        return counts.AsReadOnly();
    }

    private static long ValidateRecords(Mdf4ChannelGroup group)
    {
        long? count = null;
        foreach (Mdf4Channel channel in group.AllChannels.Where(channel => channel.ChannelType == Mdf4ChannelType.VariableLength))
        {
            // Validate one signal stream at a time. Multiple channels can reference the same
            // compressed signal block, so keeping a cursor per channel would multiply buffers.
            using var validator = new SignalValidator(channel, group.DataGroup.File.Reader);
            long records = 0;
            foreach (ArraySegment<byte> record in group.DataGroup.EnumerateRecords(group))
            {
                validator.Check(record.AsSpan());
                records++;
            }

            count = records;
        }

        return count ?? group.CountRecords();
    }

    private sealed class SignalValidator : IDisposable
    {
        private readonly Mdf4Channel _channel;
        private readonly byte[] _prefix = new byte[4];
        private readonly ChunkStream _data;

        public SignalValidator(Mdf4Channel channel, BlockReader reader)
        {
            _channel = channel;
            _data = new ChunkStream(DataChain.Enumerate(reader, channel.SignalDataLink, "##SD"));
        }

        public void Check(ReadOnlySpan<byte> record)
        {
            if (_channel.IsInvalid(record))
            {
                return;
            }

            ulong offset = _channel.ReadSignalDataOffset(record);
            if (offset > long.MaxValue)
            {
                throw Mdf4FormatException.At(_channel.Offset, "VLSD offset exceeds Int64");
            }

            if (offset < (ulong)_data.BytesRead)
            {
                throw new NotSupportedException("Finalization requires signal offsets in ascending order.");
            }

            if (!_data.TrySkip((long)offset - _data.BytesRead) || !_data.TryRead(_prefix, 0, _prefix.Length)
                || !_data.TrySkip(BinaryPrimitives.ReadUInt32LittleEndian(_prefix)))
            {
                throw Mdf4FormatException.At(_channel.Offset, "A retained record refers to truncated VLSD data");
            }
        }

        public void Dispose() => _data.Dispose();
    }

    private static void Copy(Stream source, Stream destination)
    {
        source.Position = 0;
        destination.Position = 0;
        source.CopyTo(destination);
        destination.SetLength(destination.Position);
    }

    private static void WriteNumber(Stream stream, long position, long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        stream.Position = position;
        stream.Write(bytes, 0, bytes.Length);
    }

    private sealed class TailRepair
    {
        private readonly Stream _stream;
        private readonly BlockReader _reader;
        private readonly ushort _flags;
        private readonly HashSet<long> _metadata = new();
        private readonly List<(long Link, RawBlock List, int Count, long OrphanHeader)> _listsToCompact = new();
        private readonly long _tail;
        private long _end;

        public TailRepair(Stream stream, ushort flags, Mdf4ReaderOptions options)
        {
            _stream = stream;
            _flags = flags;
            _reader = new BlockReader(stream, options);
            _tail = FindTail();
            _end = Math.Min(stream.Length, _tail);
        }

        public void Repair()
        {
            RawBlock header = Read(BlockReader.IdentificationSize, "##HD");
            long dgLink = LinkPosition(header, 0);
            for (long offset = header.Link(0); offset != 0;)
            {
                if (Missing(offset))
                {
                    WriteNumber(_stream, dgLink, 0);
                    break;
                }

                RawBlock dg = Read(offset, "##DG");
                RawBlock cg = Read(dg.Link(1), "##CG");
                long recordSize = (long)cg.U32(24) + cg.U32(28);
                if (dg.U8(0) != 0 || cg.Link(0) != 0 || recordSize == 0)
                {
                    throw new NotSupportedException("Finalization requires one stored channel group per data group.");
                }

                RepairData(dg.Link(2), LinkPosition(dg, 2), "##DT", recordSize);
                RepairChannels(cg.Link(1));
                dgLink = LinkPosition(dg, 0);
                offset = dg.Link(0);
            }

            _stream.SetLength(_end);
            foreach (var item in _listsToCompact)
            {
                CompactList(item.Link, item.List, item.Count, item.OrphanHeader);
            }
        }

        private void CompactList(long link, RawBlock list, int count, long orphanHeader)
        {
            if (count == 0)
            {
                ClearListLink(link);
                if (orphanHeader != 0)
                {
                    RetireBlock(_reader.ReadHeader(orphanHeader));
                }
            }
            else
            {
                byte flags = list.U8(0);
                if (flags > 1)
                {
                    throw new NotSupportedException("Finalization cannot compact extended DL entries.");
                }

                int dataSize = flags == 1 ? 16 : 8 + (count * 8);
                byte[] data = list.DataAt(0, dataSize).ToArray();
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), (uint)count);
                byte[] replacement = MetadataBuilder.Serialize("##DL", list.Links.AsSpan(0, count + 1).ToArray(), data);
                long offset = MetadataBuilder.Align(_stream.Length);
                _stream.Position = offset;
                _stream.Write(replacement, 0, replacement.Length);
                WriteNumber(_stream, link, offset);
            }

            // The replacement has fewer links. Reuse the old physical extent as an unreferenced
            // data block so metadata after it keeps its original offsets.
            RetireBlock(list.Header);
        }

        private void RetireBlock(BlockHeader block)
        {
            var header = new byte[BlockReader.HeaderSize];
            MetadataBuilder.WriteHeader(header, "##SD", block.Length, 0);
            _stream.Position = block.Offset;
            _stream.Write(header, 0, header.Length);
        }

        private long FindTail()
        {
            long offset = BlockReader.IdentificationSize;
            string? lastId = null;
            while (offset <= _reader.FileLength - BlockReader.HeaderSize)
            {
                BlockHeader block = _reader.ReadHeader(offset, allowTruncated: true);
                if (block.Length > _reader.FileLength - offset)
                {
                    break;
                }

                lastId = block.Id;
                offset = MetadataBuilder.Align(offset + block.Length);
            }

            if (lastId == "##DT" && offset < _reader.FileLength && (_flags & Mdf4Writer.StaleDataBlockLength) != 0)
            {
                int count = (int)Math.Min(2, _reader.FileLength - offset);
                byte[] prefix = _reader.ReadBytes(offset, count);
                if (prefix.Any(value => value != (byte)'#'))
                {
                    throw Mdf4FormatException.At(offset, "Cannot determine the boundary after a DT block with a stale length");
                }
            }

            return offset;
        }

        private void RepairChannels(long first)
        {
            var repaired = new HashSet<long>();
            var pending = new Stack<long>();
            pending.Push(first);
            while (pending.Count != 0)
            {
                long offset = pending.Pop();
                if (offset == 0)
                {
                    continue;
                }

                RawBlock cn = Read(offset, "##CN");
                if (cn.U8(0) == (byte)Mdf4ChannelType.VariableLength)
                {
                    // Repairing may move or detach the list, which only updates this channel's link.
                    if (cn.Link(5) != 0 && !repaired.Add(cn.Link(5)))
                    {
                        throw new NotSupportedException("Finalization does not support channels that share signal data.");
                    }

                    RepairData(cn.Link(5), LinkPosition(cn, 5), "##SD", recordSize: 0);
                }

                pending.Push(cn.Link(0));
                if (cn.Link(1) != 0 && _reader.ReadHeader(cn.Link(1)).Id == "##CN")
                {
                    pending.Push(cn.Link(1));
                }
            }
        }

        private void RepairData(long offset, long link, string leafId, long recordSize)
        {
            if (offset == 0)
            {
                return;
            }

            if (offset > _reader.FileLength - BlockReader.HeaderSize && Missing(offset))
            {
                ClearListLink(link);
                return;
            }

            BlockHeader start = _reader.ReadHeader(offset, allowTruncated: true);
            if (leafId == "##DT" && start.Id == "##LD")
            {
                // Column lists are published only after both payloads are complete. Clear any
                // pending next link here and validate the pairs when reading the staged records.
                for (long ld = offset; ld != 0;)
                {
                    ld = Read(ld, "##LD").Link(0);
                }

                return;
            }

            if (start.Id is "##HL" or "##DL" && start.Length > _reader.FileLength - offset)
            {
                if (!Missing(offset))
                {
                    throw Mdf4FormatException.At(offset, "Unexpected truncated list header");
                }

                ClearListLink(link);
                return;
            }

            long first = offset;
            long firstLink = link;
            if (start.Id == "##HL")
            {
                RawBlock hl = Read(offset, "##HL");
                first = hl.Link(0);
                firstLink = LinkPosition(hl, 0);
            }

            if (start.Id is not ("##HL" or "##DL"))
            {
                if (!RepairLeaf(offset, leafId, recordSize, precedingBytes: 0, out _))
                {
                    ClearListLink(link);
                }

                return;
            }

            long listLink = firstLink;
            long precedingBytes = 0;
            for (long dl = first; dl != 0;)
            {
                if (Missing(dl))
                {
                    ClearListLink(dl == first ? link : listLink);
                    break;
                }

                RawBlock list = Read(dl, "##DL");
                uint count = list.U32(4);
                if (count > list.Links.Length - 1)
                {
                    throw Mdf4FormatException.At(dl, "DL entry count exceeds its links");
                }

                for (int i = 1; i <= count; i++)
                {
                    if (list.Link(i) == 0)
                    {
                        if (list.Link(0) != 0 || (_flags & Mdf4Writer.StaleDataList) == 0
                            || list.Links.Skip(i).Take((int)count - i + 1).Any(entry => entry != 0))
                        {
                            throw Mdf4FormatException.At(dl, "Cannot safely compact a data list with a null entry");
                        }

                        bool emptyFirst = i == 1 && dl == first;
                        _listsToCompact.Add((emptyFirst ? link : listLink, list, i - 1, emptyFirst && start.Id == "##HL" ? offset : 0));
                        break;
                    }

                    if (!RepairLeaf(list.Link(i), leafId, recordSize, precedingBytes, out long length))
                    {
                        if (count != 1 || MetadataBuilder.Align(dl + list.Header.Length) != list.Link(i))
                        {
                            throw Mdf4FormatException.At(dl, "Cannot safely remove a truncated DL entry");
                        }

                        ClearListLink(dl == first ? link : listLink);
                        _end = Math.Min(_end, dl == first ? offset : dl);
                        return;
                    }

                    if (recordSize != 0)
                    {
                        precedingBytes = (precedingBytes + (length % recordSize)) % recordSize;
                    }
                }

                listLink = LinkPosition(list, 0);
                dl = list.Link(0);
            }
        }

        private bool RepairLeaf(long offset, string leafId, long recordSize, long precedingBytes, out long length)
        {
            length = 0;
            if (offset > _reader.FileLength - BlockReader.HeaderSize)
            {
                if (!Missing(offset))
                {
                    throw Mdf4FormatException.At(offset, "Invalid data link");
                }

                return false;
            }

            BlockHeader leaf = _reader.ReadHeader(offset, allowTruncated: true);
            if (leaf.LinkCount != 0 || (leaf.Id != leafId && leaf.Id != "##DZ"))
            {
                throw Mdf4FormatException.At(offset, $"Expected {leafId} or DZ data");
            }

            long available = _reader.FileLength - leaf.DataOffset;
            bool truncated = leaf.DataLength > available;
            if (!truncated)
            {
                if (leaf.Id == "##DZ")
                {
                    if (leaf.DataLength < 24)
                    {
                        throw Mdf4FormatException.At(offset, "DZ block is missing compression fields");
                    }

                    ulong original = BinaryPrimitives.ReadUInt64LittleEndian(_reader.ReadBytes(leaf.DataOffset + 8, 8));
                    if (original > (ulong)_reader.Options.MaxDecompressedBlockSize)
                    {
                        throw Mdf4FormatException.At(offset, "DZ block exceeds MaxDecompressedBlockSize");
                    }

                    length = (long)original;
                }
                else
                {
                    length = leaf.DataLength;
                }

                return true;
            }

            if (offset != _tail || (_flags & Mdf4Writer.StaleDataBlockLength) == 0)
            {
                throw Mdf4FormatException.At(offset, "Unexpected truncated data block");
            }

            if (leaf.Id != "##DT" || recordSize == 0)
            {
                return false;
            }

            length = available - (((available % recordSize) + precedingBytes) % recordSize);
            if (length <= 0)
            {
                return false;
            }

            long blockLength = BlockReader.HeaderSize + length;
            WriteNumber(_stream, offset + 8, blockLength);
            _stream.Position = offset + blockLength;
            MetadataBuilder.WritePadding(_stream, offset + blockLength);
            _end = _stream.Position;
            return true;
        }

        private bool Missing(long offset) => offset >= _tail && offset % 8 == 0;

        private void ClearListLink(long link)
        {
            if ((_flags & Mdf4Writer.StaleDataList) == 0)
            {
                throw Mdf4FormatException.At(link, "Unexpected incomplete data list");
            }

            WriteNumber(_stream, link, 0);
        }

        private RawBlock Read(long offset, string id)
        {
            BlockReader.Visit(_metadata, offset, id);
            RawBlock block = _reader.ReadBlock(offset, validateLinks: false);
            if (block.Id != id)
            {
                throw Mdf4FormatException.At(offset, $"Expected {id}, found {block.Id}");
            }

            const ushort PendingFlags = Mdf4Writer.StaleDataBlockLength | Mdf4Writer.StaleDataList;
            if ((_flags & PendingFlags) == PendingFlags)
            {
                for (int i = 0; i < block.Links.Length; i++)
                {
                    if (BlockReader.IsPendingLink(id, i, block.Links[i]))
                    {
                        WriteNumber(_stream, LinkPosition(block, i), 0);
                        block.Links[i] = 0;
                    }
                }
            }

            return block;
        }

        private static long LinkPosition(RawBlock block, int index)
            => index < block.Links.Length ? Mdf4Writer.LinkPosition(block.Offset, index)
                : throw Mdf4FormatException.At(block.Offset, $"Missing link {index}");
    }
}
