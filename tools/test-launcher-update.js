const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const {updateAsset, downloadInstaller} = require('./launcher-update');

async function test() {
  const bytes = Buffer.from('player installer fixture');
  const release = {tag_name: 'v1.2.3', assets: [{
    name: 'TheSims3OnlineSetup.exe', size: bytes.length,
    digest: 'sha256:' + crypto.createHash('sha256').update(bytes).digest('hex'),
    browser_download_url: 'https://github.com/diliotech/TheSims3Online/releases/download/v1.2.3/TheSims3OnlineSetup.exe',
  }]};
  const asset = updateAsset(release, '1.1.15');
  assert.equal(updateAsset(release, '1.2.3'), null);
  assert.equal(updateAsset(release, '1.3.0'), null);
  assert.equal(updateAsset({...release, prerelease: true}, '1.0.0'), null);
  assert.throws(() => updateAsset({...release, assets: [{...asset, browser_download_url: 'https://example.com/changed.exe'}]}, '1.0.0'));
  for (const content of [bytes, Buffer.alloc(bytes.length), Buffer.alloc(bytes.length + 1)]) {
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-update-test-'));
    try {
      const result = downloadInstaller(asset, directory, async () => new Response(content));
      if (content === bytes) assert.deepEqual(fs.readFileSync(await result), bytes);
      else await assert.rejects(result, /integrity|size exceeded/);
    } finally {
      fs.rmSync(path.join(directory, asset.name), {force: true});
      fs.rmdirSync(directory);
    }
  }
  console.log('Player updates: stable version selection, official asset URL, size and digest passed.');
}
test().catch(error => {console.error(error); process.exitCode = 1;});
