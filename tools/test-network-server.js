// One focused command covers the server and the failure regressions around it.
const path = require('node:path');
const {spawnSync} = require('node:child_process');
for (const file of ['test-server-sync-recovery.js', 'test-drive-ride-server.js', 'test-recovery-robustness.js',
  'test-action-coordinator-robustness.js', 'test-artifact-store-robustness.js', 'test-recovery-bootstrap.js']) {
  const result = spawnSync(process.execPath, [path.join(__dirname, file)], {stdio: 'inherit', windowsHide: true});
  if (result.error) throw result.error;
  if (result.status !== 0) process.exit(result.status || 1);
}
