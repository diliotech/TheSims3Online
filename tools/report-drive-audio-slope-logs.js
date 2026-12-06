const fs = require('node:fs');
const path = require('node:path');

const sessionDir = path.resolve(process.argv[2] || path.join(__dirname, '..', 'artifacts', 'local-game-test'));
const sessionFile = path.join(sessionDir, 'session.json');
if (!fs.existsSync(sessionFile)) throw new Error(`Missing ${sessionFile}`);
const session = JSON.parse(fs.readFileSync(sessionFile, 'utf8'));
const directLogs = new Set();

function visit(value, key) {
  if (Array.isArray(value)) { value.forEach((item, index) => visit(item, `${key}[${index}]`)); return; }
  if (value && typeof value === 'object') {
    for (const [name, item] of Object.entries(value)) visit(item, key ? `${key}.${name}` : name);
    return;
  }
  if (typeof value === 'string' && /(?:path|profile|documents|cache|diagnostic|log)/i.test(key) &&
      /[\\/]/.test(value) && !/token|secret|credential|password/i.test(key)) {
    process.stdout.write(`PATH ${key}=${value}\n`);
    if (/\.logFile$/i.test(key)) directLogs.add(value);
    if (/\.cache$/i.test(key)) directLogs.add(path.join(value, 'diagnostics', 'TS3MultiplayerObservation.log'));
  }
}
visit(session, '');

function walk(directory, depth = 0) {
  if (depth > 8 || !fs.existsSync(directory)) return;
  for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
    const full = path.join(directory, entry.name);
    if (entry.isDirectory()) walk(full, depth + 1);
    else if (/TS3MultiplayerObservation\.log$/i.test(entry.name)) scan(full);
  }
}

function scan(file) {
  process.stdout.write(`LOG ${file}\n`);
  const lines = fs.readFileSync(file, 'utf8').split(/\r?\n/);
  let count = 0;
  for (const line of lines) {
    if (!/manual drive (?:radio|slope visual|driver entered|passenger entered|visual diagnostic|failed)/i.test(line)) continue;
    if (count++ >= 100) { process.stdout.write('... more matching lines omitted\n'); break; }
    process.stdout.write(`${line}\n`);
  }
}

walk(sessionDir);
for (const file of directLogs) if (fs.existsSync(file)) scan(file);
