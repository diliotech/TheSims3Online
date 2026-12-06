using System;
using System.IO;
using System.Reflection;
using s3pi.Interfaces;
using s3pi.Package;

class InspectDriveWheelPackage
{
    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (sender, eventArgs) =>
        {
            string file = Path.Combine(@"C:\Program Files\s3pe", new AssemblyName(eventArgs.Name).Name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        try { return Inspect(args); }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    static int Inspect(string[] args)
    {
        if (args.Length < 4) throw new ArgumentException("Expected PACKAGE and wheel CLIP files");
        ulong[] ids = new ulong[args.Length - 1];
        ids[0] = 0x623A11A8B33A4480UL;
        ids[1] = 0x5ED8FFDF6D4B52D5UL;
        ids[2] = 0x0E0D1AC2E182CD01UL;
        for (int i = 3; i < ids.Length; i++)
        {
            string file = Path.GetFileNameWithoutExtension(args[i + 1]);
            if (file == "drive-native-motion-trial") { ids[i] = 0x7FA6A92A0FD45819UL; continue; }
            var match = System.Text.RegularExpressions.Regex.Match(file, @"^drive-wheel-(forward|reverse|stop)-(-?[12])$");
            if (!match.Success) throw new ArgumentException("Unknown CLIP " + file);
            string name = "o_codexdrivewheel_" + match.Groups[1].Value + "_" + match.Groups[2].Value;
            ulong hash = 14695981039346656037UL;
            foreach (char c in name) unchecked { hash = (hash * 1099511628211UL) ^ c; }
            ids[i] = hash & 0x7FFFFFFFFFFFFFFFUL;
        }
        IPackage package = Package.OpenPackage(0, Path.GetFullPath(args[0]), false);
        try
        {
            int mismatches = 0;
            for (int i = 0; i < ids.Length; ++i)
            {
                IResourceIndexEntry found = null;
                foreach (IResourceIndexEntry entry in package.GetResourceList)
                {
                    if (entry.ResourceType == 0x6B20C4F3 && entry.ResourceGroup == 0 && entry.Instance == ids[i])
                    {
                        if (found != null) throw new Exception("Duplicate wheel CLIP " + ids[i].ToString("X16"));
                        found = entry;
                    }
                }
                if (found == null) throw new Exception("Missing wheel CLIP " + ids[i].ToString("X16"));
                byte[] expected = File.ReadAllBytes(args[i + 1]);
                using (Stream stream = ((Package)package).GetResource(found))
                using (MemoryStream memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    byte[] actual = memory.ToArray();
                    int firstDifference = actual.Length == expected.Length ? -1 : Math.Min(actual.Length, expected.Length);
                    if (firstDifference < 0)
                        for (int n = 0; n < expected.Length; n++)
                            if (actual[n] != expected[n]) { firstDifference = n; break; }
                    if (firstDifference >= 0)
                    {
                        ++mismatches;
                        Console.WriteLine("STALE " + ids[i].ToString("X16") + " firstDifference=" + firstDifference +
                            " packageBytes=" + actual.Length + " currentBytes=" + expected.Length);
                    }
                    else Console.WriteLine("MATCH " + ids[i].ToString("X16") + " bytes=" + expected.Length);
                }
            }
            return mismatches == 0 ? 0 : 1;
        }
        finally { Package.ClosePackage(0, package); }
    }
}
