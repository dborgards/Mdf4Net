using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>A common property entry or subtree. The original XML retains type and vendor attributes.</summary>
public sealed class Mdf4Property
{
    private readonly XElement _element;
    internal Mdf4Property(XElement element) => _element = element;
    /// <summary>Property name.</summary>
    public string? Name => (string?)_element.Attribute("name");
    /// <summary>Declared storage type.</summary>
    public string? Type => (string?)_element.Attribute("type");
    /// <summary>Text of a leaf entry.</summary>
    public string? Value => _element.HasElements ? null : _element.Value;
    /// <summary>Nested entries.</summary>
    public IEnumerable<Mdf4Property> Children => _element.Elements().Select(e => new Mdf4Property(e));
}

/// <summary>Editable ASAM comment backed by its XML tree. Unedited elements and attributes are retained.</summary>
public abstract class Mdf4Comment
{
    private XElement _root;
    internal Mdf4Comment(string kind)
    {
        XNamespace ns = "http://www.asam.net/mdf/v4";
        _root = new XElement(ns + (kind + "comment"), new XElement(ns + "TX", string.Empty));
    }

    /// <summary>Plain comment text.</summary>
    public string? Text { get => Get("TX"); set => Set("TX", value ?? string.Empty); }

    /// <summary>Top-level common properties, including nested trees.</summary>
    public IEnumerable<Mdf4Property> CommonProperties => Child(_root, "common_properties")?.Elements()
        .Select(e => new Mdf4Property(e)) ?? Enumerable.Empty<Mdf4Property>();

    /// <summary>Access to extension elements for tool-specific metadata.</summary>
    public IEnumerable<XElement> Extensions => Child(_root, "extensions")?.Elements() ?? Enumerable.Empty<XElement>();

    /// <summary>Adds a copy of a tool-specific extension.</summary>
    public void AddExtension(XElement element)
    {
        if (element == null) throw new ArgumentNullException(nameof(element));
        if (element.Name.Namespace == _root.Name.Namespace)
            throw new ArgumentException("Extension content must use a vendor namespace.", nameof(element));
        Section("extensions").Add(new XElement(_root.Name.Namespace + "extension", new XElement(element)));
    }

    /// <summary>Sets a string property, creating any named parent trees in order.</summary>
    public void SetProperty(string name, string value, params string[] parents)
    {
        XElement container = Section("common_properties");
        foreach (string parent in parents) container = Entry(container, "tree", parent);
        Entry(container, "e", name).Value = value;
    }

    /// <summary>Returns the current XML, including unknown elements.</summary>
    public string ToXml() => _root.ToString(SaveOptions.DisableFormatting);

    /// <summary>Parses a well-formed MDF comment with DTDs disabled.</summary>
    public static Mdf4Comment Parse(string xml)
        => TextBlocks.ParseXml(xml ?? throw new ArgumentNullException(nameof(xml))).Metadata
            ?? throw new Mdf4FormatException("Invalid or unsupported comment XML.");

    internal static Mdf4Comment? FromElement(XElement root)
    {
        Mdf4Comment? result = root.Name.LocalName switch
        {
            "HDcomment" => new Mdf4HeaderComment(),
            "FHcomment" => new Mdf4HistoryComment(),
            "CGcomment" => new Mdf4GroupComment(),
            "CNcomment" => new Mdf4ChannelComment(),
            "CCcomment" => new Mdf4ConversionComment(),
            "SIcomment" => new Mdf4SourceComment(),
            "EVcomment" => new Mdf4EventComment(),
            "ATcomment" => new Mdf4AttachmentComment(),
            _ => null,
        };
        if (result != null) result._root = root;
        return result;
    }

