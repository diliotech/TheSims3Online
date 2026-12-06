// Inspect or reopen a disposable two-window room at its original loopback address.
const fs = require('node:fs');
const path = require('node:path');
const {inventoryCounts} = require('./check-fishing-checkpoint');
const directory = path.resolve(process.argv[2]);
const allowed = path.resolve(__dirname, '../artifacts/local-game-test');
if (path.dirname(directory) !== allowed) throw Error('Select an isolated test directory.');
const session = JSON.parse(fs.readFileSync(path.join(directory, 'session.json')));
const server = path.join(directory, 'server');
const room = JSON.parse(fs.readFileSync(path.join(server, 'active-room.json')));
if (session.sessionId !== room.sessionId) throw Error('Unexpected room session.');
function inspect() { console.log(JSON.stringify({
  lamps: room.lamps.map(([id, event]) => ({id, lot: event.target, setting: event.eventType})),
  players: room.players.map(player => ({
    slot: player.slot, incarnation: player.incarnation, position: player.canonicalState?.position,
    inventory: player.checkpoint ? inventoryCounts(server, player.slot) : null,
  })),
}, null, 2)); }

async function run(command) {
  if (command === 'inspect') return inspect();
  const {loadConfig, root} = require('./network-client');
  const endpoint = new URL(session.serverUrl);
  if (endpoint.origin !== session.serverUrl || endpoint.protocol !== 'http:' ||
      endpoint.hostname !== '127.0.0.1' || !endpoint.port || session.room !== room.roomId ||
      session.room !== 'local_' + path.basename(directory).replaceAll('-', '').slice(0, 24))
    throw Error('Invalid disposable room endpoint.');
  if (command === 'serve') {
    const config = loadConfig();
    config.room = session.room;
    config.server = {...config.server, bind: '127.0.0.1', httpPort: Number(endpoint.port), eventPort: 0, chatPort: 0,
      storageDirectory: server, worldDirectory: path.join(root, 'artifacts/baselines/Sunset Valley.sims3')};
    const result = await require('./start-network-server').startConfiguredServer(config);
    if (result.server.room?.sessionId !== session.sessionId) {
      await result.server.close(); throw Error('The prepared build cannot resume this room.');
    }
    console.log('Serving existing test room on loopback.');
    for (const signal of ['SIGINT', 'SIGTERM']) process.once(signal, () => result.server.close());
    return;
  }
  if (!['join1', 'join2'].includes(command)) throw Error('Expected inspect, serve, join1 or join2.');
  const args = [path.join(__dirname, 'start-network-game.js')];
  if (command === 'join2') args.push('--second-profile');
  const child = require('node:child_process').spawn(process.execPath, args, {
    env: {...process.env, TS3_MP_SERVER_URL: endpoint.origin, TS3_MP_ROOM_ID: session.room, TS3_LAUNCHER_PROGRESS: '1'},
    stdio: 'inherit', windowsHide: true,
  });
  await new Promise((resolve, reject) => {child.once('error', reject); child.once('exit', code =>
    code === 0 ? resolve() : reject(Error('Client exited with ' + code)));});
}
run(process.argv[3] || 'inspect').catch(error => {console.error(error.message); process.exitCode = 1;});
