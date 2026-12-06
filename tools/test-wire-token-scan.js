const assert = require('node:assert/strict');
const fs = require('node:fs');
const {performance} = require('node:perf_hooks');
const {wireTokens, httpError} = require('./network-artifact-store');

function reference(text, limit = 200000) {
  const values = [];
  let offset = 0;
  while (offset < text.length) {
    const colon = text.indexOf(':', offset);
    if (colon < offset || !/^\d{1,8}$/.test(text.slice(offset, colon))) throw httpError(422, 'invalid-wire-token');
    const size = Number(text.slice(offset, colon));
    offset = colon + 1;
    if (offset + size > text.length || values.length >= limit) throw httpError(422, 'invalid-wire-token-bound');
    values.push(text.slice(offset, offset + size));
    offset += size;
  }
  return values;
}

function outcome(parse, text, limit) {
  try { return parse(text, limit); }
  catch (error) { return [error.status, error.message]; }
}

function wire(values) {
  return values.map(value => `${value.length}:${value}`).join('');
}

let checks = 0;
function check(text, limit) {
  assert.deepEqual(outcome(wireTokens, text, limit), outcome(reference, text, limit));
  ++checks;
}

for (const prefix of ['', '0', '00000000', '000000000', '8', '00000008', '99999999',
  '-1', '+1', '１', '1 ', ' 1', '1\n', '\r1', 'ab', '18446744073709551615'])
  for (const tail of ['', ':', ':mesh:α😀', ':0:0:0:0:0:', '::::', '1:😀'])
    for (const limit of [undefined, 0, 1, 12]) check(prefix + tail, limit);

const alphabet = ['0', '1', '2', '9', ':', '\n', 'é', '\0', '😀'];
let seed = 0x29db6712;
function random(maximum) {
  seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
  return (seed >>> 16) % maximum;
}
for (let iteration = 0; iteration < 3000; ++iteration) {
  const fields = Array.from({length: random(12)}, () =>
    Array.from({length: random(18)}, () => alphabet[random(alphabet.length)]).join(''));
  const original = wire(fields);
  check(original, random(14));
  const offset = random(original.length + 1);
  check(original.slice(0, offset) + alphabet[random(alphabet.length)] + original.slice(offset + 1));
}

const surface = ['4', '120', '159', '0', '0', '2093027101', '1', '11720834', '0', '60',
  ...Array(15).fill('4294967295')];
const fullBatch = wire(['TS3SURF1', '6076256740943331329', '4294967305', '650770281484863344', '512',
  ...Array.from({length: 512}, () => surface).flat()]);
check(fullBatch);
check(fullBatch, 12804);
for (const filename of process.argv.slice(2)) check(fs.readFileSync(filename, 'utf8'));
console.log(`${checks} wire-token equivalence checks passed`);

function sample(parse) {
  for (let i = 0; i < 15; ++i) parse(fullBatch);
  const times = [];
  for (let run = 0; run < 5; ++run) {
    const start = performance.now();
    for (let i = 0; i < 100; ++i) parse(fullBatch);
    times.push(performance.now() - start);
  }
  return times.sort((a, b) => a - b)[2];
}

console.log(`512 surface cells × 100 parses (median ms): ${sample(reference).toFixed(1)} → ${sample(wireTokens).toFixed(1)}`);
