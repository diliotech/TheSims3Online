const fs = require('node:fs');
const path = require('node:path');
const { randomUUID } = require('node:crypto');
const {gameLocalePattern} = require('./game-locales');

function resolveSave(documents, configured = process.env.TS3_AUTOLOAD_SAVE) {
  const saves = path.join(documents, 'Electronic Arts', 'The Sims 3', 'Saves');
  const candidates = fs.readdirSync(saves, { withFileTypes: true })
    .filter(entry => entry.isDirectory() && /\.sims3$/i.test(entry.name))
    .map(entry => entry.name);
  const requested = configured ? path.win32.basename(configured) : null;
  const name = requested || (candidates.includes('Sunset Valley.sims3') ? 'Sunset Valley.sims3' : candidates[0]);
  if (!name || !candidates.includes(name)) throw Error(`Save ausente em ${saves}: ${name || '(nenhum)'}`);
  if (/["\r\n]/.test(name)) throw Error('Nome de save invalido para worldFile.');
  return name;
}

function gameArguments(save, {windowed = true, locale = ''} = {}) {
  if (locale && !gameLocalePattern.test(locale)) throw Error('Invalid TS3 game locale.');
  // Keep EA's own argument quoting by selecting windowsVerbatimArguments in spawn.
  // This is a presence switch: ':false' would still suppress initial story progression.
  return [...(windowed ? ['-w'] : []), ...(locale ? [`-l:${locale}`] : []), '-disablestoryprogression', '-SimWhileMinimized:true', '-tutorial:off', '-tutorialIntro:off', '-enableLifeEvents:false', '-enableLifeEventSharing:false', `-worldFile:"${save}"`];
}

function gameEnvironment(extra = {}) {
  const env = { ...process.env, ...extra };
  delete env.TS3_AUTOLOAD_SAVE;
  delete env.TS3_TRACE_ONLY;
  return env;
}

function multiplayerEnvironment(playerId, playerName, extra = {}) {
  const slots = {host: 1, guest: 2};
  if (typeof playerId !== 'string' || !Object.hasOwn(slots, playerId)) {
    throw Error('Identidade multiplayer invalida: use host ou guest (slots 1 e 2).');
  }
  if (typeof playerName !== 'string' || !playerName.trim() || /[\r\n\0]/.test(playerName) || playerName.length > 64) {
    throw Error('Nome multiplayer invalido.');
  }
  // Keep the two local players stable even when this shell inherited another slot.
  const slot = slots[playerId];
  return gameEnvironment({
    ...extra,
    TS3_MP_SPAWN: '1',
    TS3_MP_PLAYER_ID: playerId,
    TS3_MP_PLAYER_NAME: playerName.trim(),
    TS3_MP_PLAYER_SLOT: String(slot),
  });
}

function preparePlayerSession(root, configured = process.env.TS3_MP_SESSION_DIR) {
  if (configured) {
    const existing = path.resolve(configured);
    if (!fs.existsSync(existing) || !fs.statSync(existing).isDirectory()) throw Error(`Sessao multiplayer ausente: ${existing}`);
    return existing;
  }
  const directory = path.join(path.resolve(root), 'artifacts', 'player-sessions', `${Date.now()}-${randomUUID()}`);
  fs.mkdirSync(directory, {recursive: true});
  return directory;
}

module.exports = { resolveSave, gameArguments, gameEnvironment, multiplayerEnvironment, preparePlayerSession };
