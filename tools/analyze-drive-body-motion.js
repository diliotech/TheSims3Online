// Measures image-space motion of rigid car details without assuming paint colour.
// Usage: node tools/analyze-drive-body-motion.js VIDEO OUTPUT --car x,y,w,h [--background x,y,w,h]
//        [--segment seconds:seconds] [--search pixels] [--follow-car]
const fs = require('node:fs');
const path = require('node:path');
const { spawn, spawnSync } = require('node:child_process');

const video = path.resolve(process.argv[2] || '');
const output = path.resolve(process.argv[3] || '');
if (!process.argv[2] || !process.argv[3]) throw Error('VIDEO and OUTPUT are required');
function option(name, fallback) {
  const index = process.argv.indexOf(name);
  return index < 0 ? fallback : process.argv[index + 1];
}
function rect(value) {
  if (!value) return null;
  const numbers = value.split(',').map(Number);
  if (numbers.length !== 4 || numbers.some(n => !Number.isInteger(n)) ||
      numbers[2] < 20 || numbers[3] < 20) throw Error(`Invalid rectangle ${value}`);
  return { x: numbers[0], y: numbers[1], w: numbers[2], h: numbers[3] };
}
const car = rect(option('--car'));
const background = rect(option('--background'));
if (!car) throw Error('--car x,y,w,h is required');
const segment = option('--segment', '0:1000').split(':').map(Number);
if (segment.length !== 2 || segment.some(n => !Number.isFinite(n)) || segment[1] <= segment[0])
  throw Error('Invalid --segment start:end');
const search = Number(option('--search', '8'));
if (!Number.isInteger(search) || search < 2 || search > 30) throw Error('Invalid --search');

const probe = spawnSync('ffprobe', ['-v', 'error', '-select_streams', 'v:0',
  '-show_entries', 'stream=width,height,r_frame_rate', '-of', 'json', video],
{ encoding: 'utf8', windowsHide: true });
if (probe.status !== 0) throw Error(`ffprobe: ${probe.stderr}`);
const stream = JSON.parse(probe.stdout).streams[0];
const width = stream.width, height = stream.height;
const [numerator, denominator] = stream.r_frame_rate.split('/').map(Number);
const fps = numerator / denominator, frameBytes = width * height;
for (const [label, area] of [['car', car], ['background', background]])
  if (area && (area.x < 8 + search || area.y < 8 + search ||
      area.x + area.w > width - search - 8 || area.y + area.h > height - search - 8))
    throw Error(`${label} rectangle is too close to a frame edge`);

