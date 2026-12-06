const { spawnSync } = require('node:child_process');
const path = require('node:path');
const root = path.resolve(__dirname, '..');
const refs = [
  'artifacts/simcore/28EE9D383A73463E.dll',
  'artifacts/simcore/342EE04373CF1E1C.dll',
  'artifacts/scripts/C356DF69B70ADD42.dll',
  'artifacts/scripts/78CF6CF5304D0C4F.dll',
  'artifacts/gameplay/03D6C8D903CE868C.dll',
  'artifacts/gameplay/B9C90FDC6793BC0A.dll',
  'artifacts/gameplay/F7C3ADE896D4E765.dll',
  'artifacts/references/Sims3Metadata.dll',
];
const args = ['/nologo', '/target:library', '/platform:x86', '/unsafe', '/nostdlib+', '/noconfig',
  '/out:' + path.join(root, 'artifacts', 'TS3MultiplayerObservation.dll'),
  ...refs.map(ref => '/reference:' + path.join(root, ref)),
  path.join(root, 'probe', 'Properties', 'AssemblyInfo.cs'),
  path.join(root, 'probe', 'ModText.cs'),
  path.join(root, 'probe', 'Observation.cs'),
  path.join(root, 'probe', 'PlayerBootstrap.cs'),
  path.join(root, 'probe', 'PlayerRecovery.cs'),
  path.join(root, 'probe', 'RoomLighting.cs'),
  path.join(root, 'probe', 'LiveBuy.cs'),
  path.join(root, 'probe', 'LiveBuyPlacement.cs'),
  path.join(root, 'probe', 'LiveBuildWalls.cs'),
  path.join(root, 'probe', 'LiveBuildSurfaces.cs'),
  path.join(root, 'probe', 'LiveBuildStructureTiles.cs'),
  path.join(root, 'probe', 'LiveBuildElevation.cs'),
  path.join(root, 'probe', 'LiveBuildBasements.cs'),
  path.join(root, 'probe', 'LiveBuildWallpaper.cs'),
  path.join(root, 'probe', 'LiveBuildRoofs.cs'),
  path.join(root, 'probe', 'LiveBuildStairs.cs'),
  path.join(root, 'probe', 'LiveBuildTerrainPaint.cs'),
  path.join(root, 'probe', 'LiveBuildFloorRecipes.cs'),
  path.join(root, 'probe', 'LiveBuyPresence.cs'),
  path.join(root, 'probe', 'ServerCoordination.cs'),
  path.join(root, 'probe', 'PlayerProfileDiagnostics.cs'),
  path.join(root, 'probe', 'FishingProgress.cs'),
  path.join(root, 'probe', 'ServerDivergence.cs'),
  path.join(root, 'probe', 'NativeBridgeInterop.cs'),
  path.join(root, 'probe', 'SessionFailure.cs'),
  path.join(root, 'probe', 'NetworkPump.cs'),
  path.join(root, 'probe', 'SessionPolicy.cs'),
  path.join(root, 'probe', 'SessionClock.cs'),
  path.join(root, 'probe', 'SessionRestrictions.cs'),
  path.join(root, 'probe', 'DeadWorld.cs'),
  path.join(root, 'probe', 'NetworkInteractions.cs'),
  path.join(root, 'probe', 'InteractionWireCodec.cs'),
  path.join(root, 'probe', 'WireInteractionCallbacks.cs'),
  path.join(root, 'probe', 'NetworkLifecycle.cs'),
  path.join(root, 'probe', 'PlayerRoutingPolicy.cs'),
  path.join(root, 'probe', 'PlayerAutonomyPolicy.cs'),
  path.join(root, 'probe', 'PlayerStateMonitor.cs'),
  path.join(root, 'probe', 'PlayerPresentationPolicy.cs'),
  path.join(root, 'probe', 'InventoryWireCodec.cs'),
  path.join(root, 'probe', 'NetworkInventory.cs'),
  path.join(root, 'probe', 'NetworkTravel.cs'),
  path.join(root, 'probe', 'ManualDriving.cs'),
  path.join(root, 'probe', 'ManualWalk.cs'),
  path.join(root, 'probe', 'ManualWalkMotion.cs'),
  path.join(root, 'probe', 'ManualWalkAnimation.cs'),
  path.join(root, 'probe', 'ManualWalkWire.cs'),
  path.join(root, 'probe', 'DriveAppearance.cs'),
  path.join(root, 'probe', 'DriveCollisionGeometry.cs'),
  path.join(root, 'probe', 'DriveSlopeVisual.cs'),
  path.join(root, 'probe', 'DriveCollisionWire.cs'),
  path.join(root, 'probe', 'InteractionDecisionSync.cs'),
  path.join(root, 'probe', 'InteractionTrace.cs'),
  path.join(root, 'probe', 'PlayerPresence.cs'),
  path.join(root, 'probe', 'PlayerNameLabels.cs'),
  path.join(root, 'probe', 'SessionUiPolicy.cs'),
  path.join(root, 'probe', 'SessionEventPolicy.cs'),
  path.join(root, 'probe', 'PlayerSessionState.cs'),
  path.join(root, 'probe', 'PlayerMapTags.cs')];
