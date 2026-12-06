const fs = require('node:fs');
const path = require('node:path');
const { spawn } = require('node:child_process');

const video = path.resolve(process.argv[2]);
const output = path.resolve(process.argv[3]);
const width = 664, height = 678, frameBytes = width * height * 3;
const ffmpeg = spawn('ffmpeg', ['-hide_banner', '-loglevel', 'error', '-i', video,
  '-f', 'rawvideo', '-pix_fmt', 'rgb24', '-'], { windowsHide: true });
const samples = [];
let pending = Buffer.alloc(0), errorText = '';

function measure(frame, index) {
  let pixels = 0, sumX = 0, sumY = 0;
  let tirePixels = 0, tireSumX = 0, tireSumY = 0;
  let rearOrangeY = null;
  let minX = width, maxX = 0, minY = height, maxY = 0;
  for (let y = 240; y < 550; y++) for (let x = 80; x < 620; x++) {
    const i = (y * width + x) * 3;
    const r = frame[i], g = frame[i + 1], b = frame[i + 2];
    if (r < 130 || g < 45 || g > 175 || b > 100 || r < g * 1.35) continue;
    pixels++; sumX += x; sumY += y;
    minX = Math.min(minX, x); maxX = Math.max(maxX, x);
    minY = Math.min(minY, y); maxY = Math.max(maxY, y);
  }
  for (let y = 375; y < 445; y++) {
    let count = 0;
    for (let x = 295; x < 370; x++) {
      const i = (y * width + x) * 3;
      const r = frame[i], g = frame[i + 1], b = frame[i + 2];
      if (r >= 130 && g >= 45 && g <= 175 && b <= 100 && r >= g * 1.35) count++;
    }
    if (count >= 20) rearOrangeY = y;
  }
  for (let y = 375; y < 420; y++) for (let x = 310; x < 355; x++) {
    const i = (y * width + x) * 3;
    const r = frame[i], g = frame[i + 1], b = frame[i + 2];
    if (r < 135 || g < 135 || b < 135 || Math.abs(r - g) > 30 || Math.abs(g - b) > 30) continue;
    tirePixels++; tireSumX += x; tireSumY += y;
  }
  return { sec: index / 60, pixels, x: pixels ? sumX / pixels : null,
    y: pixels ? sumY / pixels : null, minX, maxX, minY, maxY,
    tirePixels, tireX: tirePixels ? tireSumX / tirePixels : null,
    tireY: tirePixels ? tireSumY / tirePixels : null, rearOrangeY };
}

ffmpeg.stdout.on('data', chunk => {
  pending = Buffer.concat([pending, chunk]);
  while (pending.length >= frameBytes) {
    samples.push(measure(pending.subarray(0, frameBytes), samples.length));
    pending = pending.subarray(frameBytes);
  }
});
ffmpeg.stderr.on('data', chunk => { errorText += chunk.toString(); });
ffmpeg.on('exit', code => {
  if (code !== 0) { console.error(errorText); process.exitCode = code; return; }
  const seconds = [];
  for (let second = 0; second < Math.ceil(samples.length / 60); second++) {
    const row = samples[Math.min(samples.length - 1, second * 60 + 30)];
    seconds.push({ sec: row.sec, pixels: row.pixels, x: row.x, y: row.y,
      tirePixels: row.tirePixels, tireX: row.tireX, tireY: row.tireY,
      rearOrangeY: row.rearOrangeY,
      minX: row.minX, maxX: row.maxX, minY: row.minY, maxY: row.maxY });
  }
  const stats = (rows, key) => {
    const values = rows.map(row => row[key]);
    const deltas = values.slice(1).map((value, i) => value - values[i]);
    return { min: Math.min(...values), max: Math.max(...values),
      maxStep: Math.max(...deltas.map(Math.abs)),
      reversals: deltas.slice(1).filter((value, i) =>
        Math.abs(value) > 0.5 && Math.abs(deltas[i]) > 0.5 && Math.sign(value) !== Math.sign(deltas[i])).length };
  };
  const stableStats = [[0.25, 1.5], [1.5, 2.5], [2.5, 5.5]].map(([start, end]) => {
    const rows = samples.filter(row => row.sec >= start && row.sec < end && row.tirePixels >= 50);
    return { start, end, frames: rows.length, tireX: stats(rows, 'tireX'),
      tireY: stats(rows, 'tireY'), rearOrangeY: stats(rows.filter(row => row.rearOrangeY !== null), 'rearOrangeY'),
      largeVerticalSteps: rows.slice(1).map((row, i) => ({
        sec: row.sec, step: row.tireY - rows[i].tireY,
      })).filter(row => Math.abs(row.step) >= 2).slice(0, 20) };
  });
  fs.writeFileSync(output, JSON.stringify({ video, width, height, fps: 60, seconds, stableStats, samples }, null, 2) + '\n');
  console.log(JSON.stringify({ seconds, stableStats }, null, 2));
});