    private static XElement Entry(XElement parent, string tag, string name)
    {
        var entry = parent.Elements(parent.Name.Namespace + tag).FirstOrDefault(e => (string?)e.Attribute("name") == name);
        if (entry == null)
        {
            entry = new XElement(parent.Name.Namespace + tag, new XAttribute("name", name));
            parent.Add(entry);
        }
        return entry;
    }
    private static XElement? Child(XElement parent, string key) => parent.Element(parent.Name.Namespace + key);
    internal string? Get(string name) => Child(_root, name)?.Value;
    internal void Set(string name, string? value)
    {
        if (value == null) Child(_root, name)?.Remove();
        else Section(name).Value = value;
    }
    internal XElement Section(string name)
    {
        var value = Child(_root, name);
        if (value != null) return value;
        value = new XElement(_root.Name.Namespace + name);
        // Preserve the schema sequence regardless of object initializer order.
        var tail = _root.Elements().FirstOrDefault(e => e.Name.Namespace == _root.Name.Namespace &&
            Order(e.Name.LocalName) > Order(name));
        if (name == "TX") _root.AddFirst(value);
        else if (tail == null) _root.Add(value);
        else tail.AddBeforeSelf(value);
        return value;
    }

    private static int Order(string tag) => tag switch
    {
        "TX" => 0,
        "tool_id" or "names" or "time_source" or "pre_trigger_interval" => 1,
        "tool_vendor" or "path" or "linker_name" or "post_trigger_interval" => 2,
        "tool_version" or "bus" or "linker_address" => 3,
        "user_name" or "protocol" or "axis_monotony" => 4,
        "raster" => 5,
        "formula" => 6,
        "common_properties" => 8,
        "extensions" => 9,
        _ => 7,
    };

    internal XElement? Find(string key) => Child(_root, key);

    internal IEnumerable<XElement> Names => Child(_root, "names")?.Elements() ?? Enumerable.Empty<XElement>();
}

/// <summary>Metadata for a HD block.</summary>
public sealed class Mdf4HeaderComment : Mdf4Comment
{
    /// <summary>Creates an empty HD comment.</summary>
    public Mdf4HeaderComment() : base("HD") { }
    /// <summary>Measurement author.</summary>
    public string? Author { get => CommonProperties.FirstOrDefault(e => e.Name == "author")?.Value; set => SetProperty("author", value ?? string.Empty); }
    /// <summary>Measurement department.</summary>
    public string? Department { get => CommonProperties.FirstOrDefault(e => e.Name == "department")?.Value; set => SetProperty("department", value ?? string.Empty); }
    /// <summary>Measurement project.</summary>
    public string? Project { get => CommonProperties.FirstOrDefault(e => e.Name == "project")?.Value; set => SetProperty("project", value ?? string.Empty); }
    /// <summary>Measurement subject.</summary>
    public string? Subject { get => CommonProperties.FirstOrDefault(e => e.Name == "subject")?.Value; set => SetProperty("subject", value ?? string.Empty); }
}

/// <summary>Metadata for a FH block.</summary>
public sealed class Mdf4HistoryComment : Mdf4Comment
{
    /// <summary>Creates an empty FH comment.</summary>
    public Mdf4HistoryComment() : base("FH")
    {
        ToolId = "Mdf4Net";
        ToolVendor = "Mdf4Net";
        ToolVersion = Mdf4Writer.LibraryVersion();
    }
    /// <summary>Content of the tool_id field.</summary>
    public string? ToolId { get => Get("tool_id"); set => Set("tool_id", value); }
    /// <summary>Content of the tool_vendor field.</summary>
    public string? ToolVendor { get => Get("tool_vendor"); set => Set("tool_vendor", value); }
    /// <summary>Content of the tool_version field.</summary>
    public string? ToolVersion { get => Get("tool_version"); set => Set("tool_version", value); }
    /// <summary>Content of the user_name field.</summary>
    public string? UserName { get => Get("user_name"); set => Set("user_name", value); }
}

/// <summary>An alternative display or vendor name in a given language.</summary>
/// <param name="Role">name, display, description or vendor.</param>
/// <param name="Value">The name or description.</param>
/// <param name="Language">Optional xml:lang tag.</param>
public readonly record struct Mdf4AlternativeName(string Role, string Value, string? Language);

/// <summary>Metadata that supports alternative names.</summary>
public abstract class Mdf4NamedComment : Mdf4Comment
{
    internal Mdf4NamedComment(string kind) : base(kind) { }
    private static readonly string[] Roles = { "name", "display", "vendor", "description" };

    /// <summary>Alternative names with their roles and optional language codes.</summary>
    public IEnumerable<Mdf4AlternativeName> AlternativeNames => Names.Select(n =>
        new Mdf4AlternativeName(n.Name.LocalName, n.Value, (string?)n.Attribute(XNamespace.Xml + "lang")));

