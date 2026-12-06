const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const {spawnSync} = require('node:child_process');

const root = path.resolve(__dirname, '..');
const compiler = 'C:/Windows/Microsoft.NET/Framework/v4.0.30319/csc.exe';
const output = path.join(root, 'release/TheSims3OnlineLauncher.exe');
const icon = path.join(root, 'assets/launcher/icon.ico');
if (!fs.existsSync(compiler)) throw Error('The .NET Framework v4 C# compiler was not found.');
if (!fs.existsSync(icon)) throw Error(`The launcher icon was not found: ${icon}`);
const translations = new Map();
let language = null;
for (const raw of fs.readFileSync(path.join(root, 'launcher/strings.txt'), 'utf8').split(/\r?\n/)) {
  const line = raw.trim();
  if (!line || line.startsWith('#')) continue;
  if (/^\[[^\]]+\]$/.test(line)) {
    language = line.slice(1, -1);
    if (translations.has(language)) throw Error(`Duplicate launcher language: ${language}`);
    translations.set(language, new Map());
    continue;
  }
  const divider = line.indexOf('=');
  if (!language || divider < 1) throw Error(`Invalid launcher translation: ${line}`);
  const key = line.slice(0, divider), value = line.slice(divider + 1);
  if (!value || translations.get(language).has(key)) throw Error(`Missing or repeated launcher translation: ${language}/${key}`);
  translations.get(language).set(key, value);
}
const english = translations.get('en');
if (!english || !translations.has('pt-BR') || !translations.has('es')) throw Error('Launcher requires en, pt-BR and es translations.');
for (const [name, entries] of translations) {
  if (entries.size !== english.size || [...english.keys()].some(key => !entries.has(key)))
    throw Error(`Launcher translation keys differ: ${name}`);
}
const webviewCore = path.join(root, 'release/Microsoft.Web.WebView2.Core.dll');
const webviewForms = path.join(root, 'release/Microsoft.Web.WebView2.WinForms.dll');
for (const file of [webviewCore, webviewForms]) if (!fs.existsSync(file)) throw Error(`Missing WebView2 SDK assembly: ${file}`);
const build = spawnSync(compiler, ['/nologo', '/target:winexe', '/platform:anycpu', '/optimize+',
  `/win32icon:${icon}`,
  `/resource:${path.join(root, 'launcher/strings.txt')},LauncherStrings`,
  '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', '/reference:System.Web.Extensions.dll',
  `/reference:${webviewCore}`, `/reference:${webviewForms}`, `/out:${output}`,
  path.join(root, 'launcher/WebLauncher.cs')], {cwd: root, encoding: 'utf8'});
if (build.status !== 0) throw Error(`Launcher build failed:\n${build.stdout || ''}${build.stderr || ''}`);
for (const [culture, expected] of [['en-US', 'en'], ['pt-BR', 'pt-BR'], ['es-ES', 'es']]) {
  const check = spawnSync(output, ['--self-test', culture], {cwd: root, encoding: 'utf8'});
  if (check.status !== 0 || !check.stdout.includes(`language=${expected}`))
    throw Error(`Launcher ${culture} self-test failed:\n${check.stdout || ''}${check.stderr || ''}`);
}
const files = ['release/TheSims3OnlineLauncher.exe', 'assets/launcher/logo.png', 'assets/launcher/background.png',
  'assets/launcher/icon.png', 'assets/launcher/icon.ico',
  'launcher/ui/index.html', 'launcher/ui/style.css', 'launcher/ui/app.js', 'launcher/strings.txt',
  'release/Microsoft.Web.WebView2.Core.dll', 'release/Microsoft.Web.WebView2.WinForms.dll',
  'release/runtimes/win-x86/native/WebView2Loader.dll', 'release/runtimes/win-x64/native/WebView2Loader.dll',
  'release/runtimes/win-arm64/native/WebView2Loader.dll',
  'release/WebView2-LICENSE.txt', 'release/WebView2-NOTICE.txt'];
const manifest = {files: files.map(file => {
  const data = fs.readFileSync(path.join(root, file));
  return {file, bytes: data.length, sha256: crypto.createHash('sha256').update(data).digest('hex')};
})};
fs.writeFileSync(path.join(root, 'release/launcher-manifest.json'), `${JSON.stringify(manifest, null, 2)}\n`);
console.log(`WebView2 launcher built and verified: ${manifest.files[0].bytes} bytes; English, pt-BR, Spanish self-tests passed.`);
