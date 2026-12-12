using System.Xml.Linq;

namespace MocRecovery;

internal static class ArtworkNames
{
    internal static List<string> Apply(XDocument doc, IReadOnlyDictionary<string, string> entries,
        IReadOnlyList<ArtworkRow> rows, CancellationToken token)
    {
        var hierarchy = new ParameterHierarchy(doc);
        var meshes = doc.Descendants("CArtMeshSource").Where(mesh => mesh.HasElements)
            .ToDictionary(ParameterHierarchy.Id);
        var deformers = ParameterHierarchy.Deformers(doc)
            .ToDictionary(source => ParameterHierarchy.Reference(source, "guid")!);
        var reserved = meshes.Values.Select(ParameterHierarchy.Label).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var crops = rows.Where(row => row.Outcome == "Atlas crop created" && row.Source != null)
            .ToDictionary(row => row.Mesh, row => row.Source!);
        var affected = new HashSet<XElement>();
        var notes = new List<string>();
        int renamed = 0, considered = 0;
        foreach (var (id, mesh) in meshes)
        {
            token.ThrowIfCancellationRequested();
            var label = ParameterHierarchy.Label(mesh);
            if (!DeformerNames.Placeholder(id, "ArtMesh", "Mesh", "Drawable", "Layer") ||
                (label.Length != 0 && label != id)) continue;

            considered++;
            if (!crops.TryGetValue(id, out var file) ||
                !entries.TryGetValue(file, out var cropPath))
            {
                notes.Add($"ARTWORK NAME RETAINED: {id} (no atlas crop available).");
                continue;
            }

            var parents = new List<XElement>();
            var source = mesh;
            while (ParameterHierarchy.Reference(source, "targetDeformerGuid") is string guid &&
                deformers.TryGetValue(guid, out var parent) && !parents.Contains(parent))
            {
                parents.Add(parent);
                source = parent;
            }

            string[] Drivers(XElement item) => hierarchy.Bindings(item).Select(binding => binding.Guid)
                .Distinct().SelectMany(hierarchy.ParameterLabels).ToArray();
            var drivers = Drivers(mesh);
            // A direct binding is preferred. A distant ancestor can move the whole head.
            if (drivers.Length == 0 && parents.Count > 0) drivers = Drivers(parents[0]);
            string? region = DriverRegion(drivers);
            var suggestion = region == null ? null : Classify(File.ReadAllBytes(cropPath), region, token);
            if (suggestion is not { } name || !reserved.Add(name.Label))
            {
                notes.Add($"ARTWORK NAME RETAINED: {id} (no unique label supported by both the crop and the rig).");
                continue;
            }

            mesh.Descendants("s").Single(e => (string?)e.Attribute("xs.n") == "localName").Value = name.Label;
            notes.Add($"INFERRED ARTMESH NAME: {id} → {name.Label} ({name.Evidence}; {region} parameter binding).");
            renamed++;
            affected.UnionWith(parents);
        }
        if (affected.Count > 0) notes.AddRange(DeformerNames.NameFromRig(doc, affected));
        NameDeformersFromCrops(meshes, deformers, crops, entries, notes, token);
        notes.Insert(0, $"Artwork naming: {renamed} of {considered} generic ArtMeshes renamed. Runtime IDs are preserved.");
        return notes;
    }

