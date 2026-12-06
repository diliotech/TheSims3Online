// Embed the explicitly requested data-only NoIntroMaxis video replacements in
// the trusted MP package. Runtime profiles still load exactly one package.
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const {spawnSync} = require('node:child_process');
const root = path.resolve(__dirname, '..');
const canonicalAsset = path.join(root, 'probe', 'resources', 'NoIntroMaxis.package');
const sourceSha256 = 'f640358b905870a85e4eb7a02179efe70bcc82a845887f659df1556f7fa7e645';
const directory = path.join(root, 'artifacts', 'no-intro');
const hash = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
function verifyNoIntroAsset(filename = canonicalAsset) {
  const info = fs.lstatSync(filename);
  if (!info.isFile() || info.isSymbolicLink() || info.size !== 1630 || hash(fs.readFileSync(filename)) !== sourceSha256)
    throw Error('NoIntroMaxis asset differs from the reviewed data-only package');
  return true;
}
function run(command, args) {
  const result = spawnSync(command, args, {cwd: root, encoding: 'utf8', windowsHide: true, maxBuffer: 4 * 1024 * 1024});
  if (result.error || result.status !== 0) throw result.error || Error((result.stdout || '') + (result.stderr || ''));
  return result.stdout;
}
function buildHelper() {
  fs.mkdirSync(directory, {recursive: true});
  const source = path.join(directory, 'EmbedNoIntro.cs');
  const executable = path.join(directory, 'EmbedNoIntro.exe');
  fs.writeFileSync(source, String.raw`using System;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;
using s3pi.Interfaces;
using s3pi.Package;
class ResourceKey : IResourceKey {
    public uint ResourceType { get; set; }
    public uint ResourceGroup { get; set; }
    public ulong Instance { get; set; }
    public bool Equals(IResourceKey a, IResourceKey b) { return a.ResourceType==b.ResourceType && a.ResourceGroup==b.ResourceGroup && a.Instance==b.Instance; }
    public int GetHashCode(IResourceKey value) { return value.ResourceType.GetHashCode() ^ value.ResourceGroup.GetHashCode() ^ value.Instance.GetHashCode(); }
    public bool Equals(IResourceKey other) { return other!=null && Equals(this,other); }
    public int CompareTo(IResourceKey other) { int n=ResourceType.CompareTo(other.ResourceType); if(n!=0)return n; n=ResourceGroup.CompareTo(other.ResourceGroup); return n!=0?n:Instance.CompareTo(other.Instance); }
}
class EmbedNoIntro {
    const uint VideoType=0xB1CC1AF6, NameMapType=0x0166038C;
    static string Key(IResourceKey value) { return String.Format("{0:X8}-{1:X8}-{2:X16}", value.ResourceType,value.ResourceGroup,value.Instance); }
    static byte[] Bytes(IPackage package,IResourceIndexEntry entry) {
        using(Stream input=((Package)package).GetResource(entry)) using(MemoryStream output=new MemoryStream()) { input.CopyTo(output); return output.ToArray(); }
    }
    static string Digest(byte[] value) { using(SHA256 sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(value)).Replace("-",""); }
    static Dictionary<string,string> Inventory(IPackage package) {
        Dictionary<string,string> result=new Dictionary<string,string>();
        foreach(IResourceIndexEntry entry in package.GetResourceList) {
            string key=Key(entry); if(result.ContainsKey(key))throw new Exception("Duplicate resource: "+key);
            result.Add(key,Digest(Bytes(package,entry)));
        }
        return result;
    }
    static int Main(string[] args) {
        AppDomain.CurrentDomain.AssemblyResolve += (sender,e) => { string d=Environment.GetEnvironmentVariable("TS3_S3PE_DIR") ?? @"C:\Program Files\s3pe"; string p=Path.Combine(d,new AssemblyName(e.Name).Name+".dll"); return File.Exists(p)?Assembly.LoadFrom(p):null; };
        try { return Merge(args); } catch(Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }
    static int Merge(string[] args) {
        bool verify = args.Length == 2;
        if(!verify && (args.Length!=3 || File.Exists(args[2])))throw new Exception("Expected SOURCE INPUT [NEW_OUTPUT]");
        IPackage source=Package.OpenPackage(0,Path.GetFullPath(args[0]),false);
        IPackage target=null;
        Dictionary<string,string> before=null, videos=new Dictionary<string,string>();
        int added=0, names=0; List<MemoryStream> addedStreams=new List<MemoryStream>();
        try {
            target=Package.OpenPackage(0,Path.GetFullPath(args[1]),false);
            before=Inventory(target);
            foreach(IResourceIndexEntry entry in source.GetResourceList) {
                if(entry.ResourceType==NameMapType) { ++names; continue; }
                if(entry.ResourceType!=VideoType || entry.ResourceGroup!=0 || entry.Memsize!=72)
                    throw new Exception("NoIntro source contains an unreviewed resource: "+Key(entry));
                byte[] bytes=Bytes(source,entry); string key=Key(entry), digest=Digest(bytes);
                if(bytes.Length!=72 || videos.ContainsKey(key))throw new Exception("Invalid NoIntro replacement");
                videos.Add(key,digest);
                string existing;
                if(before.TryGetValue(key,out existing)) { if(existing!=digest)throw new Exception("Conflicting existing video resource: "+key); continue; }
                if(verify)throw new Exception("Missing NoIntroMaxis video: "+key);
                MemoryStream input=new MemoryStream(bytes); addedStreams.Add(input);
                target.AddResource(new ResourceKey{ResourceType=entry.ResourceType,ResourceGroup=entry.ResourceGroup,Instance=entry.Instance},input,false);
                ++added;
            }
            if(videos.Count!=14 || names!=1)throw new Exception("Unexpected NoIntro inventory");
            if(verify)return 0;
            target.SaveAs(Path.GetFullPath(args[2]));
        } finally {
            if(target!=null)Package.ClosePackage(0,target); Package.ClosePackage(0,source);
            foreach(MemoryStream stream in addedStreams)stream.Dispose();
        }
        IPackage output=Package.OpenPackage(0,Path.GetFullPath(args[2]),false);
        int total=0;
        try {
            Dictionary<string,string> after=Inventory(output); total=after.Count;
            foreach(KeyValuePair<string,string> entry in before)
                if(!after.ContainsKey(entry.Key)||after[entry.Key]!=entry.Value)throw new Exception("Existing resource changed: "+entry.Key);
            foreach(KeyValuePair<string,string> entry in videos)
                if(!after.ContainsKey(entry.Key)||after[entry.Key]!=entry.Value)throw new Exception("NoIntro replacement verification failed");
            if(after.Count!=before.Count+added)throw new Exception("Unexpected output resource count");
        } finally { Package.ClosePackage(0,output); }
        Console.WriteLine("{\"videoCount\":"+videos.Count+",\"added\":"+added+",\"preserved\":"+before.Count+",\"total\":"+total+",\"dataOnly\":true}");
        return 0;
    }
}
`, 'utf8');
  const s3pe = process.env.TS3_S3PE_DIR || 'C:/Program Files/s3pe';
  run('C:/Windows/Microsoft.NET/Framework/v4.0.30319/csc.exe', ['/nologo', '/target:exe', '/platform:x86',
    '/out:' + executable, '/reference:' + path.join(s3pe, 's3pi.Package.dll'),
    '/reference:' + path.join(s3pe, 's3pi.Interfaces.dll'), source]);
  return executable;
}
function embedNoIntro(packagePath) {
  verifyNoIntroAsset();
  packagePath = path.resolve(packagePath);
  const relative = path.relative(path.join(root, 'artifacts'), packagePath);
  if (path.isAbsolute(relative) || relative === '..' || relative.startsWith('..' + path.sep) ||
      path.extname(packagePath).toLowerCase() !== '.package') throw Error('NoIntro embedding is restricted to build artifacts');
  const info = fs.lstatSync(packagePath);
  if (!info.isFile() || info.isSymbolicLink()) throw Error('Invalid multiplayer package');
  const before = hash(fs.readFileSync(packagePath));
  const temporary = packagePath + '.nointro-' + crypto.randomUUID() + '.package';
  const result = JSON.parse(run(buildHelper(), [canonicalAsset, packagePath, temporary]).trim());
  if (hash(fs.readFileSync(packagePath)) !== before) throw Error('Multiplayer package changed during NoIntro merge');
  const after = hash(fs.readFileSync(temporary));
  const backup = packagePath + '.before-nointro.' + Date.now() + '.bak';
  fs.renameSync(packagePath, backup);
  try { fs.renameSync(temporary, packagePath); }
  catch (error) { if (!fs.existsSync(packagePath)) fs.renameSync(backup, packagePath); throw error; }
  const receipt = {sourceSha256, packagePath, beforeSha256: before, sha256: after, backup, ...result,
    scope: 'Fourteen reviewed video resources only; the MP script/XML/name-map and all other original resources remain byte-identical.'};
  fs.writeFileSync(path.join(directory, 'last-build.json'), JSON.stringify(receipt, null, 2) + '\n');
  return receipt;
}
if (require.main === module) {
  if (process.argv.length !== 3) throw Error('Usage: node tools/embed-nointro.js artifacts/package.package');
  console.log(JSON.stringify(embedNoIntro(process.argv[2]), null, 2));
}
function verifyEmbeddedNoIntro(file) {
  verifyNoIntroAsset();
  run(buildHelper(), [canonicalAsset, path.resolve(file)]);
}
module.exports = {embedNoIntro, verifyNoIntroAsset, verifyEmbeddedNoIntro};
