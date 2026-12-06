const fs = require('node:fs');
const path = require('node:path');
const {spawn} = require('node:child_process');
const {root, loadConfig, prepareNetworkClient} = require('./network-client');
const {createRuntimeProfile} = require('./runtime-profile');
const {assertProfileAvailable} = require('./network-recovery-client');
const {assertGamesClosed, applyPendingPackage, assertRuntimeInstalled, ensureNetworkServer, launchClient, releaseClients, closeLocalServerWhenIdle, finishRuntimeProfile} = require('./network-launcher');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));

async function run(options = {}) {
  const config = options.config || loadConfig(); assertGamesClosed();
  const documentsRoots = options.documentsRoots || [config.documents, path.join(root, 'artifacts/second-game/Documents')];
  const layout = path.join(root, 'artifacts/native/TS3WindowLayout.exe');
  for (const file of [config.gameExecutable, layout]) if (!fs.existsSync(file)) throw Error(`Arquivo ausente: ${file}`);
  for (const documents of documentsRoots) assertProfileAvailable(config, documents);
  applyPendingPackage(config, []);
  await assertRuntimeInstalled(config, []);
  const server = await ensureNetworkServer(config, {startLocal: true});
  const clients = [], games = [], players = [], profiles = [];
  try {
    for (let index = 0; index < documentsRoots.length; index++) {
      const profile = createRuntimeProfile(documentsRoots[index], {
        packageSource: config.packageSource,
        musicSource: config.loadingMusicPackage ? path.resolve(root, config.loadingMusicPackage) : null,
        textSource: config.loadingTextPackage ? path.resolve(root, config.loadingTextPackage) : null,
        screenSource: config.loadingScreenPackage ? path.resolve(root, config.loadingScreenPackage) : null,
      }); profiles.push(profile);
      await assertRuntimeInstalled(config, [profile.documents]);
      const clientConfig = options.serverUrls?.[index] ? {...config, serverUrl: options.serverUrls[index]} : config;
      clients.push(await prepareNetworkClient(clientConfig, {
        documents: profile.documents, identityDocuments: documentsRoots[index],
        name: options.names?.[index] || `Jogador ${index + 1}`,
        newSession: process.argv.includes('--new-session') || !!options.newSession,
        resetRoom: index === 0 && (process.argv.includes('--new-session') || !!options.newSession),
        localWorldDirectory: options.localWorldDirectory || null,
      }));
    }
    if (new Set(clients.map(client => client.sessionDirectory)).size !== clients.length) throw Error('Caches dos clientes precisam ser separados.');
    console.log(`Sala ${config.room}: ${clients.length} jogadores atribuidos pelo servidor, sem host de jogador.`);
    for (const client of clients) console.log(`Jogador ${client.identity.slot}: ${options.localWorldDirectory ? 'save incluído verificado' : 'mundo recebido pela rede'}; cache ${client.sessionDirectory}`);
    for (let index = 0; index < clients.length; ++index) {
      if (index) await Promise.race([delay(20000), games[0].done.then(() => {throw Error('A primeira instancia encerrou antes de iniciar a segunda.');})]);
      const client = clients[index], logFile = path.join(client.documents, 'Electronic Arts/The Sims 3/TS3MultiplayerObservation.log');
      const logStart = fs.existsSync(logFile) ? fs.statSync(logFile).size : 0;
      const game = launchClient(config, client, {
        runtimeProfile: profiles[index],
        buildDiagnostics: options.buildDiagnostics,
      }); games.push(game);
      game.cleanup = game.done.finally(async () => {
        const archived = finishRuntimeProfile(client, profiles[index], {
          archiveCrashReports: options.buildDiagnostics,
        });
        const player = players.find(value => value.pid === game.child.pid);
        if (player && archived) { player.runtimeLogFile = player.logFile; player.logFile = archived; player.logStart = 0; }
        await require('./action-latency').archive(archived);
      }); game.cleanup.catch(() => {});
      await game.started;
      players.push({id: `player-${client.identity.slot}`, playerId: client.identity.playerId, pid: game.child.pid, documents: client.documents, identityDocuments: client.identityDocuments, logFile, logStart, cache: client.sessionDirectory});
      if (options.onGameStarted) options.onGameStarted({pid: game.child.pid, index});
    }
    const manifest = {session: clients[0].sessionDirectory, sessionId: clients[0].identity.sessionId, room: config.room,
      save: clients[0].saveName, pair: clients.length === 2, transport: 'network-private-caches', players, started: new Date().toISOString()};
    fs.writeFileSync(path.join(root, 'artifacts/player-spawn-latest-test.json'), JSON.stringify(manifest, null, 2) + '\n');
    if (games.length === 2) {
      const helper = spawn(layout, games.map(game => String(game.child.pid)), {cwd: root, detached: true, stdio: 'ignore', windowsHide: true});
      helper.on('error', error => console.error(`Nao foi possivel organizar janelas: ${error.message}`)); helper.unref();
    }
    console.log(`Iniciados jogadores ${games.map(game => game.child.pid).join(' e ')}; janelas podem ser maximizadas.`);
    if (options.onStarted) await options.onStarted({games, players, clients, manifest});
    await Promise.all(games.map(game => game.done));
    await Promise.all(games.map(game => game.cleanup));
    fs.writeFileSync(path.join(root, 'artifacts/player-spawn-latest-test.json'), JSON.stringify(manifest, null, 2) + '\n');
  } finally {
    await releaseClients(clients);
    // Profiles attached to a game are disposed only by its exit handler.
    for (let index = games.length; index < profiles.length; ++index) profiles[index].dispose();
    await closeLocalServerWhenIdle(server);
  }
}
if (require.main === module) run().catch(error => {console.error(error.message); process.exitCode = 1;});
module.exports = {run};
