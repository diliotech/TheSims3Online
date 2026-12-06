const assert = require('node:assert/strict');
const path = require('node:path');
const {deriveClaims, readClaimSidecar} = require('./server-wire-claims');
const {ActionCoordinator} = require('./server-action-coordinator');
const {readPlacement} = require('./live-buy-placements');

const player1 = String(0x5453335000000001n);
const player2 = String(0x5453335000000002n);
const type = 'TS3MultiplayerObservation|TS3MultiplayerObservation.Bootstrap+LiveBuy';
const encode = values => values.map(value => `${String(value).length}:${value}`).join('');
const lotField = value => [type, 'mLot', 'int', 'mscorlib|System.UInt64', String(value)];
const lotClaim = lot => `object:${0x54534c0000000000n | BigInt(lot)}`;
const payload = (player, fields, interaction = type) => {
  const definition = type + '+Definition';
  return encode(['TS3IW4', definition, encode([definition, 0]), interaction, 'game', player, 'Sim',
    ...Array(7).fill('null'), 'bool', 0, fields.length, ...fields.flat()]);
};
const getClaims = (player, lot) => deriveClaims(payload(player, [lotField(lot)]), player);
const claims1 = getClaims(player1, 100);
const claims2 = getClaims(player2, 100);
const claims3 = getClaims(player2, 200);
assert.deepEqual([...claims1], [`sim:${player1}`, lotClaim(100)]);
assert.deepEqual([...claims2], [`sim:${player2}`, lotClaim(100)]);
assert.deepEqual([...claims3], [`sim:${player2}`, lotClaim(200)]);
assert.deepEqual([...deriveClaims(payload(player1, [lotField(100)], 'Other'), player1)], [`sim:${player1}`]);
assert.throws(() => deriveClaims(payload(player1, []), player1), /live-buy-missing-lot/);
assert.throws(() => deriveClaims(payload(player1, [lotField(0)]), player1), /live-buy-invalid-lot-id/);
assert.throws(() => deriveClaims(payload(player1, [lotField(100), lotField(200)]), player1), /live-buy-invalid-lot-field/);
assert.throws(() => deriveClaims(payload(player1, [[type, 'mLot', 'int', 'mscorlib|System.Int64', 1]]), player1), /live-buy-invalid-lot-field/);
assert.throws(() => deriveClaims(payload(player1, [lotField(1n << 64n)]), player1), /invalid-wire-id/);
const sidecar = encode(['TS3CLAIM1', player1, '1', '123', 1, lotClaim(100)]);
assert.deepEqual(readClaimSidecar(sidecar, player1, '1', '123', claims1), [...claims1].sort());
assert.throws(() => readClaimSidecar(encode(['TS3CLAIM1', player1, '1', '123', 1, lotClaim(200)]),
  player1, '1', '123', claims1), /claim-sidecar-unproven-object/);

const grants = [];
const coordinator = new ActionCoordinator({grant: event => grants.push(event)});
const action1 = {sim: player1, actor: '1', source: 'session1'};
const action2 = {sim: player2, actor: '2', source: 'session2'};
const recipients = ['session1', 'session2'];
assert.equal(coordinator.propose(action1, [...claims1], recipients).granted, true);
assert.equal(coordinator.propose(action2, [...claims2], recipients).deferred, true);
coordinator.drained(action1, 'session1');
assert.deepEqual(grants, []);
coordinator.drained(action1, 'session2');
assert.deepEqual(grants, [action2]);
assert.equal(coordinator.propose(action1, [...claims1], recipients).granted, false);

const parallel = new ActionCoordinator();
assert.equal(parallel.propose(action1, [...claims1], recipients).granted, true);
assert.equal(parallel.propose(action2, [...claims3], recipients).granted, true);

const fireplaceId = 0x5453420000000001n;
const placementEvent = {sim: player1, actor: '15'};
const basePlacement = [player1, 15, fireplaceId, 100, 'new', 0x319e4f1d, 0, 128, 0, 10, 0, 20, 1, 0, 0, ''];
const chimneyPart = ['part', 0x319e4f1d, 0, 129, 1, 10, 3, 20, 1, 0, 0, '<preset/>'];
const multipart = (recipe, placement = basePlacement) =>
  readPlacement(encode(['TS3BUY2', ...placement, encode(recipe)]), placementEvent, new Map());
assert.equal(readPlacement(encode(['TS3BUY1', ...basePlacement]), placementEvent, new Map()).id, String(fireplaceId));
assert.equal(multipart([2, 'root', ...chimneyPart]).id, String(fireplaceId));
assert.equal(multipart([1, 'root']).lot, '100');
assert.equal(multipart([2, ...chimneyPart, 'root']).mode, 'new');
for (const badRecipe of [
  [2, 'root', 'root'],
  [2, 'root'],
  [25, 'root'],
  [2, 'root', ...chimneyPart, 'extra'],
  [2, 'root', ...chimneyPart.map((value, i) => i === 1 ? 1 : value)],
  [2, 'root', ...chimneyPart.map((value, i) => i === 5 ? 30 : value)],
  [2, 'root', ...chimneyPart.map((value, i) => i === 8 ? 0 : value)]
]) assert.throws(() => multipart(badRecipe), /buy-fireplace-invalid-recipe/);
assert.throws(() => multipart([1, 'root'], basePlacement.map((value, i) => i === 4 ? 'remove' : value)),
  /buy-fireplace-invalid-recipe/);
const removedPlacement = new Map([[String(fireplaceId),
  {mode: 'remove', lot: '100', type: String(0x319e4f1d), group: '0', instance: '128'}]]);
const fireplaceWire = placement => encode(['TS3BUY2', ...placement, encode([2, 'root', ...chimneyPart])]);
assert.equal(readPlacement(fireplaceWire(basePlacement), placementEvent, removedPlacement), null);
const restoredPlacement = basePlacement.map((value, index) => index === 2 ? fireplaceId + 1n : value);
assert.equal(readPlacement(fireplaceWire(restoredPlacement), placementEvent, removedPlacement).id, String(fireplaceId + 1n));

if (process.argv[2]) require('./embed-nointro').verifyEmbeddedNoIntro(path.resolve(process.argv[2]));
console.log('Compra ao vivo: verificações de claims, concorrência, repetição e lareiras compostas passaram.');
