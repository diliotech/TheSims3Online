using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Collections.Generic;
using s3pi.Interfaces;
using s3pi.Package;

class LoadingTextKey : IResourceKey {
    public uint ResourceType { get; set; }
    public uint ResourceGroup { get; set; }
    public ulong Instance { get; set; }
    public bool Equals(IResourceKey x, IResourceKey y) { return x.ResourceType == y.ResourceType && x.ResourceGroup == y.ResourceGroup && x.Instance == y.Instance; }
    public int GetHashCode(IResourceKey value) { return value.ResourceType.GetHashCode() ^ value.ResourceGroup.GetHashCode() ^ value.Instance.GetHashCode(); }
    public bool Equals(IResourceKey other) { return other != null && Equals(this, other); }
    public int CompareTo(IResourceKey other) { int v = ResourceType.CompareTo(other.ResourceType); if (v != 0) return v; v = ResourceGroup.CompareTo(other.ResourceGroup); return v != 0 ? v : Instance.CompareTo(other.Instance); }
}

class CreateLoadingTextPackage {
    const uint StblType = 0x220557DA;
    const ulong EnglishInstance = 0x000F16B00BA8342FUL;
    const ulong CustomEnglishInstance = 0x000F16B000000001UL;

    static ulong Fnv64(string value) {
        ulong hash = 14695981039346656037UL;
        foreach (byte b in Encoding.UTF8.GetBytes(value.ToLowerInvariant())) unchecked {hash = (hash * 1099511628211UL) ^ b;}
        return hash;
    }

    static int Main(string[] args) {
        if (args.Length < 4 || File.Exists(args[3])) {
            Console.Error.WriteLine("Usage: create-loading-text-package.exe S3PE_DIR GAME_ROOT PHRASES.txt NEW.package");
            return 2;
        }
        string library = args[0];
        AppDomain.CurrentDomain.AssemblyResolve += (sender, e) => {
            string file = Path.Combine(library, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        string[] phrases = File.ReadAllLines(args[2], new UTF8Encoding(false));
        if (phrases.Length != 10) throw new Exception("Expected exactly ten loading captions.");
        var replacements = new Dictionary<ulong, string>();
        for (int i = 0; i < phrases.Length; ++i) {
            if (String.IsNullOrWhiteSpace(phrases[i]) || phrases[i].Length > 100 || phrases[i].IndexOfAny(new char[] {'\r', '\n', '\0'}) >= 0)
                throw new Exception("Invalid caption at position " + (i + 1));
            replacements.Add(Fnv64("Ui/Caption/LoadingText:Text" + (i + 1)), phrases[i]);
        }
        string source = Path.Combine(args[1], "GameData/Shared/Packages/DeltaBuild0.package");
        IPackage game = Package.OpenPackage(0, Path.GetFullPath(source), false);
        byte[] original = null;
        try {
            foreach (IResourceIndexEntry entry in game.GetResourceList) {
                if (entry.ResourceType != StblType || entry.ResourceGroup != 0 || entry.Instance != EnglishInstance) continue;
                using (Stream stream = ((Package)game).GetResource(entry))
                using (MemoryStream copy = new MemoryStream()) {stream.CopyTo(copy); original = copy.ToArray();}
                break;
            }
        } finally {Package.ClosePackage(0, game);}
        if (original == null || original.Length < 17 || Encoding.ASCII.GetString(original, 0, 4) != "STBL")
            throw new Exception("Supported English loading string table not found in this game installation.");
        byte[] updated;
        var found = new HashSet<ulong>();
        using (MemoryStream input = new MemoryStream(original))
        using (BinaryReader reader = new BinaryReader(input))
        using (MemoryStream output = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(output)) {
            byte[] header = reader.ReadBytes(17);
            BitConverter.GetBytes((uint)10).CopyTo(header, 7);
            writer.Write(header);
            uint count = BitConverter.ToUInt32(original, 7);
            for (uint i = 0; i < count; ++i) {
                if (input.Position + 12 > input.Length) throw new Exception("Truncated STBL entry.");
                ulong key = reader.ReadUInt64();
                uint length = reader.ReadUInt32();
                if (length > (input.Length - input.Position) / 2) throw new Exception("Invalid STBL string length.");
                byte[] value = reader.ReadBytes(checked((int)length * 2));
                string replacement;
                if (replacements.TryGetValue(key, out replacement)) {
                    if (!found.Add(key)) throw new Exception("Duplicate loading string key.");
                    writer.Write(key);
                    writer.Write((uint)replacement.Length);
                    writer.Write(Encoding.Unicode.GetBytes(replacement));
                    Console.WriteLine("Text{0}: {1:X16} -> {2}", Array.IndexOf(phrases, replacement) + 1, key, replacement);
                }
            }
            updated = output.ToArray();
        }
        if (found.Count != 10) throw new Exception("Only " + found.Count + " of ten loading caption keys were found in the installed game.");
        IPackage package = Package.NewPackage(0);
        var tables = new List<Stream>();
        using (MemoryStream stream = new MemoryStream(updated)) {
            try {
                package.AddResource(new LoadingTextKey {ResourceType = StblType, ResourceGroup = 0, Instance = CustomEnglishInstance}, stream, false);
                for (int i = 4; i < args.Length; i++) {
                    ulong instance = Convert.ToUInt64(Path.GetFileNameWithoutExtension(args[i]), 16);
                    var table = new MemoryStream(File.ReadAllBytes(args[i]));
                    tables.Add(table);
                    package.AddResource(new LoadingTextKey {ResourceType = StblType, ResourceGroup = 0, Instance = instance}, table, false);
                }
                package.SaveAs(Path.GetFullPath(args[3]));
            } finally {
                Package.ClosePackage(0, package);
                foreach (Stream table in tables) table.Dispose();
            }
        }
        Console.WriteLine("Created {0} sparse loading-caption tables.", args.Length - 3);
        return 0;
    }
}
