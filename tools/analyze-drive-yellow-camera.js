const fs = require('node:fs');
const { spawn } = require('node:child_process');

const video = process.argv[2];
const output = process.argv[3];
if (!video || !output) throw new Error('usage: node tools/analyze-drive-yellow-camera.js VIDEO OUTPUT');

const width = 664, height = 678, frameBytes = width * height * 3;
const rows = [];
let pending = Buffer.alloc(0), frameNumber = 0;

function pixels(frame, rect, test) {
  let count = 0, sumX = 0, sumY = 0;
  for (let y = rect[1]; y <= rect[3]; y++) {
    let at = (y * width + rect[0]) * 3;
    for (let x = rect[0]; x <= rect[2]; x++, at += 3) {
      const r = frame[at], g = frame[at + 1], b = frame[at + 2];
      if (!test(r, g, b)) continue;
      count++; sumX += x; sumY += y;
    }
  }
  return count ? { count, x: sumX / count, y: sumY / count } : { count };
}

function analyze(frame) {
  const paint = pixels(frame, [284, 296, 382, 530], (r, g, b) =>
    r > 132 && g > 95 && b < 145 && r > g * 1.065 && g > b * 1.30);
  const wheel = pixels(frame, [315, 431, 351, 525], (r, g, b) =>
    r > 75 && g > 75 && b > 75 && Math.max(r, g, b) - Math.min(r, g, b) < 38);
  const marker = pixels(frame, [298, 240, 331, 381], (r, g, b) =>
    g > 150 && g > r * 1.45 && g > b * 1.18 && r < 180);
  rows.push({ frame: frameNumber, sec: frameNumber / 60, paint, wheel, marker });
}

const ffmpeg = spawn('ffmpeg', ['-hide_banner', '-loglevel', 'error', '-i', video,
  '-f', 'rawvideo', '-pix_fmt', 'rgb24', '-'], { windowsHide: true });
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
  fs.writeFileSync(output, JSON.stringify({ video, rows }, null, 2) + '\n');
  console.log(JSON.stringify({ video, frames: rows.length,
    everyHalfSecond: rows.filter(r => r.frame % 30 === 0)
      .map(r => ({ sec: r.sec, paint: r.paint, wheel: r.wheel, marker: r.marker })) }));
});
