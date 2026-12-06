const {spawn} = require('node:child_process');
const crypto = require('node:crypto');
const path = require('node:path');
const os = require('node:os');
const {root, loadConfig, request} = require('./network-client');
const {startConfiguredServer} = require('./start-network-server');
const {startHostBridge, startClientBridge} = require('./direct-link/transport-bridge');
const {openHttpTunnel} = require('./direct-link/tunnel');
const {directoryUrl, createRoom, heartbeat, closeRoom, claimRoom} = require('./public-room-directory');

function invitation(url, secret, room) {
  if (!/^[a-zA-Z0-9_-]{1,64}$/.test(room)) throw Error('Invalid room name.');
  return `${url}#ts3mp=${secret}.${room}`;
}

function invitationCode(url, secret, room) {
  const parsed = parseInvitation(invitation(url, secret, room));
  const host = Buffer.from(new URL(parsed.publicUrl).host, 'utf8').toString('base64url');
  return `TS3-${host}.${parsed.secret}.${parsed.room}`;
}

function parseInvitation(value) {
  if (typeof value !== 'string' || value.length > 600) throw Error('Invalid invitation.');
  const code = /^TS3-([A-Za-z0-9_-]{4,128})\.([a-f0-9]{64})\.([a-zA-Z0-9_-]{1,64})$/.exec(value);
  if (code) {
    const host = Buffer.from(code[1], 'base64url').toString('utf8');
    if (Buffer.from(host, 'utf8').toString('base64url') !== code[1] ||
        !/^[a-z0-9.-]{1,253}$/.test(host) || !host.endsWith('.app.lhr.life'))
      throw Error('Invalid invitation code.');
    value = invitation(`https://${host}/`, code[2], code[3]);
  }
  let url;
  try { url = new URL(value); }
  catch { throw Error('Invalid invitation.'); }
  const match = /^#ts3mp=([a-f0-9]{64})\.([a-zA-Z0-9_-]{1,64})$/.exec(url.hash);
  if (url.protocol !== 'https:' || url.username || url.password || url.pathname !== '/' || url.search || !match)
    throw Error('Invalid invitation link.');
  url.hash = '';
  return {publicUrl: url.href, secret: match[1], room: match[2]};
}

function privateIPv4(value) {
  const parts = value.split('.').map(Number);
  return parts.length === 4 && parts.every(part => Number.isInteger(part) && part >= 0 && part <= 255) &&
    (parts[0] === 10 || parts[0] === 192 && parts[1] === 168 ||
      parts[0] === 172 && parts[1] >= 16 && parts[1] <= 31);
}

function virtualIPv4(value) {
  const parts = value.split('.').map(Number);
  return privateIPv4(value) || parts.length === 4 && parts.every(part => Number.isInteger(part) && part >= 0 && part <= 255) &&
    (parts[0] === 25 || parts[0] === 26 || parts[0] === 100 && parts[1] >= 64 && parts[1] <= 127);
}

function lanAddress() {
  const adapters = Object.entries(os.networkInterfaces()).flatMap(([name, addresses]) =>
    /hamachi|radmin|tailscale|zerotier|wireguard|vpn/i.test(name) ? [] :
    addresses.filter(address => address.family === 'IPv4' && !address.internal && privateIPv4(address.address))
      .map(address => ({name, address: address.address})));
  adapters.sort((a, b) => Number(/wi-?fi|wlan|wireless/i.test(b.name)) -
    Number(/wi-?fi|wlan|wireless/i.test(a.name)));
  if (!adapters.length) throw Error('No private IPv4 network was found for a local room.');
  return adapters[0].address;
}

function virtualAddress(value) {
  if (!virtualIPv4(value || '')) throw Error('Enter your own private-network IPv4 address.');
  const assigned = Object.values(os.networkInterfaces()).some(addresses =>
    addresses.some(address => address.family === 'IPv4' && !address.internal && address.address === value));
  if (!assigned) throw Error('This private-network IPv4 address is not assigned to this PC.');
  return value;
}

function parseLocalInvitation(code) {
  const match = /^TS3(LAN|VPN)-(\d{1,3}(?:\.\d{1,3}){3})-(\d{1,5})-(room_[a-f0-9]{16})$/.exec(code || '');
  if (!match || !(match[1] === 'LAN' ? privateIPv4(match[2]) : virtualIPv4(match[2])) ||
      Number(match[3]) < 1 || Number(match[3]) > 65535)
    throw Error('Invalid local room code.');
  return {serverUrl: `http://${match[2]}:${match[3]}`, room: match[4]};
}

function stopped({stdin = false} = {}) {
  return new Promise(resolve => {
    process.once('SIGINT', resolve);
    process.once('SIGTERM', resolve);
    if (stdin) {
      process.stdin.setEncoding('utf8');
      process.stdin.on('data', value => {if (value.includes('STOP')) resolve();});
      process.stdin.once('end', resolve);
      process.stdin.resume();
    }
  });
}

