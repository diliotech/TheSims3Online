const fs = require('node:fs');
const { spawn } = require('node:child_process');

const video = process.argv[2];
const mode = Number(process.argv[3]);
const out = process.argv[4];
if (!video || ![5, 7].includes(mode) || !out)
  throw new Error('usage: node tools/analyze-drive-camera-phase.js VIDEO 5|7 OUTPUT');

const width = 664, height = 678, frameBytes = width * height * 3;
let pending = Buffer.alloc(0), frameNumber = 0;
const rows = [];

function sample(frame, rect, predicate) {
  let n = 0, sx = 0, sy = 0, minX = Infinity, maxX = -1, minY = Infinity, maxY = -1;
  for (let y = rect[1]; y <= rect[3]; y++) {
    let at = (y * width + rect[0]) * 3;
    for (let x = rect[0]; x <= rect[2]; x++, at += 3) {
      const r = frame[at], g = frame[at + 1], b = frame[at + 2];
      if (!predicate(r, g, b, x, y)) continue;
      n++; sx += x; sy += y;
      if (x < minX) minX = x; if (x > maxX) maxX = x;
      if (y < minY) minY = y; if (y > maxY) maxY = y;
    }
  }
  return n ? { n, x: sx / n, y: sy / n, minX, maxX, minY, maxY } : { n: 0 };
}

const red = (r, g, b) => r > 73 && r > g * 1.47 && r > b * 1.35 && g < 115 && b < 120;
const diamond = (r, g, b) => g > 150 && g > r * 1.45 && g > b * 1.18 && r < 180;

function analyze(frame) {
  const car = sample(frame, mode === 7 ? [284, 310, 386, 533] : [0, 140, 663, 465], red);
  const marker = sample(frame, mode === 7 ? [282, 240, 378, 391] : [0, 35, 663, 157], diamond);
  let label = null;
  if (mode === 7) {
    const lines = [];
    for (let y = 275; y <= 348; y++) {
      let dark = 0;
      for (let x = 303; x <= 338; x++) {
        const p = (y * width + x) * 3;
        if (frame[p] < 70 && frame[p + 1] < 73 && frame[p + 2] < 75) dark++;
      }
      if (dark >= 21) lines.push(y);
    }
    if (lines.length >= 5 && lines.length <= 28)
      label = { y: lines.reduce((a, b) => a + b, 0) / lines.length,
        minY: lines[0], maxY: lines.at(-1), n: lines.length };
  }
  const trunk = mode === 7 ? sample(frame, [205, 195, 295, 325],
    (r, g, b) => r < 72 && g < 73 && b < 60 && g < r * 1.4)
    : sample(frame, [515, 180, 595, 279],
      (r, g, b) => r < 90 && g < 90 && b < 60 && r > g * .93);
  rows.push({ frame: frameNumber, sec: frameNumber / 60, car, marker, label, trunk });
}

const ffmpeg = spawn('ffmpeg', ['-hide_banner', '-loglevel', 'error', '-i', video,
  '-t', '3.7', '-f', 'rawvideo', '-pix_fmt', 'rgb24', '-'], { windowsHide: true });
let ffmpegError = '';
ffmpeg.stderr.on('data', x => ffmpegError += x.toString());
ffmpeg.stdout.on('data', chunk => {
  pending = Buffer.concat([pending, chunk]);
  while (pending.length >= frameBytes) {
    analyze(pending.subarray(0, frameBytes));
    pending = pending.subarray(frameBytes);
    frameNumber++;
  }
});
ffmpeg.on('exit', code => {
  if (code) throw new Error(`ffmpeg ${code}: ${ffmpegError}`);
  fs.writeFileSync(out, JSON.stringify({ video, mode, rows }, null, 2) + '\n');
  console.log(JSON.stringify({ mode, frames: rows.length,
    everyTenth: rows.filter(r => r.frame % 10 === 0 && r.sec >= 1.2 && r.sec <= 3.5)
      .map(r => ({ sec: r.sec, car: r.car, marker: r.marker, label: r.label, trunk: r.trunk })) }));
});
