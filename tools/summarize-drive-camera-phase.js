const fs = require('node:fs');
for (const file of process.argv.slice(2)) {
  const { mode, rows } = JSON.parse(fs.readFileSync(file, 'utf8'));
  const axis = mode === 7 ? 'y' : 'x';
  const sample = rows.filter(r => r.sec >= 1.2 && r.sec <= 3.5 &&
    r.car.n > (mode === 7 ? 4000 : 6000) && r.marker.n > 60);
  const car = sample.map(r => r.car[axis]);
  const marker = sample.map(r => r.marker[axis]);
  const diffCar = car.slice(1).map((v, i) => v - car[i]);
  const diffMarker = marker.slice(1).map((v, i) => v - marker[i]);
  const corr = (xs, ys) => {
    const mx = xs.reduce((a, b) => a + b, 0) / xs.length;
    const my = ys.reduce((a, b) => a + b, 0) / ys.length;
    let xy = 0, xx = 0, yy = 0;
    for (let i = 0; i < xs.length; i++) {
      const x = xs[i] - mx, y = ys[i] - my;
      xy += x * y; xx += x * x; yy += y * y;
    }
    return xy / Math.sqrt(xx * yy);
  };
  const percentile = (xs, p) => {
    const sorted = xs.slice().sort((a, b) => a - b);
    return sorted[Math.ceil(sorted.length * p) - 1];
  };
  const lagCorrelations = {};
  for (let lag = -4; lag <= 4; lag++) {
    const xs = [], ys = [];
    for (let i = 0; i < diffCar.length; i++) {
      const j = i + lag;
      if (j < 0 || j >= diffMarker.length) continue;
      xs.push(diffCar[i]); ys.push(diffMarker[j]);
    }
    lagCorrelations[lag] = +corr(xs, ys).toFixed(3);
  }
  const offsets = car.map((v, i) => v - marker[i]);
  const sortedOffsets = offsets.slice().sort((a, b) => a - b);
  let label = null;
  if (mode === 7) {
    const labeled = sample.filter(r => r.label);
    const carSteps = [], markerSteps = [], labelSteps = [];
    for (let i = 1; i < labeled.length; i++) {
      if (labeled[i].frame !== labeled[i - 1].frame + 1) continue;
      carSteps.push(labeled[i].car.y - labeled[i - 1].car.y);
      markerSteps.push(labeled[i].marker.y - labeled[i - 1].marker.y);
      labelSteps.push(labeled[i].label.y - labeled[i - 1].label.y);
    }
    label = { frames: labeled.length, carMarkerCorrelation: corr(carSteps, markerSteps),
      carLabelCorrelation: corr(carSteps, labelSteps),
      p95Step: { car: percentile(carSteps.map(Math.abs), .95),
        marker: percentile(markerSteps.map(Math.abs), .95),
        label: percentile(labelSteps.map(Math.abs), .95) },
      verticalRange: [Math.min(...labeled.map(r => r.label.y)),
        Math.max(...labeled.map(r => r.label.y))] };
  } else {
    const initial = sample.filter(r => r.sec >= 1.3 && r.sec <= 2.0);
    const edgeSteps = [], markerSteps = [], trunkSteps = [];
    for (let i = 1; i < initial.length; i++) {
      if (initial[i].frame !== initial[i - 1].frame + 1) continue;
      edgeSteps.push(initial[i].car.maxX - initial[i - 1].car.maxX);
      markerSteps.push(initial[i].marker.x - initial[i - 1].marker.x);
      trunkSteps.push(initial[i].trunk.x - initial[i - 1].trunk.x);
    }
    const leadEdgeLag = {};
    for (let lag = -3; lag <= 3; lag++) {
      const xs = [], ys = [];
      for (let i = 0; i < edgeSteps.length; i++) {
        const j = i + lag;
        if (j >= 0 && j < markerSteps.length) {
          xs.push(edgeSteps[i]); ys.push(markerSteps[j]);
        }
      }
      leadEdgeLag[lag] = +corr(xs, ys).toFixed(3);
    }
    label = { initialFrames: initial.length, leadEdgeLag,
      carFrontRange: [Math.min(...initial.map(r => r.car.maxX)),
        Math.max(...initial.map(r => r.car.maxX))],
      markerRange: [Math.min(...initial.map(r => r.marker.x)),
        Math.max(...initial.map(r => r.marker.x))],
      trunkRange: [Math.min(...initial.map(r => r.trunk.x)),
        Math.max(...initial.map(r => r.trunk.x))],
      edgeTrunkCorrelation: corr(edgeSteps, trunkSteps) };
  }
  console.log(JSON.stringify({ file, mode, axis, frames: sample.length,
    lagCorrelations, offsetRange: [sortedOffsets[0], sortedOffsets.at(-1)],
    offsetMedian: sortedOffsets[Math.floor(sortedOffsets.length / 2)], label }));
}
