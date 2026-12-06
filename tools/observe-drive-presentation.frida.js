// Observation for the local Steam TS3W image 10b2423e2368 and our own overlay.
// Each sampled event is saved in memory and reported in batches. No replacements
// or game calls. Run for a bounded interval in the disposable local test only.
if (Process.arch !== 'ia32' || Process.pointerSize !== 4) throw Error('Expected 32-bit TS3W');
const exe = Process.getModuleByName('TS3W.exe');
const overlay = Process.enumerateModules().find(m => /TS3ChatOverlay/i.test(m.name));
if (!overlay) throw Error('The local multiplayer overlay is not loaded');
const va = address => exe.base.add(address - 0x400000);
const events = [];
const sites = {};
const cameraImplementations = {};
let missed = 0;
function sample(kind, thread, xyz, extra) {
  if (events.length < 600) events.push([Date.now(), kind, thread, xyz, extra]);
  else missed++;
}
function vector(address) {
  return [0, 4, 8].map(i => Math.round(address.add(i).readFloat() * 1000) / 1000);
}
function guid(sp) { return sp.add(8).readU32().toString(16) + ':' + sp.add(4).readU32().toString(16); }
function readActiveCamera() {
  const manager = va(0x11e9400).readPointer();
  if (manager.isNull()) return;
  const scene = manager.add(0x14).readPointer();
  if (scene.isNull()) return;
  const camera = scene.add(0x8c).readPointer();
  if (camera.isNull()) return;
  const vtable = camera.readPointer();
  const implementation = vtable.add(0x2c).readPointer();
  const key = implementation.toString();
  if (cameraImplementations[key]) return;
  cameraImplementations[key] = true;
  send({ type: 'active-camera',
    imageAddress: implementation.sub(exe.base).add(0x400000).toString(),
    vtableImageAddress: vtable.sub(exe.base).add(0x400000).toString() });
}
readActiveCamera();
Interceptor.attach(va(0x73d550), { onEnter() {
  readActiveCamera();
  sample('camera', this.threadId, vector(this.context.sp.add(4)), vector(this.context.sp.add(16)));
} });
Interceptor.attach(va(0x744e30), { onEnter() {
  sample('position', this.threadId, vector(this.context.sp.add(12)), guid(this.context.sp));
} });
Interceptor.attach(va(0x744b90), { onEnter() {
  sample('matrix', this.threadId, vector(this.context.sp.add(12 + 48)), guid(this.context.sp));
} });
// HookedEndScene in our own overlay reads the game client rect before drawing UI.
// Keep distinct call sites so the analysis counts a recurring site once per scene.
const user32 = Process.getModuleByName('user32.dll');
Interceptor.attach(user32.getExportByName('GetClientRect'), { onEnter() {
  const addr = this.returnAddress;
  if (addr.compare(overlay.base) < 0 || addr.compare(overlay.base.add(overlay.size)) >= 0) return;
  const offset = addr.sub(overlay.base).toString();
  sites[offset] = (sites[offset] || 0) + 1;
  sample('overlay', this.threadId, null, offset);
} });
send({ type: 'identity', pid: Process.id, module: exe.name, overlay: overlay.name,
  render: va(0x11d8a88).readU32(), simulator: va(0x11d8a8c).readU32() });
// Both TS3 pose writers notify event 14 through this registered list.
const observers = [];
let listener = va(0x11dc2a8 + 14 * 4).readPointer();
while (!listener.isNull() && observers.length < 32) {
  observers.push(listener.add(4).readPointer().sub(exe.base).add(0x400000).toString());
  listener = listener.add(8).readPointer();
}
send({ type: 'pose-listeners', observers });
setInterval(() => {
  send({ type: 'frames', events: events.splice(0), missed, sites });
  missed = 0;
}, 600);
