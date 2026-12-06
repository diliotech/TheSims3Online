const fs = require('node:fs');

function percentile(values, fraction) {
  const ordered = values.slice().sort((a, b) => a - b);
  return ordered[Math.ceil(ordered.length * fraction) - 1];
}

const spareOnly = process.argv.includes('--spare');
for (const file of process.argv.slice(2).filter(value => value !== '--spare')) {
  const { rows } = JSON.parse(fs.readFileSync(file, 'utf8'));
  const window = rows.filter(r => r.sec >= 1 && r.sec <= 4.6);
  const valid = r => r.wheel.count >= 300 && r.wheel.x >= 327 && r.wheel.x <= 336 &&
    (spareOnly || (r.paint.count >= 4500 && r.paint.x >= 328 && r.paint.x <= 340));
  const good = window.filter(valid);
  const steps = [];
  for (let i = 1; i < window.length; i++) {
    const a = window[i - 1], b = window[i];
    if (!valid(a) || !valid(b)) continue;
    steps.push({ frame: b.frame, sec: b.sec,
      wheel: b.wheel.y - a.wheel.y, paint: b.paint.y - a.paint.y,
      marker: b.marker.count && a.marker.count ? b.marker.y - a.marker.y : null });
  }
  const stats = field => {
    const values = steps.map(s => Math.abs(s[field]));
    let reversal = 0, strong = 0, biggestReturn = 0;
    for (let i = 0; i < steps.length; i++) {
      if (values[i] >= 6) strong++;
      if (!i || steps[i].frame !== steps[i - 1].frame + 1) continue;
      const previous = steps[i - 1][field], current = steps[i][field];
      if (previous * current < 0 && Math.abs(previous) >= 2 &&
          Math.abs(current) >= 2 && Math.abs(previous - current) >= 6) {
        reversal++;
        biggestReturn = Math.max(biggestReturn, Math.abs(previous - current));
      }
    }
    const observedSeconds = steps.length / 60;
    return { median: percentile(values, .5), p95: percentile(values, .95),
      max: Math.max(...values), strong, strongPerMinute: strong * 60 / observedSeconds,
      reversal, reversalsPerMinute: reversal * 60 / observedSeconds,
      biggestReturn };
  };
  const lost = window.filter(r => !valid(r)).map(r => ({ frame: r.frame, sec: r.sec,
    paintCount: r.paint.count, wheelCount: r.wheel.count,
    paintX: r.paint.x, wheelX: r.wheel.x }));
  const markerSteps = [];
  for (let i = 1; i < window.length; i++) {
    const a = window[i - 1], b = window[i];
    if (!valid(a) || !valid(b) || a.marker.count < 40 || b.marker.count < 40) continue;
    markerSteps.push({ frame: b.frame, wheel: b.wheel.y - a.wheel.y,
      marker: b.marker.y - a.marker.y });
  }
  const correlation = (xs, ys) => {
    const mx = xs.reduce((a, b) => a + b, 0) / xs.length;
    const my = ys.reduce((a, b) => a + b, 0) / ys.length;
    let xy = 0, xx = 0, yy = 0;
    for (let i = 0; i < xs.length; i++) {
      const x = xs[i] - mx, y = ys[i] - my;
      xy += x * y; xx += x * x; yy += y * y;
    }
    return xy / Math.sqrt(xx * yy);
  };
  const markerLag = {};
  for (let lag = -1; lag <= 1; lag++) {
    const xs = [], ys = [];
    for (let i = 0; i < markerSteps.length; i++) {
      const j = i + lag;
      if (j < 0 || j >= markerSteps.length ||
        Math.abs(markerSteps[j].frame - markerSteps[i].frame) !== Math.abs(lag)) continue;
      xs.push(markerSteps[i].wheel); ys.push(markerSteps[j].marker);
    }
    markerLag[lag] = correlation(xs, ys);
  }
  console.log(JSON.stringify({ file, fps: 60, window: [1, 4.6],
    inputFrames: window.length, goodFrames: good.length, adjacentPairs: steps.length,
    lost, wheel: stats('wheel'), paint: spareOnly ? undefined : stats('paint'),
    markerStepPairs: markerSteps.length, markerLag }));
}
