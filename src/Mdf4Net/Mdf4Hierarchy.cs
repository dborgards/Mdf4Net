using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>Role of an MDF hierarchy node.</summary>
public enum Mdf4HierarchyType : byte
{
    /// <summary>Group.</summary>
    Group = 0,
    /// <summary>Function. Place elements on child nodes, never directly on the function.</summary>
    Function = 1,
    /// <summary>Structure.</summary>
    Structure = 2,
    /// <summary>Map List.</summary>
    MapList = 3,
    /// <summary>Input Variable.</summary>
    InputVariable = 4,
    /// <summary>Output Variable.</summary>
    OutputVariable = 5,
    /// <summary>Local Variable.</summary>
    LocalVariable = 6,
    /// <summary>Calibration Definition.</summary>
    CalibrationDefinition = 7,
    /// <summary>Calibration Object.</summary>
    CalibrationObject = 8,
}

/// <summary>A group or channel in a hierarchy, resolved by block address.</summary>
public sealed class Mdf4HierarchyElement
{
    internal Mdf4HierarchyElement(Mdf4ChannelGroup group, Mdf4Channel? channel)
    {
        ChannelGroup = group;
        Channel = channel;
    }
    /// <summary>The owning channel group.</summary>
    public Mdf4ChannelGroup ChannelGroup { get; }
    /// <summary>The channel, or null for a whole group.</summary>
    public Mdf4Channel? Channel { get; }
}

/// <summary>A node in a file's channel hierarchy.</summary>
public sealed class Mdf4Hierarchy
{
    internal Mdf4Hierarchy() { }
    /// <summary>Display name.</summary>
    public string? Name { get; internal init; }
    /// <summary>Descriptive text.</summary>
    public string? Comment { get; internal init; }
    /// <summary>Node role.</summary>
    public Mdf4HierarchyType Type { get; internal init; }
    /// <summary>References in file order.</summary>
    public IReadOnlyList<Mdf4HierarchyElement> Elements { get; internal init; } = Array.Empty<Mdf4HierarchyElement>();
    /// <summary>Nested hierarchy nodes.</summary>
    public IReadOnlyList<Mdf4Hierarchy> Children { get; internal init; } = Array.Empty<Mdf4Hierarchy>();
}

/// <summary>A hierarchy to add after registering its groups and channels.</summary>
public sealed class Mdf4HierarchyDefinition
{
    /// <summary>Display name.</summary>
    public string? Name { get; init; }
    /// <summary>Descriptive text.</summary>
    public string? Comment { get; init; }
    /// <summary>Node role.</summary>
    public Mdf4HierarchyType Type { get; init; }
    /// <summary>Groups and optional individual channels in display order.</summary>
    public IReadOnlyList<(Mdf4ChannelGroupWriter Group, Mdf4ChannelDefinition? Channel)> Elements { get; init; }
        = Array.Empty<(Mdf4ChannelGroupWriter, Mdf4ChannelDefinition?)>();
    /// <summary>Nested nodes.</summary>
    public IReadOnlyList<Mdf4HierarchyDefinition> Children { get; init; } = Array.Empty<Mdf4HierarchyDefinition>();
}

public sealed partial class Mdf4File
{
    /// <summary>Top-level channel hierarchies in file order.</summary>
    public IReadOnlyList<Mdf4Hierarchy> Hierarchies { get; private set; } = Array.Empty<Mdf4Hierarchy>();

    internal static Mdf4Channel ResolveChannel(Dictionary<long, Mdf4Channel> channels, long dg, long cg, long cn, long owner)
    {
        if (!channels.TryGetValue(cn, out var channel) || channel.ChannelGroup.Offset != cg || channel.ChannelGroup.DataGroup.Offset != dg)
            throw Mdf4FormatException.At(owner, "Invalid DG/CG/CN reference");
        return channel;
    }

