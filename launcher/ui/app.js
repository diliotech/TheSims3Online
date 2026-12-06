let state = {language:'en', strings:{}, mode:'join', hostNetwork:'internet', virtualIp:'', name:'', status:'', busy:false,
  ready:false, running:false, invitePreview:'', gameStatus:'checking', internetStatus:'checking',
  gameMessage:'', errorTitle:'', errorDetail:'', rooms:[], directoryStatus:'unconfigured', publicVisible:false,
  gameClosing:false, testMode:false, testGamesStarted:0};
const el = id => document.getElementById(id);
const send = (action, value = '') => window.chrome?.webview?.postMessage({action, value});
const word = key => state.strings[key] || key;
const latinName = /^[A-Za-zÀ-ÖØ-öø-ÿ0-9]+(?: [A-Za-zÀ-ÖØ-öø-ÿ0-9]+)*$/u;
const codePattern = /^TS3-([A-Za-z0-9_-]{4,128})\.([a-f0-9]{64})\.([A-Za-z0-9_-]{1,64})$/;

function validName(value) {
  const name = value.trim().normalize('NFC');
  return name.length >= 2 && name.length <= 24 && latinName.test(name);
}

function validVirtualIp(value) {
  const parts = value.trim().split('.');
  if (parts.length !== 4 || parts.some(part => !/^\d{1,3}$/.test(part) ||
      String(Number(part)) !== part || Number(part) > 255)) return false;
  const octets = parts.map(Number);
  return octets[0] === 10 || octets[0] === 192 && octets[1] === 168 ||
    octets[0] === 172 && octets[1] >= 16 && octets[1] <= 31 ||
    octets[0] === 25 || octets[0] === 26 ||
    octets[0] === 100 && octets[1] >= 64 && octets[1] <= 127;
}

function validCode(value) {
  value = value.trim();
  if (value.length > 260) return false;
  const local = /^TS3(LAN|VPN)-(\d{1,3}(?:\.\d{1,3}){3})-(\d{1,5})-(room_[a-f0-9]{16})$/.exec(value);
  if (local) {
    const octets = local[2].split('.').map(Number);
    const validOctets = octets.every(number => number >= 0 && number <= 255);
    const privateAddress = validOctets && (octets[0] === 10 || octets[0] === 192 && octets[1] === 168 ||
        octets[0] === 172 && octets[1] >= 16 && octets[1] <= 31);
    const virtualAddress = validOctets && (privateAddress || octets[0] === 25 || octets[0] === 26 ||
      octets[0] === 100 && octets[1] >= 64 && octets[1] <= 127);
    return Number(local[3]) >= 1 && Number(local[3]) <= 65535 &&
      (local[1] === 'LAN' ? privateAddress : virtualAddress);
  }
  const match = codePattern.exec(value);
  if (!match) return false;
  try {
    const encoded = match[1].replace(/-/g, '+').replace(/_/g, '/');
    const host = atob(encoded);
    return btoa(host).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '') === match[1] &&
      /^[a-z0-9.-]{1,253}$/.test(host) && host.endsWith('.app.lhr.life');
  } catch {return false;}
}

function updateActions() {
  const name = el('name').value;
  const nameValid = validName(name);
  el('name-hint').hidden = !name || nameValid;
  const gameReady = state.gameStatus === 'ready';
  const online = state.internetStatus === 'online';
  const code = el('invitation').value.trim();
  el('join-action').disabled = state.busy || !gameReady || !nameValid || !validCode(code) ||
    (!code.startsWith('TS3LAN-') && !code.startsWith('TS3VPN-') && !online);
  el('host-action').disabled = state.busy || !gameReady || !nameValid ||
    (state.hostNetwork === 'internet' && !online) ||
    (state.hostNetwork === 'virtual' && !validVirtualIp(el('virtual-ip').value));
  el('paste').disabled = state.busy;
  el('start-game').disabled = state.busy || state.running;
  el('stop-room').disabled = state.busy || state.running;
  for (const id of ['join', 'host', 'public'])
    el(`tab-${id}`).disabled = state.busy || state.running || state.ready;
  el('name').disabled = state.busy || state.running;
  el('invitation').disabled = state.busy;
  el('virtual-ip').disabled = state.busy || state.ready;
  el('game-locale').disabled = state.busy || state.ready || state.running || !state.gameLocales?.length;
  el('end-game').disabled = state.gameClosing;
  el('local-test').disabled = state.busy || state.ready || state.running || !gameReady || !nameValid;
  el('check-update').disabled = state.busy || state.ready || state.running;
  for (const id of ['lan', 'virtual', 'internet']) el(`network-${id}`).disabled = state.busy || state.ready;
  el('toggle-visibility').disabled = state.busy ||
    (!state.publicVisible && (state.directoryStatus !== 'available' || !online));
  for (const button of el('public-rooms').querySelectorAll('button'))
    button.disabled = state.busy || !gameReady || !online || !nameValid || button.dataset.full === 'true';
}

