const fs = require('node:fs');
const path = require('node:path');

const file = path.resolve(__dirname, '..', 'artifacts', 'autoload-managed', 'managed-flow-Sims3GameplaySystems-all.il');
const text = fs.readFileSync(file, 'utf8');
const args = process.argv.slice(2);
const methodName = args[0] === '--method' ? args[1] : null;
for (const name of (methodName ? args.slice(2) : args)) {
  const start = text.indexOf(`.class /*`, text.indexOf(`Sims3.Gameplay.Objects.Vehicles.${name}`) - 80);
  const classStart = text.indexOf(`Sims3.Gameplay.Objects.Vehicles.${name}\r\n`, start);
  const end = text.indexOf(`} // end of class Sims3.Gameplay.Objects.Vehicles.${name}`, classStart);
  if (classStart < 0 || end < 0) { console.log(`${name}: not found`); continue; }
  const chunk = text.slice(classStart, end);
  console.log(`\n${name}`);
  if (methodName) {
    for (const part of chunk.split('.method /*').slice(1)) {
      const header = part.slice(0, part.indexOf(' cil managed'));
      if (!header.includes(`${methodName}(`)) continue;
      const stop = part.indexOf('} // end of method');
      if (stop >= 0) console.log('.method /*' + part.slice(0, part.indexOf('\n', stop)));
    }
    continue;
  }
  for (const match of chunk.matchAll(/\.method\s+\/\*([^*]+)\*\/[\s\S]*?\) cil managed/g)) {
    const signature = match[0].slice(0, match[0].indexOf(' cil managed')).replace(/\s+/g, ' ');
    if (!signature.includes('::')) console.log(signature);
  }
}