    /// <summary>Sets the name for a given role and language.</summary>
    public void SetName(string role, string name, string? language = null)
    {
        int pos = Array.IndexOf(Roles, role);
        if (pos < 0) throw new ArgumentException("Unsupported name role.", nameof(role));
        var names = Section("names");
        var node = names.Elements(names.Name.Namespace + role).FirstOrDefault(n => (string?)n.Attribute(XNamespace.Xml + "lang") == language);
        if (node == null)
        {
            node = new XElement(names.Name.Namespace + role);
            node.SetAttributeValue(XNamespace.Xml + "lang", language);
            var next = names.Elements().FirstOrDefault(n => Array.IndexOf(Roles, n.Name.LocalName) > pos);
            if (next != null) next.AddBeforeSelf(node);
            else names.Add(node);
        }
        node.Value = name;
    }
}

/// <summary>Metadata for a CG block.</summary>
public sealed class Mdf4GroupComment : Mdf4NamedComment
{
    /// <summary>Creates an empty CG comment.</summary>
    public Mdf4GroupComment() : base("CG") { }
}

/// <summary>Metadata for a CN block.</summary>
public sealed class Mdf4ChannelComment : Mdf4NamedComment
{
    /// <summary>Creates an empty CN comment.</summary>
    public Mdf4ChannelComment() : base("CN") { }
    /// <summary>Content of the formula field.</summary>
    public string? Formula
    {
        get => Find("formula")?.Elements().FirstOrDefault(e => e.Name.LocalName == "syntax")?.Value;
        set
        {
            if (value == null) Find("formula")?.Remove();
            else
            {
                var formula = Section("formula");
                formula.SetElementValue(formula.Name.Namespace + "syntax", value);
            }
        }
    }
    /// <summary>Symbol name in the linker map.</summary>
    public string? LinkerName { get => Get("linker_name"); set => Set("linker_name", value); }

}

/// <summary>Metadata for a CC block.</summary>
public sealed class Mdf4ConversionComment : Mdf4NamedComment
{
    /// <summary>Creates an empty CC comment.</summary>
    public Mdf4ConversionComment() : base("CC") { }
    /// <summary>First custom formula expression.</summary>
    public string? Formula => Find("formula")?.Elements().FirstOrDefault(e => e.Name.LocalName == "custom_syntax")?.Value;
    /// <summary>Appends a vendor-defined formula with source and version.</summary>
    public void AddFormula(string expression, string source, string version)
    {
        var formula = Section("formula");
        formula.Add(new XElement(formula.Name.Namespace + "custom_syntax", new XAttribute("source", source),
            new XAttribute("version", version), expression));
    }
}

/// <summary>Metadata for a SI block.</summary>
public sealed class Mdf4SourceComment : Mdf4NamedComment
{
    /// <summary>Creates an empty SI comment.</summary>
    public Mdf4SourceComment() : base("SI") { }
    /// <summary>Content of the bus field.</summary>
    public string? Bus
    {
        get => (string?)Find("bus")?.Attribute("name");
        set
        {
            if (value == null) Find("bus")?.Remove();
            else Section("bus").SetAttributeValue("name", value);
        }
    }
    /// <summary>Bus protocol name.</summary>
    public string? Protocol { get => Get("protocol"); set => Set("protocol", value); }
}

/// <summary>Metadata for a EV block.</summary>
public sealed class Mdf4EventComment : Mdf4Comment
{
    /// <summary>Creates an empty EV comment.</summary>
    public Mdf4EventComment() : base("EV") { }
    /// <summary>Content of the pre_trigger_interval field.</summary>
    public string? PreTriggerInterval { get => Get("pre_trigger_interval"); set => Set("pre_trigger_interval", value); }
    /// <summary>Content of the post_trigger_interval field.</summary>
    public string? PostTriggerInterval { get => Get("post_trigger_interval"); set => Set("post_trigger_interval", value); }
}

/// <summary>Metadata for a AT block.</summary>
public sealed class Mdf4AttachmentComment : Mdf4Comment
{
    /// <summary>Creates an empty AT comment.</summary>
    public Mdf4AttachmentComment() : base("AT") { }
}