args.push('/define:NATIVE_BUY_TRIAL');
if (process.env.TS3_LOCAL_MANUAL_WALK_TRIAL === '1')
  args.push(path.join(root, 'tools/tests/LocalManualWalkTrial.cs'));
if (process.env.TS3_LOCAL_NATIVE_BUILD_TRACE === '1') args.push('/define:NATIVE_BUILD_TRACE');
if (process.env.TS3_LOCAL_NATIVE_BUY_AUTO === '1') args.push('/define:NATIVE_BUY_AUTO');
if (process.env.TS3_LOCAL_DRIVE_NATIVE_MOTION_TRIAL === '1') {
  args.push('/define:DRIVE_NATIVE_MOTION_TRIAL');
  args.push(path.join(root, 'tools/tests/LocalDriveNativeMotionTrial.cs'));
} else if (process.env.TS3_LOCAL_DRIVE_CAMERA_TRIAL === '1' || process.env.TS3_LOCAL_DRIVE_WHEEL_TRIAL === '1' ||
    process.env.TS3_LOCAL_DRIVE_SEAT_TRIAL === '1' || process.env.TS3_LOCAL_DRIVE_FRAME_TRIAL === '1' ||
    ['1', 'final'].includes(process.env.TS3_LOCAL_DRIVE_RENDER_TRIAL)) {
  if (process.env.TS3_LOCAL_DRIVE_WHEEL_TRIAL === '1') args.push('/define:DRIVE_WHEEL_VALIDATION');
  if (process.env.TS3_LOCAL_DRIVE_SEAT_TRIAL === '1') args.push('/define:DRIVE_SEAT_VALIDATION');
  if (process.env.TS3_LOCAL_DRIVE_FRAME_TRIAL === '1')
    args.push('/define:DRIVE_SEAT_VALIDATION', '/define:DRIVE_FRAME_VALIDATION');
  if (['1', 'final'].includes(process.env.TS3_LOCAL_DRIVE_RENDER_TRIAL))
    args.push('/define:DRIVE_SEAT_VALIDATION', '/define:DRIVE_RENDER_VALIDATION');
  if (process.env.TS3_LOCAL_DRIVE_RENDER_TRIAL === 'final') args.push('/define:DRIVE_RENDER_TURN');
  args.push(path.join(root, 'tools/tests/LocalDriveCameraTrial.cs'));
  args.push(path.join(root, 'tools/tests/DriveCameraModesTrial.cs'));
  args.push(path.join(root, 'tools/tests/DriveCameraMotionTrial.cs'));
} else if (process.env.TS3_LOCAL_DRIVE_PARKING_TRIAL === '1') {
  args.push(path.join(root, 'tools/tests/LocalDriveParkingTrial.cs'));
} else if (process.env.TS3_LOCAL_DRIVE_ROUTE_TRIAL === '1') {
  args.push(path.join(root, 'tools/tests/LocalDriveRouteTrial.cs'));
}
const result = spawnSync('C:\\Windows\\Microsoft.NET\\Framework\\v4.0.30319\\csc.exe', args, { stdio: 'inherit' });
if (result.error) { console.error(result.error.message); process.exit(1); }
process.exit(result.status === null ? 1 : result.status);
