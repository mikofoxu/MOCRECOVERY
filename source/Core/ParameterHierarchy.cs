using System.Xml.Linq;

namespace MocRecovery;

public sealed record ParameterNode(string Id, string Name, IReadOnlyList<ParameterTarget> Targets);
public sealed record ParameterTarget(string Id, string Name, string Kind, string PartPath,
    string DeformerPath, string Binding, IReadOnlyList<string> Keys);

internal sealed class ParameterHierarchy(XDocument document)
{
    static XElement? Field(XElement source, string name) =>
        source.Descendants().FirstOrDefault(e => (string?)e.Attribute("xs.n") == name);

    internal static string? Reference(XElement source, string name) =>
        (string?)Field(source, name)?.Attribute("xs.ref");

    internal static string Label(XElement source) => Field(source, "localName")?.Value ?? "";

    internal static IEnumerable<XElement> Deformers(XDocument document) =>
        document.Descendants().Where(e => e.HasElements &&
            e.Name.LocalName is "CWarpDeformerSource" or "CRotationDeformerSource");

    static Dictionary<string, XElement> ByGuid(IEnumerable<XElement> sources) =>
        sources.Where(e => Reference(e, "guid") != null).ToDictionary(e => Reference(e, "guid")!);

    readonly Dictionary<string, XElement> shared = document.Descendants()
        .Where(e => e.Attribute("xs.id") != null).ToDictionary(e => (string)e.Attribute("xs.id")!);
    readonly Dictionary<string, XElement> parameters = ByGuid(
        document.Descendants("CParameterSource").Where(e => e.HasElements));
    readonly Dictionary<string, XElement> parts = ByGuid(
        document.Descendants("CPartSource").Where(e => e.HasElements));
    readonly Dictionary<string, XElement> deformers = ByGuid(Deformers(document));

    internal static string Id(XElement source) =>
        (string?)Field(source, "id")?.Attribute("idstr") ?? "";

    internal IEnumerable<(string Guid, string Binding, IEnumerable<string> Keys)> Bindings(XElement source)
    {
        if (Reference(source, "keyformGridSource") is string grid && shared.TryGetValue(grid, out var gridSource))
        {
            foreach (var entry in Field(gridSource, "keyformBindings")?.Elements() ?? [])
            {
                if ((string?)entry.Attribute("xs.ref") is string binding &&
                    shared.TryGetValue(binding, out var definition) &&
                    Reference(definition, "parameterGuid") is string guid)
                    yield return (guid, "Keyforms", Field(definition, "keys")?.Elements("f").Select(e => e.Value) ?? []);
            }
        }
        foreach (var morph in source.Descendants("KeyFormMorphTarget"))
            if (Reference(morph, "parameterGuid") is string guid && Field(morph, "keyValue") is XElement key)
                yield return (guid, "Blend shape", [key.Value]);
    }

    static string ParameterName(XElement source) => Field(source, "name")?.Value ?? "";

    internal IEnumerable<string> ParameterLabels(string guid) =>
        parameters.TryGetValue(guid, out var parameter) ? [Id(parameter), ParameterName(parameter)] : [];

    internal IEnumerable<XElement> OwningParts(XElement source) => Ancestors(source, parts, "parentGuid");

    static IEnumerable<XElement> Ancestors(XElement source, Dictionary<string, XElement> lookup, string field)
    {
        var visited = new HashSet<string>();
        while (Reference(source, field) is string guid && visited.Add(guid) &&
            lookup.TryGetValue(guid, out var parent))
        {
            yield return parent;
            source = parent;
        }
    }

    internal IReadOnlyList<ParameterNode> Read()
    {
        var targets = parameters.Keys.ToDictionary(guid => guid, _ => new List<ParameterTarget>());
        foreach (var source in document.Descendants().Where(e => e.HasElements))
        {
            string? kind = source.Name.LocalName switch
            {
                "CArtMeshSource" => "ArtMesh",
                "CWarpDeformerSource" => "Warp deformer",
                "CRotationDeformerSource" => "Rotation deformer",
                "CPartSource" => "Part",
                "CGlueSource" => "Glue",
                _ => null
            };
            if (kind == null) continue;
            foreach (var bindings in Bindings(source).GroupBy(b => (b.Guid, b.Binding)))
            {
                if (!targets.TryGetValue(bindings.Key.Guid, out var list)) continue;
                list.Add(new(Id(source), Label(source), kind,
                    string.Join(" / ", OwningParts(source).Reverse().Select(Label)),
                    string.Join(" / ", Ancestors(source, deformers, "targetDeformerGuid").Reverse().Select(Label)),
                    bindings.Key.Binding, bindings.SelectMany(b => b.Keys).Distinct().ToArray()));
            }
        }
        return parameters.Select(p => new ParameterNode(Id(p.Value), ParameterName(p.Value), targets[p.Key])).ToArray();
    }
}
