const fs = require('node:fs');
const path = require('node:path');
const { spawn } = require('node:child_process');

const video = path.resolve(process.argv[2] || '');
const output = path.resolve(process.argv[3] || '');
if (!process.argv[2] || !process.argv[3])
  throw new Error('usage: node tools/analyze-drive-camera-body.js VIDEO OUTPUT');

// The maroon rear trunk is shared by V1 and V6. This crop excludes the roof,
// street, top overlay and HUD; the color mask excludes the ground and name tags.
const crop = { x: 285, y: 335, w: 110, h: 200 };
const patch = { x1: 20, x2: 75, y1: 70, y2: 135 };
const frameBytes = crop.w * crop.h * 3;
let pending = Buffer.alloc(0), previous = null, index = 0;
const rows = [];

function isBody(frame, x, y) {
  const at = (y * crop.w + x) * 3;
  const r = frame[at], g = frame[at + 1], b = frame[at + 2];
  const paint = r >= 34 && r <= 165 && g < 105 && b < 115 &&
    r > g * 1.22 && r > b * 1.08;
  const glass = b >= 36 && b <= 145 && b > r * 1.08 && b > g * 0.9;
  return paint || glass;
}

function score(before, after, dx, dy) {
  let total = 0, count = 0;
  for (let y = patch.y1; y <= patch.y2; y += 2)
    for (let x = patch.x1; x <= patch.x2; x += 2) {
      if (!isBody(before, x, y)) continue;
      const a = (y * crop.w + x) * 3;
      const b = ((y + dy) * crop.w + x + dx) * 3;
      for (let c = 0; c < 3; c++) total += Math.abs(before[a + c] - after[b + c]);
      count++;
    }
  return { value: count ? total / (count * 3) : Infinity, count };
}

function measure(before, after) {
  let best = { value: Infinity, dx: 0, dy: 0, count: 0 };
  for (let dy = -25; dy <= 25; dy++)
    for (let dx = -10; dx <= 10; dx++) {
      const candidate = score(before, after, dx, dy);
      if (candidate.value < best.value)
        best = { ...candidate, dx, dy };
    }
  return { ...best, zero: score(before, after, 0, 0).value };
}

function percentile(values, fraction) {
  const sorted = values.slice().sort((a, b) => a - b);
  return sorted[Math.ceil(sorted.length * fraction) - 1];
}

const ffmpeg = spawn('ffmpeg', ['-hide_banner', '-loglevel', 'error',
  '-i', video, '-t', '3.7', '-vf', `crop=${crop.w}:${crop.h}:${crop.x}:${crop.y}`,
  '-f', 'rawvideo', '-pix_fmt', 'rgb24', '-'], { windowsHide: true });
let ffmpegError = '';
ffmpeg.stderr.on('data', chunk => { ffmpegError += chunk.toString(); });
ffmpeg.stdout.on('data', chunk => {
  pending = Buffer.concat([pending, chunk]);
  while (pending.length >= frameBytes) {
    const frame = Buffer.from(pending.subarray(0, frameBytes));
    if (previous) rows.push({ sec: index / 60, ...measure(previous, frame) });
    previous = frame;
    pending = pending.subarray(frameBytes);
    index++;
  }
});
ffmpeg.on('exit', code => {
  if (code) throw new Error(`ffmpeg ${code}: ${ffmpegError}`);
  const sample = rows.filter(row => row.sec >= 1.2 && row.sec <= 3.5 &&
    row.count >= 45 && row.value < 55);
  if (!sample.length) throw new Error('No reliable body frames in analysis segment');
  let maxReturn = 0;
  for (let i = 1; i < sample.length; i++)
    if (sample[i].dy * sample[i - 1].dy < 0)
      maxReturn = Math.max(maxReturn, Math.abs(sample[i].dy - sample[i - 1].dy));
  const summary = { video, crop, patch, segment: [1.2, 3.5],
    frames: sample.length, totalFrames: rows.length,
    maskPixelsMedian: percentile(sample.map(row => row.count), 0.5),
    p95VerticalShift: percentile(sample.map(row => Math.abs(row.dy)), 0.95),
    maxVerticalShift: Math.max(...sample.map(row => Math.abs(row.dy))),
    maxReturn, maxHorizontalShift: Math.max(...sample.map(row => Math.abs(row.dx))),
    p95MatchError: percentile(sample.map(row => row.value), 0.95),
    large: sample.filter(row => Math.abs(row.dy) >= 4) };
  fs.writeFileSync(output, JSON.stringify({ summary, rows }, null, 2) + '\n');
  console.log(JSON.stringify(summary));
});
