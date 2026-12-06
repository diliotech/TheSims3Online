const fs = require('node:fs');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const root = path.resolve(__dirname, '..');
const output = path.join(root, 'artifacts', 'player-presentation-validation');
fs.mkdirSync(output, { recursive: true });
const compiler = 'C:/Windows/Microsoft.NET/Framework/v4.0.30319/csc.exe';
const result = spawnSync(process.execPath, [path.join(root, 'tools', 'build-probe.js')], { cwd: root, stdio: 'inherit' });
if (result.error) throw result.error;
if (result.status !== 0) process.exit(result.status ?? 1);
console.log('All current production C# sources, including presentation policy, compile against the extracted TS3 assemblies.');
const harness = path.join(output, 'PlayerPresentationHarness.exe');
const compiled = spawnSync(compiler, ['/nologo', '/target:exe', '/platform:x86', `/out:${harness}`,
  path.join(root, 'probe', 'PlayerPresentationPolicy.cs'), path.join(root, 'tools', 'player-presentation-harness.cs')], { cwd: root, stdio: 'inherit' });
if (compiled.error) throw compiled.error;
if (compiled.status !== 0) process.exit(compiled.status ?? 1);
const tested = spawnSync(harness, [], { cwd: root, stdio: 'inherit' });
if (tested.error) throw tested.error;
process.exit(tested.status ?? 1);
