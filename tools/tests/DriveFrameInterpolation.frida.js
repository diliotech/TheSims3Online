// QA only. The capture runner supplies the disposable P1 identity and phase marker.
// The Steam renderer itself exposes this Boolean as its "Frame Interpolation" control.
const exe = Process.getModuleByName('TS3W.exe');
if (Process.id !== trial.pid || Process.arch !== 'ia32') throw Error('Unexpected test process');
const game = va => exe.base.add(va - 0x400000);
let started = 0, active = false, frames = 0, treatmentFrames = 0, invalid = 0;
let oldTime = 0, newTime = 0;
setInterval(() => {
  if (!started) {
    try {
      const meta = JSON.parse(File.readAllText(trial.treatment));
      if (meta.phase === 'camera-9' && meta.windows[0].pid === Process.id)
        started = Date.parse(meta.triggerUtc);
    } catch (_) { /* marker appears when the second capture starts */ }
  }
  active = started > 0 && Date.now() - started >= 0 && Date.now() - started < 6000;
}, 70);
Interceptor.attach(game(0x693660), {
  onEnter() {
    const interpolator = this.context.ecx;
    if (!interpolator.readPointer().equals(game(0xff2780))) { invalid++; return; }
    const flag = interpolator.add(0x10);
    if (flag.readU8() !== 1) { invalid++; return; }
    frames++;
    oldTime = this.context.sp.add(8).readFloat();
    newTime = this.context.sp.add(12).readFloat();
    if (active) {
      // Limit the debug setting to this calculation and restore it before the caller resumes.
      this.trialFlag = flag;
      flag.writeU8(0);
      treatmentFrames++;
    }
  },
  onLeave() { if (this.trialFlag) this.trialFlag.writeU8(1); }
});
setInterval(() => {
  send({ type: 'frame-comparison', t: Date.now(), active, frames, treatmentFrames, invalid, oldTime, newTime });
}, 650);
