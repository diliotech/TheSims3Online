const { spawnSync } = require('node:child_process');
const path = require('node:path');
const fs = require('node:fs');
const {writeTables} = require('./mod-stbl');
const refs = ['artifacts/simcore/28EE9D383A73463E.dll', 'artifacts/simcore/342EE04373CF1E1C.dll', 'artifacts/scripts/C356DF69B70ADD42.dll', 'artifacts/scripts/78CF6CF5304D0C4F.dll', 'artifacts/gameplay/03D6C8D903CE868C.dll', 'artifacts/gameplay/F7C3ADE896D4E765.dll'];
const args = ['/nologo', '/target:library', '/platform:x86', '/nostdlib+', '/noconfig', '/out:' + path.resolve('artifacts/TS3TutorialCheck.dll'), ...refs.map(x => '/reference:' + path.resolve(x)), path.resolve('probe/TutorialCheck.cs')];
const r = spawnSync('C:\\Windows\\Microsoft.NET\\Framework\\v4.0.30319\\csc.exe', args, {stdio:'inherit'});
if (r.error) throw r.error;
if (r.status !== 0) process.exit(r.status ?? 1);

function run(command, args) {
  const result = spawnSync(command, args, {stdio: 'inherit'});
  if (result.error) throw result.error;
  if (result.status !== 0) process.exit(result.status ?? 1);
}
const output = path.resolve('artifacts/TS3TutorialCheck.package');
const xml = path.resolve('artifacts/TS3TutorialCheck.xml');
const temporary = path.resolve('artifacts/TS3TutorialCheck-' + process.pid + '.package');
const tables = writeTables(path.resolve('artifacts/tutorial-stbl'), 'TS3TutorialCheck/Strings',
  require('../probe/resources/tutorial-strings.json'));
fs.writeFileSync(xml, '<?xml version="1.0" encoding="utf-8"?>\n<base><Current_Tuning><kInstantiator value="True" /></Current_Tuning></base>\n');
run(process.execPath, [path.join(__dirname, 'build-package-helper.js')]);
const builder = path.resolve('artifacts/create-probe-package.exe');
run(builder, [path.resolve('artifacts/TS3TutorialCheck.dll'), xml, temporary,
  'TS3TutorialCheck.Bootstrap', '--stbl', ...tables]);
run(builder, ['--verify-stbl', temporary, ...tables]);
if (fs.existsSync(output)) fs.renameSync(output, output + '.' + Date.now() + '.bak');
fs.renameSync(temporary, output);
