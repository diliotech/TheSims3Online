const assert = require('node:assert/strict');
const {readSamples, compare} = require('./compare-player-profiles');
function sample(reporter, fields = {}) {
  const row = {session: 'room-uuid', phase: 'action', source: '6076256740943331329', id: '4294971531',
    order: '53', slot: '1', generations: '1,2', domain: 'skills', hash: '0123456789ABCDEF', values: 'F:1:52.5', ...fields};
  return '2026-12-01 22:14:55.206 profile-state session=' + row.session + ' reporter=' + reporter +
    ' phase=' + row.phase + ' source=' + row.source + ' id=' + row.id + ' order=' + row.order +
    ' slot=' + row.slot + ' generations=' + row.generations + ' domain=' + row.domain + ' hash=' + row.hash + ' values=' + row.values;
}
async function test() {
  const left = await readSamples([sample(1), sample(1), sample(1, {domain: 'career', values: 'none'}),
    sample(1, {phase: 'ready', domain: 'traits', values: ''})]);
  const right = await readSamples([sample(2, {hash: 'AAAAAAAAAAAAAAAA', values: 'F:2:0'}),
    sample(2, {domain: 'career', values: 'none'}), sample(2, {phase: 'ready', domain: 'traits', values: ''})]);
  const result = compare(left, right);
  assert.equal(result.compared, 3);
  assert.equal(result.unpaired, 0);
  assert.equal(result.differences.length, 1);
  assert.equal(result.differences[0].domain, 'skills');
  assert.equal(result.differences[0].replicas[2].values, 'F:2:0');
  const drainLeft = await readSamples([sample(1, {phase: 'drain', order: '0'}), sample(1)]);
  const drainRight = await readSamples([sample(2, {phase: 'drain', order: '0'})]);
  assert.equal(compare(drainLeft, drainRight).compared, 1, 'both local drains survive a failure before finalization');
  assert.equal(compare(drainLeft, drainRight).unpaired, 1, 'a local drain cannot substitute for the missing final receipt');
  assert.throws(() => compare(left, left), /distinct/);
  await assert.rejects(readSamples([sample(1), sample(2)]), /single/);
  for (const change of [{session: 'elsewhere'}, {id: '100'}, {order: '55'}, {slot: '2'},
    {generations: '1,3'}, {source: '222'}, {phase: 'ready'}, {domain: 'traits'}]) {
    const other = await readSamples([sample(2, change)]);
    const one = await readSamples([sample(1)]);
    assert.equal(compare(one, other).status, 'insufficient-evidence');
    assert.equal(compare(one, other).unpaired, 2);
  }
  const ambiguous = await readSamples([sample(2), sample(2, {hash: 'AAAAAAAAAAAAAAAA'})]);
  assert.equal(compare(left, ambiguous).ambiguous, 1);
  assert.equal(compare(left, ambiguous).differences.length, 0);
  const oldLog = await readSamples(['No profile-state telemetry here.']);
  assert.equal(compare(oldLog, oldLog).status, 'insufficient-evidence');
  console.log('Profile diagnostics passed: paired domains, read-only differences, distinct slots, event and incarnation isolation, repeated and missing observations.');
}
test().catch(error => {console.error(error); process.exitCode = 1;});
