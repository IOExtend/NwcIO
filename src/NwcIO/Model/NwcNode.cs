namespace NwcIO.Model;

/// <summary>
/// A hierarchical item in the Navisworks scene graph (model item, layer, collection,
/// category, family, type or element instance).
/// </summary>
public sealed class NwcNode
{
    public required int Id { get; init; }

    public required string Name { get; set; }

    public required string Class { get; set; }

    public int Tag { get; set; }

    public string? Value { get; set; }

    /// <summary>Whether this node is explicitly hidden in the native scene graph. An ancestor may also hide it.</summary>
    public bool IsHidden { get; set; }

    /// <summary>Parent node in the scene tree, or null for root nodes.</summary>
    public NwcNode? Parent { get; set; }

    /// <summary>Child nodes nested under this item.</summary>
    public List<NwcNode> Children { get; } = [];

    private List<NwcPropertyRecord>? _properties;
    private IReadOnlyList<NwcPropertyTab>? _parsedTabs;
    private int _parsedPropertyCount;

    /// <summary>Properties attached directly to this node.</summary>
    public List<NwcPropertyRecord> Properties
    {
        get
        {
            if (_properties is { } properties) return properties;

            properties = new List<NwcPropertyRecord>(_parsedPropertyCount);
            if (_parsedTabs is { } tabs)
            {
                foreach (var tab in tabs) properties.AddRange(tab.Properties);
            }
            return Interlocked.CompareExchange(ref _properties, properties, null) ?? properties;
        }
    }

    internal void SetLazyProperties(IReadOnlyList<NwcPropertyTab> tabs, int count)
    {
        _parsedTabs = tabs;
        _parsedPropertyCount = count;
    }

    /// <summary>Property tabs in DbCache slot order, or grouped by record class for a linked writer cache. Tab records also appear in <see cref="Properties"/>.</summary>
    public List<NwcPropertyTab> PropertyTabs { get; } = [];

    /// <summary>Hyperlinks / URLs attached directly to this node (class 79 <c>LcOaURLAttribute</c>).</summary>
    public List<NwcHyperlink> Hyperlinks { get; } = [];

    /// <summary>
    /// Element unique identifier (GUID) if assigned. On a model file read through its DbCache directory it is the Revit export GUID
    /// of element nodes (<see cref="IsElement"/>), read from <c>LcOpGuidStore</c> whatever <see cref="NwcReaderOptions.ReadGuids"/>
    /// says, and null on other nodes; other files assign the GUIDs of their GUID tables to element and composite nodes in tree order.
    /// </summary>
    public Guid? ElementGuid { get; set; }

    /// <summary>True on a Revit element node of a model file read through its DbCache directory: a node that carries an element index and is the first in stored order to carry it (the second node of a sibling pair that repeats one element is not; its <see cref="Element"/> is the first). Its <see cref="ElementGuid"/> is the element's export GUID.</summary>
    public bool IsElement { get; set; }

    /// <summary>The element occurrence this node belongs to: itself when <see cref="IsElement"/>, else its parent's <see cref="Element"/>, or for the second node of a sibling pair that repeats one element the first node of the pair; null outside elements.</summary>
    public NwcNode? Element { get; set; }

    /// <summary>
    /// True when this node is a second placement of an element under another parent, which is how a linked
    /// Revit model appears in the strict hierarchy. Its geometry is kept on this node; <see cref="Element"/>
    /// points to the first placement.
    /// </summary>
    public bool IsLinkPlacement { get; set; }

    /// <summary>Root of a repeatedly placed (linked) subtree; only this node starts a scene model.</summary>
    public bool IsLinkRoot { get; set; }

    /// <summary>On a Revit element node: the GlobalId the Revit IFC export gives the element, its valid <c>IFC_GUID</c> parameter (tab <c>LcRevitData_Element</c>), else <see cref="ElementGuid"/> in the IFC base-64 form; null on other nodes.</summary>
    public string? IfcGlobalId { get; set; }

    /// <summary>
    /// GlobalId from this node's imported IFC element properties, when they contain a valid, unambiguous ID.
    /// Available on DbCache models independently of <see cref="IsElement"/> and in addition to <see cref="IfcGlobalId"/>.
    /// </summary>
    public string? SourceIfcGlobalId { get; init; }

    /// <summary>3D spatial transformation (pose and bounding box) if present.</summary>
    public NwcTransform? Transform { get; set; }

    /// <summary>Material assigned to this node.</summary>
    public NwcMaterial? Material { get; set; }

    /// <summary>On the strict path, the name of the nearest class-31 material on this node or an ancestor, <c>""</c> for one whose name is null; null without one.</summary>
    internal string? MaterialName { get; init; }

    /// <summary>The first of <see cref="Meshes"/>, or null when the node has no geometry.</summary>
    public NwcMesh? Mesh { get; set; }

    /// <summary>Every mesh instance placed at this node in a DbCache model or a linked writer cache.</summary>
    public List<NwcMesh> Meshes { get; } = [];

    public override string ToString() => $"{Name} ({Class}) [Children: {Children.Count}, Props: {_properties?.Count ?? _parsedPropertyCount}]";
}
