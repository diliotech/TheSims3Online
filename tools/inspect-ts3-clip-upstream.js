// Read-only inventory of the upstream s3py CLIP encoder. No dependencies or downloads.
const https = require('node:https');

function getJson(url) {
  return new Promise((resolve, reject) => {
    https.get(url, { headers: { 'User-Agent': 'ts3-clip-research', 'Accept': 'application/vnd.github+json' } }, response => {
      let text = '';
      response.setEncoding('utf8');
      response.on('data', chunk => { text += chunk; });
      response.on('end', () => {
        if (response.statusCode !== 200) return reject(new Error(`${response.statusCode}: ${text.slice(0, 200)}`));
        try { resolve(JSON.parse(text)); } catch (error) { reject(error); }
      });
    }).on('error', reject);
  });
}

function getText(url) {
  return new Promise((resolve, reject) => {
    https.get(url, { headers: { 'User-Agent': 'ts3-clip-research' } }, response => {
      let value = '';
      response.setEncoding('utf8');
      response.on('data', chunk => { value += chunk; });
      response.on('end', () => response.statusCode === 200 ? resolve(value) : reject(new Error(`${response.statusCode}: ${value.slice(0, 200)}`)));
    }).on('error', reject);
  });
}

async function main() {
  const repo = 'garthand/s3py';
  if (process.argv[2] === '--source') {
    const path = process.argv[3];
    if (!/^s3py\/[a-z_/]+\.py$/.test(path)) throw new Error('Source path must be a s3py Python module');
    const source = await getText(`https://raw.githubusercontent.com/${repo}/main/${path}`);
    if (process.argv[4] === '--range') {
      const from = Number(process.argv[5]);
      const to = Number(process.argv[6]);
      if (!Number.isInteger(from) || !Number.isInteger(to) || from < 1 || to < from || to - from > 220) throw new Error('Invalid line range');
      source.split(/\r?\n/).slice(from - 1, to).forEach((line, index) => process.stdout.write(`${from + index}: ${line}\n`));
      return;
    }
    const pattern = process.argv[4] ? new RegExp(process.argv[4], 'i') : /class Clip|def read|def write|def create_key|quaternion|coordinate/i;
    const lines = source.split(/\r?\n/);
    for (let i = 0; i < lines.length; i++) {
      if (!pattern.test(lines[i])) continue;
      const from = Math.max(0, i - 3);
      const to = Math.min(lines.length, i + 12);
      for (let n = from; n < to; n++) process.stdout.write(`${n + 1}: ${lines[n]}\n`);
      process.stdout.write('---\n');
      i = to - 1;
    }
    return;
  }
  const tree = await getJson(`https://api.github.com/repos/${repo}/git/trees/main?recursive=1`);
  if (tree.truncated) throw new Error('Upstream tree truncated');
  for (const item of tree.tree) {
    if (item.type === 'blob' && /(^s3py\/|animation|clip|license)/i.test(item.path)) {
      process.stdout.write(`${item.path}\n`);
    }
  }
}

main().catch(error => { console.error(error.message); process.exitCode = 1; });
