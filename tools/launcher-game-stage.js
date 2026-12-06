const fs = require('node:fs');

// Each game has a fresh Documents tree. Read incrementally until its own READY echo.
function watchGameStage(file, pid, notify = console.log) {
  let offset = 0, partial = '', stage = 0;
  const timer = setInterval(() => {
    let fd;
    try {
      fd = fs.openSync(file, 'r');
      const buffer = Buffer.allocUnsafe(65536);
      const count = fs.readSync(fd, buffer, 0, buffer.length, offset);
      if (!count) return;
      offset += count;
      const lines = (partial + buffer.toString('latin1', 0, count)).split('\n');
      partial = lines.pop().slice(-1200);
      for (const line of lines) {
        const match = /^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} launcher stage=([1-5])\r?$/.exec(line);
        if (!match || Number(match[1]) <= stage) continue;
        stage = Number(match[1]);
        notify(`TS3_LAUNCHER_STAGE\t${pid}\t${stage}`);
        if (stage === 5) clearInterval(timer);
      }
    } catch (error) {
      if (!['ENOENT', 'EBUSY', 'EACCES'].includes(error.code)) clearInterval(timer);
    } finally { if (fd !== undefined) fs.closeSync(fd); }
  }, 500);
  timer.unref();
  return () => clearInterval(timer);
}

module.exports = {watchGameStage};
