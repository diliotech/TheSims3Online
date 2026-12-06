const fs = require('node:fs');

const inputs = process.argv.slice(2);
if (inputs.length !== 2) throw new Error('Pass two body analysis JSON paths');

function percentile(xs, p) {
  const sorted = xs.slice().sort((a, b) => a - b);
  return sorted[Math.ceil(sorted.length * p) - 1];
}

for (const file of inputs) {
  const { rows } = JSON.parse(fs.readFileSync(file, 'utf8'));
  const sample = rows.filter(r => r.sec >= 1.2 && r.sec <= 3.5 &&
    r.count >= 400 && r.value <= 3 && Math.abs(r.dy) < 25);
  const shifts = sample.map(r => Math.abs(r.dy));
  const reversals = [];
  for (let i = 1; i < sample.length; i++) {
    const a = sample[i - 1], b = sample[i];
    if (b.sec - a.sec > 1 / 60 + .0001) continue;
    if (a.dy * b.dy < 0) reversals.push(Math.abs(a.dy - b.dy));
  }
  console.log(JSON.stringify({ file, reliableFrames: sample.length,
    observedFrames: rows.filter(r => r.sec >= 1.2 && r.sec <= 3.5).length,
    p50: percentile(shifts, .5), p90: percentile(shifts, .9),
    p95: percentile(shifts, .95), max: Math.max(...shifts),
    reversals: reversals.length, biggestReversal: Math.max(0, ...reversals),
    matchErrorP95: percentile(sample.map(r => r.value), .95) }));
}
