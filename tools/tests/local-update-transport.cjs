// Preloaded only by scripts/test-player-installer.js. The shipped updater still
// requests its two official URLs. Serve their test responses from the fixture.
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const {Readable} = require('node:stream');
const subprocess = require('node:child_process');
const spec = JSON.parse(fs.readFileSync(process.env.TS3_UPDATE_TEST_SPEC, 'utf8'));
const asset = spec.release.assets[0];
const calls = [];
globalThis.fetch = async function(url) {
  calls.push(url);
  if (url === 'https://api.github.com/repos/diliotech/TheSims3Online/releases/latest')
    return Response.json(spec.release);
  assert.equal(url, asset.browser_download_url);
  return new Response(Readable.toWeb(fs.createReadStream(spec.source)));
};

const spawn = subprocess.spawn;
subprocess.spawn = function(target, args, options) {
  assert.deepEqual(calls, ['https://api.github.com/repos/diliotech/TheSims3Online/releases/latest', asset.browser_download_url]);
  assert.deepEqual(args, []);
  assert.equal(options.detached, true);
  assert.equal(path.basename(target), asset.name);
  assert.notEqual(path.resolve(target), path.resolve(spec.source));
  assert.equal(path.dirname(path.dirname(target)), spec.downloadDirectory);
  const digest = 'sha256:' + crypto.createHash('sha256').update(fs.readFileSync(target)).digest('hex');
  assert.equal(digest, asset.digest);
  // Launch the actual setup silently. Let the test parent observe its exit;
  // once spawn is acknowledged the updater process can exit normally.
  const child = spawn(target, spec.installArgs, {...options, windowsHide: true});
  child.once('spawn', () => fs.writeFileSync(spec.receipt, JSON.stringify({pid: child.pid, digest, target})));
  return child;
};
