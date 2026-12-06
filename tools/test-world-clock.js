const fs = require('node:fs');
const path = require('node:path');
const {spawnSync} = require('node:child_process');
const root = path.resolve(__dirname, '..');
const output = path.join(root, 'artifacts/WorldClockHarness.exe');
const result = spawnSync('C:/Windows/Microsoft.NET/Framework/v4.0.30319/csc.exe', ['/nologo', '/define:NATIVE_BUY_TRIAL', '/out:' + output,
  path.join(root, 'tools/tests/WorldClockHarness.cs'), path.join(root, 'probe/SessionClock.cs')], {stdio: 'inherit'});
if (result.error) throw result.error;
if (result.status !== 0) process.exit(result.status || 1);
const test = spawnSync(output, [], {stdio: 'inherit'});
if (test.error) throw test.error;
if (test.status === 0) fs.unlinkSync(output);
process.exit(test.status || 0);
