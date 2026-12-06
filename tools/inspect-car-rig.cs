using System;
using System.IO;
using System.Reflection;
using s3pi.Interfaces;
using s3pi.Package;
using NameMapResource;

class InspectCarRig {
    static void Main(string[] args) {
        AppDomain.CurrentDomain.AssemblyResolve += (sender, e) => {
            string file = Path.Combine(@"C:\Program Files\s3pe", new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        foreach (string file in args) Inspect(file);
    }
    static void Inspect(string file) {
        Console.WriteLine("PACKAGE " + Path.GetFileName(file));
        IPackage package = Package.OpenPackage(0, Path.GetFullPath(file), false);
        try {
            foreach (IResourceIndexEntry entry in package.GetResourceList) {
                if (entry.ResourceType == 0x8EAF13DE && entry.Instance == 0x5EBF5C93ADFA462AUL) {
                    using (Stream stream = ((Package)package).GetResource(entry)) {
                        string output = Path.Combine("artifacts", "rig-investigation");
                        Directory.CreateDirectory(output);
                        string target = Path.Combine(output, Path.GetFileNameWithoutExtension(file) + "-carSedan.grannyrig");
                        using (FileStream saved = File.Create(target)) stream.CopyTo(saved);
                        Console.WriteLine("RIG " + entry.ResourceType.ToString("X8") + "-" +
                            entry.ResourceGroup.ToString("X8") + "-" + entry.Instance.ToString("X16") +
                            " saved=" + target + " size=" + entry.Memsize);
                    }
                }
                if (entry.ResourceType != 0x0166038C) continue;
                using (Stream stream = ((Package)package).GetResource(entry)) {
                    var names = new NameMapResource.NameMapResource(0, stream);
                    foreach (ulong key in names.Keys) {
                        string name = names[key];
                        if (name.IndexOf("carsedan", StringComparison.OrdinalIgnoreCase) < 0 &&
                            name.IndexOf("wheelRotate", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        Console.WriteLine("NMAP " + key.ToString("X16") + " " + name);
                        foreach (IResourceIndexEntry candidate in package.GetResourceList)
                            if (candidate.Instance == key)
                                Console.WriteLine("RESOURCE " + candidate.ResourceType.ToString("X8") + "-" +
                                    candidate.ResourceGroup.ToString("X8") + "-" + candidate.Instance.ToString("X16") +
                                    " size=" + candidate.Memsize);
                    }
                }
            }
        } finally { Package.ClosePackage(0, package); }
    }
}
