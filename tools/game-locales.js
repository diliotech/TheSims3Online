const fs = require('node:fs');
const path = require('node:path');

const gameLocalePattern = /^[a-z]{2,3}-[a-z]{2}$/i;

function readGameLocales(executable) {
  const file = path.join(path.dirname(executable), 'Default.ini');
  try {
    if (fs.statSync(file).size > 1024 * 1024) return [];
    const source = fs.readFileSync(file, 'utf8');
    const version = source.match(/^\[Version\]\s*\r?\n([^[]*)/im);
    const languages = version?.[1].match(/^\s*languages\s*=\s*([^\r\n;#]*)/im);
    return [...new Set((languages?.[1] || '').split(',').map(value => value.trim().toLowerCase())
      .filter(value => gameLocalePattern.test(value)))];
  } catch (error) {
    if (['ENOENT', 'ENOTDIR', 'EACCES', 'EPERM'].includes(error.code)) return [];
    throw error;
  }
}

const localizedFolders = new Map([
  ['de-de', 'Die Sims 3'], ['es-es', 'Los Sims 3'], ['fr-fr', 'Les Sims 3'],
  ['nl-nl', 'De Sims 3'], ['pt-pt', 'Os Sims 3'], ['ja-jp', 'ザ･シムズ３'],
  ['ko-kr', '심즈 3'], ['zh-cn', '模拟人生3'], ['zh-tw', '模擬市民3'],
  ['zh-hk', '模擬市民3'], ['th-th', 'เดอะซิมส์ 3'],
]);

function localizedGameFolder(locale) {
  return localizedFolders.get(locale?.toLowerCase());
}

module.exports = {readGameLocales, gameLocalePattern, localizedGameFolder};
