const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const {root, loadConfig} = require('./network-client');
const {startConfiguredServer} = require('./start-network-server');
const {run} = require('./start-two-games');
const {closeLocalServerWhenIdle} = require('./network-launcher');
const launcher = process.argv.includes('--launcher');
const single = process.argv.includes('--single');
const buildDiagnostics = process.argv.includes('--walls');
const manualWalkTrial = process.argv.includes('--manual-walk');
const manualWalkInteractive = process.argv.includes('--manual-walk-interactive');
const manualWalk = manualWalkTrial || manualWalkInteractive;
let stopRequested = false;
if (launcher) {
  process.stdin.setEncoding('utf8');
  process.stdin.on('data', value => {if (value.includes('STOP_TEST')) stopRequested = true;});
  process.stdin.resume();
}

async function main() {
  const config = loadConfig();
  if (manualWalk) {
    if (launcher || single || buildDiagnostics || (manualWalkTrial && manualWalkInteractive))
      throw Error('Manual walk trial requires two standalone windows and exactly one trial mode.');
    const build = manualWalkInteractive ? 'artifacts/manual-walk/player' : 'artifacts/manual-walk';
    config.packageSource = path.join(root, build, 'TS3MultiplayerObservation-v35.package');
    config.overlaySource = path.join(root, 'artifacts/native/chat-overlay-build/Release/TS3ChatOverlay.asi');
    config.openCasWhenNoSavedSim = false;
    config.recoverPersonalSim = false;
  }
  if (buildDiagnostics) {
    config.packageSource = path.join(root, 'artifacts/native-build-trace/TS3MultiplayerObservation-v35.package');
    config.overlaySource = path.join(root, 'artifacts/native/build-wall-interop/Release/TS3ChatOverlay.asi');
  }
  const testPlayerOne = process.env.TS3_LOCAL_TEST_PLAYER_1 || 'Player 1';
  const testPlayerTwo = process.env.TS3_LOCAL_TEST_PLAYER_2 || 'Player 2';
  const firstName = process.env.TS3_MP_PLAYER_NAME || testPlayerOne;
  const names = launcher ? [firstName, firstName === testPlayerTwo ? testPlayerOne : testPlayerTwo] : null;
  const id = crypto.randomUUID();
  const directory = path.join(root, 'artifacts/local-game-test', id);
  fs.mkdirSync(directory, {recursive: true});
  config.room = `local_${id.replaceAll('-', '').slice(0, 24)}`;
  config.server = {...config.server, bind: '127.0.0.1', httpPort: 0, eventPort: 0, chatPort: 0,
    storageDirectory: path.join(directory, 'server'),
    worldDirectory: launcher || manualWalk ? path.join(root, 'artifacts/baselines/Sunset Valley.sims3') :
      config.server.worldDirectory};
  if (manualWalk) {
    delete config.server.compatibility;
    delete config.server.compatibilityFile;
  }
  let server, timer, walkMonitor, games = [];
  try {
    const started = await startConfiguredServer(config, manualWalk ? {
      onLog(event) { fs.appendFileSync(path.join(directory, 'server.log'), JSON.stringify(event) + '\n'); },
    } : undefined);
    server = started.server;
    config.serverUrl = `http://127.0.0.1:${started.addresses.http.port}`;
    await run({config, names, newSession: true, localWorldDirectory: config.server.worldDirectory,
      buildDiagnostics,
      documentsRoots: single ? [config.documents] : undefined,
      onGameStarted: launcher ? ({pid}) => console.log(`TS3_LAUNCHER_GAME_STARTED\t${pid}`) : null,
      onStarted({games: startedGames, players, manifest}) {
        games = startedGames;
        if (buildDiagnostics) {
          for (const {child} of games) {
            child.once('exit', (code, signal) =>
              console.log(`TS3 diagnóstico encerrou: pid=${child.pid} code=${code} signal=${signal}`));
          }
        }
        fs.writeFileSync(path.join(directory, 'session.json'), JSON.stringify({room: config.room,
          sessionId: manifest.sessionId, serverUrl: config.serverUrl, transport: 'local TCP', players: players.map(player =>
            ({id: player.id, pid: player.pid, logFile: player.logFile, cache: player.cache})),
          started: new Date().toISOString()}, null, 2) + '\n');
        console.log(`TS3 locais iniciados (${players.length}): ${players.map(player => player.pid).join(' e ')}.`);
        if (manualWalkTrial) {
          let completed = false;
          walkMonitor = setInterval(() => {
            const files = players.map(({logFile}) => fs.existsSync(logFile) ? fs.readFileSync(logFile, 'utf8') : '');
            if (!completed && /LOCAL MANUAL WALK (completed|failed )/.test(files[0])) {
              completed = true;
              for (const [index, log] of files.entries()) {
                const lines = log.split(/\r?\n/).filter(line => /manual walk|LOCAL MANUAL WALK/.test(line));
                fs.writeFileSync(path.join(directory, `manual-walk-player-${index + 1}.log`), lines.join('\n') + '\n');
              }
              const stages = [1, 2, 3, 4, 5].every(stage => files[0].includes(`stage=${stage} completed=True`));
              const received = files[1].split(/\r?\n/).filter(line => line.includes('manual walk pose received'));
              const observer = received.some(line => line.includes('gait=1')) &&
                received.some(line => line.includes('gait=2')) && received.filter(line => line.includes('terminal=True')).length >= 5;
              const locomotion = /manual walk sample[^\r\n]*gait=1[^\r\n]*steps=[1-9]/.test(files[0]) &&
                /manual walk sample[^\r\n]*gait=2[^\r\n]*steps=[1-9]/.test(files[0]);
              const animations = [1, 2].every(gait => files.every(log => log.includes(`entered gait=${gait} clip=`))) &&
                [3, 4].every(gait => files[1].includes(`entered gait=${gait} clip=`));
              const stairs = (files[0].match(/manual walk stairs end[^\r\n]*ok=True/g) || []).length >= 2;
              const collision = files[0].includes('LOCAL MANUAL WALK wall assertion passed=True');
              const door = files[0].includes('LOCAL MANUAL WALK door assertion passed=True');
              console.log(`Manual walk trial ${directory}: stages=${stages} observer=${observer} locomotion=${locomotion} animations=${animations} stairs=${stairs} collision=${collision} door=${door}`);
              if (!stages || !observer || !locomotion || !animations || !stairs || !collision || !door) process.exitCode = 1;
              for (const game of games) if (game.child.exitCode === null) game.child.kill();
            }
          }, 1000);
        }
        if (!launcher && !manualWalkInteractive) timer = setTimeout(() => {
          console.log('Limite de 10 minutos do teste atingido; encerrando as instancias.');
          if (manualWalkTrial) process.exitCode = 1;
          for (const game of games) if (game.child.exitCode === null) game.child.kill();
        }, 10 * 60 * 1000);
      }});
    // run owns the two original game processes. Reconnected processes have
    // separate launchers and can still need this isolated server after both exit.
    if (!stopRequested) {
      await closeLocalServerWhenIdle(server);
      server = null;
    }
  } finally {
    if (timer) clearTimeout(timer);
    if (walkMonitor) clearInterval(walkMonitor);
    if (server) await server.close();
    console.log(`Evidencias do teste: ${directory}`);
  }
}

main().then(() => {if (launcher) process.stdin.pause();}).catch(error => {
  if (launcher) process.stdin.pause();
  if (launcher && stopRequested && error.message.includes('A primeira instancia encerrou antes')) return;
  console.error(error.stack);
  process.exitCode = 1;
});