// The local reverse proxy picks a fresh TCP port every time the same
// invitation is opened. Scope recovery to that invitation's remote origin.
function bridgeIdentity(invite) {
  return crypto.createHash('sha256').update(JSON.stringify([new URL(invite.publicUrl).origin, invite.room,
    invite.secret || 'directory-ticket'])).digest('hex');
}
function startGame(serverUrl, room, {launcher = false, bridge = ''} = {}) {
  const child = spawn(process.execPath, [require.resolve('./start-network-game')], {
    env: {...process.env, TS3_MP_SERVER_URL: serverUrl, TS3_MP_ROOM_ID: room,
      TS3_MP_BRIDGE_IDENTITY: bridge, TS3_LAUNCHER_FULLSCREEN: launcher ? '1' : '0'},
    stdio: 'inherit', windowsHide: true,
  });
  const done = new Promise((resolve, reject) => {
    child.once('error', reject);
    child.once('exit', (code, signal) => resolve({code, signal}));
  });
  return {child, done};
}

async function host({play = false, launcher = false, publicRoom = false, lan = false, virtual = false,
  virtualIp = ''} = {}) {
  const config = loadConfig();
  if ((lan || virtual) && publicRoom || lan && virtual) throw Error('Invalid room network mode.');
  const directory = lan || virtual ? null : directoryUrl();
  if (publicRoom && !directory) throw Error('Public room directory is not configured.');
  const stop = stopped({stdin: launcher});
  if (launcher) config.room = `room_${crypto.randomBytes(8).toString('hex')}`;
  const address = virtual ? virtualAddress(virtualIp) : lan ? lanAddress() : '127.0.0.1';
  config.server = {...config.server, bind: address, httpPort: 0, eventPort: 0, chatPort: 0,
    strictPackages: launcher,
    storageDirectory: launcher ? path.join(root, 'artifacts/launcher-rooms', config.room) :
      config.server?.storageDirectory};
  let server, bridge, tunnel, registration, heartbeatTimer, publishPending;
  try {
    const started = await startConfiguredServer(config);
    server = started.server;
    const ports = started.addresses;
    if (!lan && !virtual) {
      bridge = await startHostBridge({httpPort: ports.http.port, eventPort: ports.event.port, chatPort: ports.chat.port});
      tunnel = await openHttpTunnel(bridge.port);
    }
    async function publish() {
      if (!directory || !tunnel || registration || publishPending) return;
      publishPending = (async () => {
        const created = await createRoom(directory, {name: `${config.playerName} Sunset Valley`.slice(0, 40),
          language: process.env.TS3_PUBLIC_ROOM_LANGUAGE || 'en', endpoint: tunnel.url,
          gameRoomId: config.room});
        registration = created;
        bridge.enablePublicRoom({roomId: config.room, signingKey: created.signingKey});
        heartbeatTimer = setInterval(() => {
          const players = Math.max(1, server.room?.players.filter(player => !player.retired).length || 0);
          heartbeat(directory, created.id, created.ownerKey, players).catch(() => {});
        }, 15000);
        console.log(`TS3_LAUNCHER_PUBLIC_REGISTERED\t${created.id}`);
      })();
      try {await publishPending;}
      catch (error) {console.log(`TS3_LAUNCHER_PUBLIC_FAILED\t${error.message}`);}
      finally {publishPending = null;}
    }
    async function hide() {
      if (publishPending) await publishPending.catch(() => {});
      if (!registration) return;
      bridge.disablePublicRoom();
      if (heartbeatTimer) clearInterval(heartbeatTimer);
      heartbeatTimer = null;
      const previous = registration; registration = null;
      await closeRoom(directory, previous.id, previous.ownerKey).catch(() => {});
      console.log('TS3_LAUNCHER_PUBLIC_HIDDEN');
    }
    if (launcher) process.stdin.on('data', value => {
      if (value.includes('PUBLIC')) publish();
      if (value.includes('PRIVATE')) hide();
    });
    if (publicRoom) await publish();
    const link = lan || virtual ? `TS3${virtual ? 'VPN' : 'LAN'}-${address}-${ports.http.port}-${config.room}` :
      launcher ? invitationCode(tunnel.url, bridge.secret, config.room) :
        invitation(tunnel.url, bridge.secret, config.room);
    const localServerUrl = `http://${address}:${ports.http.port}`;
    const start = launcher && play ? new Promise(resolve =>
      process.stdin.on('data', value => {if (value.includes('START')) resolve({start: true});})) : null;
    const tunnelDone = tunnel ? new Promise(resolve => tunnel.child.once('exit', code => resolve({tunnelExit: true, code}))) :
      new Promise(() => {});
    if (launcher) console.log(`TS3_LAUNCHER_READY\t${link}`);
    else {
      console.log('Compartilhe este link somente com o jogador convidado:');
      console.log(link);
      console.log('Servidor ativo. Ctrl+C encerra o link e a sala.');
    }
    if (start) {
      const decision = await Promise.race([start, stop.then(() => ({stop: true})), tunnelDone]);
      if (!decision.start) {
        if (decision.tunnelExit) process.exitCode = 1;
        return;
      }
    }
    const game = play ? startGame(localServerUrl, config.room, {launcher}) : null;
    const result = await Promise.race([stop, tunnelDone,
      ...(game ? [game.done] : [])]);
    if (result?.tunnelExit) process.exitCode = 1;
    else if (result?.code) process.exitCode = result.code;
  } finally {
    if (heartbeatTimer) clearInterval(heartbeatTimer);
    if (registration) await closeRoom(directory, registration.id, registration.ownerKey).catch(() => {});
    if (launcher) process.stdin.pause();
    if (tunnel) await tunnel.close();
    if (bridge) await bridge.close();
    if (server) await server.close();
  }
}