let roomsSignature = '';
function renderRooms() {
  const signature = JSON.stringify([state.rooms, state.directoryStatus, state.language]);
  if (signature === roomsSignature) return;
  roomsSignature = signature;
  const container = el('public-rooms');
  container.replaceChildren();
  const rooms = Array.isArray(state.rooms) ? state.rooms : [];
  if (!rooms.length) {
    const empty = document.createElement('div'); empty.className = 'public-empty';
    empty.textContent = word(state.directoryStatus === 'unconfigured' ? 'directoryUnconfigured' :
      state.directoryStatus === 'offline' ? 'directoryOffline' : 'noRooms');
    container.appendChild(empty);
    return;
  }
  for (const room of rooms) {
    if (!/^[a-f0-9]{32}$/.test(room.id) || typeof room.name !== 'string') continue;
    const row = document.createElement('div'); row.className = 'public-room';
    const info = document.createElement('div'); info.className = 'public-room-info';
    const title = document.createElement('span'); title.className = 'public-room-name'; title.textContent = room.name;
    const meta = document.createElement('span'); meta.className = 'public-room-meta';
    const languageKey = {en:'languageEnglish', 'pt-BR':'languagePortuguese', es:'languageSpanish'}[room.language];
    meta.textContent = `${room.players}/2${languageKey ? ' · ' + word(languageKey) : ''}`;
    info.append(title, meta);
    const button = document.createElement('button'); button.type = 'button';
    button.textContent = word(room.players >= 2 ? 'roomFull' : 'roomJoin');
    button.dataset.full = String(room.players >= 2);
    button.onclick = () => {if (!button.disabled) send('publicJoin', {id:room.id, name:el('name').value});};
    row.append(info, button); container.appendChild(row);
  }
}

let gameLocaleOptions = '';
function renderGameLocales() {
  const select = el('game-locale');
  const locales = state.gameLocales || [];
  const signature = JSON.stringify([state.language, locales, word('gameLocaleDefault')]);
  if (signature !== gameLocaleOptions) {
    gameLocaleOptions = signature;
    const known = {'en-us':'languageEnglish', 'pt-br':'languagePortuguese', 'es-es':'gameLocaleSpain', 'es-mx':'gameLocaleMexico'};
    const names = new Intl.DisplayNames([state.language], {type:'language'});
    select.replaceChildren(new Option(word('gameLocaleDefault'), ''));
    for (const locale of locales) {
      const label = known[locale] ? word(known[locale]) : names.of(locale);
      select.add(new Option(`${label} (${locale})`, locale));
    }
  }
  select.value = locales.includes(state.gameLocale) ? state.gameLocale : '';
}

