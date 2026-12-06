const fs = require('node:fs');
const path = require('node:path');
const {spawn, execFileSync} = require('node:child_process');
const {root, request, protocol, fileHash, networkEnvironment, leaveNetworkClient} = require('./network-client');
const {gameArguments} = require('./game-startup');
const {readGameLocales} = require('./game-locales');
const {recordRunningProfile, assertProfileAvailable} = require('./network-recovery-client');
const {assertSupportedGameVersion} = require('./game-version-policy');
const personalSim = require('./personal-sim-template');

function assertGamesClosed() {
  const listing = execFileSync('tasklist.exe', ['/FI', 'IMAGENAME eq TS3W.exe', '/FO', 'CSV', '/NH'], {encoding: 'utf8'});
  if (/"TS3W\.exe"/i.test(listing)) throw Error('Feche as instancias TS3W existentes antes de iniciar uma nova sessao.');
}

function applyPendingPackage(config, documentsRoots) {
  assertSupportedGameVersion(config.gameExecutable);
  const s3mmDirectory = path.join(config.documents, 'Electronic Arts/The Sims 3/S3MM');
  require('./manage-s3mm-interaction-observer').ensureInstalled(s3mmDirectory);
  const pending = path.join(root, 'artifacts/player-package-update.pending');
  const bin = path.dirname(config.gameExecutable);
  const targets = [
    [path.join(root, 'artifacts/native/TS3RingBridge.asi'), path.join(bin, 'TS3RingBridge.asi')],
    [config.overlaySource || path.join(root, 'artifacts/native/TS3ChatOverlay-real.asi'), path.join(bin, 'TS3ChatOverlay.asi')],
    [path.join(root, 'artifacts/native/TS3ChatOverlay-strings.txt'), path.join(bin, 'TS3ChatOverlay-strings.txt')],
    ...documentsRoots.map(documents => [path.join(root, 'artifacts/TS3MultiplayerObservation-v35.package'), path.join(documents, 'Electronic Arts/The Sims 3/Mods/Packages/TS3MultiplayerObservation.package')]),
  ];
  const outdated = targets.some(([source, target]) => fs.existsSync(source) &&
    (!fs.existsSync(target) || !fs.readFileSync(source).equals(fs.readFileSync(target))));
  if (!fs.existsSync(pending) && !outdated) return;
  execFileSync(process.execPath, [path.join(root, 'tools/install-player-spawn.js')], {
    cwd: root, stdio: 'inherit', env: {...process.env, TS3_GAME_EXE: config.gameExecutable,
      TS3_MP_INSTALL_PROFILES: JSON.stringify(documentsRoots),
      TS3_MP_OVERLAY_SOURCE: config.overlaySource || ''},
  });
  if (fs.existsSync(pending)) fs.renameSync(pending, `${pending}.applied-${Date.now()}`);
}

async function assertRuntimeInstalled(config, documentsRoots) {
  const hook = require('./manage-s3mm-interaction-observer').status();
  if (hook.status !== 'installed' || hook.files.some(file => !file.matches))
    throw Error('Hook global de interacoes ausente; inicie novamente com o jogo fechado.');
  const bin = path.dirname(config.gameExecutable);
  const files = [
    [path.join(root, 'artifacts/native/TS3RingBridge.asi'), path.join(bin, 'TS3RingBridge.asi')],
    [config.overlaySource || path.join(root, 'artifacts/native/TS3ChatOverlay-real.asi'), path.join(bin, 'TS3ChatOverlay.asi')],
    [path.join(root, 'artifacts/native/TS3ChatOverlay-strings.txt'), path.join(bin, 'TS3ChatOverlay-strings.txt')],
    ...documentsRoots.map(documents => [config.packageSource || path.join(root, 'artifacts/TS3MultiplayerObservation-v35.package'), path.join(documents, 'Electronic Arts/The Sims 3/Mods/Packages/TS3MultiplayerObservation.package')]),
  ];
  for (const [source, target] of files) if (!fs.existsSync(target) || await fileHash(source) !== await fileHash(target))
    throw Error(`Componente ausente/desatualizado: ${target}. Instale o pacote multiplayer antes de iniciar.`);
}

async function ensureNetworkServer(config, {startLocal = false} = {}) {
  try {
    const status = await request(config.serverUrl, '/status', {timeout: 2000});
    if (status.protocol !== protocol) throw Error('Servico encontrado usa outro protocolo.');
    return null;
  } catch (error) {
    const hostname = new URL(config.serverUrl).hostname;
    if (!startLocal || !['127.0.0.1', 'localhost', '[::1]', '::1'].includes(hostname)) throw error;
    const {startConfiguredServer} = require('./start-network-server');
    const local = await startConfiguredServer(config);
    const status = await request(config.serverUrl, '/status');
    if (status.protocol !== protocol) {await local.server.close(); throw Error('Servidor local nao confirmou protocolo.');}
    console.log('Servidor local iniciado: mesmo protocolo usado entre computadores.');
    return local.server;
  }
}