    private async ValueTask<IReadOnlyList<Mdf4Hierarchy>> ReadHierarchyAsync(ReadMode mode, long link, HashSet<long> visited, Dictionary<long, Mdf4Channel> channels, int depth)
    {
        if (link == 0) return Array.Empty<Mdf4Hierarchy>();
        if (depth >= Math.Min(Reader.Options.MaxNestingDepth, 128))
            throw Mdf4FormatException.At(link, "Hierarchy nesting limit exceeded");
        var nodes = new List<Mdf4Hierarchy>();
        while (link != 0)
        {
            BlockReader.Visit(visited, link, "CH");
            var block = await Reader.ReadBlockAsync(mode, link, "##CH").ConfigureAwait(false);
            uint count = block.U32(0);
            if (4 + 3L * count > block.Links.Length)
                throw Mdf4FormatException.At(link, "CH elements exceed available links");
            var elements = new List<Mdf4HierarchyElement>();
            for (int i = 0; i < count; i++)
            {
                int start = 4 + 3 * i;
                long dg = block.Link(start), cg = block.Link(start + 1), cn = block.Link(start + 2);
                var group = FindChannelGroup(cg);
                if (group == null || group.DataGroup.Offset != dg)
                    throw Mdf4FormatException.At(link, "Invalid CH group reference");
                elements.Add(new Mdf4HierarchyElement(group, cn == 0 ? null : ResolveChannel(channels, dg, cg, cn, link)));
            }
            nodes.Add(new Mdf4Hierarchy
            {
                Name = await TextBlocks.ReadTextAsync(mode, Reader, block.Link(2)).ConfigureAwait(false),
                Comment = await TextBlocks.ReadTextAsync(mode, Reader, block.Link(3)).ConfigureAwait(false),
                Type = (Mdf4HierarchyType)block.U8(4),
                Elements = elements.AsReadOnly(),
                Children = await ReadHierarchyAsync(mode, block.Link(1), visited, channels, depth + 1).ConfigureAwait(false),
            });
            link = block.Link(0);
        }
        return nodes.AsReadOnly();
    }
}

public sealed partial class Mdf4Writer
{
    private long _nextHierarchyLink = LinkPosition(BlockReader.IdentificationSize, 2);

    private void LinkChannels(Mdf4ChannelGroupWriter group, object dg, PendingBlock cg)
    {
        foreach (var layout in ChannelLayout.Flatten(group.TopLevel))
        {
            var links = layout.ChannelBlock!.Links;
            if (layout.Definition.LengthChannel is Mdf4ChannelDefinition size)
                links[5] = group.Layout(size).ChannelBlock;
            if (layout.Definition.DefaultX is Mdf4ChannelDefinition axis)
            {
                if (group.FindLayout(axis) is { } match && match != layout)
                {
                    links[8] = dg;
                    links[9] = cg;
                    links[10] = match.ChannelBlock;
                }
                else if (axis != layout.Definition && _eventChannels.TryGetValue(axis, out var item))
                {
                    links[8] = item.Group.DataGroupOffset;
                    links[9] = item.Group.GroupBlockOffset;
                    links[10] = item.Layout.BlockOffset;
                }
                else throw new ArgumentException("Default X must identify another channel in this writer.");
            }
        }
    }

    /// <summary>Appends a hierarchy and its descendants to the file.</summary>
    public void AddHierarchy(Mdf4HierarchyDefinition definition)
    {
        ThrowIfCompleted();
        var meta = new MetadataBuilder();
        var seen = new HashSet<Mdf4HierarchyDefinition>();
        PendingBlock Build(Mdf4HierarchyDefinition node, PendingBlock? next, int depth)
        {
            if (node == null || !seen.Add(node) || depth >= Mdf4ReaderOptions.Default.MaxNestingDepth)
                throw new ArgumentException("Expected a tree within the default nesting limit.", nameof(definition));
            if (node.Type == Mdf4HierarchyType.Function && node.Elements.Count != 0)
                throw new ArgumentException("Function nodes cannot contain direct hierarchy elements.", nameof(definition));
            PendingBlock? child = null;
            for (int i = node.Children.Count - 1; i >= 0; i--)
                child = Build(node.Children[i], child, depth + 1);
            var links = new List<object?> { next, child, meta.Text(node.Name), meta.Text(node.Comment) };
            foreach (var (group, channel) in node.Elements)
            {
                if (!_groups.Contains(group)) throw new ArgumentException("Unknown hierarchy group.", nameof(definition));
                links.Add(group.DataGroupOffset);
                links.Add(group.GroupBlockOffset);
                links.Add(channel == null ? null : group.Layout(channel).BlockOffset);
            }
            var data = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)node.Elements.Count);
            data[4] = (byte)node.Type;
            return meta.Add("##CH", links.ToArray(), data);
        }
        var root = Build(definition, null, 0);
        ResetPendingLink();
        _appendFailed = true;
        _end = meta.WriteAll(_stream, _end);
        PublishLink(_nextHierarchyLink, root.Offset);
        _nextHierarchyLink = LinkPosition(root.Offset, 0);
        _appendFailed = false;
    }
}
