const fs = require('node:fs');
const path = require('node:path');
const { spawn, spawnSync } = require('node:child_process');

const root = path.resolve(__dirname, '..', 'artifacts', 'local-game-test');
const startedUtc = new Date().toISOString();
const explicitSession = process.argv[2] || '';
const openRoad = process.argv[3] === 'open-road';
const cameraSuite = process.argv[3] === 'camera-suite';
const wheelTrial = process.argv[3] === 'wheel';
const frameTrial = process.argv[3] === 'frame';
const finalRenderTrial = process.argv[3] === 'render-final';
const renderTrial = finalRenderTrial || process.argv[3] === 'render';
const seatTrial = renderTrial || frameTrial || process.argv[3] === 'seat';
const existing = new Set(fs.readdirSync(root, { withFileTypes: true })
  .filter(entry => entry.isDirectory() && entry.name !== explicitSession &&
    fs.existsSync(path.join(root, entry.name, 'session.json'))).map(entry => entry.name));
const cameraPasses = finalRenderTrial ? [9] : seatTrial ? [8, 9] : wheelTrial ? [5, 1, 7] : [1, 6, 2, 3, 4, 5];
const triggers = cameraSuite || wheelTrial || seatTrial ? cameraPasses.map(mode => ({
  phase: 'camera-' + mode, phrase: 'LOCAL DRIVE CAMERA measured mode=' + mode + ' before W', seconds: 5.5,
})) : openRoad ? [
  { phase: 'open-road', phrase: 'LOCAL DRIVE CAMERA open-road started', seconds: 8 },
] : [
  { phase: 'first-acceleration', phrase: 'LOCAL DRIVE REGRESSION parked push phase started', seconds: 9 },
  { phase: 'second-drive', phrase: 'LOCAL DRIVE REGRESSION second entry driver=', seconds: 7 },
];
let sessionDir = null, session = null, logOffset = 0, pending = '';
if (finalRenderTrial)
  triggers.push({ phase: 'graphics-turn', phrase: 'LOCAL DRIVE CAMERA graphical turn start', seconds: 6 });
let windows = null, busy = false, deadline = Date.now() + 8 * 60 * 1000;
const completed = new Set();
let timingTrace = null;

function startSeatTimingTrace() {
  const cli = path.join(process.env.APPDATA || '', 'npm', 'node_modules', 'rea-agents', 'scripts', 'rea.mjs');
  let script = path.join(__dirname, 'observe-drive-presentation.frida.js');
  if (!fs.existsSync(cli)) { console.error('REA CLI not found for the native timing trace'); return; }
  const out = path.join(sessionDir, 'analysis-frames');
  fs.mkdirSync(out, { recursive: true });
  if (frameTrial) {
    const exe = require('./network-client').loadConfig().gameExecutable;
    const digest = require('node:crypto').createHash('sha256').update(fs.readFileSync(exe)).digest('hex');
    if (digest !== '10b2423e2368e161774462b0ef1960231ad0af298d564a7bb6a6e78c5e880609')
      throw Error('This FrameDB comparison requires the inspected Steam build');
    const source = fs.readFileSync(path.join(__dirname, 'tests', 'DriveFrameInterpolation.frida.js'), 'utf8');
    script = path.join(out, 'frame-comparison.js');
    const phase = { pid: session.players[0].pid, treatment: path.join(out, 'camera-9-capture.json') };
    fs.writeFileSync(script, 'const trial = ' + JSON.stringify(phase) + ';\n' + source);
  }
  const trace = fs.createWriteStream(path.join(out, 'native-presentation.json'));
  const child = spawn(process.execPath, [cli, 'instrument-with-frida', 'attach', String(session.players[0].pid),
    '--script-file', script, '--duration-ms', '27000', '--format', 'json'], { windowsHide: true });
  child.stdout.pipe(trace);
  child.stderr.on('data', data => process.stderr.write(data));
  return new Promise(resolve => {
    child.on('error', error => { console.error(error.message); resolve(); });
    child.on('close', code => { console.log('Native timing observation exit=' + code); resolve(); });
  });
}

function findSession() {
  for (const entry of fs.readdirSync(root, { withFileTypes: true })) {
    if (!entry.isDirectory() || existing.has(entry.name)) continue;
    const dir = path.join(root, entry.name);
    const file = path.join(dir, 'session.json');
    if (!fs.existsSync(file)) continue;
    try {
      const data = JSON.parse(fs.readFileSync(file, 'utf8'));
      if (data.players?.length !== 2) continue;
      sessionDir = dir;
      session = data;
      console.log(`Session ${entry.name} P1=${data.players[0].pid} P2=${data.players[1].pid}`);
      return;
    } catch { /* session writer has not finished */ }
  }
}

