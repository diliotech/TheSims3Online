const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const http = require('node:http');
const https = require('node:https');
const os = require('node:os');
const {pipeline} = require('node:stream/promises');
const {Transform} = require('node:stream');
const {readResumeIdentity, rememberResumeIdentity, recoveryBootstrap, assertProfileAvailable} = require('./network-recovery-client');
const {assertSupportedGameVersion} = require('./game-version-policy');
const {canonicalPlayerName} = require('./player-name');
const root = path.resolve(__dirname, '..');
const protocol = 'TS3-MULTIPLAYER/2';
const hash = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
const fileHash = async file => {
  const digest = crypto.createHash('sha256');
  for await (const chunk of fs.createReadStream(file)) digest.update(chunk);
  return digest.digest('hex');
};

function loadConfig(file = process.env.TS3_MP_CONFIG || path.join(root, 'multiplayer.config.json')) {
  const config = JSON.parse(fs.readFileSync(path.resolve(file), 'utf8'));
  config.serverUrl = process.env.TS3_MP_SERVER_URL || config.serverUrl;
  config.bridgeIdentity = process.env.TS3_MP_BRIDGE_IDENTITY || null;
  config.room = process.env.TS3_MP_ROOM_ID || config.room;
  config.playerName = process.env.TS3_MP_PLAYER_NAME || config.playerName;
  config.gameExecutable = path.resolve(process.env.TS3_GAME_EXE || config.gameExecutable);
  config.documents = path.resolve(config.documents || path.join(process.env.USERPROFILE || os.homedir(), 'Documents'));
  const url = new URL(config.serverUrl);
  if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.pathname !== '/' || url.search || url.hash)
    throw Error('serverUrl deve ser http(s)://servidor:porta, sem caminho ou credenciais.');
  config.serverUrl = url.origin;
  if (!/^[a-zA-Z0-9_-]{1,64}$/.test(config.room)) throw Error('Nome da sala invalido.');
  config.playerName = canonicalPlayerName(config.playerName);
  if (!config.playerName) throw Error('Nome de jogador invalido: use 2 a 24 letras latinas ou numeros, separados por espacos simples.');
  for (const option of ['openCasWhenNoSavedSim', 'recoverPersonalSim']) {
    if (config[option] === undefined) config[option] = true;
    if (typeof config[option] !== 'boolean') throw Error(`${option} deve ser true ou false.`);
  }
  return config;
}

function request(serverUrl, route, {method = 'GET', token, body, timeout = 15000} = {}) {
  const url = new URL(route, serverUrl);
  const bytes = body === undefined ? null : Buffer.from(JSON.stringify(body));
  return new Promise((resolve, reject) => {
    const req = (url.protocol === 'https:' ? https : http).request(url, {
      method, headers: {...(token ? {Authorization: `Bearer ${token}`} : {}), ...(bytes ? {'Content-Type': 'application/json', 'Content-Length': bytes.length} : {})},
    }, res => {
      let size = 0; const chunks = [];
      res.on('data', chunk => {size += chunk.length; if (size > 2 * 1024 * 1024) res.destroy(Error('Resposta do servidor excedeu o limite.')); else chunks.push(chunk);});
      res.on('error', reject);
      res.on('end', () => {
        let value; const text = Buffer.concat(chunks).toString('utf8');
        try {value = text ? JSON.parse(text) : null;} catch {return reject(Error(`Resposta JSON invalida do servidor (${res.statusCode}).`));}
        if (res.statusCode < 200 || res.statusCode >= 300) return reject(Error(`Servidor recusou ${method} ${route}: ${res.statusCode} ${value?.error || value?.message || ''}`));
        resolve(value);
      });
    });
    req.setTimeout(timeout, () => req.destroy(Error('Servidor multiplayer nao respondeu no prazo.')));
    req.on('error', reject); if (bytes) req.write(bytes); req.end();
  });
}

