// Read-only game discovery for the graphical launcher. Setup remains a separate action.
const fs = require('node:fs');
const path = require('node:path');
const {findGame} = require('./setup-multiplayer');
const {assertSupportedGameVersion, readGameVersion} = require('./game-version-policy');
const {readGameLocales} = require('./game-locales');

const root = path.resolve(__dirname, '..');
const configFile = path.join(root, 'multiplayer.config.json');
const compatibilityFile = path.join(root, 'artifacts/server-compatibility.json');

function preparedBuildMatches() {
  try {
    const installed = JSON.parse(fs.readFileSync(compatibilityFile, 'utf8'));
    const mod = JSON.parse(fs.readFileSync(path.join(root, 'release/manifest.json'), 'utf8'));
    return installed.mod === mod.sha256 && mod.includesNoIntro === true;
  } catch { return false; }
}

function check(gamePath = null) {
  let existing;
  try {existing = fs.existsSync(configFile) ? JSON.parse(fs.readFileSync(configFile, 'utf8')) : null;}
  catch (error) {return {status: 'error', message: `Invalid multiplayer configuration: ${error.message}`};}
  let game;
  try {game = findGame(gamePath ? {game: gamePath} : {}, existing);}
  catch (error) {return {status: 'missing', message: error.message};}
  const locales = readGameLocales(game);
  try {
    const actual = assertSupportedGameVersion(game);
    const setupNeeded = !existing || !existing.gameExecutable ||
      path.resolve(existing.gameExecutable) !== game || !preparedBuildMatches();
    return {status: 'ready', game, version: actual.version, setupNeeded, locales};
  } catch (error) {
    let version = '';
    try {version = readGameVersion(game).version;} catch { /* Keep the original diagnostic. */ }
    return {status: 'unsupported', game, version, locales, message: error.message};
  }
}

if (require.main === module) {
  const args = process.argv.slice(2);
  const result = args.length === 0 ? check() : args.length === 2 && args[0] === '--game' ? check(args[1]) :
    {status: 'error', message: 'Usage: node tools/check-launcher-game.js [--game TS3W.exe]'};
  console.log(`TS3_LAUNCHER_GAME\t${JSON.stringify(result)}`);
}

module.exports = {check};