function render() {
  document.documentElement.lang = state.language;
  renderGameLocales();
  for (const [id, key] of Object.entries({
    heading:'heading', subheading:'subheading', 'game-locale-label':'gameLocaleLabel', 'tab-join':'join', 'tab-host':'host',
    'tab-public':'roomsTab', 'end-game':'endGame', 'local-test-text':'localTest', 'check-update':'checkUpdate',
    'name-label':'name', 'name-hint':'nameRules', 'join-label':'joinLabel',
    paste:'paste', 'join-action':'joinAction', 'host-note':'hostNote', 'host-action':'hostAction',
    'ready-lead':'readyLead', 'ready-help':'readyHelp', 'host-link-label':'hostLink',
    'copy-link':'copy', 'start-game':'start', 'stop-room':'stop',
    'copy-error':'copyError', 'dismiss-error':'dismiss', 'error-description':'errorDescription',
    'select-game':'selectGame', 'running-title':'runningTitle', 'running-detail':'runningDetail',
    'public-title':'publicRooms',
    'network-lan':'networkLan', 'network-virtual':'networkVirtual', 'network-internet':'networkInternet',
    'virtual-ip-label':'virtualIpLabel'}))
    el(id).textContent = word(key);
  el('minimize').setAttribute('aria-label', word('minimize'));
  el('close').setAttribute('aria-label', word('close'));
  el('network-options').setAttribute('aria-label', word('networkLabel'));
  el('invitation').placeholder = word('codePlaceholder');
  el('virtual-ip').placeholder = word('virtualIpPlaceholder');
  if (document.activeElement !== el('virtual-ip')) el('virtual-ip').value = state.virtualIp || '';
  if (document.activeElement !== el('name')) el('name').value = state.name || '';
  el('host-link').value = state.invitePreview || '';
  el('status').textContent = state.status ? word(state.status) : '';
  const gameKey = {checking:'gameChecking',ready:'gameReady',missing:'gameMissing',
    unsupported:'gameUnsupported',error:'gameError'}[state.gameStatus] || 'gameError';
  el('game-check-text').textContent = word(gameKey);
  el('game-check').dataset.state = state.gameStatus;
  el('game-check').title = state.gameStatus === 'unsupported' ?
    [word('gameSupportedRelease'), state.gameVersion].filter(Boolean).join(' · ') : word(gameKey);
  el('select-game').hidden = state.gameStatus === 'ready' || state.gameStatus === 'checking';
  el('internet-check-text').textContent = word(state.internetStatus === 'online' ? 'internetOnline' :
    state.internetStatus === 'offline' ? 'internetOffline' : 'internetChecking');
  el('internet-check').dataset.state = state.internetStatus;
  el('public-status').textContent = state.directoryStatus === 'available' ? word('directoryLive') : '';
  el('host-note').textContent = word({lan:'hostNoteLan',virtual:'hostNoteVirtual',internet:'hostNoteInternet'}[state.hostNetwork]);
  el('virtual-ip-field').hidden = state.hostNetwork !== 'virtual';
  for (const id of ['lan', 'virtual', 'internet'])
    el(`network-${id}`).setAttribute('aria-checked', String(state.hostNetwork === id));
  el('toggle-visibility').hidden = state.hostNetwork !== 'internet' || !state.ready;
  el('toggle-visibility').textContent = word(state.publicVisible ? 'hideVisible' : 'makeVisible');
  el('end-game').textContent = word(state.gameClosing ? 'endingGame' : 'endGame');
  el('running-title').textContent = word(state.testMode ?
    state.testGamesStarted < 2 ? 'testStartingTitle' : 'testRunningTitle' : 'runningTitle');
  el('running-detail').textContent = state.stages?.length ? state.stages.map((stage, index) =>
    (state.testMode ? `#${index + 1} · ` : '') + word(`stage${stage}`)).join('  |  ') : word('runningDetail');
  renderRooms();
  const host = state.mode === 'host';
  const publicTab = state.mode === 'public';
  el('tab-host').setAttribute('aria-selected', String(host));
  el('tab-join').setAttribute('aria-selected', String(!host && !publicTab));
  el('tab-public').setAttribute('aria-selected', String(publicTab));
  el('join-section').hidden = host || publicTab;
  el('host-section').hidden = !host;
  el('public-section').hidden = !publicTab;
  el('host-create').hidden = state.ready;
  el('host-ready').hidden = !state.ready;
  el('error-overlay').hidden = !state.errorTitle;
  el('error-title').textContent = state.errorTitle ? word(state.errorTitle) : '';
  el('error-detail').value = state.errorDetail || '';
  el('running-overlay').hidden = !state.running;
  document.body.classList.toggle('game-running', state.running);
  updateActions();
  document.body.classList.add('ready');
}

window.launcher = {
  receive(message) {state = {...state, ...message}; render();},
  setCode(code) {el('invitation').value = code; updateActions();}
};
el('game-locale').onchange = () => send('gameLocale', el('game-locale').value);
el('tab-join').onclick = () => send('mode', {mode:'join', name:el('name').value});
el('tab-host').onclick = () => send('mode', {mode:'host', name:el('name').value});
el('tab-public').onclick = () => send('mode', {mode:'public', name:el('name').value});
el('join-action').onclick = () => {if (!el('join-action').disabled) send('join', {name:el('name').value, link:el('invitation').value});};
el('host-action').onclick = () => {if (!el('host-action').disabled)
  send('host', {name:el('name').value, virtualIp:el('virtual-ip').value.trim()});};
for (const id of ['lan', 'virtual', 'internet'])
  el(`network-${id}`).onclick = () => send('hostNetwork', id);
el('toggle-visibility').onclick = () => send(state.publicVisible ? 'hide' : 'publish');
el('start-game').onclick = () => send('start');
el('check-update').onclick = () => send('update');
el('local-test').onclick = () => {if (!el('local-test').disabled)
  send('localTest', {name:el('name').value});};
el('end-game').onclick = () => {if (!el('end-game').disabled) send('endGame');};
el('stop-room').onclick = () => send('stop');
el('paste').onclick = () => send('paste');
el('select-game').onclick = () => send('selectGame');
el('copy-link').onclick = () => send('copyLink');
el('copy-error').onclick = () => send('copyError');
el('dismiss-error').onclick = () => send('dismiss');
el('close').onclick = () => send('close');
el('minimize').onclick = () => send('minimize');
el('name').oninput = () => {state.name = el('name').value; send('name', state.name); updateActions();};
el('invitation').oninput = updateActions;
el('virtual-ip').oninput = () => {state.virtualIp = el('virtual-ip').value;
  send('virtualIp', state.virtualIp); updateActions();};
el('invitation').onkeydown = event => {
  if (event.key === 'Enter' && !el('join-action').disabled)
    send('join', {name:el('name').value, link:el('invitation').value});
};
let dragging = false;
el('window-bar').addEventListener('pointerdown', event => {
  if (event.target.closest('button')) return;
  dragging = true;
  send('dragStart', {x:event.screenX, y:event.screenY});
});
window.addEventListener('pointermove', event => {if (dragging) send('dragMove', {x:event.screenX, y:event.screenY});});
window.addEventListener('pointerup', () => {dragging = false;});
