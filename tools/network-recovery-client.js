const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const crypto = require('node:crypto');

function credentialFile(config, documents) {
  const id = crypto.createHash('sha256').update(JSON.stringify([identityEndpoint(config), config.room, path.resolve(documents).toLowerCase()])).digest('hex');
  const directory = config.identityDirectory || path.join(process.env.LOCALAPPDATA || path.join(os.homedir(), '.local', 'share'), 'TS3Multiplayer', 'identities');
  return path.join(directory, id + '.json');
}
function identityEndpoint(config) {
  if (!config.bridgeIdentity) return config.serverUrl;
  const url = new URL(config.serverUrl);
  if (url.protocol !== 'http:' || url.hostname !== '127.0.0.1' || !/^[a-f0-9]{64}$/.test(config.bridgeIdentity))
    throw Error('Identidade do convite invalida para a ponte local.');
  return 'bridge:' + config.bridgeIdentity;
}
function readResumeIdentity(config, documents) {
  const file = credentialFile(config, documents);
  if (!fs.existsSync(file)) return null;
  const value = JSON.parse(fs.readFileSync(file, 'utf8'));
  if (value.serverUrl !== identityEndpoint(config) || value.room !== config.room || !/^[a-f0-9]{64}$/.test(value.resumeKey || '')) throw Error('Identidade de recuperacao local invalida.');
  return value;
}
function rememberResumeIdentity(config, documents, identity, previous) {
  const resumeKey = identity.resumeKey || previous?.resumeKey;
  if (!/^[a-f0-9]{64}$/.test(resumeKey || '')) throw Error('Servidor nao retornou credencial de recuperacao valida.');
  const file = credentialFile(config, documents);
  fs.mkdirSync(path.dirname(file), {recursive: true, mode: 0o700});
  const temp = file + '.new-' + crypto.randomUUID();
  const record = {serverUrl: identityEndpoint(config), room: config.room, playerId: identity.playerId, slot: identity.slot,
    sessionId: identity.sessionId, incarnation: identity.incarnation, resumeKey};
  try {fs.writeFileSync(temp, JSON.stringify(record) + '\n', {flag: 'wx', mode: 0o600}); fs.renameSync(temp, file);}
  finally {if (fs.existsSync(temp)) fs.unlinkSync(temp);}
}
function recoveryBootstrap(identity, recovery) {
  const uint64 = value => (typeof value === 'string' || Number.isSafeInteger(value)) &&
    /^(?:0|[1-9][0-9]{0,19})$/.test(String(value)) && BigInt(value) <= 0xffffffffffffffffn;
  const familyMatches = (slot, checkpoint) => uint64(checkpoint.revision) && String(checkpoint.revision) !== '0' &&
    checkpoint.familyKey === `checkpoints/${0x5453335000000000n + BigInt(slot)}-${checkpoint.revision}.package`;
  if (!recovery || recovery.sessionId !== identity.sessionId || recovery.incarnation !== identity.incarnation ||
      typeof recovery.restoring !== 'boolean' || recovery.restoring !== identity.restoring || !Array.isArray(recovery.players) || recovery.players.length > 2)
    throw Error('Resposta de recuperacao nao pertence a conexao confirmada.');
  const slots = new Set();
  for (const player of recovery.players) {
    if (!player || ![1, 2].includes(player.slot) || slots.has(player.slot) || !Number.isInteger(player.incarnation) ||
        player.incarnation < 1 || player.incarnation > 0xffffffff || typeof player.connected !== 'boolean')
      throw Error('Lista de jogadores da recuperacao invalida.');
    slots.add(player.slot);
    if (player.checkpoint && !familyMatches(player.slot, player.checkpoint)) throw Error('Familia recuperada nao corresponde ao jogador.');
  }
  const own = recovery.players.find(player => player.slot === identity.slot);
  if (!own || own.incarnation !== identity.incarnation || !own.connected)
    throw Error('Jogador local ausente ou obsoleto na recuperacao.');
  const checkpoint = recovery.checkpoint || null;
  if (!identity.restoring && checkpoint) throw Error('Checkpoint inesperado para um jogador novo.');
  const sim = String(0x5453335000000000n + BigInt(identity.slot));
  if (identity.restoring && (!checkpoint || !familyMatches(identity.slot, checkpoint) || !uint64(checkpoint.inventory?.generation) ||
      String(checkpoint.inventory.generation) === '0' || checkpoint.inventory.manifestKey !== `inventory/${sim}-${checkpoint.inventory.generation}.wire` ||
      checkpoint.inventory.packageKey !== `inventory/${sim}-${checkpoint.inventory.generation}.package` ||
      !Number.isInteger(checkpoint.funds) || checkpoint.funds < 0 || checkpoint.funds > 99999999 ||
      !['positionPacket', 'forwardPacket', 'outfitPacket'].every(name => checkpoint[name] && uint64(checkpoint[name].actor) && uint64(checkpoint[name].target))))
    throw Error('Checkpoint de recuperacao incompleto.');
  const players = recovery.players;
  const peer = slot => players.find(player => player.slot === slot);
  const packets = name => checkpoint?.[name] || {actor: '0', target: '0'};
  const pos = packets('positionPacket'), fwd = packets('forwardPacket'), outfit = packets('outfitPacket');
  const tokens = ['TS3BOOT2', String(identity.incarnation), identity.restoring ? '1' : '0', String(checkpoint?.revision || 0),
    checkpoint?.familyKey || '', checkpoint?.inventory?.manifestKey || '', checkpoint?.inventory?.packageKey || '', String(checkpoint?.inventory?.generation || 0),
    String(checkpoint?.funds ?? -1), String(pos.actor), String(pos.target), String(fwd.actor), String(fwd.target), String(outfit.actor), String(outfit.target),
    // A slot not assigned yet has generation zero. Assuming generation one
    // would make the managed client ignore that player's first C3 announcement.
    String(peer(1)?.incarnation || 0), peer(1)?.connected ? '1' : '0', String(peer(2)?.incarnation || 0), peer(2)?.connected ? '1' : '0',
    peer(1)?.checkpoint?.familyKey || '', peer(2)?.checkpoint?.familyKey || ''];
  return tokens.map(value => `${value.length}:${value}`).join('');
}
function profileLockFile(config, documents) {
  return credentialFile(config, documents).replace(/\.json$/, '.running.json');
}
function processAlive(pid) {
  if (!Number.isInteger(pid) || pid < 1) return false;
  try {process.kill(pid, 0); return true;} catch (error) {if (error.code === 'ESRCH') return false; throw error;}
}
function assertProfileAvailable(config, documents) {
  const file = profileLockFile(config, documents);
  if (!fs.existsSync(file)) return;
  const lock = JSON.parse(fs.readFileSync(file, 'utf8'));
  if (processAlive(lock.pid)) throw Error('Este perfil ja tem uma instancia aberta. Feche apenas essa instancia antes de reconectar.');
}
function recordRunningProfile(config, client, pid) {
  const identityDocuments = client.identityDocuments || client.documents;
  const file = profileLockFile(config, identityDocuments);
  fs.mkdirSync(path.dirname(file), {recursive: true, mode: 0o700});
  fs.writeFileSync(file, JSON.stringify({pid, documents: client.documents, identityDocuments, sessionId: client.identity.sessionId, incarnation: client.identity.incarnation}) + '\n', {mode: 0o600});
  return () => {
    if (!fs.existsSync(file)) return;
    const value = JSON.parse(fs.readFileSync(file, 'utf8'));
    if (value.pid === pid) fs.unlinkSync(file);
  };
}
module.exports = {credentialFile, readResumeIdentity, rememberResumeIdentity, recoveryBootstrap, assertProfileAvailable, recordRunningProfile};
