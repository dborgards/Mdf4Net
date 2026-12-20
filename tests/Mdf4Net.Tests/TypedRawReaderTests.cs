using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class TypedRawReaderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Asammdf_Scalars_Keep_Their_Numeric_Type_And_Skip_Conversions()
    {
        string path = MdfTestFile.FixturePath("asammdf", "asammdf_numeric_c2.mf4");
        using var file = await Mdf4File.OpenAsync(path, cancellationToken: Token);
        Mdf4Channel Signal(string name) => file.FindChannel("a_" + name)!;

        Signal("u8").ReadRawValues<byte>(0, 2).Should().Equal(0, 1);
        Signal("u16").ReadRawValues<ushort>(0, 2).Should().Equal(0, 37);
        Signal("u32").ReadRawValues<uint>(0, 2).Should().Equal(0, 65537);
        Signal("u64").ReadRawValues<ulong>(0, 2).Should().Equal(0, 4294967297UL);
        Signal("i8").ReadRawValues<sbyte>(0, 2).Should().Equal(-128, -127);
        Signal("i16").ReadRawValues<short>(0, 2).Should().Equal(-16000, -15989);
        Signal("i32").ReadRawValues<int>(0, 2).Should().Equal(0, -70001);
        Signal("i64").ReadRawValues<long>(0, 2).Should().Equal(-9000000000L, -7999999993L);
        Signal("f32").ReadRawValues<float>(0, 2).Should().Equal(0f, 0.5f);
        Signal("f32").ReadRawValues<double>(0, 2).Should().Equal(0d, 0.5d);
        Signal("f64").ReadRawValues<double>(0, 1).Should().Equal(0d);
        Signal("linear").ReadDoubles(0, 2).Should().Equal(-10, -9.75);
        Signal("linear").ReadRawValues<uint>(0, 2).Should().Equal(0, 1);
        Signal("state").ReadValues(0, 2).Should().Equal("Off", "Idle");
        (await Signal("state").ReadRawValuesAsync<byte>(0, 4, Token)).Should().Equal(0, 1, 2, 3);
    }

    [Fact]
    public async Task Exact_Integers_And_Valid_NaN_Survive_Alongside_Invalid_Records()
    {
        const ulong Counter = (1UL << 53) + 1;
        var bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Values");
            var u = definition.Add(new Mdf4ChannelDefinition("u", Mdf4DataType.UnsignedIntegerBe, 64)
            {
                Conversion = Mdf4ConversionDefinition.Linear(0.5),
                CanBeInvalid = true,
            });
            var s = definition.Add(new Mdf4ChannelDefinition("s", Mdf4DataType.SignedIntegerLe, 64) { CanBeInvalid = true });
            var f = definition.Add(new Mdf4ChannelDefinition("f", Mdf4DataType.FloatBe, 64) { CanBeInvalid = true });
            var group = writer.AddChannelGroup(definition);
            group.BeginRecord().Set(u, Counter).Set(s, long.MinValue + 1).Set(f, double.NaN).Commit();
            group.BeginRecord().Commit();
            group.BeginRecord().Set(u, ulong.MaxValue).Set(s, long.MaxValue).Set(f, 0d).Commit();
        });
        using var file = MdfTestFile.Open(bytes);
        var counter = file.FindChannel("u")!;
        counter.ReadRawValues<ulong>().Should().Equal(Counter, null, ulong.MaxValue);
        (await counter.ReadRawValuesAsync<ulong>(1, int.MaxValue, Token)).Should().Equal(null, ulong.MaxValue);
        file.FindChannel("s")!.ReadRawValues<long>().Should().Equal(long.MinValue + 1, null, long.MaxValue);
        var value = file.FindChannel("f")!;
        value.ReadRawValues<double>().Should().Equal(double.NaN, null, 0d);
        (await value.ReadRawValuesAsync<double>(0, 3, Token)).Should().Equal(double.NaN, null, 0d);
    }

    [Fact]
    public void Non_Byte_Aligned_Fields_Use_Their_Declared_Width_And_Signedness()
    {
        var raw = new RawMdf();
        var signed = raw.Channel("s", Mdf4ChannelType.FixedLength, Mdf4DataType.SignedIntegerBe, 0, 12, bitOffset: 3);
        var unsigned = raw.Channel("u", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 2, 9, signed, bitOffset: 1);
        var group = raw.ChannelGroup(0, 1, 4, 0, unsigned);
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, group, raw.DataBlock(new byte[] { 0x7f, 0xf0, 0xfe, 0x03 }))));
        file.FindChannel("s")!.ReadRawValues<short>().Should().Equal(-2);
        file.FindChannel("s")!.ReadRawValues<int>().Should().Equal(-2);
        file.FindChannel("u")!.ReadRawValues<ushort>().Should().Equal(511);
        Assert.Throws<InvalidOperationException>(() => file.FindChannel("u")!.ReadRawValues<byte>());
    }

    [Fact]
    public async Task Type_Compatibility_Depends_On_The_Layout_Even_For_Empty_And_Invalid_Windows()
    {
        string path = MdfTestFile.FixturePath("asammdf", "asammdf_numeric_c2.mf4");
        using var file = Mdf4File.Open(path);
        Mdf4Channel Signal(string name) => file.FindChannel("a_" + name)!;
        Assert.Throws<InvalidOperationException>(() => Signal("u8").ReadRawValues<sbyte>());
        Assert.Throws<InvalidOperationException>(() => Signal("i16").ReadRawValues<ushort>(0, 0));
        Assert.Throws<InvalidOperationException>(() => Signal("i16").ReadRawValues<sbyte>(0, 1));
        Assert.Throws<InvalidOperationException>(() => Signal("u32").ReadRawValues<ushort>(0, 1));
        Assert.Throws<InvalidOperationException>(() => Signal("u64").ReadRawValues<uint>(0, 1));
        Assert.Throws<InvalidOperationException>(() => Signal("i32").ReadRawValues<short>());
        Assert.Throws<InvalidOperationException>(() => Signal("i64").ReadRawValues<int>());
        Assert.Throws<InvalidOperationException>(() => Signal("u64").ReadRawValues<double>());
        Assert.Throws<InvalidOperationException>(() => Signal("f32").ReadRawValues<decimal>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Signal("f64").ReadRawValuesAsync<float>(long.MaxValue, 1, Token));
        using var columns = MdfTestFile.Open(ColumnStorageTests.CreateFile(false));
        var speed = columns.FindChannel("speed")!;
        Assert.Throws<InvalidOperationException>(() => speed.ReadRawValues<byte>(1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => speed.ReadRawValues<ushort>(-1, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => speed.ReadRawValuesAsync<ushort>(0, -1, Token));
        speed.ReadRawValues<ushort>(long.MaxValue, 1).Should().BeEmpty();
        speed.ReadRawValues<ushort>(0, 0).Should().BeEmpty();
        columns.Dispose();
        Assert.Throws<ObjectDisposedException>(() => speed.ReadRawValues<ushort>());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => speed.ReadRawValuesAsync<ushort>(0, 0, Token));
    }

    [Fact]
    public async Task Column_And_Interleaved_Windows_Retain_Invalid_Positions_And_Virtual_Indices()
    {
        using var columns = MdfTestFile.Open(ColumnStorageTests.CreateFile(true));
        var speed = columns.FindChannel("speed")!;
        (await speed.ReadRawValuesAsync<ushort>(0, 10, Token)).Should().Equal(10, null, 30, 40, 50);
        using var file = MdfTestFile.Open(UnsortedReaderTests.BuildUnsorted(2, out var expected, out int virtualCount, compress: true));
        var channel = file.FindChannel("value")!;
        var samples = expected.Select(row => row.Valid ? (byte?)row.Value : null).ToArray();
        channel.ReadRawValues<byte>().Should().Equal(samples);
        (await channel.ReadRawValuesAsync<byte>(7, 11, Token)).Should().Equal(samples.Skip(7).Take(11));
        var master = file.FindChannel("vt")!;
        master.ReadRawValues<ulong>().Should().Equal(Enumerable.Range(0, virtualCount).Select(i => (ulong?)i));
        master.ReadRawValues<ulong>(1, int.MaxValue).Should().Equal(Enumerable.Range(1, virtualCount - 1).Select(i => (ulong?)i));
        Assert.Throws<InvalidOperationException>(() => master.ReadRawValues<uint>());
        Assert.Throws<InvalidOperationException>(() => file.FindChannel("text")!.ReadRawValues<ulong>());
    }
}
