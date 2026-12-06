const fs = require('node:fs');
const path = require('node:path');
const {spawnSync} = require('node:child_process');

const root = path.resolve(__dirname, '..');
const s3pe = 'C:/Program Files/s3pe';
const compiler = 'C:/Windows/Microsoft.NET/Framework/v4.0.30319/csc.exe';
const helper = path.join(root, 'artifacts/extraction-bin/extract-s3sa.exe');
const source = path.join(root, 'artifacts/references/QuackGames_ThirdPerson');
const output = path.join(source, 'assemblies');

function run(command, args) {
  const result = spawnSync(command, args, {cwd: root, encoding: 'utf8'});
  if (result.stdout) process.stdout.write(result.stdout);
  if (result.stderr) process.stderr.write(result.stderr);
  if (result.error) throw result.error;
  if (result.status !== 0) throw Error(`${path.basename(command)} failed (${result.status})`);
}

for (const file of [compiler, 's3pi.Interfaces.dll', 's3pi.Package.dll'].map(item =>
  item.endsWith('.dll') ? path.join(s3pe, item) : item))
  if (!fs.existsSync(file)) throw Error(`Missing dependency: ${file}`);
fs.mkdirSync(path.dirname(helper), {recursive: true});
fs.mkdirSync(output, {recursive: true});
run(compiler, ['/nologo', '/target:exe', '/platform:x86', '/out:' + helper,
  ...['s3pi.Interfaces.dll', 's3pi.Package.dll'].map(name => '/reference:' + path.join(s3pe, name)),
  path.join(root, 'tools/extract-s3sa.cs')]);
if (!fs.readdirSync(output).some(name => name.endsWith('.s3sa')))
  for (const name of ['QuackGames_ThirdPerson.package', 'QuackGames_ThirdPerson_Jazz.package'])
    run(helper, [path.join(source, name), output]);
for (const name of fs.readdirSync(output).filter(name => name.endsWith('.s3sa'))) {
  const bytes = fs.readFileSync(path.join(output, name));
  let offset = -1;
  for (let index = 0; index + 0x40 < bytes.length; ++index) {
    if (bytes[index] !== 0x4d || bytes[index + 1] !== 0x5a) continue;
    const pe = index + bytes.readUInt32LE(index + 0x3c);
    if (pe + 4 <= bytes.length && bytes.toString('ascii', pe, pe + 4) === 'PE\0\0') {
      offset = index; break;
    }
  }
  if (offset < 0) throw Error(`No PE assembly found in ${name}`);
  const dll = path.join(output, name.replace(/\.s3sa$/, '.dll'));
  fs.writeFileSync(dll, bytes.subarray(offset));
  console.log(`${path.basename(dll)} extracted at S3SA offset ${offset}`);
}
