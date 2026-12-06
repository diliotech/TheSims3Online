const fs = require('node:fs');
const path = require('node:path');
const { spawn } = require('node:child_process');

const video = path.resolve(process.argv[2]);
const output = path.resolve(process.argv[3]);
const width = 664, height = 678, frameBytes = width * height * 3;
const samples = [];
const ffmpeg = spawn('ffmpeg', ['-hide_banner', '-loglevel', 'error', '-i', video,
  '-f', 'rawvideo', '-pix_fmt', 'rgb24', '-'], { windowsHide: true });
let pending = Buffer.alloc(0);

function black(frame, x, y) {
  const i = (y * width + x) * 3;
  return frame[i] < 80 && frame[i + 1] < 80 && frame[i + 2] < 80;
}

function measure(frame, index) {
  let edgeY = null, leftX = null, rightX = null;
  let windowTopY = null, windowBottomY = null;
  for (let y = 315; y <= 385; y++) {
    let count = 0;
    for (let x = 310; x <= 353; x++) {
      const i = (y * width + x) * 3;
      const r = frame[i], g = frame[i + 1], b = frame[i + 2];
      if (r >= 38 && r <= 135 && g >= 35 && g <= 150 && b >= g + 5 && b >= r + 5) count++;
    }
    if (count >= 15) {
      if (windowTopY === null) windowTopY = y;
      windowBottomY = y;
    }
  }
  for (let y = 445; y >= 390; y--) {
    let count = 0;
    for (let x = 295; x < 370; x++) if (black(frame, x, y)) count++;
    if (count >= 18) { edgeY = y; break; }
  }
  for (let x = 280; x <= 395; x++) {
    let count = 0;
    for (let y = 360; y < 410; y++) if (black(frame, x, y)) count++;
    if (count >= 12) { leftX = x; break; }
  }
  for (let x = 395; x >= 280; x--) {
    let count = 0;
    for (let y = 360; y < 410; y++) if (black(frame, x, y)) count++;
    if (count >= 12) { rightX = x; break; }
  }
  return { frame: index, sec: index / 60, rearBottomY: edgeY, leftX, rightX,
    windowTopY, windowBottomY };
}

ffmpeg.stdout.on('data', chunk => {
  pending = Buffer.concat([pending, chunk]);
  while (pending.length >= frameBytes) {
    samples.push(measure(pending.subarray(0, frameBytes), samples.length));
    pending = pending.subarray(frameBytes);
  }
});
let errors = '';
ffmpeg.stderr.on('data', chunk => { errors += chunk.toString(); });
ffmpeg.on('exit', code => {
  if (code !== 0) { console.error(errors); process.exitCode = code; return; }
  const windows = [[1, 3], [3, 5], [5, 8], [8, 10]];
  const summary = windows.map(([start, end]) => {
    const rows = samples.filter(row => row.sec >= start && row.sec < end && row.rearBottomY !== null);
    const stats = key => {
      const values = rows.map(row => row[key]).filter(value => value !== null);
      const changes = values.slice(1).map((value, i) => value - values[i]);
      const reversals = changes.slice(1).filter((value, i) => value !== 0 && changes[i] !== 0 && Math.sign(value) !== Math.sign(changes[i])).length;
      return { min: Math.min(...values), max: Math.max(...values), reversals };
    };
    const jumps = rows.slice(1).map((row, i) => ({ sec: row.sec, before: rows[i].rearBottomY,
      after: row.rearBottomY, delta: row.rearBottomY - rows[i].rearBottomY }))
      .filter(row => Math.abs(row.delta) >= 5);
    return { start, end, frames: rows.length, rearBottomY: stats('rearBottomY'),
      leftX: stats('leftX'), rightX: stats('rightX'), windowTopY: stats('windowTopY'),
      windowBottomY: stats('windowBottomY'), jumps: jumps.slice(0, 10), jumpCount: jumps.length };
  });
  const data = { video, width, height, fps: 60, summary, samples };
  fs.writeFileSync(output, JSON.stringify(data, null, 2) + '\n');
  console.log(JSON.stringify(summary, null, 2));
});
