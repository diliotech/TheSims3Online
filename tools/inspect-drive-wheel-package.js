const path = require('node:path');
const { spawnSync } = require('node:child_process');
const root = path.resolve(__dirname, '..');
const packagePath = process.argv[2] ? path.resolve(process.argv[2]) : path.join(root, 'artifacts/TS3MultiplayerObservation-v35.package');
const output = path.join(root, 'artifacts/InspectDriveWheelPackage.exe');
const s3pe = 'C:\\Program Files\\s3pe';
function run(command, args) {
  const result = spawnSync(command, args, { cwd: root, stdio: 'inherit' });
  if (result.error) throw result.error;
  if (result.status !== 0) process.exit(result.status || 1);
}
run('C:\\Windows\\Microsoft.NET\\Framework\\v4.0.30319\\csc.exe', [
  '/nologo', '/out:' + output,
  '/reference:' + path.join(s3pe, 's3pi.Interfaces.dll'),
  '/reference:' + path.join(s3pe, 's3pi.Package.dll'),
  path.join(root, 'tools/inspect-drive-wheel-package.cs'),
]);
const expectedAssets = ['forward', 'reverse', 'stop']
  .map(direction => path.join(root, `tools/assets/drive-wheel-${direction}.animation`));
for (const direction of ['forward', 'reverse', 'stop'])
  for (const steer of [-2, -1, 1, 2])
    expectedAssets.push(path.join(root, `tools/assets/drive-wheel-${direction}-${steer}.animation`));
if (process.env.TS3_LOCAL_DRIVE_NATIVE_MOTION_TRIAL === '1')
  expectedAssets.push(path.join(root, 'tools/assets/drive-native-motion-trial.animation'));
run(output, [packagePath, ...expectedAssets]);
