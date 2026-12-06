const fs = require('node:fs');
const path = require('node:path');
const { spawn } = require('node:child_process');

// Usage: node tools/analyze-drive-wheel.js video.mkv output.json startSec durationSec centerX centerY [radiusX radiusY verticalTolerance]
// Seed a visible wheel in the first frame of the segment. Coordinates are in
// the 664x678 game capture. The tracker follows its bright hub and dark tire;
// phase uses only the spoke annulus, excluding hub, tire and background.
const [videoArg, outputArg, startArg, durationArg, xArg, yArg, rxArg, ryArg, toleranceArg] =
  process.argv.slice(2);
if (!videoArg || !outputArg || !startArg || !durationArg || !xArg || !yArg)
  throw new Error('usage: node tools/analyze-drive-wheel.js VIDEO OUTPUT START DURATION X Y [RX RY]');
const video = path.resolve(videoArg), output = path.resolve(outputArg);
const start = Number(startArg), duration = Number(durationArg);
const seed = { x: Number(xArg), y: Number(yArg) };
const rx = Number(rxArg || 43), ry = Number(ryArg || 49);
const verticalTolerance = Number(toleranceArg || 8);
if (![start, duration, seed.x, seed.y, rx, ry, verticalTolerance].every(Number.isFinite))
  throw new Error('All numeric arguments must be finite');

const cropY = 300, width = 664, height = 200, frameBytes = width * height * 3;
const angles = 120, radii = [0.55, 0.68, 0.79];
let pending = Buffer.alloc(0), frameIndex = 0, previous = null;
let center = { x: seed.x, y: seed.y - cropY };
const rows = [];

function luminance(frame, x, y) {
  x = Math.round(x); y = Math.round(y);
  if (x < 0 || x >= width || y < 0 || y >= height) return 0;
  const offset = (y * width + x) * 3;
  return (77 * frame[offset] + 150 * frame[offset + 1] +
    29 * frame[offset + 2]) / 256;
}

function pixel(frame, x, y) {
  if (x < 0 || x >= width || y < 0 || y >= height) return [0, 0, 0];
  const offset = (y * width + x) * 3;
  return [frame[offset], frame[offset + 1], frame[offset + 2]];
}

function tireBottomCenter(frame) {
  let maximum = -1, bottoms = [];
  const lowX = Math.max(48, Math.round(center.x) - 20);
  const highX = Math.min(width - 48, Math.round(center.x) + 20);
  for (let x = lowX; x <= highX; x++) {
    for (let y = Math.min(height - 5, Math.round(center.y + ry * 1.45));
         y >= Math.max(45, Math.round(center.y + ry * 0.45)); y--) {
      const [r, g, b] = pixel(frame, x, y);
      const [belowR, belowG, belowB] = pixel(frame, x, y + 3);
      if (r < 90 && g < 90 && b < 90 &&
          belowG > 42 && belowG > belowR * 1.22 && belowG > belowB * 1.1) {
        if (y > maximum) maximum = y;
        bottoms.push({ x, y });
        break;
      }
    }
  }
  if (maximum < 0) return null;
  const top = bottoms.filter(item => item.y >= maximum - 2);
  if (top.length < 3) return null;
  return { x: Math.round(top.reduce((sum, item) => sum + item.x, 0) / top.length),
    y: Math.round(maximum - ry * 1.06), bottom: maximum };
}

function hubScore(frame, x, y) {
  if (x < rx * 1.16 + 2 || x >= width - rx * 1.16 - 2 ||
      y < ry * 1.16 + 2 || y >= height - ry * 1.16 - 2) return -Infinity;
  let hub = 0, rim = 0, tire = 0, tireSquare = 0;
  for (let i = 0; i < 16; i++) {
    const a = 2 * Math.PI * i / 16;
    rim += luminance(frame, x + Math.cos(a) * rx * 0.67,
      y + Math.sin(a) * ry * 0.67);
    const tirePixel = luminance(frame, x + Math.cos(a) * rx * 1.16,
      y + Math.sin(a) * ry * 1.16);
    tire += tirePixel; tireSquare += tirePixel * tirePixel;
  }
  for (let dy = -3; dy <= 3; dy += 3)
    for (let dx = -3; dx <= 3; dx += 3)
      hub += luminance(frame, x + dx, y + dy);
  rim /= 16; tire /= 16; hub /= 9;
  // The center remains bright while the dark tire remains concentric.
  const tireVariation = Math.sqrt(Math.max(0, tireSquare / 16 - tire * tire));
  return rim - tire + 0.5 * (hub - tire) - 0.35 * tireVariation;
}

