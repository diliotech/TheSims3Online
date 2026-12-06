const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { resolveSave, gameArguments, gameEnvironment, multiplayerEnvironment, preparePlayerSession } = require('./game-startup');
const {readGameLocales} = require('./game-locales');

test('multiplayer startup suppresses initial story progression and preserves save quoting', () => {
  assert.deepEqual(gameArguments('Sunset Valley.sims3'), ['-w', '-disablestoryprogression', '-SimWhileMinimized:true', '-tutorial:off', '-tutorialIntro:off', '-enableLifeEvents:false', '-enableLifeEventSharing:false', '-worldFile:"Sunset Valley.sims3"']);
  const fullscreen = gameArguments('Sunset Valley.sims3', {windowed: false});
  assert.equal(fullscreen.includes('-w'), false);
  assert.equal(fullscreen.includes('-SimWhileMinimized:true'), true);
});
test('old package autoload trigger is excluded from game environment', () => {
  const env = gameEnvironment({TS3_AUTOLOAD_SAVE:'legacy', TS3_TRACE_ONLY:'1', TS3_TEST_DOCUMENTS:'profile'});
  assert.equal(env.TS3_AUTOLOAD_SAVE, undefined);
  assert.equal(env.TS3_TRACE_ONLY, undefined);
  assert.equal(env.TS3_TEST_DOCUMENTS, 'profile');
});

test('game language is passed to windowed and fullscreen starts', () => {
  for (const locale of ['en-US', 'pt-BR', 'es-ES', 'es-MX', 'fr-fr', 'zh-hk']) {
    for (const windowed of [true, false])
      assert.ok(gameArguments('Sunset Valley.sims3', {locale, windowed}).includes(`-l:${locale}`));
  }
  assert.ok(!gameArguments('Sunset Valley.sims3').some(argument => argument.startsWith('-l:')));
  assert.throws(() => gameArguments('Sunset Valley.sims3', {locale: 'es-ES -w'}), /Invalid TS3 game locale/);
});

test('read available languages even from an unvalidated TS3.exe installation', () => {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-locales-'));
  try {
    const executable = path.join(directory, 'TS3.exe');
    assert.deepEqual(readGameLocales(executable), []);
    fs.writeFileSync(path.join(directory, 'Default.ini'), '[Config]\r\nlanguages=de-de\r\n[Version]\r\nlanguages=EN-US, fr-fr, zh-hk, FR-FR, invalid! ; comment\r\n');
    assert.deepEqual(readGameLocales(executable), ['en-us', 'fr-fr', 'zh-hk']);
  } finally {
    fs.unlinkSync(path.join(directory, 'Default.ini'));
    fs.rmdirSync(directory);
  }
});

test('single-instance startup preserves an explicit multiplayer opt-in', () => {
  const env = gameEnvironment({TS3_MP_SPAWN:'1', TS3_MP_PLAYER_ID:'host', TS3_MP_PLAYER_NAME:'Jogador 1', TS3_MP_PLAYER_SLOT:'1'});
  assert.equal(env.TS3_MP_SPAWN, '1');
  assert.equal(env.TS3_MP_PLAYER_ID, 'host');
  assert.equal(env.TS3_MP_PLAYER_NAME, 'Jogador 1');
  assert.equal(env.TS3_MP_PLAYER_SLOT, '1');
});

test('local multiplayer players always receive separate stable identities and slots', () => {
  const extra = {TS3_MP_SPAWN:'0', TS3_MP_PLAYER_ID:'inherited', TS3_MP_PLAYER_NAME:'Inherited', TS3_MP_PLAYER_SLOT:'8', TS3_AUTOLOAD_SAVE:'legacy'};
  const host = multiplayerEnvironment('host', 'Jogador 1', extra);
  const guest = multiplayerEnvironment('guest', 'Jogador 2', {...extra, TS3_TEST_DOCUMENTS:'guest-profile'});
  assert.equal(host.TS3_MP_SPAWN, '1');
  assert.equal(host.TS3_MP_PLAYER_ID, 'host');
  assert.equal(host.TS3_MP_PLAYER_NAME, 'Jogador 1');
  assert.equal(host.TS3_MP_PLAYER_SLOT, '1');
  assert.equal(guest.TS3_MP_SPAWN, '1');
  assert.equal(guest.TS3_MP_PLAYER_ID, 'guest');
  assert.equal(guest.TS3_MP_PLAYER_NAME, 'Jogador 2');
  assert.equal(guest.TS3_MP_PLAYER_SLOT, '2');
  assert.equal(guest.TS3_TEST_DOCUMENTS, 'guest-profile');
  assert.equal(guest.TS3_AUTOLOAD_SAVE, undefined);
});

test('launcher only accepts the two players supported by the current bootstrap', () => {
  for (const slot of [undefined, '0', '1', '3', '9', '1.5', 'invalid']) {
    assert.throws(() => multiplayerEnvironment('player3', 'Jogador 3', {TS3_MP_PLAYER_SLOT:slot}), /Identidade multiplayer/);
  }
  assert.throws(() => multiplayerEnvironment('../host', 'Jogador 1'), /Identidade multiplayer/);
  assert.throws(() => multiplayerEnvironment('host', 'Jogador\n1'), /Nome multiplayer/);
});

test('player exports share an existing session directory without deleting its contents', () => {
  const fixture = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-session-test-'));
  try {
    const directory = preparePlayerSession(fixture, '');
    assert.ok(path.isAbsolute(directory));
    const evidence = path.join(directory, 'player-1.package');
    fs.writeFileSync(evidence, 'export');
    assert.equal(preparePlayerSession(fixture, directory), directory);
    assert.equal(fs.readFileSync(evidence, 'utf8'), 'export');
    assert.throws(() => preparePlayerSession(fixture, path.join(fixture, 'missing')), /Sessao multiplayer ausente/);
    assert.throws(() => preparePlayerSession(fixture, evidence), /Sessao multiplayer ausente/);
    fs.unlinkSync(evidence);
    fs.rmdirSync(directory);
    fs.rmdirSync(path.dirname(directory));
    fs.rmdirSync(path.dirname(path.dirname(directory)));
  } finally {
    fs.rmdirSync(fixture);
  }
});
test('save is resolved within the selected documents profile', () => {
  const fixture = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-startup-test-'));
  const saves = path.join(fixture, 'Electronic Arts', 'The Sims 3', 'Saves');
  try {
    fs.mkdirSync(path.join(saves, 'Sunset Valley.sims3'), {recursive:true});
    assert.equal(resolveSave(fixture, ''), 'Sunset Valley.sims3');
    assert.equal(resolveSave(fixture, 'C:\\old-profile\\Saves\\Sunset Valley.sims3'), 'Sunset Valley.sims3');
    assert.throws(() => resolveSave(fixture, 'missing.sims3'), /Save ausente/);
  } finally {
    fs.rmdirSync(path.join(saves, 'Sunset Valley.sims3'));
    fs.rmdirSync(saves);
    fs.rmdirSync(path.dirname(saves));
    fs.rmdirSync(path.dirname(path.dirname(saves)));
    fs.rmdirSync(fixture);
  }
});
