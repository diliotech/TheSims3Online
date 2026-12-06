const {root, loadConfig, prepareNetworkClient} = require('./network-client');
const {applyPendingPackage, assertRuntimeInstalled, ensureNetworkServer, launchClient, releaseClients, finishRuntimeProfile} = require('./network-launcher');
const {createRuntimeProfile} = require('./runtime-profile');
const {assertProfileAvailable} = require('./network-recovery-client');
const path = require('node:path');

async function run() {
  const config = loadConfig();
  const identityDocuments = process.argv.includes('--second-profile') ? path.resolve(__dirname, '../artifacts/second-game/Documents') : config.documents;
  assertProfileAvailable(config, identityDocuments);
  // Persistent Documents are only a preferences/identity source. Install ASIs
  // without writing a package or configuration into the personal profile.
  applyPendingPackage(config, []);
  await assertRuntimeInstalled(config, []);
  await ensureNetworkServer(config);
  const clients = [], runtimeProfile = createRuntimeProfile(identityDocuments, {
    fullscreen: process.env.TS3_LAUNCHER_FULLSCREEN === '1',
    musicSource: config.loadingMusicPackage ? path.resolve(root, config.loadingMusicPackage) : null,
    textSource: config.loadingTextPackage ? path.resolve(root, config.loadingTextPackage) : null,
    screenSource: config.loadingScreenPackage ? path.resolve(root, config.loadingScreenPackage) : null,
  });
  let cleanup;
  try {
    await assertRuntimeInstalled(config, [runtimeProfile.documents]);
    const client = await prepareNetworkClient(config, {documents: runtimeProfile.documents, identityDocuments,
      newSession: process.argv.includes('--new-session'),
      // The graphical launcher never imports a world supplied by an unknown host.
      // Match the server manifest against the bundled baseline before copying it.
      localWorldDirectory: process.env.TS3_LAUNCHER_FULLSCREEN === '1' ?
        path.join(root, 'artifacts/baselines/Sunset Valley.sims3') : null}); clients.push(client);
    console.log(`Sala ${config.room}, jogador ${client.identity.slot}, conexao ${client.identity.incarnation}; ${client.identity.restoring ? 'restaurando ultimo estado confirmado' : 'novo jogador'}.`);
    const game = launchClient(config, client, {runtimeProfile});
    cleanup = game.done.finally(() => require('./action-latency').archive(finishRuntimeProfile(client, runtimeProfile))); cleanup.catch(() => {});
    await game.started;
    console.log(`TS3 iniciado: PID ${game.child.pid}.`);
    await game.done;
    await cleanup;
  } finally {
    await releaseClients(clients);
    if (!cleanup) runtimeProfile.dispose();
  }
}
run().catch(error => {console.error(error.message); process.exitCode = 1;});
