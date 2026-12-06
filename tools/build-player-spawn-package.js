const fs = require('node:fs');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const root = path.resolve(__dirname, '..');
const artifacts = path.join(root, 'artifacts');
const option = process.argv.slice(2);
let requestedOutput = null;
for (let index = 0; index < option.length; index++) {
  if (option[index] === '--output' && option[index + 1]) requestedOutput = option[++index];
  else throw Error('Uso: node .\\tools\\build-player-spawn-package.js [--output artifacts/CAMINHO.package]');
}
const output = requestedOutput ? path.resolve(root, requestedOutput) : path.join(artifacts, 'TS3MultiplayerObservation-v35.package');
if (!output.toLowerCase().endsWith('.package') || !output.startsWith(artifacts + path.sep))
  throw Error('O package de saida deve ficar dentro de artifacts/.');
function run(command, args) {
  const result = spawnSync(command, args, { cwd: root, stdio: 'inherit' });
  if (result.error) throw result.error;
  if (result.status !== 0) throw Error(`Build falhou: ${command} (${result.status})`);
}
run(process.execPath, [path.join(root, 'tools/build-probe.js')]);
run(process.execPath, [path.join(root, 'tools/build-package-helper.js')]);
// The builder refuses an existing output. Preserve every compiled iteration.
fs.mkdirSync(path.dirname(output), {recursive: true});
if (fs.existsSync(output)) fs.renameSync(output, output + '.' + Date.now() + '.bak');
const packageArgs = [
  path.join(root, 'artifacts/TS3MultiplayerObservation.dll'),
  path.join(root, 'probe/TS3MultiplayerObservation.Bootstrap.xml'),
  output,
  'TS3MultiplayerObservation.Bootstrap',
];
run(process.execPath, [path.join(root, 'tools/generate-drive-wheel-clips.js')]);
packageArgs.push(path.join(root, 'tools/assets/drive-wheel-forward.animation'),
  path.join(root, 'tools/assets/drive-wheel-reverse.animation'),
  path.join(root, 'tools/assets/drive-wheel-stop.animation'));
for (const direction of ['forward', 'reverse', 'stop'])
  for (const steer of [-2, -1, 1, 2])
    packageArgs.push(path.join(root, `tools/assets/drive-wheel-${direction}-${steer}.animation`));
if (process.env.TS3_LOCAL_DRIVE_NATIVE_MOTION_TRIAL === '1') {
  run(process.execPath, [path.join(root, 'tools/generate-drive-native-motion-clip.js'), '--write']);
  packageArgs.push(path.join(root, 'tools/assets/drive-native-motion-trial.animation'));
}
const tables = require('./mod-stbl').buildModTables(path.join(artifacts, 'mod-stbl'));
run(path.join(root, 'artifacts/create-probe-package.exe'), [...packageArgs, '--stbl', ...tables]);
require('./embed-nointro').embedNoIntro(output);
run(path.join(root, 'artifacts/create-probe-package.exe'), ['--verify-stbl', output, ...tables]);
console.log(`Pacote de spawn: ${output}`);
