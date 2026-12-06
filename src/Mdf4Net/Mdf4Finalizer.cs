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
    public static IReadOnlyList<long> Finalize(string path)
    {
        string fullPath = Path.GetFullPath(path);
        using var source = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        ushort? flags = ReadFlags(source);
        if (flags is null)
        {
            return ExistingCounts(source);
        }

        string temporary = Path.Combine(Path.GetDirectoryName(fullPath)!, $".mdf-finalize-{Guid.NewGuid():N}.tmp");
        try
        {
            IReadOnlyList<long> result;
            using (var staged = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                result = Prepare(source, staged, flags.Value);
                staged.Flush(flushToDisk: true);
            }

            File.Replace(temporary, fullPath, destinationBackupFileName: null);
            return result;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>Writes a finalized copy and returns the retained record counts in file order.</summary>
    /// <remarks>The streams must be distinct and seekable. Malformed input leaves the destination untouched.</remarks>
    public static IReadOnlyList<long> Finalize(Stream source, Stream destination)
    {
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
            IReadOnlyList<long> existing = ExistingCounts(source);
            Copy(source, destination);
            return existing;
        }

        string temporary = Path.Combine(Path.GetTempPath(), $"mdf-finalize-{Guid.NewGuid():N}.tmp");
        using var staged = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);
        IReadOnlyList<long> result = Prepare(source, staged, flags.Value);
        Copy(staged, destination);
        return result;
    }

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
        switch (Encoding.ASCII.GetString(id, 0, 8))
        {
            case "MDF     ":
                return null;
            case "UnFinMF ":
                break;
            default:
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

    private static IReadOnlyList<long> ExistingCounts(Stream source)
    {
        using Mdf4File file = Mdf4File.Open(source, leaveOpen: true);
        return Array.AsReadOnly(file.ChannelGroups.Select(group => (long)Math.Min(group.CycleCount, long.MaxValue)).ToArray());
    }

    private static IReadOnlyList<long> Prepare(Stream source, Stream staged, ushort flags)
    {
        Copy(source, staged);
        if ((flags & (Mdf4Writer.StaleDataBlockLength | Mdf4Writer.StaleDataList)) != 0)
        {
            new TailRepair(staged, flags).Repair();
        }

        var counts = new List<long>();
        using (Mdf4File file = Mdf4File.Open(staged, leaveOpen: true))
        {
            foreach (Mdf4ChannelGroup group in file.ChannelGroups)
            {
                if (group.DataGroup.IsUnsorted || group.IsVariableLengthSignalData || group.RecordSize == 0)
                {
                    throw new NotSupportedException("Finalization requires sorted groups with stored records.");
                }

                Mdf4Channel[] variableChannels = group.AllChannels.Where(channel => channel.ChannelType == Mdf4ChannelType.VariableLength).ToArray();
                foreach (Mdf4Channel channel in group.AllChannels)
                {
                    channel.ValidateLayout();
                }

                long count = 0;
                foreach (ArraySegment<byte> record in group.DataGroup.EnumerateRecords(group))
                {
                    foreach (Mdf4Channel channel in variableChannels)
                    {
                        if (!channel.IsInvalid(record.AsSpan()))
                        {
                            channel.ValidateSignalData(record.AsSpan());
                        }
                    }

                    count++;
                }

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
        using (Mdf4File file = Mdf4File.Open(staged, leaveOpen: true))
        {
            foreach (Mdf4ChannelGroup group in file.ChannelGroups)
            {
                group.CountRecords();
            }
        }

        return counts.AsReadOnly();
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
        private readonly long _tail;
        private long _end;

        public TailRepair(Stream stream, ushort flags)
        {
            _stream = stream;
            _flags = flags;
            _reader = new BlockReader(stream, Mdf4ReaderOptions.Default);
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
        }

        private long FindTail()
        {
            long offset = BlockReader.IdentificationSize;
            while (offset <= _reader.FileLength - BlockReader.HeaderSize)
            {
                BlockHeader block = _reader.ReadHeader(offset, allowTruncated: true);
                if (block.Length > _reader.FileLength - offset)
                {
                    break;
                }

                offset = MetadataBuilder.Align(offset + block.Length);
            }

            return offset;
        }

        private void RepairChannels(long first)
        {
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
                if (!RepairLeaf(offset, leafId, recordSize))
                {
                    ClearListLink(link);
                }

                return;
            }

            long listLink = firstLink;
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
                    if (list.Link(i) != 0 && !RepairLeaf(list.Link(i), leafId, recordSize))
                    {
                        if (count != 1 || MetadataBuilder.Align(dl + list.Header.Length) != list.Link(i))
                        {
                            throw Mdf4FormatException.At(dl, "Cannot safely remove a truncated DL entry");
                        }

                        ClearListLink(dl == first ? link : listLink);
                        _end = Math.Min(_end, dl == first ? offset : dl);
                        return;
                    }
                }

                listLink = LinkPosition(list, 0);
                dl = list.Link(0);
            }
        }

        private bool RepairLeaf(long offset, string leafId, long recordSize)
        {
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
                return true;
            }

            if (offset != _tail || (_flags & Mdf4Writer.StaleDataBlockLength) == 0)
            {
                throw Mdf4FormatException.At(offset, "Unexpected truncated data block");
            }

            if (leaf.Id != "##DT" || recordSize == 0 || available < recordSize)
            {
                return false;
            }

            long length = BlockReader.HeaderSize + (available / recordSize * recordSize);
            WriteNumber(_stream, offset + 8, length);
            _stream.Position = offset + length;
            MetadataBuilder.WritePadding(_stream, offset + length);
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
            return block.Id == id ? block : throw Mdf4FormatException.At(offset, $"Expected {id}, found {block.Id}");
        }

        private static long LinkPosition(RawBlock block, int index)
            => index < block.Links.Length ? Mdf4Writer.LinkPosition(block.Offset, index)
                : throw Mdf4FormatException.At(block.Offset, $"Missing link {index}");
    }
}
