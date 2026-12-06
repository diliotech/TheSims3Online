const fs = require('node:fs');
const file = process.argv[2];
const pattern = (process.argv[3] || 'wheel').toLowerCase();
if (!file) throw new Error('usage: scan-native-strings.js file pattern');
const data = fs.readFileSync(file);
for (const stride of [1, 2]) {
  let start = -1;
  let value = '';
  for (let i = 0; i < data.length; i += stride) {
    const code = data[i];
    const valid = (stride === 1 || data[i + 1] === 0) && code >= 32 && code <= 126;
    if (valid) {
      if (start < 0) start = i;
      value += String.fromCharCode(code);
    } else {
      if (value.length >= 4 && value.toLowerCase().includes(pattern))
        console.log(`${stride === 1 ? 'ascii' : 'utf16'} 0x${start.toString(16)} ${value.slice(0, 160)}`);
      start = -1; value = '';
    }
  }
}
