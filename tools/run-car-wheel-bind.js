const { spawnSync } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');
const root = path.resolve(__dirname, '..');
const output = path.join(root, 'artifacts', 'InspectCarWheelBind.exe');
const compiler = 'C:\\Windows\\Microsoft.NET\\Framework\\v4.0.30319\\csc.exe';
const sources = [path.join(root, 'tools', 'inspect-car-wheel-bind.cs')];
const refs = ['System.Custom.dll', 's3pi.Interfaces.dll', 's3pi.RigResource.dll'].map(file =>
  '/reference:' + path.join('C:\\Program Files\\s3pe', file));
const build = spawnSync(compiler, ['/nologo', '/out:' + output, ...refs, ...sources], { stdio: 'inherit' });
if (build.error) throw build.error;
if (build.status !== 0) process.exit(build.status || 1);
const files = process.argv.length > 2 ? process.argv.slice(2).map(file => path.resolve(file)) : [
  path.join(root, 'artifacts', 'rig-investigation', 'DeltaBuild0-carSedan.grannyrig')];
const inspect = spawnSync(output, files, { stdio: 'inherit' });
if (inspect.error) throw inspect.error;
if (inspect.status === 0) fs.unlinkSync(output);
process.exit(inspect.status || 0);