function percentile(values, fraction) {
  if (!values.length) return null;
  const sorted = values.slice().sort((a, b) => a - b);
  return sorted[Math.max(0, Math.ceil(sorted.length * fraction) - 1)];
}
function median(values) { return percentile(values, 0.5); }
function detect(frame, area) {
  const candidates = [];
  for (let y = area.y + 5; y < area.y + area.h - 5; y += 4)
    for (let x = area.x + 5; x < area.x + area.w - 5; x += 4) {
      const at = y * width + x;
      const gx = Math.abs(frame[at + 2] - frame[at - 2]);
      const gy = Math.abs(frame[at + 2 * width] - frame[at - 2 * width]);
      // Both directions favour corners and patterned body details over smooth sky/grass.
      const score = Math.min(gx, gy) + 0.3 * Math.max(gx, gy);
      if (score >= 15) candidates.push({ x, y, score });
    }
  candidates.sort((a, b) => b.score - a.score);
  const chosen = [];
  for (const point of candidates) {
    if (chosen.every(other => Math.abs(point.x - other.x) >= 9 ||
        Math.abs(point.y - other.y) >= 9)) chosen.push(point);
    if (chosen.length >= 28) break;
  }
  return chosen;
}
function patchError(before, after, x, y, dx, dy, stop) {
  let error = 0;
  for (let py = -3; py <= 3; py++) {
    let a = (y + py) * width + x - 3;
    let b = (y + py + dy) * width + x + dx - 3;
    for (let px = 0; px < 7; px++) {
      error += Math.abs(before[a++] - after[b++]);
      if (error >= stop) return error;
    }
  }
  return error;
}
function track(before, after, area) {
  const points = detect(before, area), matches = [];
  for (const point of points) {
    let best = { error: Infinity, dx: 0, dy: 0 };
    for (let dy = -search; dy <= search; dy++)
      for (let dx = -search; dx <= search; dx++) {
        const error = patchError(before, after, point.x, point.y, dx, dy, best.error);
        if (error < best.error) best = { error, dx, dy };
      }
    if (best.error / 49 <= 20) matches.push(best);
  }
  if (!matches.length) return { candidatePoints: points.length, matches: 0, inliers: 0,
    dx: null, dy: null, error: null, trusted: false };
  const mx = median(matches.map(m => m.dx)), my = median(matches.map(m => m.dy));
  const inliers = matches.filter(m => Math.abs(m.dx - mx) <= 2 && Math.abs(m.dy - my) <= 2);
  const dx = median(inliers.map(m => m.dx)), dy = median(inliers.map(m => m.dy));
  const error = median(inliers.map(m => m.error / 49));
  return { candidatePoints: points.length, matches: matches.length,
    inliers: inliers.length, dx, dy, error,
    trusted: inliers.length >= 6 && inliers.length / matches.length >= 0.45 && error <= 18 };
}
function moved(area, dx, dy) {
  return { x: Math.max(8 + search, Math.min(width - search - 8 - area.w,
      area.x + Math.round(dx))),
    y: Math.max(8 + search, Math.min(height - search - 8 - area.h,
      area.y + Math.round(dy))), w: area.w, h: area.h };
}
function summarize(rows, key) {
  const usable = rows.filter(row => row.sec >= segment[0] && row.sec <= segment[1] && row[key].trusted);
  let reversals = 0, largeReversals = 0, p95Return = [];
  for (let i = 1; i < usable.length; i++) {
    if (usable[i].frame !== usable[i - 1].frame + 1) continue;
    const before = usable[i - 1][key], after = usable[i][key];
    if (before.dy * after.dy < 0) {
      reversals++;
      p95Return.push(Math.abs(before.dy - after.dy));
      if (Math.abs(before.dy) >= 3 && Math.abs(after.dy) >= 3) largeReversals++;
    }
  }
  return { trustedPairs: usable.length,
    totalPairsInSegment: rows.filter(row => row.sec >= segment[0] && row.sec <= segment[1]).length,
    medianFeatures: median(usable.map(row => row[key].inliers)),
    medianMatchError: median(usable.map(row => row[key].error)),
    p95AbsDx: percentile(usable.map(row => Math.abs(row[key].dx)), 0.95),
    p95AbsDy: percentile(usable.map(row => Math.abs(row[key].dy)), 0.95),
    maxAbsDy: usable.length ? Math.max(...usable.map(row => Math.abs(row[key].dy))) : null,
    pairsAtSearchLimit: usable.filter(row => Math.abs(row[key].dx) === search ||
      Math.abs(row[key].dy) === search).length,
    largestVerticalPairs: usable.slice().sort((a, b) =>
      Math.abs(b[key].dy) - Math.abs(a[key].dy)).slice(0, 5).map(row =>
      ({ sec: row.sec, dx: row[key].dx, dy: row[key].dy,
        inliers: row[key].inliers, error: row[key].error })),
    verticalReversals: reversals, largeVerticalReversals: largeReversals,
    p95VerticalReturn: percentile(p95Return, 0.95) };
}

const processVideo = spawn('ffmpeg', ['-hide_banner', '-loglevel', 'error', '-i', video,
  '-an', '-pix_fmt', 'gray', '-f', 'rawvideo', '-'], { windowsHide: true });
let previous = null, pending = Buffer.alloc(0), index = 0, stderr = '';
let carDx = 0, carDy = 0;
const rows = [];
processVideo.stderr.on('data', chunk => { stderr += chunk.toString(); });
processVideo.stdout.on('data', chunk => {
  pending = Buffer.concat([pending, chunk]);
  while (pending.length >= frameBytes) {
    const current = Buffer.from(pending.subarray(0, frameBytes));
    pending = pending.subarray(frameBytes);
    if (previous) {
      const measurement = track(previous, current, moved(car, carDx, carDy));
      // Fixed image coordinates are safer for A/B captures whose car stays in
      // frame. Following is opt-in because a weak region can drift into HUD.
      if (measurement.trusted && process.argv.includes('--follow-car')) {
        carDx = Math.max(-45, Math.min(45, carDx + measurement.dx));
        carDy = Math.max(-45, Math.min(45, carDy + measurement.dy));
      }
      rows.push({ frame: index, sec: index / fps,
        carRoiShift: { dx: carDx, dy: carDy }, car: measurement,
        ...(background ? { background: track(previous, current, background) } : {}) });
    }
    previous = current; index++;
  }
});
processVideo.on('close', code => {
  if (code !== 0) throw Error(`ffmpeg ${code}: ${stderr}`);
  const summary = { video, width, height, fps, car, background, segment,
    frames: index, finalCarRoiShift: { dx: carDx, dy: carDy },
    carMotion: summarize(rows, 'car'),
    ...(background ? { backgroundMotion: summarize(rows, 'background') } : {}) };
  fs.writeFileSync(output, JSON.stringify({ summary, rows }, null, 2) + '\n');
  process.stdout.write(`${JSON.stringify(summary)}\n`);
});
