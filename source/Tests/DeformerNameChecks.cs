using MocRecovery;
using System.Xml.Linq;
static class DeformerNameChecks
{
    public static void Run()
    {
        XElement Deformer(string id,string parent="root")=>new("CWarpDeformerSource",
            new XElement("CDeformerGuid",new XAttribute("xs.n","guid"),new XAttribute("xs.ref",id)),
            new XElement("CDeformerGuid",new XAttribute("xs.n","targetDeformerGuid"),new XAttribute("xs.ref",parent)),
            new XElement("CDeformerId",new XAttribute("idstr",id)),
            new XElement("s",new XAttribute("xs.n","localName"),id));
        XElement Mesh(string parent,string label)=>new("CArtMeshSource",
            new XElement("CDeformerGuid",new XAttribute("xs.n","targetDeformerGuid"),new XAttribute("xs.ref",parent)),
            new XElement("s",new XAttribute("xs.n","localName"),label));
        var doc=new XDocument(new XElement("root",Deformer("Warp70"),Mesh("Warp70","Lantern wick"),
            Deformer("Warp90"),Mesh("Warp90","Cuff"),Deformer("Rotation4"),Mesh("Rotation4"," cuff "),
            Deformer("Keel"),Mesh("Keel","Rudder"),Deformer("Warp81"),Mesh("Warp81","KEEL"),
            Deformer("Warp20"),Mesh("Warp20","ArtMesh47"),Deformer("Warp71"),Mesh("Warp71","Body"),
            Deformer("Warp72"),Mesh("Warp72","Bell"),Mesh("Warp72","Clapper"),
            Deformer("Warp73"),Deformer("Warp74","Warp73"),Mesh("Warp74","Tassel")));
        CheckRigNamesAndHierarchy();
        DeformerNames.NameFromArtMeshes(doc);
        foreach(var source in doc.Descendants("CWarpDeformerSource"))
        {
            string id=(string)source.Element("CDeformerId")!.Attribute("idstr")!;
            if(source.Element("s")!.Value!=(id=="Warp70"?"Lantern wick":id))
                throw new Exception($"Unexpected inferred deformer name for {id}.");
        }
    }

    private static void CheckRigNamesAndHierarchy()
    {
        const string fixture = """
            <root>
              <CParameterSource><CParameterGuid xs.n="guid" xs.ref="mouth"/>
                <CParameterId xs.n="id" idstr="ParamMouthOpenY"/><s xs.n="name">Mouth Open</s>
              </CParameterSource>
              <CPartSource><CPartGuid xs.n="guid" xs.ref="part"/>
                <CPartId xs.n="id" idstr="PartMouth"/><s xs.n="localName">Mouth</s>
              </CPartSource>
              <CWarpDeformerSource><CDeformerGuid xs.n="guid" xs.ref="warp"/>
                <CDeformerId xs.n="id" idstr="Warp1"/><s xs.n="localName">Warp1</s>
                <KeyformGridSource xs.n="keyformGridSource" xs.ref="grid"/>
                <KeyFormMorphTarget><CParameterGuid xs.n="parameterGuid" xs.ref="mouth"/>
                  <f xs.n="keyValue">0.5</f>
                </KeyFormMorphTarget>
              </CWarpDeformerSource>
              <CArtMeshSource><CDrawableId xs.n="id" idstr="ArtMesh1"/>
                <s xs.n="localName">ArtMesh1</s><CPartGuid xs.n="parentGuid" xs.ref="part"/>
                <CDeformerGuid xs.n="targetDeformerGuid" xs.ref="warp"/>
                <KeyformGridSource xs.n="keyformGridSource" xs.ref="grid"/>
              </CArtMeshSource>
              <CArtMeshSource><s xs.n="localName">Teeth</s><CDeformerGuid xs.n="targetDeformerGuid" xs.ref="warp"/></CArtMeshSource>
              <KeyformGridSource xs.id="grid"><array_list xs.n="keyformBindings">
                <KeyformBindingSource xs.ref="binding"/>
              </array_list></KeyformGridSource>
              <KeyformBindingSource xs.id="binding"><CParameterGuid xs.n="parameterGuid" xs.ref="mouth"/>
                <array_list xs.n="keys"><f>0</f><f>1</f></array_list>
              </KeyformBindingSource>
            </root>
            """;
        var doc = XDocument.Parse(fixture);
        var notes = DeformerNames.NameFromRig(doc);
        var warp = doc.Descendants("CWarpDeformerSource").Single();
        if (ParameterHierarchy.Label(warp) != "Mouth Warp" || ParameterHierarchy.Id(warp) != "Warp1" ||
            !notes.Single().Contains("ParamMouthOpenY", StringComparison.Ordinal))
            throw new Exception("Missing inferred mouth display name or naming evidence.");

        var parameter = new ParameterHierarchy(doc).Read().Single();
        var mesh = parameter.Targets.Single(t => t.Id == "ArtMesh1");
        var blend = parameter.Targets.Single(t => t.Binding == "Blend shape");
        if (parameter.Name != "Mouth Open" || mesh.PartPath != "Mouth" || mesh.DeformerPath != "Mouth Warp" ||
            !mesh.Keys.SequenceEqual(new[] { "0", "1" }) || blend.Id != "Warp1" || blend.Keys.Single() != "0.5")
            throw new Exception("Incorrect parameter hierarchy, target paths, or key values.");
    }
}
