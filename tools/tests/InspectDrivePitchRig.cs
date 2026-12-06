using System;
using System.IO;
using System.Reflection;
using s3pi.Interfaces;
using s3pi.Package;
using NameMapResource;
using RigResource;

// Read-only QA: inspect the installed base-game car skeletons and their bind poses.
class InspectDrivePitchRig
{
    static void Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (sender, eventArgs) =>
        {
            string dll = Path.Combine(@"C:\Program Files\s3pe", new AssemblyName(eventArgs.Name).Name + ".dll");
            return File.Exists(dll) ? Assembly.LoadFrom(dll) : null;
        };
        foreach (string packagePath in args)
            InspectPackage(packagePath);
    }

    static void InspectPackage(string packagePath)
    {
        Console.WriteLine("PACKAGE " + packagePath);
        IPackage package = Package.OpenPackage(0, Path.GetFullPath(packagePath), false);
        try
        {
            foreach (IResourceIndexEntry candidate in package.GetResourceList)
                if (candidate.Instance == 0xEA7FE395UL || candidate.Instance == 0xE9ADC637UL ||
                    candidate.Instance == 0xE9ADC634UL)
                    Console.WriteLine("MESH-CANDIDATE instance=" + candidate.Instance.ToString("X16") +
                        " type=" + candidate.ResourceType.ToString("X8") +
                        " group=" + candidate.ResourceGroup.ToString("X8") + " size=" + candidate.Memsize);
            foreach (IResourceIndexEntry entry in package.GetResourceList)
            {
                if (entry.ResourceType != 0x0166038C) continue;
                using (Stream stream = ((Package)package).GetResource(entry))
                {
                    NameMapResource.NameMapResource names = new NameMapResource.NameMapResource(0, stream);
                    foreach (ulong key in names.Keys)
                    {
                        string name = names[key];
                        if (!String.Equals(name, "carSedan", StringComparison.OrdinalIgnoreCase) &&
                            name.IndexOf("carNormal", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        Console.WriteLine("NAME " + name + " key=" + key.ToString("X16"));
                        foreach (IResourceIndexEntry candidate in package.GetResourceList)
                            if (candidate.Instance == key)
                                Console.WriteLine("RESOURCE " + name + " type=" + candidate.ResourceType.ToString("X8") +
                                    " group=" + candidate.ResourceGroup.ToString("X8") + " size=" + candidate.Memsize);
                        foreach (IResourceIndexEntry rigEntry in package.GetResourceList)
                        {
                            if (rigEntry.ResourceType != 0x8EAF13DE || rigEntry.Instance != key) continue;
                            using (Stream rigStream = ((Package)package).GetResource(rigEntry))
                            {
                                RigResource.RigResource rig = new RigResource.RigResource(0, rigStream);
                                if (rig.Bones == null)
                                {
                                    Console.WriteLine("RIG " + name + " instance=" + key.ToString("X16") +
                                        " has no decoded Bones; major=" + rig.Major + " minor=" + rig.Minor);
                                    continue;
                                }
                                Console.WriteLine("RIG " + name + " instance=" + key.ToString("X16") +
                                    " skeleton=" + rig.SkeletonName + " bones=" + rig.Bones.Count);
                                for (int i = 0; i < rig.Bones.Count; i++)
                                {
                                    RigResource.RigResource.Bone bone = rig.Bones[i];
                                    Console.WriteLine(i + " parent=" + bone.ParentBoneIndex +
                                        " name=" + bone.Name + " position=" + Flat(bone.Position) +
                                        " orientation=" + Flat(bone.Orientation) + " scale=" + Flat(bone.Scaling));
                                }
                            }
                        }
                    }
                }
            }
        }
        finally { Package.ClosePackage(0, package); }
    }

    static string Flat(object value)
    {
        return value == null ? "null" : value.ToString().Replace("\r", " ").Replace("\n", " ");
    }
}