function launchClient(config, client, {runtimeProfile, startProcess = spawn, buildDiagnostics = false} = {}) {
  assertSupportedGameVersion(config.gameExecutable);
  const env = networkEnvironment(client);
  if (buildDiagnostics) env.TS3_MP_LOCAL_BUILD_DIAGNOSTIC = '1';
  else delete env.TS3_MP_LOCAL_BUILD_DIAGNOSTIC;
  const locale = (env.TS3_GAME_LOCALE || '').toLowerCase();
  if (locale && !readGameLocales(config.gameExecutable).includes(locale))
    throw Error('The selected game language is not declared by this installation: ' + locale);
  if (!runtimeProfile || runtimeProfile.documents !== client.documents || typeof runtimeProfile.verify !== 'function')
    throw Error('Um perfil temporario limpo e obrigatorio para iniciar o multiplayer.');
  runtimeProfile.verify();
  assertProfileAvailable(config, client.identityDocuments || client.documents);
  fs.mkdirSync(path.join(client.documents, 'Electronic Arts/The Sims 3/Library'), {recursive: true});
  const personalSimStartup = personalSim.prepareStartup(client, runtimeProfile.gameDirectory, config);
  if (personalSimStartup.openCas)
    fs.writeFileSync(path.join(runtimeProfile.gameDirectory, 'Library', 'TS3MP-open-cas.flag'), '', {flag: 'wx'});
  const child = startProcess(config.gameExecutable, gameArguments(client.saveName, {
    windowed: process.env.TS3_LAUNCHER_FULLSCREEN !== '1', locale}), {
    cwd: path.dirname(config.gameExecutable), env, detached: true, stdio: 'ignore',
    windowsVerbatimArguments: true, argv0: `"${config.gameExecutable}"`,
  });
  const done = new Promise((resolve, reject) => {child.once('error', reject); child.once('exit', resolve);});
  const started = new Promise((resolve, reject) => {child.once('spawn', resolve); child.once('error', reject);});
  const stopTemplateWatch = personalSim.watch(client, runtimeProfile.gameDirectory, undefined, {capture: personalSimStartup.openCas});
  done.finally(stopTemplateWatch).catch(() => {});
  started.then(() => {
    if (process.env.TS3_LAUNCHER_PROGRESS === '1') {
      const stopStages = require('./launcher-game-stage').watchGameStage(
        path.join(runtimeProfile.gameDirectory, 'TS3MultiplayerObservation.log'), child.pid);
      done.finally(stopStages).catch(() => {});
    }
    const clear = recordRunningProfile(config, client, child.pid);
    done.finally(clear).catch(() => {});
  }).catch(() => {});
  done.catch(() => {});
  started.catch(() => {});
  return {child, started, done};
}

function finishRuntimeProfile(client, runtimeProfile, {archiveCrashReports = false} = {}) {
  const source = path.join(runtimeProfile.gameDirectory, 'TS3MultiplayerObservation.log');
  const destination = path.join(client.sessionDirectory, 'diagnostics');
  let logFile = null;
  if (fs.existsSync(source)) {
    const info = fs.lstatSync(source);
    if (!info.isFile() || info.isSymbolicLink()) throw Error('Log temporario invalido; perfil preservado para diagnostico.');
    fs.mkdirSync(destination, {recursive: true});
    logFile = path.join(destination, 'TS3MultiplayerObservation.log');
    fs.copyFileSync(source, logFile, fs.constants.COPYFILE_EXCL);
  }
  if (archiveCrashReports) {
    const reports = fs.readdirSync(runtimeProfile.gameDirectory, {withFileTypes: true});
    for (const report of reports) {
      if (!report.isFile() || !/^xcpt.*\.(?:txt|mdmp)$/i.test(report.name)) continue;
      fs.mkdirSync(destination, {recursive: true});
      fs.copyFileSync(path.join(runtimeProfile.gameDirectory, report.name),
        path.join(destination, report.name), fs.constants.COPYFILE_EXCL);
    }
  }
  runtimeProfile.dispose();
  return logFile;
}

async function releaseClients(clients) {
  await Promise.allSettled(clients.map(client => leaveNetworkClient(client)));
}

async function closeLocalServerWhenIdle(server) {
  if (!server) return;
  let notified = false;
  while (server.room?.players.some(player => !player.retired)) {
    if (!notified) {
      console.log('Servidor local mantido aberto: ainda ha jogador reconectado na sala.');
      notified = true;
    }
    await new Promise(resolve => setTimeout(resolve, 500));
  }
  await server.close();
}

module.exports = {assertGamesClosed, applyPendingPackage, assertRuntimeInstalled, ensureNetworkServer, launchClient, releaseClients, closeLocalServerWhenIdle, finishRuntimeProfile};
