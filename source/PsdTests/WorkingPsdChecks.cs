using System.Text.Json;
using System.Xml.Linq;
using MocRecovery;

internal static class WorkingPsdChecks
{
    internal static void Run()
    {
        string directory=Directory.CreateTempSubdirectory().FullName;
        try
        {
            string page=Path.Combine(directory,"page.png"),psd=Path.Combine(directory,"model.working.psd");
            File.WriteAllBytes(page,PsdReader.EncodePng(2,2,[255,0,0,255, 0,255,0,255, 0,0,255,255, 255,255,0,128]));
            var project=XDocument.Parse("""
                <root><CImageCanvas><i xs.n="pixelWidth">8</i><i xs.n="pixelHeight">8</i></CImageCanvas>
                <CPartSource><CPartId idstr="__RootPart__"/><CPartGuid xs.n="guid" xs.ref="#1"/><list xs.n="_childGuids"><CPartGuid xs.ref="#2"/></list></CPartSource>
                <CPartSource><CPartId idstr="Face"/><CPartGuid xs.n="guid" xs.ref="#2"/><s xs.n="localName">Face</s><list xs.n="_childGuids"><CDrawableGuid xs.ref="#3"/></list></CPartSource>
                <CArtMeshSource><CDrawableId xs.n="id" idstr="Eye"/><CDrawableGuid xs.n="guid" xs.ref="#3"/><s xs.n="localName">Eye 目</s>
                <float-array xs.n="positions">3 2 5 2 5 4 3 4</float-array><float-array xs.n="uvs">0 1 0 0 1 0 1 1</float-array></CArtMeshSource></root>
                """);
            using var model=JsonDocument.Parse("""{"parameters":[],"binding_bands":[],"art_meshes":[{"id":"Eye","texture_index":0,"binding_band_index":null,"triangle_indices":[0,1,2,0,2,3],"keyforms":[{"opacity":1,"draw_order":500}]}]}""");
            LayeredPsd.Build(psd,project,model.RootElement,[page],_=>{},default);
            using var reader=new PsdReader(psd);
            var layer=reader.Layers.Single(l=>l.Name=="Eye 目");
            if(reader.Width!=8||reader.Height!=8||layer.Left!=3||layer.Top!=2||layer.Width!=2||layer.Height!=2||
                layer.Parent!=reader.Layers.Single(l=>l.Name=="Face").Index)throw new Exception("Incorrect PSD placement or Part.");
            var pixels=new List<byte>();PngRows.Read(reader.Png(layer),(_,row)=>pixels.AddRange(row));
            byte[] expected=[0,0,255,255,255,0,0,255,255,255,0,128,0,255,0,255];
            if(!pixels.SequenceEqual(expected))throw new Exception("Rotated mesh colors or alpha differ.");
            CheckOverlappingParts(directory);
            Console.WriteLine("PASS: working PSD rotated texture, alpha, canvas offset, Part and Unicode name");
        }
        finally {Directory.Delete(directory,true);}
    }
    private static void CheckOverlappingParts(string directory)
    {
        string page = Path.Combine(directory, "overlap.png");
        string psd = Path.Combine(directory, "overlap.psd");
        File.WriteAllBytes(page, PsdReader.EncodePng(4, 1, [
            255,0,0,255, 0,255,0,255, 0,0,255,255, 255,255,0,255
        ]));
        XElement Ref(string tag, string id) => new(tag, new XAttribute("xs.ref", id));
        XElement Field(string tag, string name, params object[] values) =>
            new(tag, new XAttribute("xs.n", name), values);
        XElement Part(string id, string guid, string name, params XElement[] children) =>
            new("CPartSource", new XElement("CPartId", new XAttribute("idstr", id)),
                Field("CPartGuid", "guid", new XAttribute("xs.ref", guid)),
                Field("s", "localName", name), Field("list", "_childGuids", children));
        string[] ids = ["Red", "Green", "Blue", "Yellow"];
        var sources = ids.Select((id, i) =>
        {
            string u = ((i + .5) / 4).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new XElement("CArtMeshSource",
                Field("CDrawableId", "id", new XAttribute("idstr", id)),
                Field("CDrawableGuid", "guid", new XAttribute("xs.ref", id)),
                Field("s", "localName", id),
                Field("float-array", "positions", "0 0 1 0 1 1 0 1"),
                Field("float-array", "uvs", $"{u} 0 {u} 0 {u} 0 {u} 0"));
        });
        var document = new XDocument(new XElement("root",
            new XElement("CImageCanvas", Field("i", "pixelWidth", 1), Field("i", "pixelHeight", 1)),
            Part("__RootPart__", "#root", "Root", Ref("CPartGuid", "#a"), Ref("CPartGuid", "#b")),
            Part("A", "#a", "A", Ref("CDrawableGuid", "Blue"), Ref("CDrawableGuid", "Red")),
            Part("B", "#b", "B", Ref("CDrawableGuid", "Green")),
            sources, Part("C", "#c", "unused")));
        // Yellow shares Blue's draw order but follows it in the runtime stacking table.
        document.Root!.Elements("CPartSource").First().Element("list")!.Add(Ref("CDrawableGuid", "Yellow"));
        using var runtime = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            parameters = Array.Empty<int>(),
            binding_bands = Array.Empty<int>(),
            art_meshes = ids.Select((id,i) => new { id, texture_index=0, binding_band_index=(int?)null,
                triangle_indices=new[] {0,1,2,0,2,3}, keyforms=new[] { new { opacity=1, draw_order=Math.Min(i,2) } } }).Reverse()
        }));
        var ranks = new Dictionary<string, (int Group, int Rank)> { ["Blue"]=(0,0), ["Yellow"]=(0,1) };
        var plan = LayeredPsd.Prepare(document, runtime.RootElement, [page], default, ranks);
        LayeredPsd.Build(psd, plan, [page], _ => {}, default);
        using var reader = new PsdReader(psd);
        var layers = reader.Layers.Where(layer => layer.Section == 0).ToArray();
        if (!layers.Select(layer => layer.Name).SequenceEqual(new[] { "A / Red", "Green", "A / Blue", "Yellow" }) ||
            layers[0].Parent != null || layers[2].Parent != null ||
            layers[1].Parent != reader.Layers.Single(layer => layer.Name == "B").Index)
            throw new Exception("PSD stacking, interleaved Part labels or contiguous group membership differs.");
        // A one-pixel merged image encodes each channel as a one-byte PackBits literal.
        byte[] expectedComposite = [0,255,0,255,0,0,0,255];
        if (!File.ReadAllBytes(psd).AsSpan()[^8..].SequenceEqual(expectedComposite))
            throw new Exception("PSD composite does not match the top layer.");
        Console.WriteLine("PASS: global PSD draw order, runtime tie break, Part folders, and matching composite");
    }

}
