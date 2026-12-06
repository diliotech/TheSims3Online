const path = require('node:path');
const { spawnSync } = require('node:child_process');
const result = spawnSync(process.execPath, [path.join(__dirname, 'build-probe.js')], {
  cwd: path.resolve(__dirname, '..'),
  env: { ...process.env, TS3_LOCAL_DRIVE_WHEEL_TRIAL: '1' },
  stdio: 'inherit',
});
if (result.error) throw result.error;
process.exit(result.status === null ? 1 : result.status);
