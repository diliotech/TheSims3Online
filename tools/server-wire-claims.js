const {wireTokens, httpError} = require('./network-artifact-store');
const BASE = 0x5453335000000000n;
const liveBuyType = 'TS3MultiplayerObservation|TS3MultiplayerObservation.Bootstrap+LiveBuy';
const integer = value => {
  if (!/^\d{1,20}$/.test(value || '') || BigInt(value) > 0xffffffffffffffffn) throw httpError(422, 'invalid-wire-id');
  return BigInt(value);
};

function deriveClaims(payload, owner) {
  const claims = new Set([`sim:${owner}`]); let nodes = 0;
  function reference(id) {
    const value = integer(id);
    if (value > BASE && value <= BASE + 8n) claims.add(`sim:${value}`);
    else if (value && value !== 0xffffffffffffffffn) claims.add(`object:${value}`);
  }
  function parse(tokens, fingerprint = false) {
    let offset = 0;
    const next = () => {if (offset >= tokens.length) throw httpError(422, 'truncated-wire-claims'); return tokens[offset++];};
    const count = () => {const text = next(); if (!/^\d+$/.test(text) || Number(text) > 4096) throw httpError(422, 'wire-collection-bound'); return Number(text);};
    function fields(depth) { const length = count(); for (let i = 0; i < length; ++i) {next(); next(); value(depth + 1);} }
    function value(depth) {
      if (++nodes > 200000 || depth > 14) throw httpError(422, 'wire-claims-bound');
      const tag = next();
      if (tag === 'null') return;
      if (['ref', 'guid', 'str', 'bool', 'char', 'f32', 'f64', 'dec'].includes(tag)) {next(); return;}
      if (tag === 'int') {next(); next(); return;}
      if (tag === 'game') {reference(next()); next(); return;}
      if (tag === 'sim') {const sim = integer(next()); if (sim <= BASE || sim > BASE + 8n) throw httpError(422, 'non-player-sim-claim'); claims.add(`sim:${sim}`); return;}
      if (tag === 'inventory') {const origin = integer(next()), token = integer(next()); next(); claims.add(`item:${origin}:${token}`); if (origin > BASE && origin <= BASE + 8n) claims.add(`sim:${origin}`); return;}
      if (tag === 'personalphone') {claims.add(`sim:${integer(next())}`); next(); return;}
      if (tag === 'household') {const slot = count(); if (slot < 1 || slot > 8) throw httpError(422, 'household-claim-slot'); claims.add(`sim:${BASE + BigInt(slot)}`); return;}
      if (tag === 'terrain') {next(); next(); return;}
      if (tag === 'lot' || tag === 'worldlot') {next(); next(); integer(next()); return;}
      if (tag === 'enum') {next(); value(depth + 1); return;}
      if (tag === 'guidref') {value(depth + 1); return;}
      const values = {relationship: 2, v2: 2, v3: 3, res: 3, hit: 4}[tag];
      if (values) {for (let i = 0; i < values; ++i) value(depth + 1); return;}
      if (tag === 'record') {count(); next(); fields(depth + 1); return;}
      if (tag === 'array' || tag === 'list' || tag === 'dict') {
        count(); next(); const length = count() * (tag === 'dict' ? 2 : 1);
        for (let i = 0; i < length; ++i) value(depth + 1); return;
      }
      throw httpError(422, 'unsupported-wire-claim-tag');
    }
    if (fingerprint) {next(); fields(0);}
    else {
      if (next() !== 'TS3IW4') throw httpError(422, 'interaction-version-mismatch');
      next(); parse(wireTokens(next()), true); const interaction = next();
      for (let i = 0; i < 8; ++i) value(0);
      if (tokens[offset] !== 'bool') throw httpError(422, 'wire-destination-flag');
      next(); const destination = next(); if (destination !== '0' && destination !== '1') throw httpError(422, 'wire-destination-flag');
      if (destination === '1') value(0);
      if (interaction !== liveBuyType) fields(0);
      else {
        let lot = 0n;
        const length = count();
        for (let i = 0; i < length; ++i) {
          const owner = next(), name = next();
          if (owner !== liveBuyType || name !== 'mLot') {value(1); continue;}
          if (lot || next() !== 'int' || next() !== 'mscorlib|System.UInt64')
            throw httpError(422, 'live-buy-invalid-lot-field');
          lot = integer(next());
          if (!lot) throw httpError(422, 'live-buy-invalid-lot-id');
        }
        if (!lot) throw httpError(422, 'live-buy-missing-lot');
        claims.add(`object:${0x54534c0000000000n | (lot & 0x000000ffffffffffn)}`);
      }
    }
    if (offset !== tokens.length) throw httpError(422, 'trailing-wire-claims');
  }
  parse(wireTokens(payload));
  return claims;
}

function readClaimSidecar(payload, sim, command, checksum, derived) {
  const tokens = wireTokens(payload);
  if (tokens[0] !== 'TS3CLAIM1' || tokens[1] !== sim || tokens[2] !== command || tokens[3] !== checksum ||
      !/^\d{1,4}$/.test(tokens[4] || '') || tokens.length !== 5 + Number(tokens[4]) || Number(tokens[4]) > 128)
    throw httpError(422, 'claim-sidecar-identity');
  const result = new Set(derived);
  for (const claim of tokens.slice(5)) {
    if (!/^(sim:\d{1,20}|object:\d{1,20}|item:\d{1,20}:\d{1,20})$/.test(claim)) throw httpError(422, 'claim-sidecar-resource');
    // Only additive claims are accepted. A sidecar cannot remove references
    // found in the typed graph; current inventory owners are extra Sim locks.
    if (claim.startsWith('sim:')) {
      const id = integer(claim.slice(4)); if (id <= BASE || id > BASE + 8n) throw httpError(422, 'claim-sidecar-sim');
    } else if (!derived.has(claim)) throw httpError(422, 'claim-sidecar-unproven-object');
    result.add(claim);
  }
  return [...result].sort();
}

module.exports = {deriveClaims, readClaimSidecar};
