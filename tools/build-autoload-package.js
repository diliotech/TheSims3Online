const { spawnSync } = require('node:child_process');
const path = require('node:path');
const {buildModTables} = require('./mod-stbl');

const root = path.resolve(__dirname, '..');
const s3pe = 'C:/Program Files/s3pe';
const compiler = 'C:/Windows/Microsoft.NET/Framework/v4.0.30319/csc.exe';
const builder = path.join(root, 'artifacts', 'create-probe-package.exe');
const output = path.join(root, 'artifacts', 'TS3MultiplayerObservation-autoload-direct.package');
const references = ['s3pi.Interfaces.dll', 's3pi.Package.dll', 's3pi.ScriptResource.dll', 's3pi.NameMapResource.dll']
  .map(name => `/reference:${path.join(s3pe, name)}`);

const compile = spawnSync(compiler, ['/nologo', '/target:exe', `/out:${builder}`, ...references, path.join(root, 'tools', 'create-probe-package.cs')], {stdio: 'inherit'});
if (compile.status !== 0) process.exit(compile.status || 1);
const run = spawnSync(builder, [
  path.join(root, 'artifacts', 'TS3MultiplayerObservation.dll'),
  path.join(root, 'probe', 'TS3MultiplayerObservation.Bootstrap.xml'),
  output,
  'TS3MultiplayerObservation.Bootstrap',
  '--stbl', ...buildModTables(path.join(root, 'artifacts/mod-stbl-autoload')),
], {stdio: 'inherit'});
if (run.status !== 0) process.exit(run.status || 1);
require('./embed-nointro').embedNoIntro(output);