async function joinResolved(invite, play, launcher = false) {
  const bridge = await startClientBridge(invite);
  try {
    const status = await request(bridge.serverUrl, '/status');
    if (status.protocol !== 'TS3-MULTIPLAYER/2') throw Error('Invitation uses an incompatible server.');
    if (launcher) console.log('TS3_LAUNCHER_CONNECTED');
    console.log(`Conexao pronta para a sala ${invite.room}.`);
    if (!play) {
      console.log('Link verificado. Para abrir o jogo, execute novamente com --play.');
      return;
    }
    const game = startGame(bridge.serverUrl, invite.room, {launcher, bridge: bridgeIdentity(invite)});
    for (const signal of ['SIGINT', 'SIGTERM']) process.once(signal, () => game.child.kill(signal));
    const result = await game.done;
    if (result.code) process.exitCode = result.code;
  } finally {await bridge.close();}
}

async function join(link, play, launcher = false) {
  if (link.startsWith('TS3LAN-') || link.startsWith('TS3VPN-')) return joinLan(link, play, launcher);
  return joinResolved(parseInvitation(link), play, launcher);
}

async function joinLan(code, play, launcher = false) {
  const invite = parseLocalInvitation(code);
  const status = await request(invite.serverUrl, '/status');
  if (status.protocol !== 'TS3-MULTIPLAYER/2') throw Error('Local room uses an incompatible server.');
  if (launcher) console.log('TS3_LAUNCHER_CONNECTED');
  if (!play) return;
  const game = startGame(invite.serverUrl, invite.room, {launcher});
  for (const signal of ['SIGINT', 'SIGTERM']) process.once(signal, () => game.child.kill(signal));
  const result = await game.done;
  if (result.code) process.exitCode = result.code;
}

async function joinPublic(id, play, launcher = false) {
  const directory = directoryUrl();
  if (!directory) throw Error('Public room directory is not configured.');
  return joinResolved(await claimRoom(directory, id), play, launcher);
}

function invitationFromStdin() {
  return new Promise((resolve, reject) => {
    let input = '';
    process.stdin.setEncoding('utf8');
    process.stdin.on('data', chunk => {
      input += chunk;
      if (input.length > 601) { reject(Error('Invitation is too long.')); process.stdin.pause(); return; }
      const newline = input.indexOf('\n');
      if (newline >= 0) { resolve(input.slice(0, newline).trim()); process.stdin.pause(); }
    });
    process.stdin.once('end', () => reject(Error('Invitation was not provided.')));
    process.stdin.resume();
  });
}

if (require.main === module) {
  const [mode, ...args] = process.argv.slice(2);
  const play = args.includes('--play');
  const launcher = args.includes('--launcher');
  const fromStdin = mode === 'join' && args[0] === '--stdin';
  const link = mode === 'join' && !fromStdin ? args[0] : null;
  const flags = mode === 'join' || mode === 'public' ? args.slice(1) : args;
  const virtualIpIndex = args.indexOf('--virtual-ip');
  const virtualIp = virtualIpIndex >= 0 ? args[virtualIpIndex + 1] : '';
  const validFlags = flags.every((flag, index) => flag === '--play' || flag === '--launcher' ||
    (mode === 'host' && (flag === '--public' || flag === '--lan' || flag === '--virtual' ||
      flag === '--virtual-ip' && args.includes('--virtual') ||
      index > 0 && flags[index - 1] === '--virtual-ip' && virtualIPv4(flag))));
  const validVirtual = mode !== 'host' || args.includes('--virtual') === (virtualIpIndex >= 0) &&
    args.filter(arg => arg === '--virtual-ip').length <= 1 &&
    (virtualIpIndex < 0 || virtualIPv4(virtualIp));
  const action = validFlags && validVirtual && mode === 'host' ? host({play, launcher,
    publicRoom: args.includes('--public'), lan: args.includes('--lan'), virtual: args.includes('--virtual'),
    virtualIp}) :
    validFlags && mode === 'join' && (link || fromStdin) ?
      (fromStdin ? invitationFromStdin().then(value => join(value, play, launcher)) : join(link, play, launcher)) :
    validFlags && mode === 'public' && /^[a-f0-9]{32}$/.test(args[0] || '') ?
      joinPublic(args[0], play, launcher) :
    Promise.reject(Error('Usage: node tools/direct-link-session.js host [--play] [--launcher] [--lan | --virtual --virtual-ip <IPv4>] | join <invitation> [--play]'));
  action.catch(error => {console.error(error.message); process.exitCode = 1;});
}

module.exports = {invitation, invitationCode, parseInvitation, virtualAddress, parseLocalInvitation, bridgeIdentity};
