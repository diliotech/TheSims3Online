using System;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Reflection;
using s3pi.Interfaces;
using s3pi.Package;
using ScriptResource;

class Key : IResourceKey {
    public uint ResourceType { get; set; }
    public uint ResourceGroup { get; set; }
    public ulong Instance { get; set; }
    public bool Equals(IResourceKey x, IResourceKey y) { return x.ResourceType == y.ResourceType && x.ResourceGroup == y.ResourceGroup && x.Instance == y.Instance; }
    public int GetHashCode(IResourceKey value) { return value.ResourceType.GetHashCode() ^ value.ResourceGroup.GetHashCode() ^ value.Instance.GetHashCode(); }
    public bool Equals(IResourceKey other) { return other != null && Equals(this, other); }
    public int CompareTo(IResourceKey other) { int v = ResourceType.CompareTo(other.ResourceType); if (v != 0) return v; v = ResourceGroup.CompareTo(other.ResourceGroup); return v != 0 ? v : Instance.CompareTo(other.Instance); }
}
class CreateProbePackage {
    static ulong Fnv64(string name) {
        ulong hash = 14695981039346656037UL;
        foreach (byte b in System.Text.Encoding.UTF8.GetBytes(name.ToLowerInvariant())) { unchecked { hash *= 1099511628211UL; hash ^= b; } }
        return hash;
    }
    static int Main(string[] args) {
        AppDomain.CurrentDomain.AssemblyResolve += (sender, e) => {
            string directory = Environment.GetEnvironmentVariable("TS3_S3PE_DIR") ?? @"C:\Program Files\s3pe";
            string file = Path.Combine(directory, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        if (args.Length > 2 && args[0] == "--verify-stbl") {
            VerifyTables(args[1], args.Skip(2).ToArray());
            return 0;
        }
        int tableStart = Array.IndexOf(args, "--stbl");
        return tableStart < 0 ? Build(args, new string[0]) :
            Build(args.Take(tableStart).ToArray(), args.Skip(tableStart + 1).ToArray());
    }
    const uint StblType = 0x220557DA;
    static ulong TableInstance(string file) {
        return UInt64.Parse(Path.GetFileNameWithoutExtension(file), NumberStyles.HexNumber);
    }
    static void VerifyTables(string path, string[] tables) {
        IPackage package = Package.OpenPackage(0, Path.GetFullPath(path), false);
        try {
            var entries = package.GetResourceList.Where(entry => entry.ResourceType == StblType).ToArray();
            if (entries.Length != tables.Length) throw new InvalidDataException("Unexpected number of STBL resources.");
            foreach (string table in tables) {
                var entry = entries.Single(item => item.ResourceGroup == 0 && item.Instance == TableInstance(table));
                using (Stream input = ((Package)package).GetResource(entry))
                using (MemoryStream bytes = new MemoryStream()) {
                    input.CopyTo(bytes);
                    if (!bytes.ToArray().SequenceEqual(File.ReadAllBytes(table)))
                        throw new InvalidDataException("Packaged STBL differs from source: " + table);
                }
            }
        } finally { Package.ClosePackage(0, package); }
        Console.WriteLine("Verified {0} STBL resources.", tables.Length);
    }
    static int Build(string[] args, string[] tables) {
        if ((args.Length != 3 && args.Length != 4 && args.Length < 7) || File.Exists(args[2])) { Console.Error.WriteLine("Expected DLL XML NEW_PACKAGE [TYPE_NAME [WHEEL_FORWARD WHEEL_REVERSE WHEEL_STOP [EXTRA_CLIPS...]]]"); return 2; }
        string typeName = args.Length >= 4 ? args[3] : "TS3MultiplayerObservation.Bootstrap";
        ulong instance = Fnv64(typeName);
        IPackage package = Package.NewPackage(0);
        try {
            ScriptResource.ScriptResource script = new ScriptResource.ScriptResource(0, null);
            NameMapResource.NameMapResource names = new NameMapResource.NameMapResource(0, null);
            names.Add(instance, typeName);
            using (BinaryReader reader = new BinaryReader(File.OpenRead(args[0])))
            using (Stream xml = File.OpenRead(args[1])) {
                script.Assembly = reader;
                package.AddResource(new Key { ResourceType = 0x073FAA07, ResourceGroup = 0, Instance = instance }, script.Stream, false);
                package.AddResource(new Key { ResourceType = 0x0333406C, ResourceGroup = 0, Instance = instance }, xml, false);
                Stream forward = null, reverse = null, stop = null;
                var extraStreams = new System.Collections.Generic.List<Stream>();
                try {
                    if (args.Length >= 7) {
                        forward = File.OpenRead(args[4]);
                        reverse = File.OpenRead(args[5]);
                        stop = File.OpenRead(args[6]);
                        package.AddResource(new Key { ResourceType = 0x6B20C4F3, ResourceGroup = 0, Instance = 0x623A11A8B33A4480UL }, forward, false);
                        package.AddResource(new Key { ResourceType = 0x6B20C4F3, ResourceGroup = 0, Instance = 0x5ED8FFDF6D4B52D5UL }, reverse, false);
                        package.AddResource(new Key { ResourceType = 0x6B20C4F3, ResourceGroup = 0, Instance = 0x0E0D1AC2E182CD01UL }, stop, false);
                    }
                    for (int index = 7; index < args.Length; index++) {
                        string name = Path.GetFileNameWithoutExtension(args[index]);
                        ulong clipId;
                        if (name == "drive-native-motion-trial") clipId = 0x7FA6A92A0FD45819UL;
                        else {
                            var match = System.Text.RegularExpressions.Regex.Match(name,
                                @"^drive-wheel-(forward|reverse|stop)-(-?[12])$");
                            if (!match.Success) throw new InvalidDataException("Unknown animation " + name);
                            clipId = Fnv64("o_codexDriveWheel_" + match.Groups[1].Value + "_" + match.Groups[2].Value)
                                & 0x7FFFFFFFFFFFFFFFUL;
                        }
                        Stream data = File.OpenRead(args[index]);
                        extraStreams.Add(data);
                        package.AddResource(new Key { ResourceType = 0x6B20C4F3, ResourceGroup = 0,
                            Instance = clipId }, data, false);
                    }
                    package.AddResource(new Key { ResourceType = 0x0166038C, ResourceGroup = 0, Instance = 0 }, names.Stream, false);
                    foreach (string table in tables) {
                        var data = new MemoryStream(File.ReadAllBytes(table));
                        extraStreams.Add(data);
                        package.AddResource(new Key { ResourceType = StblType, ResourceGroup = 0, Instance = TableInstance(table) }, data, false);
                    }
                    package.SaveAs(Path.GetFullPath(args[2]));
                } finally {
                    foreach (Stream data in extraStreams) data.Dispose();
                    if (forward != null) forward.Dispose();
                    if (reverse != null) reverse.Dispose();
                    if (stop != null) stop.Dispose();
                }
            }
        } finally { Package.ClosePackage(0, package); }
        Console.WriteLine("PACKAGE criado instance={0:X16}", instance);
        return 0;
    }
}