function safeRelative(value) {
  if (typeof value !== 'string' || !value || value.length > 512 || value.includes('\\') || value.includes(':') || /[\x00-\x1f]/.test(value)) throw Error('Caminho remoto invalido.');
  const parts = value.split('/');
  if (parts.some(part => !part || part === '.' || part === '..' || /[<>"|?*]/.test(part) || /[. ]$/.test(part) || /^(con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|$)/i.test(part)))
    throw Error('Caminho remoto inseguro.');
  return parts.join('/');
}

async function downloadFile(serverUrl, route, target, expected, token) {
  if (!Number.isSafeInteger(expected.size) || expected.size < 0 || expected.size > 1024 * 1024 * 1024 || !/^[a-f0-9]{64}$/.test(expected.sha256)) throw Error('Manifesto de arquivo invalido.');
  fs.mkdirSync(path.dirname(target), {recursive: true});
  const temp = `${target}.download-${crypto.randomUUID()}`;
  let downloaded = 0; const digest = crypto.createHash('sha256');
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 5 * 60 * 1000);
  try {
    const response = await new Promise((resolve, reject) => {
      const url = new URL(route, serverUrl);
      const req = (url.protocol === 'https:' ? https : http).get(url, {headers: {Authorization: `Bearer ${token}`}, signal: controller.signal}, resolve);
      req.setTimeout(30000, () => req.destroy(Error('Download do mundo ficou sem resposta.'))); req.on('error', reject);
    });
    if (response.statusCode !== 200) {response.resume(); throw Error(`Download do mundo recusado (${response.statusCode}).`);}
    if (response.headers['content-length'] !== String(expected.size)) {response.resume(); throw Error('Tamanho do mundo diverge do manifesto.');}
    if (response.headers['x-content-sha256'] && response.headers['x-content-sha256'] !== expected.sha256) {response.resume(); throw Error('Hash anunciado diverge do manifesto.');}
    const verifier = new Transform({transform(chunk, encoding, callback) {
      downloaded += chunk.length;
      if (downloaded > expected.size) return callback(Error('Download excedeu o tamanho anunciado.'));
      digest.update(chunk); callback(null, chunk);
    }});
    await pipeline(response, verifier, fs.createWriteStream(temp, {flags: 'wx'}), {signal: controller.signal});
    if (downloaded !== expected.size || digest.digest('hex') !== expected.sha256) throw Error('Integridade do download do mundo nao confere.');
    if (fs.existsSync(target)) throw Error(`Destino de download ja existe: ${target}`);
    fs.renameSync(temp, target);
  } finally {clearTimeout(timer); if (fs.existsSync(temp)) fs.unlinkSync(temp);}
}

async function contentFingerprint(build, documents, extraFiles = []) {
  const records = [['game/version', build.version]];
  // EP/SP installations are ignored by the process-local base-game filter.
  // Their presence on disk must not split otherwise identical base clients.
  async function walk(directory, prefix = '') {
    if (!fs.existsSync(directory)) return;
    for (const entry of fs.readdirSync(directory, {withFileTypes: true}).sort((a,b) => a.name.localeCompare(b.name))) {
      if (entry.isSymbolicLink()) throw Error('Links em Mods precisam ser resolvidos antes do multiplayer.');
      const rel = prefix + entry.name, file = path.join(directory, entry.name);
      if (entry.isDirectory()) await walk(file, rel + '/');
      else if (entry.isFile() && /\.package$/i.test(entry.name) &&
          !['ts3multiplayerobservation.package', 'ts3multiplayerloadingmusic.package',
            'ts3multiplayerloadingtext.package', 'ts3multiplayerloadingscreen.package'].includes(entry.name.toLowerCase()))
        records.push([`mods/${rel.toLowerCase()}`, await fileHash(file)]);
    }
  }
  if (documents) await walk(path.join(documents, 'Electronic Arts/The Sims 3/Mods'));
  for (const value of extraFiles) {
    const file = path.resolve(value); records.push([`extra/${path.basename(file).toLowerCase()}`, await fileHash(file)]);
  }
  records.sort((a,b) => a[0] < b[0] ? -1 : a[0] > b[0] ? 1 : 0);
  return hash(JSON.stringify(records));
}

// Server/default fingerprints describe the clean baseline. A client passes its
// actual runtime documents explicitly to validate the packages loaded there.
async function computeCompatibility(config, documents = null) {
  const build = assertSupportedGameVersion(config.gameExecutable);
  return {
    gameversion: build.version,
    contentmode: 'base-only-clean-profile-v1',
    game: await fileHash(config.gameExecutable),
    mod: await fileHash(config.packageSource || path.join(root, 'artifacts/TS3MultiplayerObservation-v35.package')),
    bridge: await fileHash(path.join(root, 'artifacts/native/TS3RingBridge.asi')),
    overlay: await fileHash(config.overlaySource || path.join(root, 'artifacts/native/TS3ChatOverlay-real.asi')),
    s3mm: await fileHash(path.join(root, 'artifacts/s3mm-experiment/release/Sims3MonoModder.asi')),
    interactionhook: await fileHash(path.join(root, 'artifacts/s3mm-interaction-observer/TS3MP.S3MMInteractionObserver.dll')),
    ...(config.loadingMusicPackage ? {loadingmusic: await fileHash(path.resolve(root, config.loadingMusicPackage))} : {}),
    ...(config.loadingTextPackage ? {loadingtext: await fileHash(path.resolve(root, config.loadingTextPackage))} : {}),
    ...(config.loadingScreenPackage ? {loadingscreen: await fileHash(path.resolve(root, config.loadingScreenPackage))} : {}),
    content: await contentFingerprint(build, documents, config.contentFiles || []),
  };
}

async function prepareNetworkClient(config, {documents = config.documents, identityDocuments = documents, name = config.playerName, compatibility, cacheRoot = path.join(root, 'artifacts/network-clients'), newSession = false, resetRoom = newSession, localWorldDirectory = null} = {}) {
  name = canonicalPlayerName(name);
  if (!name) throw Error('Nome de jogador invalido: use 2 a 24 letras latinas ou numeros, separados por espacos simples.');
  documents = path.resolve(documents); identityDocuments = path.resolve(identityDocuments);
  // Runtime documents can be replaced on every launch. Resume credentials and
  // the single-instance lock belong to the stable logical player profile.
  assertProfileAvailable(config, identityDocuments);
  const status = await request(config.serverUrl, '/status');
  if (status.protocol !== protocol) throw Error('Servidor multiplayer com protocolo incompativel.');
  const prefix = `/rooms/${encodeURIComponent(config.room)}`;
  const previous = newSession ? null : readResumeIdentity(config, identityDocuments);
  const identity = await request(config.serverUrl, `${prefix}/join`, {method: 'POST', body: {
    name, compatibility: compatibility || await computeCompatibility(config, documents),
    ...(previous ? {resumeKey: previous.resumeKey} : {}), ...(resetRoom ? {fresh: true} : {}),
  }});
  try {
    if (!/^[a-zA-Z0-9_-]{1,80}$/.test(identity.sessionId) || !/^\d{1,10}$/.test(String(identity.playerId)) || !/^\d{1,20}$/.test(String(identity.connectionNonce)) || ![1,2].includes(identity.slot) || !/^[a-f0-9]{64}$/.test(identity.token) || identity.roomId !== config.room)
      throw Error('Servidor retornou identidade de jogador invalida.');
    if (!Number.isInteger(identity.incarnation) || identity.incarnation < 1 || identity.incarnation > 0xffffffff) throw Error('Geracao de conexao invalida.');
    // Resume secrets rotate at JOIN. Persist immediately so a failed download
    // cannot strand the player with an already revoked credential.
    rememberResumeIdentity(config, identityDocuments, identity, previous);
    for (const port of [identity.eventPort, identity.chatPort]) if (!Number.isInteger(port) || port < 1 || port > 65535) throw Error('Servidor retornou porta invalida.');
    const manifest = await request(config.serverUrl, `${prefix}/world/manifest`, {token: identity.token});
    const saveName = manifest.saveName || identity.saveName;
    if (!/^TS3MP-[a-zA-Z0-9_-]{1,100}\.sims3$/.test(saveName) || !Array.isArray(manifest.files) || manifest.files.length === 0 || manifest.files.length > 10000) throw Error('Manifesto do mundo invalido.');
    if (manifest.sessionId !== identity.sessionId || saveName !== identity.saveName ||
        manifest.sha256 !== identity.worldManifestHash || hash(JSON.stringify(manifest.files)) !== identity.worldManifestHash)
      throw Error('Manifesto do mundo nao pertence a sessao confirmada pelo servidor.');
    const recovery = await request(config.serverUrl, `${prefix}/recovery`, {token: identity.token});
    const bootstrap = recoveryBootstrap(identity, recovery);
    const sessionDirectory = path.join(path.resolve(cacheRoot), String(identity.playerId), `incarnation-${identity.incarnation}`, identity.sessionId);
    fs.mkdirSync(sessionDirectory, {recursive: true});
    const saveDirectory = path.join(documents, 'Electronic Arts/The Sims 3/Saves', saveName);
    if (fs.existsSync(saveDirectory)) {
      const source = path.resolve(saveDirectory), parent = path.resolve(documents, 'Electronic Arts/The Sims 3/Saves');
      const backup = path.resolve(parent, saveName + '.previous-' + crypto.randomUUID());
      if (path.dirname(source) !== parent || path.dirname(backup) !== parent || fs.lstatSync(source).isSymbolicLink())
        throw Error('Copia anterior do mundo fora do perfil esperado.');
      fs.renameSync(source, backup);
    }
    // Download to a fresh sibling. A failed connection never leaves a partial save selectable by TS3.
    const staging = `${saveDirectory}.download-${crypto.randomUUID()}`;
    fs.mkdirSync(staging, {recursive: true});
    try {
      if (localWorldDirectory) {
        const {worldManifest} = require('./network-artifact-store');
        const local = worldManifest(localWorldDirectory);
        if (local.sha256 !== manifest.sha256 || JSON.stringify(local.files) !== JSON.stringify(manifest.files))
          throw Error('Save incluido no projeto diverge do manifesto do servidor.');
      }
      const seen = new Set(); let total = 0;
      for (const file of manifest.files) {
        const relative = safeRelative(file.path), key = relative.toLowerCase();
        if (seen.has(key)) throw Error('Manifesto contem caminhos duplicados.'); seen.add(key);
        total += file.size; if (!Number.isSafeInteger(total) || total > 4 * 1024 * 1024 * 1024) throw Error('Mundo excedeu o limite permitido.');
        const target = path.join(staging, ...relative.split('/'));
        if (localWorldDirectory) {
          const source = path.join(path.resolve(localWorldDirectory), ...relative.split('/'));
          fs.mkdirSync(path.dirname(target), {recursive: true});
          fs.copyFileSync(source, target, fs.constants.COPYFILE_EXCL);
          if (fs.statSync(target).size !== file.size || await fileHash(target) !== file.sha256)
            throw Error('Copia local do save falhou na verificacao de integridade.');
        } else await downloadFile(config.serverUrl, `${prefix}/world/files/${relative.split('/').map(encodeURIComponent).join('/')}`, target, file, identity.token);
      }
      if (!seen.has('meta.data')) throw Error('Mundo do servidor nao contem Meta.data.');
      fs.renameSync(staging, saveDirectory);
    } catch (error) {
      // Only this newly created staging directory can be removed; never touch an existing save.
      if (fs.existsSync(staging)) {
        const resolved = path.resolve(staging), parent = path.dirname(path.resolve(saveDirectory));
        if (path.dirname(resolved) !== parent || !path.basename(resolved).startsWith(saveName + '.download-') || fs.lstatSync(resolved).isSymbolicLink())
          throw Error('Destino de limpeza do download fora do diretorio esperado.');
        fs.rmSync(resolved, {recursive: true, force: true});
      }
      throw error;
    }
    fs.writeFileSync(path.join(sessionDirectory, 'client-bootstrap.wire'), bootstrap, {flag: 'wx'});
    fs.writeFileSync(path.join(sessionDirectory, 'client-manifest.json'), JSON.stringify({room: config.room, sessionId: identity.sessionId, playerId: identity.playerId, slot: identity.slot,
      incarnation: identity.incarnation, restoring: !!identity.restoring, checkpointRevision: recovery.checkpoint?.revision || identity.checkpoint?.revision || '0',
      saveName, saveDirectory, world: manifest.files}, null, 2) + '\n', {flag: 'wx'});
    return {identity, name, sessionDirectory, saveName, saveDirectory, documents, identityDocuments, serverUrl: config.serverUrl, room: config.room};
  } catch (error) {
    await request(config.serverUrl, `${prefix}/leave`, {method: 'POST', token: identity.token}).catch(() => {});
    throw error;
  }
}

function networkEnvironment(client, inherited = process.env) {
  const {identity} = client; const url = new URL(client.serverUrl);
  const env = {...inherited,
    TS3_MP_BASE_ONLY: '1',
    TS3_MP_SPAWN: '1', TS3_MP_PLAYER_ID: `player-${identity.slot}`, TS3_MP_PLAYER_NAME: identity.name || client.name || '',
    TS3_MP_PLAYER_SLOT: String(identity.slot), TS3_MP_CLIENT_ID: String(identity.playerId), TS3_MP_CONNECTION_NONCE: String(identity.connectionNonce),
    TS3_MP_AUTH_TOKEN: identity.token, TS3_MP_SERVER_URL: client.serverUrl, TS3_MP_ROOM_ID: client.room,
    TS3_MP_SERVER_HOST: url.hostname.replace(/^\[|\]$/g, ''), TS3_MP_EVENT_PORT: String(identity.eventPort), TS3_MP_CHAT_PORT: String(identity.chatPort),
    TS3_MP_SESSION_DIR: client.sessionDirectory, TS3_MP_DOCUMENTS: client.documents, TS3_TEST_DOCUMENTS: client.documents,
  };
  delete env.TS3_AUTOLOAD_SAVE; delete env.TS3_TRACE_ONLY;
  return env;
}

async function leaveNetworkClient(client) {
  return request(client.serverUrl, `/rooms/${encodeURIComponent(client.room)}/leave`, {method: 'POST', token: client.identity.token});
}

module.exports = {root, protocol, loadConfig, request, safeRelative, downloadFile, fileHash, computeCompatibility, prepareNetworkClient, networkEnvironment, leaveNetworkClient};
