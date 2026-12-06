const {spawnSync} = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');

const root = path.resolve(__dirname, '..');
const output = path.join(root, 'artifacts', 'DriveCollisionGeometryHarness.exe');
const compiler = 'C:\\Windows\\Microsoft.NET\\Framework\\v4.0.30319\\csc.exe';
const sources = [
  path.join(root, 'probe', 'DriveCollisionGeometry.cs'),
  path.join(root, 'tools', 'tests', 'DriveCollisionGeometryHarness.cs'),
];
const build = spawnSync(compiler, ['/nologo', '/out:' + output, ...sources], {stdio: 'inherit'});
if (build.error) throw build.error;
if (build.status !== 0) process.exit(build.status || 1);
const test = spawnSync(output, [], {stdio: 'inherit'});
if (test.error) throw test.error;
if (test.status === 0) fs.unlinkSync(output);
process.exit(test.status || 0);
