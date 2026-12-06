const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const crypto = require('node:crypto');
const {applyPolicyText, validatePolicyText} = require('./session-policy');
const {localizedGameFolder} = require('./game-locales');

const RESOURCE_CONFIG = 'Priority 500\r\nPackedFile Packages/TS3MultiplayerObservation.package\r\n';
const MUSIC_PACKAGE_NAME = 'TS3MultiplayerLoadingMusic.package';
const TEXT_PACKAGE_NAME = 'TS3MultiplayerLoadingText.package';
const SCREEN_PACKAGE_NAME = 'TS3MultiplayerLoadingScreen.package';
const MARKER = '.ts3mp-profile.json';

function contains(parent, child) {
  const relative = path.relative(parent, child);
  return !path.isAbsolute(relative) && relative !== '..' && !relative.startsWith('..' + path.sep);
}
function noLinks(filename) {
  const parsed = path.parse(path.resolve(filename));
  let current = parsed.root;
  for (const piece of path.resolve(filename).slice(parsed.root.length).split(path.sep)) {
    current = path.join(current, piece);
    try {
      if (fs.lstatSync(current).isSymbolicLink()) throw Error(`Links nao sao permitidos no perfil temporario: ${current}`);
    } catch (error) {if (error.code === 'ENOENT') break; throw error;}
  }
}
function regularFile(filename, maximum) {
  noLinks(filename);
  const info = fs.lstatSync(filename);
  if (!info.isFile() || info.size > maximum) throw Error(`Arquivo do perfil invalido: ${filename}`);
}
function noTreeLinks(directory, allowedAlias, expectedTarget) {
  for (const entry of fs.readdirSync(directory, {withFileTypes: true})) {
    const filename = path.join(directory, entry.name), info = fs.lstatSync(filename);
    if (info.isSymbolicLink()) {
      if (filename === allowedAlias && fs.realpathSync(filename) === expectedTarget) continue;
      throw Error(`Limpeza recusada: link dentro do perfil temporario: ${filename}`);
    }
    if (info.isDirectory()) noTreeLinks(filename, allowedAlias, expectedTarget);
    else if (!info.isFile()) throw Error(`Limpeza recusada: arquivo especial no perfil temporario: ${filename}`);
  }
}

