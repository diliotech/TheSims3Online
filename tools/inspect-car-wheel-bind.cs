using System;
using System.IO;
using System.Reflection;
using RigResource;

class InspectCarWheelBind
{
    static void Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (sender, eventArgs) =>
        {
            string file = Path.Combine(@"C:\Program Files\s3pe", new AssemblyName(eventArgs.Name).Name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        Inspect(args);
    }

    static void Inspect(string[] args)
    {
        foreach (string file in args)
        {
            using (Stream input = File.OpenRead(file))
            {
                RigResource.RigResource rig = new RigResource.RigResource(0, input);
                Console.WriteLine("RIG " + file + " skeleton=" + rig.SkeletonName + " bones=" + rig.Bones.Count);
                for (int i = 0; i < rig.Bones.Count; i++)
                {
                    RigResource.RigResource.Bone bone = rig.Bones[i];
                    if (bone.Name.IndexOf("wheel", StringComparison.OrdinalIgnoreCase) < 0 &&
                        bone.Name.IndexOf("transformBone", StringComparison.OrdinalIgnoreCase) < 0 &&
                        bone.Name.IndexOf("offsetBone", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    Console.WriteLine(i + " parent=" + bone.ParentBoneIndex + " name=" + bone.Name +
                        " position=" + bone.Position + " orientation=" + bone.Orientation + " scale=" + bone.Scaling);
                }
            }
        }
    }
}
