using System.Globalization;
using System.Text.RegularExpressions;
using IOScene;
using NwcIO.Model;

namespace NwcIO.Scene;

public static partial class NwcSceneReader
{
    private static readonly Dictionary<string, string> TabKeys =
        new[] { "LcRevitData_Element", "LcRevitData_Type", "LcRevitMaterialProperties", "LcRevitId" }
            .ToDictionary(static name => name, static name => "nwc:" + name, StringComparer.Ordinal);

    private static readonly HashSet<string> KeyedProperties = new(StringComparer.Ordinal)
    {
        "LcRevitPropertyElementCategory", "LcRevitPropertyElementCategoryId", "LcRevitPropertyElementFamily", "LcRevitPropertyElementId",
        "LcRevitPropertyElementName", "LcRevitPropertyElementType", "LcRevitId",
    };

    // The ids of the sets of the node's tabs in slot order, each once; a tab's set is made at its first use, and a tab whose
    // properties are all left out has none (null in tabSets).
    // valuesSkipped counts the values of each tab once, at the tab's first use.
    private static List<int> PropertySetIds(NwcNode node, SceneDocument scene, Dictionary<NwcPropertyTab, int?> tabSets,
        PropertyKeyCache propertyKeys, NwcLengthUnit unit, Action<ScenePropertySet>? writePropertySet, ref int valuesSkipped)
    {
        var ids = new List<int>();
        var seen = new HashSet<int>();   // a crafted file can give one node any number of tabs, so the dedup stays linear
        foreach (var tab in node.PropertyTabs)
        {
            if (!tabSets.TryGetValue(tab, out int? id))
            {
                id = AddPropertySet(scene, tab, propertyKeys, unit, writePropertySet, ref valuesSkipped);
                tabSets.Add(tab, id);
            }

            if (id is int set && seen.Add(set))
            {
                ids.Add(set);
            }
        }

        return ids;
    }

    private static int? AddPropertySet(SceneDocument scene, NwcPropertyTab tab, PropertyKeyCache propertyKeys,
        NwcLengthUnit unit, Action<ScenePropertySet>? writePropertySet, ref int valuesSkipped)
    {
        string? setKey = tab.InternalName is { } tabName ? TabKeys.GetValueOrDefault(tabName) : null;
        var properties = new List<SceneProperty>();
        foreach (var record in tab.Properties)
        {
            if (ValueText(record, unit) is not { } text)
            {
                valuesSkipped += NeedsUnit(record, unit) ? 0 : 1;
                continue;
            }

            string? key = setKey is not null && record.InternalName is { } name ? propertyKeys.Get(setKey, name) : null;
            properties.Add(new SceneProperty { Name = record.Name, Key = key, Value = SceneValue.FromText(text) });
        }

        if (properties.Count == 0)
        {
            return null;
        }

        int id = scene.PropertySets.Count + 1;
        if (writePropertySet is not null)
        {
            writePropertySet(new ScenePropertySet { Id = id, Name = tab.Name, Key = setKey, Properties = properties });
            scene.PropertySets.Add(new ScenePropertySet { Id = id, Name = tab.Name, Key = setKey });
            return id;
        }
        scene.PropertySets.Add(new ScenePropertySet { Id = id, Name = tab.Name, Key = setKey, Properties = properties });
        return id;
    }

    // Property names repeat across elements. Bound the cache so custom names cannot turn it into another copy of the model.
    private sealed class PropertyKeyCache
    {
        private readonly Dictionary<(string Tab, string Name), string?> _keys = [];

        public string? Get(string tab, string name)
        {
            var pair = (tab, name);
            if (_keys.TryGetValue(pair, out string? key)) return key;

            // Folded lcldrevit_parameter_<text> names are lossy and repeat, unlike keys for built-in parameters.
            key = KeyedProperties.Contains(name) || StablePropertyName().IsMatch(name) ? tab + "." + name : null;
            if (_keys.Count < 16_384 && name.Length <= 256)
                _keys.Add(pair, key);
            return key;
        }
    }

    // RvtIO.Scene's display text: the invariant culture, six significant digits and its exact factors from Revit's internal units
    // (foot, square foot, cubic foot, radian); null for a value that cannot be shown, or a dimensioned one in an unknown unit.
    private static string? ValueText(NwcPropertyRecord record, NwcLengthUnit unit)
    {
        if (record.Value is not { } value)
        {
            return null;
        }

        double? metres = unit.GetMetresPerUnit();
        return record.ValueType switch
        {
            2 or 4 or 8 or 9 or 15 => value,
            3 => value == "0" ? "0" : "1",
            1 => Number(value, 1, ""),
            6 when metres is double m => Number(value, m * 1000.0, " mm"),
            10 when metres is double m => Number(value, unit == NwcLengthUnit.Feet ? 0.09290304 : m * m, " m²"),
            11 when metres is double m => Number(value, unit == NwcLengthUnit.Feet ? 0.0283168466 : m * m * m, " m³"),
            7 when metres is not null => Number(value, 180.0 / Math.PI, " °"),
            _ => null,
        };
    }

    // A dimensioned value (length, area, volume, angle: the types ValueText converts by unit) with text, in an unknown unit:
    // `unit-unknown` reports it, so it is not counted as skipped, whatever its text.
    private static bool NeedsUnit(NwcPropertyRecord record, NwcLengthUnit unit) =>
        record.Value is not null && record.ValueType is 6 or 7 or 10 or 11 && unit.GetMetresPerUnit() is null;

    // Text that is not an invariant number is left out like a non-finite one (design §6.3: never guessed, never a crash).
    private static string? Number(string stored, double factor, string unit) =>
        double.TryParse(stored, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value * factor)
            ? string.Create(CultureInfo.InvariantCulture, $"{value * factor:G6}{unit}")
            : null;

    // \z, not $, which also matches before a final newline.
    [GeneratedRegex(@"^(lcldrevit_parameter_-[0-9]+|revit_(?!mat_cust_prop_)[A-Za-z0-9_]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex StablePropertyName();
}