function createRuntimeProfile(sourceDocuments, {packageSource = path.resolve(__dirname, '../artifacts/TS3MultiplayerObservation-v35.package'),
  musicSource = null, textSource = null, screenSource = null, fullscreen = false, locale = process.env.TS3_GAME_LOCALE,
  runtimeRoot = path.join(process.env.LOCALAPPDATA || os.tmpdir(), 'TS3Multiplayer/runtime')} = {}) {
  sourceDocuments = path.resolve(sourceDocuments); runtimeRoot = path.resolve(runtimeRoot); packageSource = path.resolve(packageSource);
  if (musicSource) musicSource = path.resolve(musicSource);
  if (textSource) textSource = path.resolve(textSource);
  if (screenSource) screenSource = path.resolve(screenSource);
  if (runtimeRoot === path.parse(runtimeRoot).root || contains(sourceDocuments, runtimeRoot))
    throw Error('O diretorio temporario deve ficar separado dos documentos pessoais.');
  noLinks(runtimeRoot); regularFile(packageSource, 64 * 1024 * 1024);
  if (fs.statSync(packageSource).size === 0) throw Error('Pacote multiplayer vazio.');
  const packageHash = crypto.createHash('sha256').update(fs.readFileSync(packageSource)).digest('hex');
  if (musicSource) regularFile(musicSource, 64 * 1024 * 1024);
  if (textSource) regularFile(textSource, 64 * 1024 * 1024);
  if (screenSource) regularFile(screenSource, 64 * 1024 * 1024);
  const musicHash = musicSource ? crypto.createHash('sha256').update(fs.readFileSync(musicSource)).digest('hex') : null;
  const textHash = textSource ? crypto.createHash('sha256').update(fs.readFileSync(textSource)).digest('hex') : null;
  const screenHash = screenSource ? crypto.createHash('sha256').update(fs.readFileSync(screenSource)).digest('hex') : null;
  const resourceConfig = RESOURCE_CONFIG + (musicSource ? `PackedFile Packages/${MUSIC_PACKAGE_NAME}\r\n` : '') +
    (textSource ? `PackedFile Packages/${TEXT_PACKAGE_NAME}\r\n` : '') +
    (screenSource ? `PackedFile Packages/${SCREEN_PACKAGE_NAME}\r\n` : '');
  const sourceOptions = path.join(sourceDocuments, 'Electronic Arts/The Sims 3/Options.ini');
  noLinks(sourceOptions);
  let options = '[Options]\r\n';
  if (fs.existsSync(sourceOptions)) {regularFile(sourceOptions, 1024 * 1024); options = fs.readFileSync(sourceOptions, 'utf8');}
  options = applyPolicyText(options, {fullscreen});
  fs.mkdirSync(runtimeRoot, {recursive: true});
  const id = crypto.randomUUID(), directory = path.join(runtimeRoot, id);
  const documents = path.join(directory, 'Documents'), gameDirectory = path.join(documents, 'Electronic Arts/The Sims 3');
  const localizedFolder = localizedGameFolder(locale);
  const gameFolderAlias = localizedFolder ? path.join(documents, 'Electronic Arts', localizedFolder) : null;
  const marker = path.join(directory, MARKER);
  let disposed = false;
  function verifyIdentity() {
    const info = fs.lstatSync(directory);
    if (path.dirname(directory) !== runtimeRoot || !contains(runtimeRoot, directory) || directory === runtimeRoot ||
        directory === sourceDocuments || info.isSymbolicLink() || !info.isDirectory()) throw Error('Destino de limpeza do perfil temporario invalido.');
    noLinks(directory); regularFile(marker, 2048);
    const record = JSON.parse(fs.readFileSync(marker, 'utf8'));
    if (record.version !== 1 || record.id !== id || record.sourceDocuments !== sourceDocuments || path.basename(directory) !== id)
      throw Error('Identidade do perfil temporario alterada; limpeza recusada.');
  }
  function verify() {
    if (disposed) throw Error('Perfil temporario ja encerrado.');
    verifyIdentity();
    noLinks(gameDirectory);
    noTreeLinks(directory, gameFolderAlias, gameFolderAlias && fs.realpathSync(gameDirectory));
    if (gameFolderAlias && !fs.lstatSync(gameFolderAlias).isSymbolicLink()) throw Error('Invalid localized runtime folder alias.');
    const expectedEntries = [
      [gameDirectory, ['Library', 'Mods', 'Options.ini', 'Saves']],
      [path.join(gameDirectory, 'Mods'), ['Packages', 'Resource.cfg']],
      [path.join(gameDirectory, 'Mods/Packages'), ['TS3MultiplayerObservation.package', ...(musicSource ? [MUSIC_PACKAGE_NAME] : []),
        ...(textSource ? [TEXT_PACKAGE_NAME] : []), ...(screenSource ? [SCREEN_PACKAGE_NAME] : [])]]
    ];
    for (const [folder, expected] of expectedEntries) {
      if (!fs.lstatSync(folder).isDirectory()) throw Error(`Diretorio do perfil invalido: ${folder}`);
      if (JSON.stringify(fs.readdirSync(folder).sort()) !== JSON.stringify(expected.slice().sort()))
        throw Error(`Conteudo inesperado no perfil temporario: ${folder}`);
    }
    for (const name of ['Saves', 'Library']) {
      if (!fs.lstatSync(path.join(gameDirectory, name)).isDirectory()) throw Error(`Diretorio do perfil invalido: ${name}`);
    }
    const runtimeOptions = path.join(gameDirectory, 'Options.ini');
    regularFile(runtimeOptions, 1024 * 1024);
    validatePolicyText(fs.readFileSync(runtimeOptions, 'utf8'), {fullscreen});
    const resource = path.join(gameDirectory, 'Mods/Resource.cfg');
    regularFile(resource, 1024);
    if (fs.readFileSync(resource, 'utf8') !== resourceConfig) throw Error('Resource.cfg do perfil temporario alterado.');
    for (const filename of [packageSource, path.join(gameDirectory, 'Mods/Packages/TS3MultiplayerObservation.package')]) {
      regularFile(filename, 64 * 1024 * 1024);
      if (crypto.createHash('sha256').update(fs.readFileSync(filename)).digest('hex') !== packageHash)
        throw Error('Pacote multiplayer do perfil temporario alterado.');
    }
    if (musicSource) for (const filename of [musicSource, path.join(gameDirectory, 'Mods/Packages', MUSIC_PACKAGE_NAME)]) {
      regularFile(filename, 64 * 1024 * 1024);
      if (crypto.createHash('sha256').update(fs.readFileSync(filename)).digest('hex') !== musicHash)
        throw Error('Pacote de musica do perfil temporario alterado.');
    }
    if (textSource) for (const filename of [textSource, path.join(gameDirectory, 'Mods/Packages', TEXT_PACKAGE_NAME)]) {
      regularFile(filename, 64 * 1024 * 1024);
      if (crypto.createHash('sha256').update(fs.readFileSync(filename)).digest('hex') !== textHash)
        throw Error('Pacote de textos do perfil temporario alterado.');
    }
    if (screenSource) for (const filename of [screenSource, path.join(gameDirectory, 'Mods/Packages', SCREEN_PACKAGE_NAME)]) {
      regularFile(filename, 64 * 1024 * 1024);
      if (crypto.createHash('sha256').update(fs.readFileSync(filename)).digest('hex') !== screenHash)
        throw Error('Pacote da tela de carregamento do perfil temporario alterado.');
    }
    return true;
  }
  function dispose() {
    if (disposed) return false;
    try {fs.lstatSync(directory);} catch (error) {if (error.code === 'ENOENT') {disposed = true; return false;} throw error;}
    verifyIdentity();
    noLinks(gameDirectory);
    noTreeLinks(directory, gameFolderAlias, gameFolderAlias && fs.existsSync(gameDirectory) ? fs.realpathSync(gameDirectory) : null);
    fs.rmSync(directory, {recursive: true, force: false}); disposed = true;
    return true;
  }
  fs.mkdirSync(directory);
  try {
    fs.writeFileSync(marker, JSON.stringify({version: 1, id, sourceDocuments}) + '\n', {flag: 'wx'});
    for (const subdirectory of ['Saves', 'Library', 'Mods/Packages']) fs.mkdirSync(path.join(gameDirectory, subdirectory), {recursive: true});
    if (gameFolderAlias) fs.symlinkSync(gameDirectory, gameFolderAlias, 'junction');
    fs.writeFileSync(path.join(gameDirectory, 'Options.ini'), options, {flag: 'wx'});
    fs.writeFileSync(path.join(gameDirectory, 'Mods/Resource.cfg'), resourceConfig, {flag: 'wx'});
    fs.copyFileSync(packageSource, path.join(gameDirectory, 'Mods/Packages/TS3MultiplayerObservation.package'), fs.constants.COPYFILE_EXCL);
    if (musicSource) fs.copyFileSync(musicSource, path.join(gameDirectory, 'Mods/Packages', MUSIC_PACKAGE_NAME), fs.constants.COPYFILE_EXCL);
    if (textSource) fs.copyFileSync(textSource, path.join(gameDirectory, 'Mods/Packages', TEXT_PACKAGE_NAME), fs.constants.COPYFILE_EXCL);
    if (screenSource) fs.copyFileSync(screenSource, path.join(gameDirectory, 'Mods/Packages', SCREEN_PACKAGE_NAME), fs.constants.COPYFILE_EXCL);
  } catch (error) {
    try {dispose();} catch { /* Preserve a folder whose ownership cannot be verified. */ }
    throw error;
  }
  return Object.freeze({documents, gameDirectory, directory, sourceDocuments, verify, dispose});
}

module.exports = {createRuntimeProfile};