function handleFor(pid) {
  const result = spawnSync('powershell.exe', ['-NoProfile', '-Command',
    `(Get-Process -Id ${pid} -ErrorAction SilentlyContinue).MainWindowHandle`],
    { encoding: 'utf8', windowsHide: true, timeout: 5000 });
  return Number((result.stdout || '').trim()) || 0;
}

function getWindows() {
  if (!session) return;
  const found = session.players.map((player, index) => ({
    id: `player-${index + 1}`, pid: player.pid, hwnd: handleFor(player.pid),
  }));
  if (found.every(item => item.hwnd > 0)) {
    windows = found;
    console.log(`Windows ${found.map(item => `${item.id}=${item.hwnd}`).join(' ')}`);
  }
}

function capture(window, trigger) {
  const dir = path.join(sessionDir, 'analysis-frames');
  fs.mkdirSync(dir, { recursive: true });
  const output = path.join(dir, `${trigger.phase}-${window.id}.mkv`);
  const args = ['-y', '-hide_banner', '-loglevel', 'warning', '-f', 'gdigrab',
    '-framerate', '60', '-draw_mouse', '0', '-i', `hwnd=${window.hwnd}`,
    '-t', String(trigger.seconds), '-vf', 'pad=ceil(iw/2)*2:ceil(ih/2)*2',
    '-c:v', 'libx264', '-preset', 'ultrafast', '-crf', '24', '-pix_fmt', 'yuv420p', output];
  const spawnUtc = new Date().toISOString();
  const child = spawn('ffmpeg', args, { windowsHide: true });
  let errorText = '';
  child.stderr.on('data', chunk => { errorText += chunk.toString(); });
  return new Promise(resolve => {
    child.on('error', error => resolve({ ...window, output, spawnUtc, error: error.message }));
    child.on('exit', code => resolve({ ...window, output, spawnUtc,
      endUtc: new Date().toISOString(), code, errorText }));
  });
}

async function fire(trigger, line) {
  busy = true;
  const dir = path.join(sessionDir, 'analysis-frames');
  fs.mkdirSync(dir, { recursive: true });
  const metadata = { startedUtc, triggerUtc: new Date().toISOString(),
    triggerLine: line, phase: trigger.phase, windows, captures: [] };
  const sidecar = path.join(dir, `${trigger.phase}-capture.json`);
  fs.writeFileSync(sidecar, JSON.stringify(metadata, null, 2) + '\n');
  console.log(`Trigger ${trigger.phase}: ${line}`);
  metadata.captures = await Promise.all(windows.map(window => capture(window, trigger)));
  fs.writeFileSync(sidecar, JSON.stringify(metadata, null, 2) + '\n');
  console.log(`${trigger.phase} ${metadata.captures.map(item => `${item.id}=${item.code}`).join(' ')}`);
  completed.add(trigger.phase);
  busy = false;
  if (completed.size === triggers.length) {
    if (timingTrace) await timingTrace;
    process.exit(0);
  }
}

function poll() {
  if (Date.now() >= deadline) {
    console.log(`Capture monitor timed out; completed=${[...completed].join(',')}`);
    process.exit(completed.size ? 0 : 2);
  }
  if (!session) findSession();
  if (!session || busy) return;
  if (!windows) getWindows();
  if (!windows) return;
  const file = session.players[0].logFile;
  if (!fs.existsSync(file)) return;
  const size = fs.statSync(file).size;
  if (size < logOffset) { logOffset = 0; pending = ''; }
  if (size === logOffset) return;
  const buffer = Buffer.alloc(size - logOffset);
  const fd = fs.openSync(file, 'r');
  try { fs.readSync(fd, buffer, 0, buffer.length, logOffset); }
  finally { fs.closeSync(fd); }
  logOffset = size;
  const lines = (pending + buffer.toString('utf8')).split(/\r?\n/);
  pending = lines.pop() || '';
  for (const line of lines) {
    if (seatTrial && !renderTrial && !timingTrace && line.includes('LOCAL DRIVE CAMERA warmup started'))
      timingTrace = startSeatTimingTrace();
    const trigger = triggers.find(item => !completed.has(item.phase) && line.includes(item.phrase));
    if (trigger) { fire(trigger, line); return; }
  }
}

console.log(`Waiting for next local room since ${startedUtc}; phases=${triggers.map(item => item.phase).join(',')}`);
setInterval(poll, 350);
