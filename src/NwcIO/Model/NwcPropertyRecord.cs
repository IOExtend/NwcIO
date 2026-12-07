namespace NwcIO.Model;

/// <summary>
/// One record of the scene-tree/property stream. Records carry an item name, a class
/// (e.g. "LcRevitData_Element" for items, "LcRevitPropertyElementName" for properties)
/// and optionally a typed value.
/// </summary>
public sealed class NwcPropertyRecord
{
    // Hierarchy tabs usually carry only the display value. Keep the optional fields out of those records.
    private OptionalValues? _optional;

    public required int FirstInt { get; init; }

    public required int Tag { get; init; }

    public required string Name { get; init; }

    public required string Class { get; init; }

    /// <summary>Value type marker stored in the record: 0/2/3 int, 1/6/7/10/11 double, 4/9 string, 5 DateTime, 8 reference, 12 Point3D, 13 Point2D, 15 int64.</summary>
    public int ValueType { get; init; }

    /// <summary>String value when <see cref="ValueType"/> is a known text type; otherwise null.</summary>
    public string? Value { get; init; }

    /// <summary>Typed integer value for types 0, 2, 3, 5 and 15; null otherwise.</summary>
    public long? IntValue
    {
        get => _optional?.IntValue;
        init
        {
            if (value is not null || _optional is not null)
                (_optional ??= new()).IntValue = value;
        }
    }

    /// <summary>Typed floating-point value for types 1, 6, 7, 10 and 11; null otherwise.</summary>
    public double? DoubleValue
    {
        get => _optional?.DoubleValue;
        init
        {
            if (value is not null || _optional is not null)
                (_optional ??= new()).DoubleValue = value;
        }
    }

    /// <summary>Referenced id for type 8 records; null otherwise.</summary>
    public int? ReferenceId
    {
        get => _optional?.ReferenceId;
        init
        {
            if (value is not null || _optional is not null)
                (_optional ??= new()).ReferenceId = value;
        }
    }

    /// <summary>Referenced tag for type 8 records; null otherwise.</summary>
    public int? ReferenceTag
    {
        get => _optional?.ReferenceTag;
        init
        {
            if (value is not null || _optional is not null)
                (_optional ??= new()).ReferenceTag = value;
        }
    }

    /// <summary>Referenced class for type 8 records; null otherwise.</summary>
    public string? ReferenceClass
    {
        get => _optional?.ReferenceClass;
        init
        {
            if (value is not null || _optional is not null)
                (_optional ??= new()).ReferenceClass = value;
        }
    }

    /// <summary>The internal name of the property tab on node properties of the strict path; null on scanned records.</summary>
    public string? TabInternalName { get; init; }

    /// <summary>The internal name of the property key on node properties of the strict path; null on scanned records.</summary>
    public string? InternalName { get; init; }

    /// <summary>
    /// Parent node id for tag-53 node records, both when written from an <see cref="NwcNode"/> tree by <c>NwcWriter</c>
    /// and when scanned from a stream that carries the <c>-2</c> parent marker. Null when the hierarchy is derived
    /// from collection names and record order instead.
    /// </summary>
    public int? ParentId
    {
        get => _optional?.ParentId;
        init
        {
            if (value is not null || _optional is not null)
                (_optional ??= new()).ParentId = value;
        }
    }

    private sealed class OptionalValues
    {
        public long? IntValue;
        public double? DoubleValue;
        public int? ReferenceId;
        public int? ReferenceTag;
        public string? ReferenceClass;
        public int? ParentId;
    }
}
