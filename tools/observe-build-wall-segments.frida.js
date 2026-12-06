// Read-only trace for the supported Steam TS3W.exe, image SHA-256 10b2423e2368...
if (Process.arch !== 'ia32' || Process.pointerSize !== 4) throw Error('Expected Steam TS3W x86');
const executable = Process.getModuleByName('TS3W.exe');
const at = rva => executable.base.add(rva);
for (const [rva, word] of [[0x92dc30, 2213317461], [0x92dc34, 3967940836],
  [0x85c500, 69485707], [0x85c504, 2562231127], [0x8e5ec0, 9890792], [0x8e5dc0, 9956328]]) {
  if (at(rva).readU32() !== word) throw Error('Unexpected Steam wall routine bytes');
}

const events = [];
let dropped = 0;
function sample(kind, call, data) {
  if (events.length >= 2048) { dropped++; return; }
  events.push({kind, time: Date.now(), thread: call.threadId,
    callerRva: call.returnAddress.sub(executable.base).toString(), ...data});
}

function bytes(address, size, signed = false) {
  if (address.isNull()) return null;
  return Array.from({length: size}, (_, i) =>
    signed ? address.add(i).readS8() : address.add(i).readU8());
}

function lotId(address) {
  return address.isNull() ? null : address.add(0x48).readU64().toString();
}

function readCall(call, kind, callback) {
  try { sample(kind, call, callback(call.context.esp)); }
  catch (error) { sample('unreadable', call, {target: kind, reason: String(error)}); }
}

Interceptor.attach(at(0x92dc30), {
  onEnter() {
    readCall(this, 'wall-tool-segment', stack => ({
      lot: lotId(stack.add(4).readPointer()),
      segment: bytes(stack.add(8).readPointer(), 6, true),
      descriptor: bytes(stack.add(12).readPointer(), 16)
    }));
  },
  onLeave(value) {
    sample('wall-tool-return', this, {value: value.toInt32() & 0xff});
  }
});

Interceptor.attach(at(0x85c500), {
  onEnter() {
    if (!this.returnAddress.equals(at(0x92dd6c)) && !this.returnAddress.equals(at(0x92c7fc))) return;
    readCall(this, 'wall-dispatch', stack => ({
      lot: lotId(stack.add(4).readPointer()),
      descriptor: bytes(stack.add(8).readPointer(), 16),
      segment: bytes(stack.add(12).readPointer(), 6, true)
    }));
  }
});

Interceptor.attach(at(0x85c5a0), {
  onEnter() {
    if (!this.returnAddress.equals(at(0x92c7da))) return;
    readCall(this, 'wall-undo-candidate', stack => ({
      lot: lotId(stack.add(4).readPointer()),
      segment: bytes(stack.add(8).readPointer(), 6, true)
    }));
  }
});

Interceptor.attach(at(0x8e5ec0), {
  onEnter(args) {
    const kind = args[0].toInt32();
    if (kind === 0 || kind === 1) sample('wall-gesture-boundary', this, {input: kind});
  }
});

Interceptor.attach(at(0x8e5dc0), {
  onEnter(args) {
    const kind = args[0].toUInt32();
    if (kind >= 100 && kind <= 102) sample('wall-history-input', this, {input: kind});
  }
});

function drain() {
  const snapshot = {events: events.splice(0), dropped};
  dropped = 0;
  return snapshot;
}
rpc.exports = {drain};
send({type: 'wall-trace-ready', pid: Process.id, module: executable.name});
setInterval(() => {
  if (events.length || dropped) send({type: 'wall-trace', ...drain()});
}, 500);