    static void NameDeformersFromCrops(Dictionary<string, XElement> meshes,
        Dictionary<string, XElement> deformers, Dictionary<string, string> crops,
        IReadOnlyDictionary<string, string> entries, List<string> notes, CancellationToken token)
    {
        var controlled = deformers.Keys.ToDictionary(guid => guid,
            _ => new List<(string? Region, bool HasCrop)>());
        foreach (var (id, mesh) in meshes)
        {
            token.ThrowIfCancellationRequested();
            string label = ParameterHierarchy.Label(mesh);
            string key = string.Concat(label.Where(char.IsLetter)).ToLowerInvariant();
            string? region = key switch
            {
                var value when value.StartsWith("pupil") || value.StartsWith("iris") => "Pupil",
                var value when value.StartsWith("mouthouter") || value.StartsWith("openmouthouter") ||
                    value.StartsWith("closedmouth") || value.StartsWith("lip") => "Mouth Outline",
                var value when value.StartsWith("backhair") => "Back Hair",
                _ => DeformerNames.Region(label)
            };
            var source = mesh;
            var visited = new HashSet<string>();
            bool hasCrop = crops.TryGetValue(id, out var file) && entries.ContainsKey(file);
            while (ParameterHierarchy.Reference(source, "targetDeformerGuid") is string guid &&
                visited.Add(guid) && deformers.TryGetValue(guid, out var parent))
            {
                controlled[guid].Add((region, hasCrop));
                source = parent;
            }
        }

        var reserved = deformers.Values.SelectMany(d => new[] { ParameterHierarchy.Id(d), ParameterHierarchy.Label(d) })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<(XElement Source, string Name, int Count)>();
        foreach (var (guid, deformer) in deformers)
        {
            string id = ParameterHierarchy.Id(deformer);
            if (ParameterHierarchy.Label(deformer) != id || !DeformerNames.GenericDeformerId(id)) continue;
            var children = controlled[guid];
            if (children.Count == 0 || children.Any(child => !child.HasCrop)) continue;
            var regions = children.Select(child => child.Region).Distinct().ToArray();
            if (regions.Length != 1 || regions[0] is not string region) continue;
            var kind = deformer.Name == "CWarpDeformerSource" ? "Warp" : "Rotation";
            candidates.Add((deformer, region + " " + kind, children.Count));
        }
        foreach (var group in candidates.GroupBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() != 1 || !reserved.Add(group.Key)) continue;
            var (source, name, count) = group.Single();
            source.Descendants("s").Single(e => (string?)e.Attribute("xs.n") == "localName").Value = name;
            notes.Add($"INFERRED DEFORMER NAME: {ParameterHierarchy.Id(source)} → {name} ({count} cropped ArtMesh labels agree on a region).");
        }
    }

    static string? DriverRegion(IEnumerable<string> labels)
    {
        var regions = new HashSet<string>();
        foreach (string label in labels)
        {
            string key = string.Concat(label.Where(char.IsLetterOrDigit)).ToLowerInvariant();
            if (key.StartsWith("param")) key = key[5..];
            if (key is "mad" or "anger" or "angry" or "angermark") regions.Add("anger");
            if (key.StartsWith("mouth") || key.StartsWith("lip") || key.StartsWith("jaw")) regions.Add("mouth");
            if (key.StartsWith("brow") || key.StartsWith("eyebrow")) regions.Add("brow");
            if (key.StartsWith("eyelopen") || key.StartsWith("eyeleft") || key.StartsWith("lefteye")) regions.Add("left eye");
            if (key.StartsWith("eyeropen") || key.StartsWith("eyeright") || key.StartsWith("righteye")) regions.Add("right eye");
        }
        return regions.Count == 1 ? regions.Single() : null;
    }

    internal static (string Label, string Evidence)? Classify(byte[] png, string region, CancellationToken token)
    {
        var (width, height) = PngRows.Size(png);
        // Sample a bounded grid of visible pixels, excluding antialiased transparent edges.
        int stepX = Math.Max(1, width / 96), stepY = Math.Max(1, height / 96);
        int count = 0, dark = 0, light = 0, pink = 0, red = 0;
        int left = width, right = -1, top = height, bottom = -1;
        PngRows.Read(png, (y, row) =>
        {
            token.ThrowIfCancellationRequested();
            if (y % stepY != 0) return;
            for (int x = 0; x < width; x += stepX)
            {
                int p = x * 4;
                if (row[p + 3] < 160) continue;
                int r = row[p], g = row[p + 1], b = row[p + 2];
                int low = Math.Min(r, Math.Min(g, b)), high = Math.Max(r, Math.Max(g, b));
                count++;
                if (r >= 135 && r - g >= 60 && r - b >= 55) red++;
                if (high < 105) dark++;
                if (low >= 195 && high - low <= 45) light++;
                if (r >= 110 && r - g >= 35 && r - b >= 15) pink++;
                left = Math.Min(left, x); right = Math.Max(right, x);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y);
            }
        });
        if (count < 24) return null;
        double aspect = (double)(right - left + stepX) / (bottom - top + stepY);
        double fill = count * (double)stepX * stepY / ((right - left + stepX) * (double)(bottom - top + stepY));
        if (region == "anger" && aspect is >= 0.55 and <= 1.8 && fill < 0.7 && red >= count * 0.55)
            return ("Anger Mark", "sparse red symbol-shaped artwork");
        if (region == "mouth" && aspect >= 1.5 && dark >= count * 0.6 && pink >= count * 0.08)
            return ("Mouth Interior", "dark horizontal artwork with pink detail");
        if (region == "brow" && aspect >= 2.8 && dark >= count * 0.85)
            return ("Eyebrow", "narrow dark artwork");
        if ((region is "left eye" or "right eye") && aspect >= 1.35 && light >= count * 0.85)
            return (region == "left eye" ? "Left Eye White" : "Right Eye White", "light horizontal artwork");
        return null;
    }
}
