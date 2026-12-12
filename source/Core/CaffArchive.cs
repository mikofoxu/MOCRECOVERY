using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace MocRecovery;
// CAFF layout independently checked against the supplied original and the
// MIT-licensed moc2cmo archive implementation. No vendor code is executed.
public static class CaffArchive
{
    private sealed record Entry(string Name, long Offset, int Size, int Mode);

    private static (int Key, List<Entry> Entries) ReadDirectory(FileStream input)
    {
        byte[] header=new byte[54];input.ReadExactly(header);
        if(input.Length<58 || !header.AsSpan(0,4).SequenceEqual("CAFF"u8))throw new InvalidDataException("Not a CAFF project.");
        int key=BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(14));
        ulong Mask(int n)=>n==8 && key>=0 ? ((ulong)(uint)key<<32)|(uint)key : unchecked((ulong)(long)key)&(n==8?ulong.MaxValue:(1UL<<(n*8))-1);
        ulong Num(int n){if(input.Position+n>input.Length)throw new InvalidDataException("Truncated CAFF metadata.");ulong v=0;for(int i=0;i<n;i++)v=(v<<8)|(byte)input.ReadByte();return v^Mask(n);}
        string Str(){int n=0;for(int i=0;i<4;i++){int b=(int)Num(1);n=checked((n<<7)|(b&127));if(b<128){if(n>input.Length-input.Position)throw new InvalidDataException("Invalid CAFF string.");var s=new byte[n];for(int j=0;j<n;j++)s[j]=(byte)((byte)input.ReadByte()^(byte)key);return Encoding.UTF8.GetString(s);}}throw new InvalidDataException("Invalid CAFF string length.");}
        int count=checked((int)Num(4));if(count>input.Length/24)throw new InvalidDataException("Invalid CAFF entry count.");
        var entries=new List<Entry>();
        for(int i=0;i<count;i++){string name=Str();Str();long offset=checked((long)Num(8));int size=checked((int)Num(4));Num(1);int mode=(int)Num(1);input.Position=checked(input.Position+8);if(offset<0||offset>input.Length-size)throw new InvalidDataException("CAFF entry out of bounds.");entries.Add(new(name,offset,size,mode));}
        return (key, entries);
    }

    public static Dictionary<string,byte[]> Read(string path)
    {
        using var input = File.OpenRead(path);
        var (key, entries) = ReadDirectory(input);
        return entries.ToDictionary(entry => entry.Name, entry => ReadEntry(input, entry, key));
    }

    internal static XDocument ReadProjectXml(string path)
    {
        using var input = File.OpenRead(path);
        var (key, entries) = ReadDirectory(input);
        var entry = entries.Single(e => e.Name == "main.xml");
        if (entry.Mode == 33)
        {
            input.Position = entry.Offset;
            byte[] compressed = new byte[entry.Size];
            input.ReadExactly(compressed);
            for (int i = 0; i < compressed.Length; i++) compressed[i] ^= (byte)key;
            try
            {
                using var zip = new ZipArchive(new MemoryStream(compressed));
                using var contents = zip.GetEntry("contents")!.Open();
                return XDocument.Load(contents);
            }
            catch (InvalidDataException)
            {
                // Some projects contain a streaming ZIP without a central directory.
            }
        }
        return XDocument.Load(new MemoryStream(ReadEntry(input, entry, key)));
    }

    private static byte[] ReadEntry(FileStream input, Entry entry, int key)
    {
        var (_,offset,size,mode) = entry;
            input.Position=offset;byte[] raw=new byte[size];input.ReadExactly(raw);for(int i=0;i<raw.Length;i++)raw[i]^=(byte)key;
            if(mode==33)
            {
                try{using var z=new ZipArchive(new MemoryStream(raw));using var s=z.GetEntry("contents")!.Open();using var m=new MemoryStream();s.CopyTo(m);raw=m.ToArray();}
                catch(InvalidDataException)
                {
                    if(raw.Length<46 || !raw.AsSpan(0,4).SequenceEqual("PK\x03\x04"u8) || !raw.AsSpan(raw.Length-16,4).SequenceEqual("PK\x07\x08"u8))throw;
                    int start=30+BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(26))+BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(28));
                    int sizeZ=checked((int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(raw.Length-8)));int sizeOut=checked((int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(raw.Length-4)));
                    if(start+sizeZ>raw.Length-16)throw new InvalidDataException("Invalid streaming ZIP length.");
                    using var d=new DeflateStream(new MemoryStream(raw,start,sizeZ),CompressionMode.Decompress);using var m=new MemoryStream();d.CopyTo(m);raw=m.ToArray();if(raw.Length!=sizeOut)throw new InvalidDataException("Invalid streaming ZIP output.");
                }
            }
            else if(mode!=16)throw new InvalidDataException("Unsupported CAFF compression.");
        return raw;
    }
    public static void Write(string path,Dictionary<string,byte[]> entries)
    {
        using var compressed = new MemoryStream();
        var resources = new List<WriteEntry>();
        foreach (var (name, data) in entries)
        {
            if (name == "main.xml")
            {
                using (var zip = new ZipArchive(compressed, ZipArchiveMode.Create, leaveOpen: true))
                using (var xml = zip.CreateEntry("contents", CompressionLevel.Fastest).Open())
                    xml.Write(data);
                resources.Add(new(name, 33, compressed.Length, (output, buffer) =>
                {
                    compressed.Position = 0;
                    Copy(compressed, output, compressed.Length, 42, buffer);
                }));
            }
            else resources.Add(FromBytes(name, data));
        }
        WriteEntries(path, resources);
    }

    internal static void RewriteProject(string source, string destination, XDocument doc,
        Dictionary<string, byte[]> additions, IReadOnlyDictionary<string, string> files,
        string compressedXmlPath, CancellationToken token)
    {
        using var input = File.OpenRead(source);
        var (key, entries) = ReadDirectory(input);
        using var compressed = new FileStream(compressedXmlPath, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 65536, FileOptions.DeleteOnClose);
        using (var zip = new ZipArchive(compressed, ZipArchiveMode.Create, leaveOpen: true))
        using (var xml = zip.CreateEntry("contents", CompressionLevel.Fastest).Open())
            doc.Save(xml);

        var resources = new List<WriteEntry>();
        foreach (var entry in entries)
        {
            if (entry.Name == "main.xml")
            {
                resources.Add(new(entry.Name, 33, compressed.Length, (output, buffer) =>
                {
                    compressed.Position = 0;
                    Copy(compressed, output, compressed.Length, 42, buffer, token);
                }));
                continue;
            }
            resources.Add(new(entry.Name, entry.Mode, entry.Size, (output, buffer) =>
            {
                input.Position = entry.Offset;
                Copy(input, output, entry.Size, (byte)(key ^ 42), buffer, token);
            }));
        }
        resources.AddRange(additions.Select(pair => FromBytes(pair.Key, pair.Value)));
        foreach (var (name, file) in files)
        {
            resources.Add(new(name, 16, new FileInfo(file).Length, (output, buffer) =>
            {
                using var data = File.OpenRead(file);
                Copy(data, output, data.Length, 42, buffer, token);
            }));
        }
        WriteEntries(destination, resources);
    }

    private sealed record WriteEntry(string Name, int Mode, long Size, Action<Stream, byte[]> WriteData);

    private static WriteEntry FromBytes(string name, byte[] data) => new(name, 16, data.Length, (output, buffer) =>
    {
        using var input = new MemoryStream(data);
        Copy(input, output, data.Length, 42, buffer);
    });

    private static void Copy(Stream input, Stream output, long length, byte xor, byte[] buffer,
        CancellationToken token = default)
    {
        while (length > 0)
        {
            token.ThrowIfCancellationRequested();
            var chunk = buffer.AsSpan(0, (int)Math.Min(length, buffer.Length));
            input.ReadExactly(chunk);
            if (xor != 0)
                for (int i = 0; i < chunk.Length; i++) chunk[i] ^= xor;
            output.Write(chunk);
            length -= chunk.Length;
        }
    }

    private static void WriteEntries(string path, List<WriteEntry> entries)
    {
        if (entries.Select(e => e.Name).Distinct(StringComparer.Ordinal).Count() != entries.Count)
            throw new InvalidDataException("Duplicate CAFF entry name.");
        const int key=42;
        using var m=new FileStream(path,FileMode.Create,FileAccess.Write,FileShare.None,65536);
        void Num(ulong value,int n){ulong mask=n==8?((ulong)key<<32)|key:(ulong)key;value^=mask;for(int i=n-1;i>=0;i--)m.WriteByte((byte)(value>>(i*8)));}
        void Str(string s){byte[] b=Encoding.UTF8.GetBytes(s);int n=b.Length;var v=new List<byte>{(byte)(n&127)};while((n>>=7)>0)v.Insert(0,(byte)((n&127)|128));foreach(byte x in v)m.WriteByte((byte)(x^key));foreach(byte x in b)m.WriteByte((byte)(x^key));}
        byte[] header=new byte[54];"CAFF"u8.CopyTo(header);"----"u8.CopyTo(header.AsSpan(7));BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(14),key);header[26]=header[27]=127;m.Write(header);
        Num((ulong)entries.Count,4);
        var offsets = new long[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            Str(entry.Name);Str(entry.Name=="main.xml"?"main_xml":"");
            offsets[i] = m.Position;
            Num(0,8);Num((ulong)checked((int)entry.Size),4);Num(1,1);Num((ulong)entry.Mode,1);m.Write(new byte[8]);
        }
        var buffer = new byte[65536];
        for (int i = 0; i < entries.Count; i++)
        {
            long end = m.Position;
            m.Position = offsets[i];
            Num((ulong)end,8);
            m.Position = end;
            entries[i].WriteData(m, buffer);
        }
        m.WriteByte(98);m.WriteByte(99);
    }
}
