using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Mdf4Net.Internal;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class AsyncReaderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Synchronous_Adapters_Reject_Pending_Operations()
    {
        var pending = new TaskCompletionSource<int>();
        Action read = () => new ValueTask<int>(pending.Task).Completed();
        Action finish = () => new ValueTask(pending.Task).Completed();
        read.Should().Throw<InvalidOperationException>().WithMessage("*asynchronous I/O*");
        finish.Should().Throw<InvalidOperationException>().WithMessage("*asynchronous I/O*");
    }

    [Fact]
    public async Task A_Shortened_Stream_Reports_The_Unexpected_End_Of_The_Payload()
    {
        var raw = new RawMdf();
        var value = raw.Channel("value", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 16);
        var group = raw.ChannelGroup(0, 1, 2, 0, value);
        var data = raw.DataBlock(new byte[] { 1, 2 });
        using var stream = new MemoryStream(raw.Build(raw.DataGroup(0, group, data)));
        using var file = await Mdf4File.OpenAsync(stream, cancellationToken: Token);
        stream.SetLength(data.Offset + BlockReader.HeaderSize + 1);
        var error = await Assert.ThrowsAsync<Mdf4FormatException>(() => file.FindChannel("value")!.ReadDoublesAsync(0, 1, Token));
        error.Message.Should().Contain("Unexpected end of file");
    }

    [Fact]
    public async Task Unfinalized_Column_Lookup_Uses_The_Stored_Master_Count()
    {
        byte[] bytes = ColumnStorageTests.CreateFile(compressed: true);
        "UnFinMF "u8.CopyTo(bytes);
        using var file = await Mdf4File.OpenAsync(new AsyncOnlyStream(bytes), cancellationToken: Token);
        file.IsFinalized.Should().BeFalse();
        var remote = file.FindChannel("speed")!.ChannelGroup;
        (await remote.FindRecordAsync(1.5, Token)).Should().Be(2);
        (await remote.FindRecordAsync(double.PositiveInfinity, Token)).Should().Be(5);
    }

    [Fact]
    public async Task Interleaved_Virtual_Records_Use_Only_Their_Own_Ids()
    {
        var raw = new RawMdf();
        var counter = raw.Channel("counter", Mdf4ChannelType.VirtualData, Mdf4DataType.UnsignedIntegerLe, 0, 0);
        var other = raw.ChannelGroup(2, 2, 1, 0, null);
        var group = raw.ChannelGroup(1, 3, 0, 0, counter, next: other);
        var records = raw.DataBlock(new byte[] { 1, 2, 42, 1, 2, 43, 1 });
        using var stream = new AsyncOnlyStream(raw.Build(raw.DataGroup(1, group, records)));
        using var file = await Mdf4File.OpenAsync(stream, cancellationToken: Token);
        var channel = file.FindChannel("counter")!;
        (await channel.ReadDoublesAsync(1, 5, Token)).Should().Equal(1, 2);
        (await channel.ChannelGroup.FindRecordAsync(double.PositiveInfinity, Token)).Should().Be(3);
    }

    [Theory]
    [InlineData(Mdf4Compression.None)]
    [InlineData(Mdf4Compression.Deflate)]
    [InlineData(Mdf4Compression.TransposedDeflate)]
    public async Task Short_Async_Reads_Across_Blocks_Return_The_Same_Window(Mdf4Compression compression)
    {
        byte[] bytes = Recording(compression);
        using var stream = new AsyncOnlyStream(bytes);
        using var file = await Mdf4File.OpenAsync(stream, cancellationToken: Token);
        using var reference = MdfTestFile.Open(bytes);
        var channel = file.FindChannel("value")!;
        var group = channel.ChannelGroup;
        var expected = reference.FindChannel("value")!;
        (await group.FindRecordAsync(49.5, Token)).Should().Be(100);
        (await group.FindRecordAsync(50, Token)).Should().Be(100);
        (await group.FindRecordAsync(double.PositiveInfinity, Token)).Should().Be(500);
        (await channel.ReadDoublesAsync(95, 160, Token)).Should().Equal(expected.ReadDoubles(95, 160));
        (await group.ReadTimestampsAsync(95, 160, Token)).Should().Equal(expected.ChannelGroup.ReadTimestamps(95, 160));
        (await channel.ReadDoublesAsync(499, int.MaxValue, Token)).Should().Equal(499);
        (await channel.ReadDoublesAsync(long.MaxValue, 1, Token)).Should().BeEmpty();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => group.FindRecordAsync(double.NaN, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => channel.ReadDoublesAsync(0, -1, Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Column_And_Interleaved_Reads_Preserve_Invalidation_And_Record_Ids(bool columns)
    {
        var bytes = columns ? ColumnStorageTests.CreateFile(compressed: true)
            : UnsortedReaderTests.BuildUnsorted(2, out _, out _, compress: true);
        using var file = await Mdf4File.OpenAsync(new AsyncOnlyStream(bytes), cancellationToken: Token);
        using var reference = MdfTestFile.Open(bytes);
        var channel = file.FindChannel(columns ? "speed" : "value")!;
        var expected = reference.FindChannel(channel.Name)!;
        (await channel.ReadDoublesAsync(1, 23, Token)).Should().Equal(expected.ReadDoubles(1, 23));
        (await channel.ChannelGroup.ReadTimestampsAsync(1, 23, Token)).Should().Equal(expected.ChannelGroup.ReadTimestamps(1, 23));
        (await channel.ChannelGroup.FindRecordAsync(1.5, Token)).Should().Be(expected.ChannelGroup.FindRecord(1.5));
        if (!columns)
        {
            var signals = file.ChannelGroups.Single(g => g.IsVariableLengthSignalData);
            (await signals.ReadTimestampsAsync(2, 3, Token)).Should().Equal(2, 3, 4);
            (await signals.FindRecordAsync(double.PositiveInfinity, Token)).Should().Be(reference.ChannelGroups.Single(g => g.IsVariableLengthSignalData).CountRecords());
        }
    }

    [Theory]
    [InlineData("asammdf_numeric_c2")]
    [InlineData("asammdf_numeric_v420")]
    public async Task Path_Uses_Independent_Fixtures(string fixture)
    {
        string path = MdfTestFile.FixturePath("asammdf", fixture + ".mf4");
        using var file = await Mdf4File.OpenAsync(path, cancellationToken: Token);
        using var reference = Mdf4File.Open(path);
        var channel = file.FindChannel("a_u8")!;
        var expected = reference.FindChannel("a_u8")!;
        (await channel.ChannelGroup.ReadTimestampsAsync(1, 10, Token)).Should().Equal(expected.ChannelGroup.ReadTimestamps(1, 10));
        (await channel.ReadDoublesAsync(1, 10, Token)).Should().Equal(expected.ReadDoubles(1, 10));
    }

    [Fact]
    public async Task Open_Path_Reads_The_Last_Checkpoint_While_A_Writer_Is_Active()
    {
        string path = Path.GetTempFileName();
        try
        {
            using var writer = Mdf4Writer.Create(path);
            var definition = new Mdf4ChannelGroupDefinition("Values");
            definition.Add(Mdf4ChannelDefinition.UInt8("counter"));
            var group = writer.AddChannelGroup(definition);
            group.WriteRecord(new byte[] { 42 });
            writer.Flush();
            using var snapshot = await Mdf4File.OpenAsync(path, cancellationToken: Token);
            snapshot.IsFinalized.Should().BeFalse();
            group.WriteRecord(new byte[] { 43 });
            writer.Flush();
            var channel = snapshot.FindChannel("counter")!;
            (await channel.ReadDoublesAsync(0, 10, Token)).Should().Equal(42);
            (await channel.ChannelGroup.ReadTimestampsAsync(0, 10, Token)).Should().Equal(0);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task A_Remote_Master_Resolves_Through_Async_Reads()
    {
        using var file = await Mdf4File.OpenAsync(new AsyncOnlyStream(RemoteMasterReaderTests.BuildRemoteMaster()), cancellationToken: Token);
        var remote = file.ChannelGroups.First();
        (await remote.ReadTimestampsAsync(1, 2, Token)).Should().Equal(0.75, 1);
        (await remote.FindRecordAsync(0.6, Token)).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancel_During_Metadata_Read_Respects_Ownership(bool leaveOpen)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var stream = new AsyncOnlyStream(Recording()) { PauseAt = BlockReader.IdentificationSize + BlockReader.HeaderSize };
        var pending = Mdf4File.OpenAsync(stream, leaveOpen, cancellationToken: source.Token);
        stream.Paused.Should().BeTrue();
        source.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        error.CancellationToken.Should().Be(source.Token);
        stream.CanRead.Should().Be(leaveOpen);
        if (leaveOpen)
        {
            using var file = await Mdf4File.OpenAsync(stream, leaveOpen: true, cancellationToken: Token);
            file.FindChannel("value").Should().NotBeNull();
        }
    }

    [Fact]
    public async Task Cancellation_Before_Opening_Or_Reading_Does_No_IO()
    {
        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Mdf4File.OpenAsync("missing.mf4", cancellationToken: cancelled));
        using var stream = new AsyncOnlyStream(Recording());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Mdf4File.OpenAsync(stream, leaveOpen: true, cancellationToken: cancelled));
        stream.BytesRead.Should().Be(0);
        using var file = await Mdf4File.OpenAsync(stream, leaveOpen: true, cancellationToken: Token);
        var channel = file.FindChannel("value")!;
        long before = stream.BytesRead;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.ReadDoublesAsync(0, 0, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.ChannelGroup.FindRecordAsync(0, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.ChannelGroup.ReadTimestampsAsync(0, 10, cancelled));
        stream.BytesRead.Should().Be(before);
        file.Dispose();
        stream.CanRead.Should().BeTrue();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => channel.ReadDoublesAsync(0, 1, Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancel_Pending_Index_Or_Payload_Then_Retry_Without_Position_Interference(bool index)
    {
        byte[] bytes = Recording(Mdf4Compression.TransposedDeflate);
        using var stream = new AsyncOnlyStream(bytes);
        using var file = await Mdf4File.OpenAsync(stream, cancellationToken: Token);
        var channel = file.FindChannel("value")!;
        if (!index) await channel.ReadDoublesAsync(0, 1, Token);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        // Stop on the last DZ header during indexing, or on its actual compressed payload.
        int lastBlock = bytes.AsSpan().LastIndexOf("##DZ"u8);
        lastBlock.Should().BePositive();
        stream.PauseAt = index ? lastBlock : lastBlock + BlockReader.HeaderSize + 24;
        var pending = channel.ReadDoublesAsync(450, 3, source.Token);
        stream.Paused.Should().BeTrue();
        long position = stream.Position;
        var other = channel.ChannelGroup.ReadTimestampsAsync(220, 2, Token);
        other.IsCompleted.Should().BeFalse();
        stream.Position.Should().Be(position);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var queued = channel.ReadDoublesAsync(200, 3, waiting.Token);
        waiting.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        stream.Position.Should().Be(position);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        (await other).Should().Equal(110, 110);
        (await channel.ReadDoublesAsync(450, 3, Token)).Should().Equal(450, 451, 452);
    }

    [Fact]
    public async Task Typed_Raw_Windows_Can_Be_Cancelled_And_Retried_On_An_Async_Only_Stream()
    {
        var bytes = Recording(Mdf4Compression.TransposedDeflate);
        using var stream = new AsyncOnlyStream(bytes);
        using var file = await Mdf4File.OpenAsync(stream, cancellationToken: Token);
        var channel = file.FindChannel("value")!;
        long before = stream.BytesRead;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.ReadRawValuesAsync<ushort>(0, 1, new CancellationToken(true)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.ReadRawValuesAsync<byte>(0, 1, Token));
        stream.BytesRead.Should().Be(before);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stream.PauseAt = bytes.AsSpan().LastIndexOf("##DZ"u8);
        var pending = channel.ReadRawValuesAsync<ushort>(50, 450, source.Token);
        stream.Paused.Should().BeTrue();
        source.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        error.CancellationToken.Should().Be(source.Token);
        (await channel.ReadRawValuesAsync<ushort>(50, 450, Token)).Should().Equal(Enumerable.Range(50, 450).Select(i => (ushort?)i));
    }

    [Fact]
    public async Task An_Unfinalized_Block_Holds_The_Stream_Until_The_Length_Check_Completes()
    {
        using var stream = new AsyncOnlyStream(new RawMdf().Build(null, fileId: "UnFinMF "));
        var reader = new BlockReader(stream, Mdf4ReaderOptions.Default) { IsUnfinalized = true };
        var mode = new ReadMode(Token);
        Task<byte[]>? other = null;
        stream.OnLength = () =>
        {
            // This stream completes reads inline. Start a competing read inside Length so
            // the overlap is deterministic, even on a single-threaded test runner.
            other = reader.ReadBytesAsync(mode, 0, 1).AsTask();
            other.IsCompleted.Should().BeFalse();
        };

        await reader.ReadBlockAsync(mode, BlockReader.IdentificationSize, "##HD");
        other.Should().NotBeNull();
        (await other!).Should().Equal((byte)'U');
    }

    [Fact]
    public async Task Overlapping_Compressed_Windows_Keep_The_Correct_Payload()
    {
        using var stream = new AsyncOnlyStream(Recording(Mdf4Compression.Deflate)) { YieldReads = true };
        using var file = await Mdf4File.OpenAsync(stream, cancellationToken: Token);
        var channel = file.FindChannel("value")!;
        var windows = Enumerable.Range(0, 6).Select(i => channel.ReadDoublesAsync(75 * i, 100, Token)).ToArray();
        var results = await Task.WhenAll(windows);
        for (int i = 0; i < windows.Length; i++)
            results[i].Should().Equal(Enumerable.Range(i * 75, 100).Select(n => (double)n));
    }

    [Fact]
    public async Task Sorted_Window_Only_Reads_The_Requested_Record_Bytes_After_Indexing()
    {
        using var stream = new AsyncOnlyStream(Recording());
        using var file = await Mdf4File.OpenAsync(stream, cancellationToken: Token);
        var channel = file.FindChannel("value")!;
        await channel.ReadDoublesAsync(0, 1, Token);
        long before = stream.BytesRead;
        (await channel.ReadDoublesAsync(498, 2, Token)).Should().Equal(498, 499);
        (stream.BytesRead - before).Should().Be(2 * channel.ChannelGroup.RecordSize);
    }

    [Fact]
    public async Task Limits_And_Malformed_Columns_Produce_Format_Errors()
    {
        using var stream = new AsyncOnlyStream(Recording(Mdf4Compression.Deflate));
        await Assert.ThrowsAsync<Mdf4FormatException>(() => Mdf4File.OpenAsync(stream, true, new Mdf4ReaderOptions { MaxMetadataBlockSize = 1 }, Token));
        using var file = await Mdf4File.OpenAsync(stream, true, new Mdf4ReaderOptions { MaxDecompressedBlockSize = 1 }, Token);
        await Assert.ThrowsAsync<Mdf4FormatException>(() => file.FindChannel("value")!.ReadDoublesAsync(0, 1, Token));
        using var columns = await Mdf4File.OpenAsync(new AsyncOnlyStream(ColumnStorageTests.CreateFile(false, wrongInvalidationSize: true)), cancellationToken: Token);
        await Assert.ThrowsAsync<Mdf4FormatException>(() => columns.FindChannel("speed")!.ReadDoublesAsync(0, 1, Token));
    }

    private static byte[] Recording(Mdf4Compression compression = Mdf4Compression.None)
        => MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Device");
            definition.AddTime();
            var value = definition.Add(Mdf4ChannelDefinition.UInt16("value"));
            var group = writer.AddChannelGroup(definition);
            // Each timestamp occurs twice to exercise lookup of the first matching record.
            for (int i = 0; i < 500; i++)
                group.BeginRecord(Math.Floor(i / 2d)).Set(value, (long)i).Commit();
        }, new Mdf4WriterOptions { Compression = compression, DataBlockSize = 1024 });

    private sealed class AsyncOnlyStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public long BytesRead { get; private set; }
        public long PauseAt { get; set; } = -1;
        public bool Paused { get; private set; }
        public bool YieldReads { get; set; }
        public Action? OnLength { get; set; }

        public override long Length
        {
            get
            {
                OnLength?.Invoke();
                return base.Length;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Synchronous read");

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (Position == PauseAt)
            {
                PauseAt = -1;
                cancellationToken.CanBeCanceled.Should().BeTrue();
                Paused = true;
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (YieldReads) await Task.Yield();
            int read = base.Read(buffer, offset, Math.Min(count, 7));
            BytesRead += read;
            return read;
        }
    }
}
