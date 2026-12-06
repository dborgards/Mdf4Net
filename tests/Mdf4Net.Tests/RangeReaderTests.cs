using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class RangeReaderTests
{
    [Theory]
    [InlineData(Mdf4Compression.None)]
    [InlineData(Mdf4Compression.Deflate)]
    [InlineData(Mdf4Compression.TransposedDeflate)]
    public void Ranges_Read_Across_Record_And_Signal_Block_Boundaries(Mdf4Compression compression)
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Device");
            definition.AddTime();
            Mdf4ChannelDefinition number = definition.Add(Mdf4ChannelDefinition.UInt16("number"));
            Mdf4ChannelDefinition text = definition.Add(Mdf4ChannelDefinition.VariableLengthString("text"));
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
            for (int i = 0; i < 500; i++)
            {
                group.BeginRecord(Math.Floor(i / 2.0)).Set(number, (long)i).Set(text, "sample " + i).Commit();
            }
        }, new Mdf4WriterOptions { Compression = compression, DataBlockSize = 1024 });

        using Mdf4File file = MdfTestFile.Open(bytes);
        Mdf4Channel number = file.FindChannel("number")!;
        Mdf4ChannelGroup group = number.ChannelGroup;
        group.FindRecord(24).Should().Be(48);
        group.FindRecord(24.5).Should().Be(50);
        group.FindRecord(300).Should().Be(500);
        group.ReadTimestamps(48, 120).Should().Equal(Enumerable.Range(48, 120).Select(i => Math.Floor(i / 2.0)));
        number.ReadDoubles(48, 120).Should().Equal(Enumerable.Range(48, 120).Select(i => (double)i));
        number.ReadRawValues(499, int.MaxValue).Should().Equal((object)499UL);
        number.ReadDoubles(long.MaxValue, 1).Should().BeEmpty();
        number.EnumerateDoubles().Take(2).Select(s => (s.Index, s.Value, s.IsInvalid)).Should().Equal((0L, 0.0, false), (1L, 1.0, false));
        Mdf4Channel text = file.FindChannel("text")!;
        text.ReadValues(48, 120).Should().Equal(Enumerable.Range(48, 120).Select(i => (object)("sample " + i)));
    }

    [Theory]
    [InlineData(Mdf4Compression.None)]
    [InlineData(Mdf4Compression.Deflate)]
    public void A_Window_Near_The_End_Of_A_Large_Recording_Only_Reads_A_Small_Amount(Mdf4Compression compression)
    {
        const int records = 32_768;
        const int recordSize = 1024;
        const int budget = 2 * 1024 * 1024;
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Device");
            definition.Add(Mdf4ChannelDefinition.UInt8("number"));
            definition.Add(Mdf4ChannelDefinition.Bytes("padding", recordSize - 1));
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
            var record = new byte[recordSize];
            new Random(2).NextBytes(record);
            for (int i = 0; i < records; i++)
            {
                record[0] = unchecked((byte)i);
                group.WriteRecord(record);
            }
        }, new Mdf4WriterOptions { Compression = compression, DataBlockSize = 64 * 1024 });

        using var stream = new ReadBudget(bytes, budget);
        using Mdf4File file = Mdf4File.Open(stream);
#if NET10_0_OR_GREATER
        long start = GC.GetAllocatedBytesForCurrentThread();
#endif
        double[] values = file.FindChannel("number")!.ReadDoubles(records - 4, 4);
#if NET10_0_OR_GREATER
        (GC.GetAllocatedBytesForCurrentThread() - start).Should().BeLessThan(budget);
#endif
        values.Should().Equal(252, 253, 254, 255);
    }

    private sealed class ReadBudget(byte[] bytes, int budget) : MemoryStream(bytes, writable: false)
    {
        private int _remaining = budget;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            if ((_remaining -= read) < 0)
            {
                throw new IOException("Range read exceeded its I/O budget.");
            }

            return read;
        }
    }
}
