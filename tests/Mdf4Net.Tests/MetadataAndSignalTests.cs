using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class MetadataAndSignalTests
{
    [Fact]
    public void Metadata_Trees_Unknown_Elements_And_Names_Survive_Editing()
    {
        var header = new Mdf4HeaderComment { Text = "Run", Author = "Author" };
        header.SetProperty("sensor", "P1", "rig", "input");
        var channel = (Mdf4ChannelComment)Mdf4Comment.Parse("<CNcomment><TX>before</TX><vendor attr='keep'/><extensions><x/></extensions></CNcomment>");
        channel.Text = "after";
        channel.SetName("display", "P");
        var cc = Mdf4ConversionDefinition.Linear(1);
        cc.Metadata = new Mdf4ConversionComment { Text = "CC" };
        var bytes = MdfTestFile.Write(writer =>
        {
            var group = new Mdf4ChannelGroupDefinition("data")
            {
                Metadata = new Mdf4GroupComment { Text = "CG" },
                Source = new Mdf4SourceDefinition("device", Mdf4SourceType.Ecu) { Metadata = new Mdf4SourceComment { Text = "SI" } },
            };
            group.Add(new Mdf4ChannelDefinition("pressure", Mdf4DataType.UnsignedIntegerLe, 8) { Metadata = channel, Conversion = cc });
            writer.AddChannelGroup(group);
            writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 0) { Metadata = new Mdf4EventComment { Text = "EV" } });
            writer.AddAttachment(new Mdf4AttachmentDefinition("a", "text/plain", new byte[] { 1 }) { Metadata = new Mdf4AttachmentComment { Text = "AT" } });
        }, new Mdf4WriterOptions { Metadata = header, HistoryMetadata = new Mdf4HistoryComment { ToolId = "test" } });
        using var file = MdfTestFile.Open(bytes);
        file.Metadata!.Author.Should().Be("Author");
        file.Metadata.CommonProperties.Last().Children.Single().Children.Single().Value.Should().Be("P1");
        file.FileHistory.Single().Metadata!.ToolId.Should().Be("test");
        var cn = file.FindChannel("pressure")!;
        cn.Metadata!.Text.Should().Be("after");
        cn.Metadata.ToXml().Should().Contain("keep");
        cn.Metadata.AlternativeNames.Single().Value.Should().Be("P");
        cn.Metadata.Extensions.Single().Name.LocalName.Should().Be("x");
        cn.ChannelGroup.Metadata!.Text.Should().Be("CG");
        cn.ChannelGroup.Source!.Metadata!.Text.Should().Be("SI");
        cn.Conversion!.Metadata!.Text.Should().Be("CC");
        cn.Conversion.Formula.Should().BeNull();
        file.Events.Single().Metadata!.Text.Should().Be("EV");
        file.Attachments.Single().Metadata!.Text.Should().Be("AT");
        Action parse = () => Mdf4Comment.Parse("<!DOCTYPE a><CNcomment><TX/></CNcomment>");
        parse.Should().Throw<Mdf4FormatException>();
    }

    [Fact]
    public void Event_Structure_Uses_Master_And_Template()
    {
        var raw = new RawMdf();
        var ev = raw.Block("##EV", new object?[] { null, null, null, raw.Text("trip"), null }, new byte[32]);
        ev.Data[0] = 6;
        ev.Data[1] = 1;
        var member = raw.Channel("event.code", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 1, 8);
        var signal = raw.Channel("event", Mdf4ChannelType.FixedLength, Mdf4DataType.ByteArray, 1, 8,
            flags: Mdf4ChannelFlags.EventSignal, data: ev, composition: member);
        var time = raw.Channel("time", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, signal, Mdf4SyncType.Time);
        var group = raw.ChannelGroup(0, 2, 2, 0, time, flags: 16);
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, group, raw.DataBlock(new byte[] { 1, 8, 2, 9 })), version: 420));
        file.Events.Select(e => e.Time).Should().Equal(1d, 2d);
        file.Events[0].Name.Should().Be("trip");
        file.Events[1].Fields["code"].Should().Be(9UL);
    }

    [Fact]
    public void Numbered_Inputs_Have_Explicit_Bindings_And_Preserve_Raw_Values()
    {
        const string Formula = "IF(X1 >= 2 && X2 < 5, MAX(X1**3, X2 % 2), 0)";
        using var file = MdfTestFile.Open(RawMdf.AlgebraicFile(raw => raw.Text(Formula)));
        var channel = file.FindChannel("value")!;
        var conversion = channel.Conversion!;
        conversion.Formula.Should().Be(Formula);
        conversion.FormulaInputCount.Should().Be(2);
        ((Action)(() => conversion.EvaluateFormula(1))).Should().Throw<ArgumentException>();
        ((Action)(() => conversion.EvaluateFormula(null!))).Should().Throw<ArgumentException>();
        conversion.EvaluateFormula(2, 3).Should().Be(8d);
        conversion.EvaluateFormula(2, 6).Should().Be(0d);
        channel.ReadRawValues().Should().Equal(2UL);
        Action read = () => channel.ReadDoubles();
        read.Should().Throw<NotSupportedException>();
    }

    [Theory]
    [InlineData("X1 == X2", double.NaN, double.NaN, 0d)]
    [InlineData("X1 != X2", double.NaN, double.NaN, 1d)]
    [InlineData("X1 == X2", -0.0, 0.0, 1d)]
    [InlineData("X1 == X2", 1.0, 1.0000000000000002, 0d)]
    [InlineData("IF(X1 || X2, 2, 3)", -0.0, 0.0, 3d)]
    [InlineData("IF(X1 && X2, 2, 3)", double.Epsilon, -1.0, 2d)]
    public void Formula_Comparisons_Keep_Ieee_Equality_And_Numeric_Truth(string formula, double x, double y, double expected)
    {
        using var file = MdfTestFile.Open(RawMdf.AlgebraicFile(raw => raw.Text(formula)));
        file.FindChannel("value")!.Conversion!.EvaluateFormula(x, y).Should().Be(expected);
    }

    [Fact]
    public void Header_Properties_Are_Upserted_Without_Losing_Their_Declared_Type()
    {
        var header = (Mdf4HeaderComment)Mdf4Comment.Parse(
            "<HDcomment><common_properties><e name='author' type='string'>old</e></common_properties></HDcomment>");
        header.Project.Should().BeNull();
        header.Department.Should().BeNull();
        header.Subject.Should().BeNull();
        header.Text = null;
        header.Author = "Ada";
        header.Project = "Calibration";
        header.Department = "Lab";
        header.Subject = "ECU";
        header.SetProperty("gain", "2", "sensor");
        header.SetProperty("gain", "3", "sensor");
        var copy = (Mdf4HeaderComment)Mdf4Comment.Parse(header.ToXml());
        copy.Author.Should().Be("Ada");
        copy.Project.Should().Be("Calibration");
        copy.Department.Should().Be("Lab");
        copy.Subject.Should().Be("ECU");
        copy.CommonProperties.Single(p => p.Name == "author").Type.Should().Be("string");
        var sensor = copy.CommonProperties.Single(p => p.Name == "sensor");
        sensor.Value.Should().BeNull();
        sensor.Children.Single().Value.Should().Be("3");
        copy.Author = copy.Subject = copy.Department = copy.Project = null;
        copy.CommonProperties.First().Value.Should().BeEmpty();
        new Mdf4HeaderComment().Author.Should().BeNull();
    }

    [Fact]
    public void Channel_Names_And_Extensions_Retain_Order_Languages_And_Vendor_Content()
    {
        var channel = new Mdf4ChannelComment();
        channel.Extensions.Should().BeEmpty();
        channel.AlternativeNames.Should().BeEmpty();
        channel.Formula.Should().BeNull();
        channel.Formula = null;
        var vendor = new XElement(XName.Get("probe", "urn:fixture"), "original");
        channel.AddExtension(vendor);
        vendor.Value = "changed";
        channel.Formula = "X1 * 2";
        channel.LinkerName = "physical";
        channel.SetName("vendor", "device");
        channel.SetName("display", "Press", "en");
        channel.SetName("display", "Druck", "de");
        channel.SetName("display", "Pressure", "en");
        var copy = (Mdf4ChannelComment)Mdf4Comment.Parse(channel.ToXml());
        copy.AlternativeNames.Should().Equal(new Mdf4AlternativeName("display", "Pressure", "en"),
            new Mdf4AlternativeName("display", "Druck", "de"), new Mdf4AlternativeName("vendor", "device", null));
        copy.Extensions.Single().Elements().Single().Value.Should().Be("original");
        copy.Formula.Should().Be("X1 * 2");
        copy.LinkerName.Should().Be("physical");
        copy.Formula = null;
        copy.LinkerName = null;
        copy.Formula.Should().BeNull();
        copy.LinkerName.Should().BeNull();
        ((Action)(() => copy.SetName("unknown", "bad"))).Should().Throw<ArgumentException>();
        ((Action)(() => copy.AddExtension(null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => copy.AddExtension(new XElement(XName.Get("extra", "http://www.asam.net/mdf/v4")))))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Metadata_Fields_Are_Serialized_In_Schema_Order()
    {
        var history = new Mdf4HistoryComment { UserName = "Ada", ToolVendor = "Vendor", ToolVersion = "1" };
        var h = (Mdf4HistoryComment)Mdf4Comment.Parse(history.ToXml());
        h.UserName.Should().Be("Ada");
        h.ToolVendor.Should().Be("Vendor");
        h.ToolVersion.Should().Be("1");
        var source = new Mdf4SourceComment { Protocol = "CANopen", Bus = "CAN" };
        source.SetName("name", "CAN1");
        var si = (Mdf4SourceComment)Mdf4Comment.Parse(source.ToXml());
        si.Bus.Should().Be("CAN");
        si.Protocol.Should().Be("CANopen");
        si.Bus = null;
        si.Bus = null;
        si.Bus.Should().BeNull();
        var trigger = new Mdf4EventComment { PostTriggerInterval = "2", PreTriggerInterval = "0.5" };
        var ev = (Mdf4EventComment)Mdf4Comment.Parse(trigger.ToXml());
        ev.PreTriggerInterval.Should().Be("0.5");
        ev.PostTriggerInterval.Should().Be("2");
        var conversion = new Mdf4ConversionComment();
        conversion.Formula.Should().BeNull();
        conversion.AddFormula("X1 + 1", "probe", "2");
        conversion.SetName("display", "gain");
        ((Mdf4ConversionComment)Mdf4Comment.Parse(conversion.ToXml())).Formula.Should().Be("X1 + 1");
        XElement.Parse(trigger.ToXml()).Elements().Select(e => e.Name.LocalName)
            .Should().Equal("TX", "pre_trigger_interval", "post_trigger_interval");
    }

    [Fact]
    public void Unrecognized_And_Excessively_Deep_Comments_Are_Rejected()
    {
        ((Action)(() => Mdf4Comment.Parse(null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => Mdf4Comment.Parse("<unknown/>"))).Should().Throw<Mdf4FormatException>();
        string nested = string.Concat(Enumerable.Repeat("<a>", 130)) + string.Concat(Enumerable.Repeat("</a>", 130));
        ((Action)(() => Mdf4Comment.Parse("<HDcomment>" + nested + "</HDcomment>"))).Should().Throw<Mdf4FormatException>();
    }

    [Theory]
    [InlineData("asin(0) + acos(1) + atan(0) + atan2(0,1)", 0)]
    [InlineData("sinh(0) + cosh(0) + tanh(0)", 1)]
    [InlineData("ln(1) + log10(100)", 2)]
    [InlineData("floor(1.7) + ceil(1.7) + round(2.6)", 6)]
    [InlineData("min(7, pow(2, 3)) + 2^3^2", 519)]
    [InlineData("X <= 2 && X > 1", 1)]
    [InlineData("X >= 3 || X < 1", 0)]
    [InlineData("X > 2 || X <= 1", 0)]
    [InlineData("X == 2 || X != 2", 1)]
    [InlineData("0 && X", 0)]
    [InlineData("X - 2 + X % 2", 0)]
    public void Additional_Functions_And_Operators_Are_Applied_To_Samples(string formula, double expected)
    {
        using var file = MdfTestFile.Open(RawMdf.AlgebraicFile(raw => raw.Text(formula)));
        var c = file.FindChannel("value")!;
        c.Conversion!.FormulaInputCount.Should().Be(1);
        c.ReadDoubles().Single().Should().BeApproximately(expected, 1e-12);
    }

    [Theory]
    [InlineData("IF(X,2,)")]
    [InlineData("IF(X,2,3")]
    [InlineData("IF(X,2)")]
    [InlineData("MIN(X,)")]
    [InlineData("MIN(X,1")]
    [InlineData("f(X,1)")]
    [InlineData("X129 + 1")]
    public void Unsupported_Functions_Do_Not_Hide_The_Raw_Signal(string formula)
    {
        using var file = MdfTestFile.Open(RawMdf.AlgebraicFile(raw => raw.Text(formula)));
        var channel = file.FindChannel("value")!;
        var conversion = channel.Conversion!;
        conversion.Formula.Should().Be(formula);
        conversion.FormulaInputCount.Should().Be(0);
        ((Action)(() => conversion.EvaluateFormula(1))).Should().Throw<NotSupportedException>();
        channel.ReadRawValues().Should().Equal(2UL);
    }

    [Theory]
    [InlineData(410, 16, true, true)]
    [InlineData(420, 0, true, true)]
    [InlineData(420, 16, false, true)]
    [InlineData(420, 16, true, false)]
    public void Event_Signals_Require_A_420_Group_Clock_And_Template(int version, int flags, bool master, bool template)
    {
        var raw = new RawMdf();
        var ev = template ? raw.Block("##EV", new object?[5], new byte[32]) : null;
        var signal = raw.Channel("event", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 1, 8,
            flags: Mdf4ChannelFlags.EventSignal, data: ev);
        var first = master ? raw.Channel("t", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, signal, Mdf4SyncType.Time) : signal;
        var group = raw.ChannelGroup(0, 0, 2, 0, first, flags: (ushort)flags);
        var bytes = raw.Build(raw.DataGroup(0, group, null), version: (ushort)version);
        Assert.Throws<Mdf4FormatException>(() => MdfTestFile.Open(bytes));
    }

    [Theory]
    [InlineData("Name", "Comment", true)]
    [InlineData("name", "comment", true)]
    [InlineData("Name", "Comment", false)]
    public void Only_Text_Fields_Override_The_Event_Template(string name, string comment, bool text)
    {
        var raw = new RawMdf();
        var ev = raw.Block("##EV", new object?[] { null, null, null, raw.Text("trip"), raw.Text("default") }, new byte[32]);
        var type = text ? Mdf4DataType.StringUtf8 : Mdf4DataType.UnsignedIntegerLe;
        var note = raw.Channel("event." + comment, Mdf4ChannelType.FixedLength, type, 3, 16);
        var title = raw.Channel("event." + name, Mdf4ChannelType.FixedLength, type, 1, 16, note);
        var signal = raw.Channel("event", Mdf4ChannelType.FixedLength, Mdf4DataType.ByteArray, 1, 32,
            flags: Mdf4ChannelFlags.EventSignal, data: ev, composition: title);
        var time = raw.Channel("time", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, signal, Mdf4SyncType.Time,
            conversion: raw.Linear(0.5, 1));
        var group = raw.ChannelGroup(0, 1, 5, 0, time, flags: 16);
        var data = raw.DataBlock(new byte[] { 4, 65, 0, 66, 0 });
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, group, data), version: 420));
        var item = file.Events.Single();
        item.Time.Should().Be(3);
        item.Name.Should().Be(text ? "A" : "trip");
        item.Comment.Should().Be(text ? "B" : "default");
        if (!text) item.Fields[name].Should().Be(65UL);
    }

    [Fact]
    public void Metadata_Insertion_Preserves_Vendor_Elements_And_Schema_Order()
    {
        var cn = (Mdf4ChannelComment)Mdf4Comment.Parse("<CNcomment xmlns:v='urn:tool'><TX/><v:extra/><linker_address/><axis_monotony/><raster/><formula><other/></formula></CNcomment>");
        var source = (Mdf4SourceComment)Mdf4Comment.Parse("<SIcomment><TX/><time_source/><path/></SIcomment>");
        source.Protocol = "CAN";
        XElement.Parse(source.ToXml()).Elements().Last().Name.LocalName.Should().Be("protocol");
        cn.Formula.Should().BeNull();
        cn.LinkerName = null;
        cn.LinkerName = "ref";
        cn.Formula = "X";
        cn.SetProperty("example", "1");
        XElement.Parse(cn.ToXml()).Elements().Select(e => e.Name.LocalName).Should()
            .Equal("TX", "extra", "linker_name", "linker_address", "axis_monotony", "raster", "formula", "common_properties");
        var cc = (Mdf4ConversionComment)Mdf4Comment.Parse("<CCcomment><TX/><formula><syntax/></formula></CCcomment>");
        cc.Formula.Should().BeNull();
    }
}
