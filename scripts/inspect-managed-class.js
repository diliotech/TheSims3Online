const fs = require('node:fs');
const path = require('node:path');

const [fileName, className, pattern = '.method'] = process.argv.slice(2);
if (!fileName || !className) throw new Error('usage: file class [pattern]');
const text = fs.readFileSync(path.resolve(fileName), 'utf8');
const start = text.indexOf(` ${className}\r\n`);
const end = text.indexOf(`} // end of class ${className}`, start);
if (start < 0 || end < 0) throw new Error(`class not found: ${className}`);
const lines = text.slice(start, end).split(/\r?\n/);
if (pattern.startsWith('raw:')) {
  for (let i = 0; i < lines.length; i++)
    if (lines[i].toLowerCase().includes(pattern.slice(4).toLowerCase())) console.log(`${i + 1}: ${lines[i].trim()}`);
  process.exit(0);
}
for (let i = 0; i < lines.length; i++) {
  if (!lines[i].includes('.method /*')) continue;
  const signature = lines.slice(i, i + 5).join(' ').split('cil managed')[0].replace(/\s+/g, ' ').trim();
  if (pattern === '.method' || signature.toLowerCase().includes(pattern.toLowerCase()))
    console.log(`${i + 1}: ${signature}`);
}