function locate(frame) {
  const tire = tireBottomCenter(frame);
  if (tire) {
    center = { x: tire.x, y: tire.y };
    return { x: tire.x, y: tire.y,
      score: hubScore(frame, tire.x, tire.y), tireBottom: tire.bottom };
  }
  let best = { x: center.x, y: center.y, score: -Infinity };
  const minimumY = Math.max(Math.round(seed.y - cropY - verticalTolerance), Math.round(center.y) - 13);
  const maximumY = Math.min(Math.round(seed.y - cropY + verticalTolerance), Math.round(center.y) + 13);
  for (let y = minimumY; y <= maximumY; y += 2)
    for (let x = Math.round(center.x) - 13; x <= Math.round(center.x) + 13; x += 2) {
      const score = hubScore(frame, x, y);
      if (score > best.score) best = { x, y, score };
    }
  // Refine the hub to sub-grid pixel accuracy before measuring spoke motion.
  const coarse = best;
  for (let y = Math.max(coarse.y - 2, minimumY);
       y <= Math.min(coarse.y + 2, maximumY); y++)
    for (let x = coarse.x - 2; x <= coarse.x + 2; x++) {
      const score = hubScore(frame, x, y);
      if (score > best.score) best = { x, y, score };
    }
  center = { x: best.x, y: best.y };
  return best;
}

function spokeSignal(frame, x, y) {
  const signal = [];
  for (const radius of radii) {
    const ring = [];
    for (let i = 0; i < angles; i++) {
      const a = 2 * Math.PI * i / angles;
      ring.push(luminance(frame, x + Math.cos(a) * rx * radius,
        y + Math.sin(a) * ry * radius));
    }
    const mean = ring.reduce((sum, value) => sum + value, 0) / angles;
    for (let i = 0; i < angles; i++) signal.push(ring[i] - mean);
  }
  return signal;
}

function phaseStep(before, after) {
  const halfPeriod = angles / 10; // five spokes: nearest phase within ±36°.
  let bestShift = 0, bestScore = -Infinity, zeroScore = 0;
  for (let shift = -halfPeriod; shift <= halfPeriod; shift++) {
    let dot = 0, energyA = 0, energyB = 0;
    for (let ring = 0; ring < radii.length; ring++)
      for (let i = 0; i < angles; i++) {
        const a = before[ring * angles + i];
        const b = after[ring * angles + (i + shift + angles) % angles];
        dot += a * b; energyA += a * a; energyB += b * b;
      }
    const score = dot / Math.sqrt(energyA * energyB || 1);
    if (shift === 0) zeroScore = score;
    if (score > bestScore) { bestScore = score; bestShift = shift; }
  }
  return { phaseDeg: bestShift * 360 / angles,
    coherence: bestScore, zeroCoherence: zeroScore };
}

function percentile(values, fraction) {
  if (!values.length) return null;
  const sorted = values.slice().sort((a, b) => a - b);
  return sorted[Math.ceil(sorted.length * fraction) - 1];
}

const ffmpeg = spawn('ffmpeg', ['-hide_banner', '-loglevel', 'error',
  '-ss', String(start), '-i', video, '-t', String(duration),
  '-vf', `crop=${width}:${height}:0:${cropY}`,
  '-f', 'rawvideo', '-pix_fmt', 'rgb24', '-'], { windowsHide: true });
let ffmpegError = '';
ffmpeg.stderr.on('data', chunk => { ffmpegError += chunk.toString(); });
ffmpeg.stdout.on('data', chunk => {
  pending = Buffer.concat([pending, chunk]);
  while (pending.length >= frameBytes) {
    const frame = Buffer.from(pending.subarray(0, frameBytes));
    pending = pending.subarray(frameBytes);
    const hub = locate(frame);
    const signal = spokeSignal(frame, hub.x, hub.y);
    const row = { sec: start + frameIndex / 60,
      hubX: hub.x, hubY: hub.y + cropY, hubScore: hub.score };
    if (previous) Object.assign(row, phaseStep(previous.signal, signal));
    rows.push(row);
    previous = { signal };
    frameIndex++;
  }
});
ffmpeg.on('exit', code => {
  if (code) throw new Error(`ffmpeg ${code}: ${ffmpegError}`);
  const valid = rows.filter(row => row.phaseDeg !== undefined &&
    row.hubScore >= 25 && row.coherence >= 0.80);
  const shifts = valid.map(row => row.phaseDeg);
  const moving = shifts.filter(value => Math.abs(value) >= 3);
  const summary = { video, start, duration, seed, rx, ry, verticalTolerance, frames: rows.length,
    validFrames: valid.length,
    medianHubScore: percentile(valid.map(row => row.hubScore), 0.5),
    medianCoherence: percentile(valid.map(row => row.coherence), 0.5),
    medianAbsPhaseDeg: percentile(shifts.map(Math.abs), 0.5),
    p95AbsPhaseDeg: percentile(shifts.map(Math.abs), 0.95),
    cumulativeSignedPhaseDeg: shifts.reduce((sum, value) => sum + value, 0),
    movingFrames: moving.length,
    positiveFrames: moving.filter(value => value > 0).length,
    negativeFrames: moving.filter(value => value < 0).length,
    firstHub: rows[0] && { x: rows[0].hubX, y: rows[0].hubY },
    lastHub: rows.at(-1) && { x: rows.at(-1).hubX, y: rows.at(-1).hubY } };
  fs.writeFileSync(output, JSON.stringify({ summary, rows }, null, 2) + '\n');
  console.log(JSON.stringify(summary));
});
