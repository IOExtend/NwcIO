using NwcIO.Internal.Parsing;

namespace NwcIO.Model;

/// <summary>Receives one node occurrence of the expanded scene tree.</summary>
public delegate void NwcNodeOccurrenceHandler(NwcNodeOccurrence occurrence);

/// <summary>
/// A read-only view of one <see cref="NwcNode"/> the ordinary read would create. Copy any data needed after the callback returns.
/// </summary>
public readonly ref struct NwcNodeOccurrence
{
    private static readonly IReadOnlyList<NwcPropertyTab> NoTabs = [];
    private static readonly IReadOnlyList<NwcHyperlink> NoHyperlinks = [];
    private readonly List<NwcPropertyTab>? _tabs;
    private readonly bool _includeProperties;
    private readonly string? _sourceIfcGlobalId;

    internal NwcNodeOccurrence(int id, int? parentId, int? elementId, HierarchyParser.Node stored,
        List<NwcPropertyTab>? tabs, bool includeProperties, bool isHidden, bool isLinkPlacement, Guid? elementGuid, string? ifcGlobalId,
        string? sourceIfcGlobalId)
    {
        Id = id;
        _sourceIfcGlobalId = sourceIfcGlobalId;
        ParentId = parentId;
        ElementId = elementId;
        Stored = stored;
        _tabs = tabs;
        _includeProperties = includeProperties;
        IsHidden = isHidden;
        IsLinkPlacement = isLinkPlacement;
        ElementGuid = elementGuid;
        IfcGlobalId = ifcGlobalId;
    }

    internal HierarchyParser.Node Stored { get; }

    /// <summary>The preorder index, equal to <see cref="NwcNode.Id"/> of an ordinary read and to the leaf ID of the placement callbacks.</summary>
    public int Id { get; }

    /// <summary>The <see cref="Id"/> of the parent, which was delivered earlier; null for the synthetic root (ID 0).</summary>
    public int? ParentId { get; }

    /// <summary>The <see cref="Id"/> of <see cref="NwcNode.Element"/>: this occurrence or one delivered earlier; null outside elements.</summary>
    public int? ElementId { get; }

    /// <inheritdoc cref="NwcNode.Name"/>
    public string Name => Stored.Name;

    /// <inheritdoc cref="NwcNode.Class"/>
    public string Class => Stored.Class;

    /// <inheritdoc cref="NwcNode.Tag"/>
    public int Tag => Stored.Tag;

    /// <inheritdoc cref="NwcNode.IsHidden"/>
    public bool IsHidden { get; }

    /// <inheritdoc cref="NwcNode.IsElement"/>
    public bool IsElement => ElementId == Id;

    /// <inheritdoc cref="NwcNode.IsLinkPlacement"/>
    public bool IsLinkPlacement { get; }

    /// <inheritdoc cref="NwcNode.ElementGuid"/>
    public Guid? ElementGuid { get; }

    /// <inheritdoc cref="NwcNode.IfcGlobalId"/>
    public string? IfcGlobalId { get; }

    /// <inheritdoc cref="NwcNode.SourceIfcGlobalId"/>
    public string? SourceIfcGlobalId => _includeProperties ? (_tabs is null ? null : Stored.SourceIfcGlobalIdOf(_tabs)) : _sourceIfcGlobalId;

    /// <inheritdoc cref="NwcNode.Transform"/>
    public NwcTransform? Transform => Stored.Transform;

    /// <summary>
    /// The property tabs in slot order; empty when <see cref="NwcReaderOptions.ReadPropertyRecords"/> is false. Their records in
    /// order are <see cref="NwcNode.Properties"/>. Occurrences that share a tab get the same instance.
    /// </summary>
    public IReadOnlyList<NwcPropertyTab> PropertyTabs => (_includeProperties ? _tabs : null) ?? NoTabs;

    /// <summary>The hyperlinks of the node; empty when <see cref="NwcReaderOptions.ReadPropertyRecords"/> is false.</summary>
    public IReadOnlyList<NwcHyperlink> Hyperlinks => (_includeProperties ? Stored.Hyperlinks : null) ?? NoHyperlinks;
}
