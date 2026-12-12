using System.Buffers.Binary;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Text.RegularExpressions;
namespace MocRecovery;
public static class DeformerNames
{
    public static string[] ReadIds(byte[] bytes)
    {
        if(bytes.Length<704||!bytes.AsSpan(0,4).SequenceEqual("MOC3"u8))throw new InvalidDataException("Invalid MOC3 header.");
        SdkTarget.FromMocVersion(bytes[4]);
        bool big=bytes[5] switch{0=>false,1=>true,_=>throw new InvalidDataException("Invalid MOC3 endianness.")};
        uint Word(int p){if(p<0||p>bytes.Length-4)throw new InvalidDataException("Truncated deformer metadata.");return big?BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(p,4)):BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p,4));}
        int counts=checked((int)Word(64));int count=checked((int)Word(checked(counts+4)));int offset=checked((int)Word(64+11*4));
        if(counts<704||count<0||count>1_000_000||count>0&&(offset<704||(long)offset+count*64L>bytes.Length))throw new InvalidDataException("Deformer ID table is out of bounds.");
        var result=new string[count];var utf8=new UTF8Encoding(false,true);
        for(int i=0;i<count;i++)
        {
            var slot=bytes.AsSpan(offset+i*64,64);int end=slot.IndexOf((byte)0);if(end<0)end=64;
            result[i]=utf8.GetString(slot[..end]);XmlConvert.VerifyXmlChars(result[i]);
            if(string.IsNullOrWhiteSpace(result[i]))throw new InvalidDataException("Empty stored deformer ID.");
        }
        if(result.Distinct(StringComparer.Ordinal).Count()!=count)throw new InvalidDataException("Duplicate stored deformer IDs.");
        return result;
    }
    public static List<string> NameFromArtMeshes(string archivePath)
    {
        var entries=CaffArchive.Read(archivePath);
        var doc=XDocument.Load(new MemoryStream(entries["main.xml"]));
        var notes=NameFromArtMeshes(doc);
        using var ms=new MemoryStream();
        using(var writer=XmlWriter.Create(ms,new XmlWriterSettings{Encoding=new UTF8Encoding(false),Indent=true,CloseOutput=false}))doc.Save(writer);
        entries["main.xml"]=ms.ToArray();CaffArchive.Write(archivePath,entries);
        return notes;
    }
    public static List<string> NameFromArtMeshes(XDocument doc)
    {
        string? Ref(XElement e,string field)=>(string?)e.Descendants("CDeformerGuid").SingleOrDefault(g=>(string?)g.Attribute("xs.n")==field)?.Attribute("xs.ref");
        var sources=doc.Descendants().Where(e=>e.HasElements&&(e.Name=="CWarpDeformerSource"||e.Name=="CRotationDeformerSource")).ToArray();
        var byGuid=sources.ToDictionary(e=>Ref(e,"guid")??throw new InvalidDataException("Deformer GUID missing."));
        var comparer=StringComparer.OrdinalIgnoreCase;
        var names=byGuid.Keys.ToDictionary(k=>k,k=>new HashSet<string>(comparer));
        var directParents=new HashSet<string>();
        foreach(var mesh in doc.Descendants("CArtMeshSource").Where(e=>e.HasElements))
        {
            string name=(mesh.Descendants("s").SingleOrDefault(e=>(string?)e.Attribute("xs.n")=="localName")?.Value??"").Trim();
            string? parent=Ref(mesh,"targetDeformerGuid");var visited=new HashSet<string>();
            if(parent!=null)directParents.Add(parent);
            while(parent!=null&&byGuid.TryGetValue(parent,out var deformer))
            {
                if(!visited.Add(parent))throw new InvalidDataException("Cycle in deformer hierarchy while deriving display names.");
                names[parent].Add(name);parent=Ref(deformer,"targetDeformerGuid");
            }
        }
        // Count all plausible owners before assigning labels, including ancestors.
        // This prevents traversal order from deciding which deformer gets a shared name.
        var contested=names.Values.Where(set=>set.Count==1).Select(set=>set.Single())
            .GroupBy(name=>name,comparer).Where(group=>group.Count()>1).Select(group=>group.Key).ToHashSet(comparer);
        static XElement Label(XElement source)=>source.Descendants("s").Single(e=>(string?)e.Attribute("xs.n")=="localName");
        static string Id(XElement source)=>(string)source.Descendants("CDeformerId").Single().Attribute("idstr")!;
        var reserved=sources.SelectMany(source=>new[]{Id(source).Trim(),Label(source).Value.Trim()}).ToHashSet(comparer);
        var notes=new List<string>();int changed=0;
        foreach(var (guid,source) in byGuid)
        {
            var candidates=names[guid];string id=Id(source);
            var label=Label(source);
            string candidate=candidates.Count==1?candidates.Single():"";
            string? reason=null;
            if(label.Value!=id || !GenericDeformerId(id))
                reason="already has a descriptive name or ID";
            else if(candidates.Count>1)reason="controls differently named or unnamed ArtMeshes";
            else if(!directParents.Contains(guid))reason="no directly controlled ArtMesh";
            else if(candidate.Length==0 || BroadLabels.Contains(candidate) || Placeholder(candidate,"ArtMesh","Mesh","Layer","Drawable","Object") ||
                !candidate.Any(char.IsLetter))reason="mesh label is blank or generic";
            else if(contested.Contains(candidate)||reserved.Contains(candidate))reason="candidate label is shared or already in use: "+candidate;
            if(reason!=null){notes.Add($"DEFORMER NAME RETAINED: {id} {reason}.");continue;}
            label.Value=candidate;
            changed++;
            notes.Add($"INFERRED DEFORMER NAME: {id} → {candidate} (unique controlled ArtMesh label).");
        }
        notes.Insert(0,$"Deformer display names derived from ArtMeshes: {changed}; retained: {sources.Length-changed}. Stored IDs are preserved.");
        return notes;
    }
    internal static List<string> NameFromRig(XDocument doc, IReadOnlySet<XElement>? eligible = null)
    {
        var hierarchy = new ParameterHierarchy(doc);
        var deformers = ParameterHierarchy.Deformers(doc)
            .ToDictionary(e => ParameterHierarchy.Reference(e, "guid")!);
        var artwork = deformers.Keys.ToDictionary(guid => guid, _ => new List<string?>());
        foreach (var mesh in doc.Descendants("CArtMeshSource").Where(e => e.HasElements))
        {
            string? region = Region(ParameterHierarchy.Label(mesh)) ??
                hierarchy.OwningParts(mesh).Select(part =>
                    Region(ParameterHierarchy.Label(part)) ?? Region(ParameterHierarchy.Id(part)))
                    .FirstOrDefault(value => value != null);
            var visited = new HashSet<string>();
            var current = mesh;
            while (ParameterHierarchy.Reference(current, "targetDeformerGuid") is string parent &&
                visited.Add(parent) && deformers.TryGetValue(parent, out var deformer))
            {
                artwork[parent].Add(region);
                current = deformer;
            }
        }

        var candidates = new List<(XElement Source, string Name, string Evidence)>();
        foreach (var (guid, deformer) in deformers)
        {
            if (eligible != null && !eligible.Contains(deformer)) continue;
            string id = ParameterHierarchy.Id(deformer);
            if (ParameterHierarchy.Label(deformer) != id || !GenericDeformerId(id))
                continue;

            var regions = artwork[guid].Distinct().ToArray();
            if (regions.Length == 0 || regions.Contains(null)) continue;
            var drivers = hierarchy.Bindings(deformer).Select(b => b.Guid).Distinct()
                .SelectMany(hierarchy.ParameterLabels).Where(label => label.Length > 0).Distinct().ToArray();
            var driverRegions = drivers.Select(Region).OfType<string>().Distinct().ToArray();
            string? region = regions.Length == 1 ? regions[0] : null;
            if (region is "Eye" && driverRegions.Length == 1 && driverRegions[0] is "Left Eye" or "Right Eye")
                region = driverRegions[0];
            bool headAngles = drivers.Any(driver => Compact(driver) is
                "paramanglex" or "paramangley" or "paramanglez" or "headanglex" or "headangley" or "headanglez");
            if (region == null && headAngles && regions.Contains("Mouth") &&
                regions.Any(r => r is "Eye" or "Left Eye" or "Right Eye") &&
                regions.All(r => r is "Head" or "Face" or "Mouth" or "Eye" or "Left Eye" or "Right Eye"
                    or "Hair" or "Front Hair" or "Back Hair"))
                region = "Head";
            if (region == null) continue;

            string kind = deformer.Name == "CWarpDeformerSource" ? "Warp" : "Rotation";
            string evidence = "controlled artwork: " + string.Join(", ", regions);
            if (drivers.Length > 0) evidence += "; bound parameters: " + string.Join(", ", drivers);
            candidates.Add((deformer, region + " " + kind, evidence));
        }

        var reserved = deformers.Values.SelectMany(d => new[] { ParameterHierarchy.Id(d), ParameterHierarchy.Label(d) })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        foreach (var group in candidates.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() != 1 || !reserved.Add(group.Key)) continue;
            var (source, name, evidence) = group.Single();
            source.Descendants("s").Single(e => (string?)e.Attribute("xs.n") == "localName").Value = name;
            notes.Add($"INFERRED DEFORMER NAME: {ParameterHierarchy.Id(source)} → {name} ({evidence}).");
        }
        return notes;
    }

    internal static bool GenericDeformerId(string id) =>
        Placeholder(id, "Warp", "Rotation", "Deformer", "WarpDeformer", "RotationDeformer");

    static string Compact(string name) =>
        string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    internal static string? Region(string name)
    {
        string value = Compact(name);
        if (value.Contains("mouth") || value.StartsWith("lip") || value.Contains("upperlip") || value.Contains("lowerlip") || value.Contains("teeth") ||
            value.Contains("tongue") || value.StartsWith("tooth")) return "Mouth";
        if (value.Contains("fronthair") || value.Contains("hairfront") || value.StartsWith("bangs")) return "Front Hair";
        if (value.Contains("backhair") || value.Contains("hairback")) return "Back Hair";
        if (value.Contains("hair")) return "Hair";
        if (value.Contains("eyebrow") || value.Contains("brow") || value.Contains("eyeball")) return null;
        if (Regex.IsMatch(value, @"(?:lefteye|eyeleft|eyel(?:open|smile|blink|lash|lid|white|iris|[0-9]|$))")) return "Left Eye";
        if (Regex.IsMatch(value, @"(?:righteye|eyeright|eyer(?:open|smile|blink|lash|lid|white|iris|[0-9]|$))")) return "Right Eye";
        if (value.Contains("eye") || value.StartsWith("iris") || value.StartsWith("pupil")) return "Eye";
        if (Regex.IsMatch(value, @"^face[0-9]*$")) return "Face";
        if (Regex.IsMatch(value, @"^head[0-9]*$")) return "Head";
        return null;
    }

    internal static List<string> NameMeshesFromParts(XDocument doc)
    {
        static XElement? Field(XElement source, string type, string name) =>
            source.Descendants(type).FirstOrDefault(x => (string?)x.Attribute("xs.n") == name);

        var parts = new Dictionary<string, string>();
        foreach (var part in doc.Descendants("CPartSource").Where(p => p.HasElements))
        {
            var guid = (string?)Field(part, "CPartGuid", "guid")?.Attribute("xs.ref");
            var name = Field(part, "s", "localName")?.Value.Trim();
            if (guid != null && !string.IsNullOrEmpty(name) && name != "Root Part" &&
                !Placeholder(name, "Part", "Group") && name.Any(char.IsLetter))
                parts[guid] = name;
        }
        var meshes = doc.Descendants("CArtMeshSource").Where(m => m.HasElements).ToArray();
        var usedNames = meshes.Select(m => Field(m, "s", "localName")?.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        foreach (var mesh in meshes)
        {
            var id = (string?)Field(mesh, "CDrawableId", "id")?.Attribute("idstr");
            var label = Field(mesh, "s", "localName");
            var parent = (string?)Field(mesh, "CPartGuid", "parentGuid")?.Attribute("xs.ref");
            if (id == null || label?.Value != id || !Placeholder(id,"ArtMesh","Mesh","Drawable") ||
                parent == null || !parts.TryGetValue(parent, out var partName)) continue;
            int suffixStart = id.Length;
            while (suffixStart > 0 && char.IsAsciiDigit(id[suffixStart - 1])) suffixStart--;
            string candidate = partName + id[suffixStart..];
            if (!usedNames.Add(candidate)) continue;
            label.Value = candidate;
            notes.Add($"INFERRED ARTMESH NAME: {id} → {label.Value} (owning Part).");
        }
        return notes;
    }

    // Category-only labels describe a region, not a distinct deformer role.
    static readonly HashSet<string> BroadLabels=new(StringComparer.OrdinalIgnoreCase)
        {"face","head","body","hair","model","group","parts","part","artwork","default","unnamed"};

    internal static bool Placeholder(string value,params string[] prefixes)
    {
        foreach(string prefix in prefixes)
        {
            if(!value.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))continue;
            string suffix=value[prefix.Length..].TrimStart(' ','_','-');
            if(suffix.All(char.IsAsciiDigit))return true;
        }
        return false;
    }

    public static string Apply(XDocument doc,string mocPath)
    {
        try
        {
            var bytes=File.ReadAllBytes(mocPath);
            var ids=ReadIds(bytes);
            var sources=doc.Descendants().Where(e=>e.HasElements&&(e.Name=="CWarpDeformerSource"||e.Name=="CRotationDeformerSource")).ToArray();
            if(sources.Length!=ids.Length)throw new InvalidDataException("Recovered deformer count differs from ID table.");
            var guids=doc.Descendants("CDeformerGuid").Where(e=>e.Attribute("xs.id")!=null).ToDictionary(e=>(string)e.Attribute("xs.id")!,e=>e);
            var changes=new List<(XElement Source,XElement Guid,int Index)>();var used=new HashSet<int>();
            foreach(var source in sources)
            {
                var guidRef=source.Descendants("CDeformerGuid").Single(e=>(string?)e.Attribute("xs.n")=="guid");
                var guid=guids[(string)guidRef.Attribute("xs.ref")!];string note=(string?)guid.Attribute("note")??"";
                if(!note.StartsWith("Deformer",StringComparison.Ordinal)||!int.TryParse(note[8..],out int index)||index<0||index>=ids.Length||!used.Add(index))throw new InvalidDataException("Cannot verify deformer index mapping.");
                _=source.Descendants("CDeformerId").Single();_=source.Descendants("s").Single(e=>(string?)e.Attribute("xs.n")=="localName");
                changes.Add((source,guid,index));
            }
            foreach(var (source,guid,index) in changes)
            {
                source.Descendants("CDeformerId").Single().SetAttributeValue("idstr",ids[index]);
                source.Descendants("s").Single(e=>(string?)e.Attribute("xs.n")=="localName").Value=ids[index];
                guid.SetAttributeValue("note",ids[index]);
            }
            string warpNote;
            try
            {
                var flags = WarpTransforms.Read(bytes, ids.Length);
                var fields = new List<(XElement Field, bool Value)>();
                foreach (var (source, _, index) in changes)
                {
                    bool warp = source.Name == "CWarpDeformerSource";
                    if (warp != flags[index].HasValue)
                        throw new InvalidDataException("Editor and runtime deformer kinds differ.");
                    if (warp)
                        fields.Add((source.Elements("b").Single(e => (string?)e.Attribute("xs.n") == "isQuadTransform"), flags[index]!.Value));
                }
                foreach (var (field, value) in fields) field.Value = XmlConvert.ToString(value);
                warpNote = $"Warp transform modes restored: {fields.Count(f => f.Value)} quad, {fields.Count(f => !f.Value)} legacy.";
            }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
            {
                warpNote = "WARP TRANSFORM MODES NOT RESTORED: " + e.Message;
            }
            return $"Stored deformer IDs preserved as IDs and display names: {ids.Length}. Stored IDs are the initial display labels; the later ArtMesh naming pass may change display labels only. {warpNote}";
        }
        catch(Exception e) when(e is InvalidDataException or OverflowException or DecoderFallbackException or XmlException or InvalidOperationException or KeyNotFoundException)
        {return "DEFORMER IDS NOT RESTORED: "+e.Message+" Generated names retained.";}
    }
}
