using System;
using System.Reflection;
class InspectS3piRigApi {
    static void Main() {
        AppDomain.CurrentDomain.AssemblyResolve += (sender, e) => {
            string file = System.IO.Path.Combine(@"C:\Program Files\s3pe", new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        Assembly assembly = Assembly.LoadFrom(@"C:\Program Files\s3pe\s3pi.RigResource.dll");
        foreach (Type type in assembly.GetExportedTypes()) {
            Console.WriteLine(type.FullName);
            foreach (ConstructorInfo constructor in type.GetConstructors()) Console.WriteLine("  " + constructor);
            foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("  " + property);
        }
    }
}
