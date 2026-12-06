const fs = require('node:fs');
const path = require('node:path');
const directory = process.argv[2];
if (!directory) throw Error('Pass the room analysis-frames directory');
const read = name => JSON.parse(fs.readFileSync(path.join(directory, name), 'utf8'));
const evidence = read('native-presentation.json');
const messages = evidence.normalized_result.messages;
const errors = messages.filter(m => m.type === 'error');
if (errors.length) throw Error('Instrumentation error: ' + JSON.stringify(errors));
const payloads = messages.map(message => message.payload).filter(Boolean);
const identity = payloads.find(p => p.type === 'identity');
const batches = payloads.filter(p => p.type === 'frames');
if (!identity || !batches.length) throw Error('Missing timing data');
const events = batches.flatMap(p => p.events).sort((a, b) => a[0] - b[0]);
function ms(values) {
  if (!values.length) return null;
  const sorted = [...values].sort((a, b) => a - b);
  return { median: sorted[Math.floor((sorted.length - 1) * 0.5)],
    p95: sorted[Math.floor((sorted.length - 1) * 0.95)] };
}
function cadence(rows) {
  return { count: rows.length, threads: [...new Set(rows.map(row => row[2]))],
    intervalMs: ms(rows.slice(1).map((row, i) => row[0] - rows[i][0])) };
}
function nearestEarlier(rows, time) {
  for (let i = rows.length - 1; i >= 0; i--) if (rows[i][0] <= time) return time - rows[i][0];
  return null;
}
function mostFrequent(values) {
  const counts = new Map();
  for (const v of values) counts.set(v, (counts.get(v) || 0) + 1);
  return [...counts.entries()].sort((a, b) => b[1] - a[1])[0]?.[0];
}
console.log(JSON.stringify({ evidence: evidence.evidence_id, identity,
  nativeCamera: payloads.filter(p => p.type === 'active-camera'),
  poseListeners: payloads.find(p => p.type === 'pose-listeners'), dropped: batches.reduce((sum, p) => sum + p.missed, 0) }));
for (const mode of [8, 9]) {
  const capture = read('camera-' + mode + '-capture.json');
  const marker = Date.parse(capture.triggerUtc);
  const rows = events.filter(row => row[0] >= marker + 1000 && row[0] < marker + 4500);
  const objectWrites = rows.filter(row => row[1] === 'matrix' || row[1] === 'position');
  const car = mostFrequent(objectWrites.map(row => row[4]));
  const poses = objectWrites.filter(row => row[4] === car);
  const cameras = rows.filter(row => row[1] === 'camera');
  const overlay = rows.filter(row => row[1] === 'overlay');
  const site = mostFrequent(overlay.map(row => row[4]));
  const frames = overlay.filter(row => row[4] === site);
  console.log(JSON.stringify({ mode, car, pose: cadence(poses), camera: cadence(cameras), render: cadence(frames),
    poseToCameraMs: ms(cameras.map(row => nearestEarlier(poses, row[0])).filter(v => v !== null)),
    cameraAgeAtOverlayMs: ms(frames.map(row => nearestEarlier(cameras, row[0])).filter(v => v !== null)) }));
}
