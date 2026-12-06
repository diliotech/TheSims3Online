const fs = require('node:fs');
const path = require('node:path');
const catalog = require('../probe/resources/strings.json');
const root = path.resolve(__dirname, '..');
const prefix = 'TheSims3Online:';
const locales = new Map([[0x00, 0], [0x11, 1], [0x13, 2], [0x14, 2]]);
const gameLocales = new Map(Array.from({length: 0x17}, (_, locale) => [locale, locales.get(locale) ?? 0]));

function fnv64(key) {
  let hash = 0xcbf29ce484222325n;
  for (const byte of Buffer.from(key.toLowerCase(), 'utf8'))
    hash = BigInt.asUintN(64, hash * 0x100000001b3n ^ BigInt(byte));
  return hash;
}

function encodeTable(entries) {
  const header = Buffer.alloc(17);
  header.write('STBL');
  header[4] = 2;
  header.writeUInt32LE(entries.length, 7);
  return Buffer.concat([header, ...entries.flatMap(([key, value]) => {
    const entry = Buffer.alloc(12);
    entry.writeBigUInt64LE(key);
    entry.writeUInt32LE(value.length, 8);
    return [entry, Buffer.from(value, 'utf16le')];
  })]);
}

function buildModTables(directory) {
  const keys = new Set();
  for (const [key, values] of Object.entries(catalog)) {
    if (!/^[A-Za-z]+(?:\.[A-Za-z]+)+$/.test(key) || !Array.isArray(values) || values.length < 3 || values.length > 4)
      throw Error(`Invalid mod translation: ${key}`);
    const overrides = values.length === 4 ? values[3] : {};
    if (!overrides || typeof overrides !== 'object' || Array.isArray(overrides) ||
        Object.keys(overrides).some(locale => !/^[0-9a-f]{2}$/.test(locale) ||
          !gameLocales.has(parseInt(locale, 16)) || locales.has(parseInt(locale, 16))))
      throw Error(`Invalid locale override: ${key}`);
    const translations = [...values.slice(0, 3), ...Object.values(overrides)];
    if (translations.some(value => typeof value !== 'string' || !value.trim() || value.includes('\0')))
      throw Error(`Invalid mod translation: ${key}`);
    const placeholders = value => (value.match(/\{\d+\.[A-Za-z]+\}/g) || []).sort().join();
    if (translations.some(value => placeholders(value) !== placeholders(values[0])))
      throw Error(`Mismatched translation arguments: ${key}`);
    const hash = fnv64(prefix + key);
    if (keys.has(hash)) throw Error(`Duplicate STBL hash: ${key}`);
    keys.add(hash);
  }
  for (const file of fs.readdirSync(path.join(root, 'probe')).filter(file => file.endsWith('.cs'))) {
    const source = fs.readFileSync(path.join(root, 'probe', file), 'utf8');
    for (const [, key] of source.matchAll(/\bModText\("([^"]+)"/g)) {
      if (!Object.hasOwn(catalog, key)) throw Error(`Missing translation ${key} in ${file}`);
    }
  }
  return writeTables(directory, 'TheSims3Online/Strings', Object.fromEntries(
    Object.entries(catalog).map(([key, values]) => [prefix + key, values])), gameLocales);
}

function writeTables(directory, tableName, entries, tableLocales = locales) {
  fs.mkdirSync(directory, {recursive: true});
  const tableId = fnv64(tableName) & 0x00ffffffffffffffn;
  return Array.from(tableLocales, ([locale, language]) => {
    const instance = (BigInt(locale) << 56n) | tableId;
    const file = path.join(directory, instance.toString(16).padStart(16, '0') + '.stbl');
    fs.writeFileSync(file, encodeTable(Object.entries(entries)
      .map(([key, values]) => [fnv64(key), values[3]?.[locale.toString(16).padStart(2, '0')] ?? values[language]])));
    return file;
  });
}

module.exports = {buildModTables, writeTables, encodeTable, fnv64};
