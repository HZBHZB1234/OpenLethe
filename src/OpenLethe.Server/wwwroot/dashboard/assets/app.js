/* OpenLethe save editor - a zero-dependency single-page app over the server's /dashboard
 * JSON APIs.
 *
 * Why hand-written instead of a framework: the whole thing ships inside the server package and
 * has to work on a machine that may never see the internet. Every behaviour below maps 1:1 to
 * one HTTP call, so the official dashboard's logic is reproduced without its toolchain.
 *
 * Two conventions worth knowing before editing:
 *   1. Every write is "read the current value, patch it locally, send the whole thing back".
 *      /dashboard/userinfo is a whole-column replace - sending a delta blanks every other field.
 *   2. The server ignores the `token` field the upstream front end sends. Single account, no auth.
 */

const LANGS = ['zh', 'en'];

// --- strings -----------------------------------------------------------------

const STRINGS = {
  zh: {
    'nav.identities': '人格',
    'nav.egos': 'E.G.O',
    'nav.save': '存档',
    'nav.items': '物品与账号',
    'chrome.art': '立绘',
    'chrome.textlang': '文本',
    'artAuto': '自动（本地→镜像）',
    'artLocal': '本地解包',
    'artMirror': '镜像站',
    'artOff': '关闭',
    'artPinned': '由 ART_SOURCE 固定',

    'eyebrow': '你的存档',
    'save': '保存改动',
    'saving': '保存中…',
    'saved': '已保存。',
    'load': '读取',
    'update': '写入',
    'format': '格式化',
    'loading': '载入中…',

    'identities.title': '人格',
    'identities.desc': '设置每个人格的等级与同步阶段，然后保存。',
    'identities.setAll': '批量设置',
    'identities.sync': '同步等级 (0–4)',
    'identities.customOnly': '只看自定义人格',
    'identities.hint': '改完要进游戏？打开设置，随便输入一个兑换码即可刷新等级。',
    'identities.fail': '读取人格失败。',
    'identities.saveFail': '保存失败。',

    'egos.title': 'E.G.O',
    'egos.desc': '设置每个 E.G.O 的同步阶段，然后保存。',
    'egos.setAllSync': '批量设为同步等级',
    'egos.sync': '同步等级 (0–5)',
    'egos.hint': '按罪人分组；多数同步上限为 4，部分 E.G.O 可到 5。',
    'egos.fail': '读取 E.G.O 失败。',

    'batch.apply': '应用',
    'batch.filtered': '当前筛选',
    'batch.applied': '已暂存 {n} 项改动，记得点「保存改动」。',
    'batch.empty': '当前筛选没有可应用的条目。',
    'batch.blank': '留空不改',
    'batch.badNumber': '请输入有效数字。',

    'sinner': '罪人',
    'all': '全部',
    'level': '等级',
    'uptie': '同步',
    'search': '搜索',
    'searchPlaceholder': '搜索名称、罪人或 ID',
    'noMatch': '没有匹配的条目。',

    'save.title': '存档',
    'save.desc': '你的游戏内档案，以及重置游戏状态的工具。',
    'profile': '档案',
    'uid': '游戏内 ID',
    'name': '名称',
    'stamina': '体力',
    'exp': '经验',
    'profileFail': '读取档案失败。',
    'uidTaken': '这个游戏内 ID 已被占用。',
    'resets': '重置',
    'resetsDesc': '卡住了？在这里重置地牢存档与章节状态。',
    'resetDungeon': '重置地牢存档',
    'resetChapter': '重置章节状态',
    'resetToCompleted': '直接设为已通关',
    'dungeonResetOk': '地牢存档已重置。',
    'dungeonResetFail': '重置地牢存档失败。',
    'chapterResetOk': '章节状态已重置。',
    'chapterResetFail': '重置章节状态失败。',
    'debug': '调试',
    'debugDesc': '给开发者用的状态编辑器。改错会坏档，进游戏前请先备份。',
    'adv.md': '镜牢当前存档。除非你清楚自己在做什么，否则不要动。',
    'adv.story': '剧情地牢存档。谨慎修改，可能影响游戏状态。',
    'adv.storymd': '剧情镜牢存档。谨慎修改，可能影响游戏状态。',
    'adv.railway': '折射铁道存档。谨慎修改，可能影响游戏状态。',
    'mdState': '镜牢状态',
    'storyState': '剧情地牢状态',
    'storyMdState': '剧情镜牢状态',
    'railwayState': '折射铁道状态',
    'fetchFail': '读取失败。',
    'updateOk': '已写入。',
    'updateFail': '写入失败。',
    'badJson': '不是合法的 JSON。',
    'emptyState': '（空）',

    'items.title': '物品与账号',
    'items.desc': '本地账号的名称、等级、体力与货币物品；也可以一键满级或全解锁。',
    'account': '账号',
    'items.items': '物品',
    'itemId': '物品',
    'itemCustom': '自定义 ID…',
    'itemUnknown': '游戏文本里没有名称',
    'itemAmount': '数量',
    'itemLocked': '锁定',
    'addRow': '添加一行',
    'remove': '删除',
    'saveAccount': '保存账号',
    'accountFail': '读取账号失败。',
    'accountOk': '账号已保存。',
    'bulk': '批量操作',
    'bulkDesc': '直接改写存档，不可撤销。',
    'maxLevel': '一键满级',
    'unlockAll': '全部解锁',
    'maxLevelOk': '等级已拉满。',
    'unlockAllOk': '已全部解锁。',
    'bulkFail': '批量操作失败。',
    'confirmMaxLevel': '把所有账号等级与人格等级拉到上限？',
    'confirmUnlockAll': '解锁全部 E.G.O 与人格（同步 4）？',
    'itemsHint': '按名称选择物品；只有游戏里没有文本的条目才需要用自定义 ID。ID 为 0 的行会被忽略。勾选「锁定」的行会在服务端每次启动时恢复为这里填的数量；未勾选的行完全以保存的值为准。',
    'fatal': '出错了。',
  },
  en: {
    'nav.identities': 'Identities',
    'nav.egos': 'E.G.O',
    'nav.save': 'Save info',
    'nav.items': 'Items & account',
    'chrome.art': 'Art',
    'chrome.textlang': 'Text',
    'artAuto': 'Auto (local → mirror)',
    'artLocal': 'Local unpack',
    'artMirror': 'Mirror',
    'artOff': 'Off',
    'artPinned': 'pinned by ART_SOURCE',

    'eyebrow': 'Your save',
    'save': 'Save changes',
    'saving': 'Saving…',
    'saved': 'Saved.',
    'load': 'Fetch',
    'update': 'Update',
    'format': 'Format',
    'loading': 'Loading…',

    'identities.title': 'Identities',
    'identities.desc': 'Set the level and uptie for each identity, then save.',
    'identities.setAll': 'Batch edit',
    'identities.sync': 'Uptie (0–4)',
    'identities.customOnly': 'Custom identities only',
    'identities.hint': 'In game? Open settings and enter any coupon code to refresh your levels.',
    'identities.fail': 'Failed to load your identities.',
    'identities.saveFail': 'Failed to save. Try again.',

    'egos.title': 'E.G.O',
    'egos.desc': 'Set the uptie for each E.G.O, then save.',
    'egos.setAllSync': 'Set all to threadspin',
    'egos.sync': 'Threadspin (0–5)',
    'egos.hint': 'Grouped by sinner; most cap at 4, a few E.G.O go up to 5.',
    'egos.fail': 'Failed to load E.G.O.',

    'batch.apply': 'Apply',
    'batch.filtered': 'Current filter',
    'batch.applied': 'Staged {n} changes — remember to save.',
    'batch.empty': 'Nothing matches the current filter.',
    'batch.blank': 'Leave blank to keep',
    'batch.badNumber': 'Enter a valid number.',

    'sinner': 'Sinner',
    'all': 'All',
    'level': 'Level',
    'uptie': 'Uptie',
    'search': 'Search',
    'searchPlaceholder': 'Search name, sinner or id',
    'noMatch': 'Nothing matches that.',

    'save.title': 'Save info',
    'save.desc': 'Your in-game profile, and tools to reset game state.',
    'profile': 'Profile',
    'uid': 'Uid',
    'name': 'Name',
    'stamina': 'Stamina',
    'exp': 'Exp',
    'profileFail': 'Failed to load your profile.',
    'uidTaken': 'That in-game id is already taken.',
    'resets': 'Resets',
    'resetsDesc': 'Having trouble? Reset your dungeon information here.',
    'resetDungeon': 'Reset Dungeon Save Info',
    'resetChapter': 'Reset Chapter State',
    'resetToCompleted': 'Reset to completed state',
    'dungeonResetOk': 'Dungeon save info successfully reset!',
    'dungeonResetFail': 'Failed to reset dungeon save info. Please try again.',
    'chapterResetOk': 'Chapter state reset successfully!',
    'chapterResetFail': 'Failed to reset chapter state. Please try again.',
    'debug': 'Debug',
    'debugDesc': 'State editors for the developers. Changes here can break your save.',
    'adv.md': 'Mirror Dungeon state debugger. Do not use it unless you know what you are doing.',
    'adv.story': 'Story Dungeon state editor. Use with caution as it may affect your game state.',
    'adv.storymd': 'Story Mirror Dungeon state editor. Use with caution as it may affect your game state.',
    'adv.railway': 'Refraction Railway state editor. Use with caution as it may affect your game state.',
    'mdState': 'Mirror Dungeon State',
    'storyState': 'Story Dungeon State',
    'storyMdState': 'Story Mirror Dungeon State',
    'railwayState': 'Refraction Railway State',
    'fetchFail': 'Failed to fetch state.',
    'updateOk': 'State updated.',
    'updateFail': 'Failed to update state.',
    'badJson': 'That is not valid JSON.',
    'emptyState': '(empty)',

    'items.title': 'Items & account',
    'items.desc': 'Name, level, stamina and currency of the local account. Bulk actions below.',
    'account': 'Account',
    'items.items': 'Items',
    'itemId': 'Item',
    'itemCustom': 'Custom id…',
    'itemUnknown': 'no name in the game text',
    'itemAmount': 'Amount',
    'itemLocked': 'Lock',
    'addRow': 'Add row',
    'remove': 'Remove',
    'saveAccount': 'Save account',
    'accountFail': 'Failed to load the account.',
    'accountOk': 'Account saved.',
    'bulk': 'Bulk actions',
    'bulkDesc': 'These rewrite the save directly and cannot be undone.',
    'maxLevel': 'Max level',
    'unlockAll': 'Unlock all',
    'maxLevelOk': 'Levels maxed.',
    'unlockAllOk': 'Everything unlocked.',
    'bulkFail': 'Bulk action failed.',
    'confirmMaxLevel': 'Push account and identity levels to the cap?',
    'confirmUnlockAll': 'Unlock every E.G.O and identity at uptie 4?',
    'itemsHint': 'Choose items by name; only entries the game itself has no text for need a custom id. Rows left at 0 are ignored. A locked row is restored to the amount shown here every time the server starts; an unlocked row keeps whatever is saved.',
    'fatal': 'Something went wrong.',
  },
};

// The panel's own wording language. It follows the launcher - and, through the launcher's "auto"
// setting, the system UI language - until the player picks one with the language button; only that
// click is remembered. The provisional 'zh' below is replaced as soon as /dashboard/languages
// answers (see ensureLanguages), so a machine that is not Chinese opens in English.
let LANG = localStorage.getItem('ol.lang');
let langPinned = LANGS.includes(LANG);
if (!langPinned) LANG = 'zh';

const t = (key) => STRINGS[LANG]?.[key] ?? STRINGS.en[key] ?? key;

// --- text language ------------------------------------------------------------
//
// Two independent choices, on purpose: the panel's own wording is Chinese or English (the copy
// exists in those two), while the *names* it prints come from whichever localisation the player
// picked - the client's en/jp/kr tables or one of the translation packs installed under the game's
// lang directory. They are separate settings because wanting an English UI with Korean names is a
// perfectly reasonable thing to want.
//
// Neither one is remembered unless the player changes it here: the server reads the game's own
// choice (lang/config.json) and the launcher's language on every load, so installing a pack or
// switching the launcher to another language takes effect on the next page load instead of being
// frozen by the first visit.

let textLang = localStorage.getItem('ol.textlang') || null;
let languages = null; // { default, defaultSource, uiDefault, uiDefaultSource, text: [...], ui: [...] }

async function ensureLanguages() {
  if (languages) return languages;
  try {
    languages = await api.post('/dashboard/languages');
  } catch {
    languages = { default: 'en', text: [], ui: [] };
  }

  if (!langPinned) LANG = uiLanguage(languages) ?? LANG;
  if (!textLang || !languages.text.some((entry) => entry.id === textLang)) {
    textLang = languages.default || 'en'; // not stored: the next load asks again
  }
  return languages;
}

/// The interface language the server resolved (launcher tag, or the system when it says "auto").
/// An older server answers without uiDefault, so the browser's own preference is the last resort.
function uiLanguage(payload) {
  const served = (payload?.uiDefault || '').toLowerCase();
  if (LANGS.includes(served)) return served;

  const tag = (navigator.languages?.[0] || navigator.language || '').toLowerCase();
  return tag.startsWith('zh') ? 'zh' : 'en';
}

const currentTextLang = () => textLang || 'en';

// --- artwork source -----------------------------------------------------------
//
// Stored on the server (data/settings.json) so the choice survives a browser profile, with
// localStorage as a fast local echo. "auto" tries the local decode first and only then the mirror,
// so an offline machine still gets pictures and an un-cached id still gets one from the network.

const ART_SOURCES = ['auto', 'local', 'mirror', 'off'];
let artSource = ART_SOURCES.includes(localStorage.getItem('ol.art')) ? localStorage.getItem('ol.art') : 'auto';
let artSourcePinned = false;

async function ensureSettings() {
  try {
    const settings = await api.post('/dashboard/settings');
    if (settings?.artSource) artSource = settings.artSource;
    artSourcePinned = !!settings?.artSourcePinned;
  } catch {
    // an older server has no settings route: keep the browser's choice
  }
  localStorage.setItem('ol.art', artSource);
}

async function saveArtSource(value) {
  artSource = value;
  localStorage.setItem('ol.art', value);
  try {
    await api.post('/dashboard/settings/update', { artSource: value });
  } catch {
    // the panel still works from localStorage; the server keeps its previous value
  }
}

// --- dom helpers --------------------------------------------------------------

function h(tag, props, ...kids) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props ?? {})) {
    if (value === null || value === undefined || value === false) continue;
    if (key === 'class') node.className = value;
    else if (key === 'text') node.textContent = value;
    else if (key === 'value') node.value = value;
    else if (key === 'checked' || key === 'disabled' || key === 'selected') node[key] = Boolean(value);
    else if (key.startsWith('on') && typeof value === 'function') node.addEventListener(key.slice(2).toLowerCase(), value);
    else node.setAttribute(key, value === true ? '' : String(value));
  }
  for (const kid of kids.flat(Infinity)) {
    if (kid === null || kid === undefined || kid === false) continue;
    node.append(kid instanceof Node ? kid : document.createTextNode(String(kid)));
  }
  return node;
}

const view = document.getElementById('view');

function mount(...nodes) {
  view.replaceChildren(...nodes.flat(Infinity).filter(Boolean));
  window.scrollTo({ top: 0 });
}

// --- http ---------------------------------------------------------------------

async function request(method, path, body) {
  const init = { method, headers: {} };
  if (body !== undefined) {
    init.headers['Content-Type'] = 'application/json';
    init.body = JSON.stringify(body);
  }
  const res = await fetch(path, init);
  const text = await res.text();
  if (!res.ok) throw new HttpError(res.status, text);
  return text ? JSON.parse(text) : null;
}

class HttpError extends Error {
  constructor(status, text) {
    super(text || `HTTP ${status}`);
    this.status = status;
  }
}

const api = {
  get: (path) => request('GET', path),
  post: (path, body = {}) => request('POST', path, body),
};

// --- feedback -----------------------------------------------------------------

function toast(message, kind = '') {
  const host = document.getElementById('toasts');
  const node = h('div', { class: `toast ${kind}`.trim(), role: 'status' }, message);
  host.append(node);
  setTimeout(() => node.remove(), kind === 'err' ? 9000 : 4500);
}

function fail(error) {
  toast(error instanceof HttpError ? `${error.status}: ${error.message}` : String(error?.message ?? error), 'err');
}

/** Runs `work` with the button disabled and its label swapped, which is the only spinner this
 *  app needs. Always restores the label, even when the work throws. */
async function busy(button, label, work) {
  const original = button.textContent;
  button.disabled = true;
  button.textContent = label;
  try {
    return await work();
  } finally {
    button.disabled = false;
    button.textContent = original;
  }
}

// --- shared chrome ------------------------------------------------------------

/// A filter box for a card grid. `onInput` gets the trimmed, lower-cased text; matching is the
/// caller's business because the two pages search different fields.
function searchField(onInput) {
  return h('input', {
    class: 'input search',
    type: 'search',
    placeholder: t('searchPlaceholder'),
    'aria-label': t('search'),
    autocomplete: 'off',
    spellcheck: 'false',
    oninput: (event) => onInput(event.target.value.trim().toLowerCase()),
  });
}

/// True when `needle` (already lower-cased) names this card. Ids are matched as text too, so a
/// player who knows "10402" can find it without reading every title.
function matches(needle, ...fields) {
  if (!needle) return true;
  return fields.some((field) => field !== null && field !== undefined
    && String(field).toLowerCase().includes(needle));
}

/**
 * The rail of one button per sinner, shared by the identity and E.G.O pages: a 200-card grid is
 * unusable without it, and both localize routes already say which sinner each row belongs to.
 *
 * `rows` must carry `sinner_id`; a row without one is only reachable through "all". The label is
 * `row.sinner` for an E.G.O row (whose own `name` is the E.G.O's) and `row.name` for an identity row
 * (whose `name` IS the sinner's). Counts come from the unfiltered rows, so the rail does not move
 * while searching.
 */
function renderSinnerNav(host, { rows, selected, onPick, label }) {
  const byId = new Map();
  const counts = new Map();
  for (const row of rows) {
    if (row.sinner_id === undefined || row.sinner_id === null) continue;
    if (!byId.has(row.sinner_id)) byId.set(row.sinner_id, row.sinner || row.name || `#${row.sinner_id}`);
    counts.set(row.sinner_id, (counts.get(row.sinner_id) ?? 0) + 1);
  }

  const button = (id, text, count) => h('button', {
    type: 'button',
    'aria-pressed': String(selected === id),
    onclick: () => onPick(selected === id && id !== null ? null : id),
  }, text, h('span', { class: 'count' }, String(count)));

  host.replaceChildren(
    h('span', { class: 'field-label' }, label),
    button(null, t('all'), rows.length),
    ...[...byId.entries()]
      .sort((a, b) => a[0] - b[0])
      .map(([id, name]) => button(id, name, counts.get(id) ?? 0)));
}

function hero({ title, desc, action }) {
  return h('header', { class: 'hero' },
    h('div', { class: 'hero-inner' },
      h('div', null,
        h('p', { class: 'eyebrow' }, t('eyebrow')),
        h('h1', null, title),
        desc && h('p', { class: 'desc' }, desc)),
      action));
}

/** Two-column section: a heading rail on the left, the controls on the right. */
function section({ title, desc }, ...body) {
  return h('section', { class: 'sect' },
    h('div', { class: 'sect-head' },
      h('h2', null, title),
      desc && h('p', null, desc)),
    h('div', { class: 'sect-body' }, ...body));
}

function numberInput({ value, onInput, label, narrow }) {
  const input = h('input', {
    class: narrow ? 'input narrow' : 'input',
    type: 'number',
    inputmode: 'numeric',
    value: String(value ?? 0),
    oninput: (event) => onInput(Number(event.target.value || 0)),
  });
  return label
    ? h('label', { class: 'field' }, h('span', { class: 'field-label' }, label), input)
    : input;
}

// --- batch controls -----------------------------------------------------------

/// Identity uptie is capped at 4 by the personality rank table. E.G.O threadspin is per-E.G.O:
/// most cap at 4, but a few rows in the static `ego` table carry `maxEgoSyncLevel: 5`. The batch
/// box accepts 0–4 for identities and 0–5 for E.G.O; the E.G.O handler clamps each row against
/// its own `max_gacksung` (exposed by /dashboard/egos/localize).
const SYNC_MAX = 4;
const EGO_SYNC_MAX = 5;
const clampSync = (value, max = SYNC_MAX) => {
  const n = Math.trunc(Number(value));
  return Number.isFinite(n) ? Math.max(0, Math.min(max, n)) : max;
};

/**
 * One batch toolbar: inputs for the fields the user may change, one Apply button.
 *
 * Inputs start empty and empty means "leave this field alone"; only fields that carry a number
 * are handed to onApply. The scope is always the current filter. setCount refreshes the count
 * shown in the heading and disables Apply when the filter is empty or every field is blank.
 */
function batchBar({ title, fields, onApply }) {
  const inputs = fields.map((field) => ({
    ...field,
    node: h('input', {
      class: 'input narrow',
      type: 'number',
      inputmode: 'numeric',
      placeholder: t('batch.blank'),
      'aria-label': field.label,
      oninput: refresh,
    }),
  }));
  const apply = h('button', { class: 'btn btn-ghost', type: 'button' }, t('batch.apply'));
  const countNode = h('span', { class: 'count batch-count' });
  let count = 0;

  function read() {
    const values = {};
    for (const input of inputs) {
      const raw = input.node.value.trim();
      if (raw !== '') values[input.key] = Number(raw);
    }
    return values;
  }

  function refresh() {
    apply.disabled = count === 0 || Object.keys(read()).length === 0;
  }

  apply.addEventListener('click', () => {
    const values = read();
    if (count === 0 || Object.keys(values).length === 0) return;
    onApply(values);
  });

  const node = h('div', { class: 'field batch-field' },
    h('span', { class: 'field-label' }, title, countNode),
    h('div', { class: 'btn-row' }, ...inputs.map((input) => h('label', { class: 'field' },
      h('span', { class: 'field-label' }, input.label),
      input.node)), apply));

  return {
    node,
    setCount(n) {
      count = n;
      countNode.textContent = `${t('batch.filtered')} (${n})`;
      refresh();
    },
  };
}

function textInput({ value, name, type = 'text', onInput }) {
  return h('input', {
    class: 'input',
    type,
    name,
    value: value === undefined || value === null ? '' : String(value),
    oninput: (event) => onInput(event.target.value),
  });
}

// --- artwork ------------------------------------------------------------------

/**
 * How long one picture may stay unresolved before the frame gives up on it.
 *
 * The local decode is the slow rung: ~0.2 s of CPU per E.G.O CG, two at a time, and a pageful asks
 * for 120-200 of them at once - so on a first visit a picture can legitimately sit in that queue for
 * tens of seconds. The server prewarms this cache now, but a freshly updated game starts from an
 * empty one again. The old 12 s deadline turned the tail of the E.G.O page into text plates that no
 * amount of waiting would fix.
 */
const ART_DEADLINE_MS = 45000;

/// One retry per rung: by the time it fires the server has the picture cached, so it is a file read.
const ART_RETRIES = 1;

/**
 * One artwork frame.
 *
 * `urls` is the ladder for the configured source, best first (see artUrls): the local decode of the
 * game's own texture, the third-party mirror, then a text plate.
 *
 * The deadline starts on `loadstart`, not when the element is built: with `loading="lazy"` the
 * browser has not even begun the request for an off-screen image, so an earlier timer killed every
 * card below the fold permanently (197 identity cards, 122 E.G.O cards - the reason the E.G.O page
 * looked like it had no artwork at all). The plate is a button that puts the picture back.
 */
function art(urls, fallbackText, { cover = 'top center' } = {}) {
  const host = h('div', { class: 'tile-art' });

  const plate = () => {
    const retry = h('button', { class: 'fallback', type: 'button' }, fallbackText);
    retry.addEventListener('click', () => {
      host.replaceChildren(build());
    });
    host.replaceChildren(retry);
  };

  function build() {
    const img = h('img', {
      src: urls[0],
      alt: '',
      loading: 'lazy',
      decoding: 'async',
      style: `object-position:${cover}`,
    });

    let stage = 0;
    let retries = 0;
    let deadline = 0;

    const arm = () => {
      clearTimeout(deadline);
      deadline = setTimeout(recover, ART_DEADLINE_MS);
    };

    // A *different* URL, not the same string again: assigning `src` to a value it already has does
    // not start a second request, so a plain retry would be a no-op. The server ignores the query.
    const retryCurrent = () => {
      retries += 1;
      img.src = `${urls[stage]}${urls[stage].includes('?') ? '&' : '?'}retry=${retries}`;
    };

    const recover = () => {
      clearTimeout(deadline);
      if (stage + 1 < urls.length) {
        stage += 1;
        img.src = urls[stage];
        return; // the new fetch re-arms on its own loadstart
      }
      if (retries < ART_RETRIES) {
        retryCurrent();
        return;
      }
      plate();
    };

    img.addEventListener('loadstart', arm);
    img.addEventListener('load', () => clearTimeout(deadline));
    img.addEventListener('error', recover);
    return img;
  }

  if (urls.length === 0) plate();
  else host.append(build());
  return host;
}

const MIRROR = 'https://img.kusoge.xyz/limbus/img';

/// The URLs to try for one picture, best first, under the configured artwork source.
///
///   auto   - local decode, then the mirror, then the plate (default)
///   local  - local only: works with the network down and yields the original image
///   mirror - the third-party host only, i.e. the behaviour before local decoding existed
///   off    - no pictures at all
function artUrls(kind, id, variant) {
  const local = `/dashboard/art/${kind}/${id}?variant=${variant}`;
  const png = kind === 'egos'
    ? `${MIRROR}/ego/${id}_cg.png`
    : `${MIRROR}/profile/${id}_${variant}_info.png`;
  // The official page asked for .webp and the mirror only has .png; keep both, cheapest first.
  const webp = png.replace(/\.png$/, '.webp');

  switch (artSource) {
    case 'off': return [];
    case 'local': return [local];
    case 'mirror': return [png, webp];
    default: return [local, png, webp];
  }
}

// --- page: identities ---------------------------------------------------------

const gacksungIllust = (id) => (id % 100 === 1 ? 'normal' : 'gacksung');

async function pageIdentities() {
  document.title = 'OpenLethe — ' + t('identities.title');

  const saveButton = h('button', { class: 'btn', type: 'button', onclick: save }, t('save'));

  let rows = [];
  let localized = new Map();
  let sinner = null;
  let customOnly = false;
  let needle = '';
  let status = null; // null | {kind, text}

  const listHost = h('ul', { class: 'cards' });
  const navHost = h('nav', { class: 'sinner-nav', 'aria-label': t('sinner') });
  const statusNode = h('p', { class: 'status' });
  const countNode = h('span', { class: 'count' });

  // One node per identity, reused across repaints: rebuilding 200 cards on every keystroke would
  // otherwise restart 200 image requests that the browser already finished.
  const tiles = new Map();
  const tile = (row) => {
    const id = row.personality_id;
    const cached = tiles.get(id);
    if (cached?.row === row) return cached.node;
    const node = tileOf(row);
    tiles.set(id, { row, node });
    return node;
  };

  const batch = batchBar({
    title: t('identities.setAll'),
    fields: [
      { key: 'level', label: t('level') },
      { key: 'gacksung', label: t('identities.sync') },
    ],
    onApply: applyBatch,
  });

  /// Batch edits stay local until Save: the update route takes the whole list and merges by id.
  /// Blank fields arrive absent; only the ones filled in are written to the current filter.
  function applyBatch(values) {
    if (!Object.values(values).every(Number.isFinite)) {
      setStatus('err', t('batch.badNumber'));
      return;
    }
    const targets = visible();
    if (targets.length === 0) {
      setStatus('err', t('batch.empty'));
      return;
    }
    const patch = {};
    if ('level' in values) patch.level = Math.trunc(values.level);
    if ('gacksung' in values) patch.gacksung = clampSync(values.gacksung);
    const ids = new Set(targets.map((row) => row.personality_id));
    rows = rows.map((row) => (ids.has(row.personality_id) ? { ...row, ...patch } : row));
    setStatus('ok', t('batch.applied').replace('{n}', String(targets.length)));
    paint();
  }

  mount(
    hero({ title: t('identities.title'), desc: t('identities.desc'), action: saveButton }),
    h('div', { class: 'page' },
      h('div', { class: 'toolbar' },
        batch.node,
        h('label', { class: 'check' },
          h('input', {
            type: 'checkbox',
            onchange: (e) => { customOnly = e.target.checked; paint(); },
          }),
          t('identities.customOnly')),
        h('div', { class: 'field search-field' },
          h('span', { class: 'field-label' }, t('search')),
          h('div', { class: 'search-row' },
            searchField((value) => { needle = value; paint(); }),
            countNode)),
        h('div', { class: 'grow' }, statusNode)),
      h('div', { class: 'split' }, navHost, listHost)));

  function setStatus(kind, text) {
    status = text ? { kind, text } : null;
    paintStatus();
  }

  function paintStatus() {
    statusNode.className = `status ${status?.kind ?? ''}`.trim();
    statusNode.replaceChildren(
      h('span', { class: 'dot', 'aria-hidden': 'true' }),
      status ? status.text : t('identities.hint'));
  }

  function visible() {
    return rows.filter((row) => {
      if (sinner !== null && row.sinner_id !== sinner) return false;
      if (customOnly && !row.custom) return false;
      return matches(needle, row.title, row.name, row.personality_id);
    });
  }

  function paint() {
    renderSinnerNav(navHost, {
      rows, selected: sinner, label: t('sinner'),
      onPick: (id) => { sinner = id; paint(); },
    });

    const shown = visible();
    batch.setCount(shown.length);
    countNode.textContent = `${shown.length} / ${rows.length}`;
    listHost.replaceChildren(...shown.map(tile));
    if (shown.length === 0) {
      listHost.replaceChildren(h('li', { class: 'hint' }, rows.length === 0 ? '—' : t('noMatch')));
    }
  }

  function tileOf(row) {
    return h('li', { class: 'tile' },
      art(artUrls('identities', row.personality_id, gacksungIllust(row.personality_id)),
        row.name || String(row.personality_id)),
      h('h3', null, row.title || String(row.personality_id)),
      // The same small label the E.G.O page prints (`#20101 · Yi Sang`): the id the save column,
      // the name tables and every mod are keyed by. `name` is the sinner for an identity row, and
      // an identity that no table names still shows its number instead of nothing.
      h('p', { class: 'meta' }, `#${row.personality_id}`, row.name ? ` · ${row.name}` : ''),
      h('div', { class: 'fields' },
        numberInput({
          label: t('level'), value: row.level,
          onInput: (v) => { row.level = v; },
        }),
        numberInput({
          label: t('uptie'), value: row.gacksung,
          onInput: (v) => { row.gacksung = v; },
        })));
  }

  async function save() {
    if (rows.length === 0) return;
    try {
      await busy(saveButton, t('saving'), async () => {
        // The server merges by personality_id, so sending the untouched rows is fine and keeps
        // identities hidden by the current filter from being dropped.
        const result = await api.post('/dashboard/personalities/update', {
          list: rows.map((row) => ({ ...row, level: Number(row.level), gacksung: Number(row.gacksung) })),
        });
        rows = join(result?.list ?? rows);
        tiles.clear(); // the response carries fresh objects: their nodes have to be rebuilt
        setStatus('ok', `${t('saved')} ${t('identities.hint')}`);
        paint();
      });
    } catch (error) {
      setStatus('err', t('identities.saveFail'));
      fail(error);
    }
  }

  /** Mirrors the official client: personalities joined with the localisation table by id.
   *  Unlike the official client, an identity missing from that table is kept (with its raw id as
   *  the title) instead of being dropped - silently hiding rows we can still edit is worse. */
  function join(list) {
    return (list ?? []).map((row) => {
      const loc = localized.get(row.personality_id);
      return {
        ...row,
        title: loc?.title ?? '',
        name: loc?.name ?? '',
        sinner_id: loc?.sinner_id ?? Math.trunc(row.personality_id / 100) % 100,
        custom: loc?.custom === true,
      };
    });
  }

  async function load() {
    paintStatus();
    try {
      const [personalities, localize] = await Promise.all([
        api.post('/dashboard/personalities'),
        api.post('/dashboard/personalities/localize', { lang: currentTextLang() }),
      ]);
      localized = new Map((localize ?? []).map((entry) => [entry.id, entry]));
      rows = join(personalities?.list ?? []);
      tiles.clear();
      paint();
    } catch (error) {
      setStatus('err', t('identities.fail'));
      fail(error);
    }
  }

  await load();
}

// --- page: egos ---------------------------------------------------------------

async function pageEgos() {
  document.title = 'OpenLethe — ' + t('egos.title');

  const saveButton = h('button', { class: 'btn', type: 'button', onclick: save }, t('save'));
  const listHost = h('ul', { class: 'cards' });
  const navHost = h('nav', { class: 'sinner-nav', 'aria-label': t('sinner') });
  const countNode = h('span', { class: 'count' });

  let rows = [];
  let names = new Map();
  let sinner = null;
  let needle = '';

  // Same node cache as the identity grid: filtering must not re-request the artwork.
  const tiles = new Map();
  const tile = (row) => {
    const id = row.ego_id;
    const cached = tiles.get(id);
    if (cached?.row === row) return cached.node;
    const node = tileOf(row);
    tiles.set(id, { row, node });
    return node;
  };

  const batch = batchBar({
    title: t('egos.setAllSync'),
    fields: [{ key: 'gacksung', label: t('egos.sync') }],
    onApply: applyBatch,
  });

  /// Batch edits stay local until Save. The written value is capped per E.G.O: `max_gacksung`
  /// comes from the static table (5 for a handful of E.G.O, 4 for the rest), so entering 5 can
  /// never push a 4-cap E.G.O past its own limit.
  function applyBatch(values) {
    const wanted = values.gacksung;
    if (!Number.isFinite(wanted)) {
      toast(t('batch.badNumber'), 'err');
      return;
    }
    const targets = visible();
    if (targets.length === 0) {
      toast(t('batch.empty'), 'err');
      return;
    }
    const value = clampSync(wanted, EGO_SYNC_MAX);
    const ids = new Set(targets.map((row) => row.ego_id));
    rows = rows.map((row) => {
      if (!ids.has(row.ego_id)) return row;
      const max = Number.isFinite(row.max_gacksung) ? row.max_gacksung : SYNC_MAX;
      return { ...row, gacksung: Math.min(value, max) };
    });
    toast(t('batch.applied').replace('{n}', String(targets.length)), 'ok');
    paint();
  }

  mount(
    hero({ title: t('egos.title'), desc: t('egos.desc'), action: saveButton }),
    h('div', { class: 'page' },
      h('div', { class: 'toolbar' },
        batch.node,
        h('div', { class: 'field search-field' },
          h('span', { class: 'field-label' }, t('search')),
          h('div', { class: 'search-row' },
            searchField((value) => { needle = value; paint(); }),
            countNode)),
        h('div', { class: 'grow' },
          h('p', { class: 'hint' }, t('egos.hint')))),
      h('div', { class: 'split' }, navHost, listHost)));

  /// The update response is the stored column - ids and uptie only. Re-join the names onto it,
  /// otherwise every card turns into "#20101" the moment the user saves. `max_gacksung` follows
  /// the same join: an older server without that localize field falls back to the 4-cap default.
  function applyNames(list) {
    return (list ?? []).map((row) => {
      const named = names.get(row.ego_id);
      return {
        ...row,
        name: named?.name ?? '',
        sinner: named?.sinner ?? '',
        sinner_id: named?.sinner_id ?? null,
        max_gacksung: named?.max_gacksung ?? SYNC_MAX,
      };
    });
  }

  function visible() {
    return rows.filter((row) => {
      if (sinner !== null && row.sinner_id !== sinner) return false;
      return matches(needle, row.name, row.sinner, row.ego_id);
    });
  }

  function paint() {
    renderSinnerNav(navHost, {
      rows, selected: sinner, label: t('sinner'),
      onPick: (id) => { sinner = id; paint(); },
    });

    const shown = visible();
    batch.setCount(shown.length);
    countNode.textContent = `${shown.length} / ${rows.length}`;
    listHost.replaceChildren(...shown.map(tile));
    if (shown.length === 0) {
      listHost.replaceChildren(h('li', { class: 'hint' }, rows.length === 0 ? '—' : t('noMatch')));
    }
  }

  function tileOf(row) {
    const label = row.name || `#${row.ego_id}`;
    return h('li', { class: 'tile' },
      art(artUrls('egos', row.ego_id, 'normal'), label, { cover: 'center' }),
      h('h3', null, label),
      h('p', { class: 'meta' }, `#${row.ego_id}`, row.sinner ? ` · ${row.sinner}` : ''),
      h('div', { class: 'fields single' },
        numberInput({ label: t('uptie'), value: row.gacksung, onInput: (v) => { row.gacksung = v; } })));
  }

  async function save() {
    if (rows.length === 0) return;
    try {
      await busy(saveButton, t('saving'), async () => {
        const result = await api.post('/dashboard/egos/update', {
          list: rows.map((row) => ({ ...row, gacksung: Number(row.gacksung) })),
        });
        rows = result?.list ? applyNames(result.list) : rows;
        tiles.clear();
        toast(t('saved'), 'ok');
        paint();
      });
    } catch (error) {
      fail(error);
    }
  }

  try {
    const [egos, localized] = await Promise.all([
      api.post('/dashboard/egos'),
      api.post('/dashboard/egos/localize', { lang: currentTextLang() }).catch(() => []), // fork-only; older servers lack it
    ]);
    names = new Map((localized ?? []).map((entry) => [entry.id, entry]));
    rows = applyNames(egos?.list);
    paint();
  } catch (error) {
    fail(error);
    mount(hero({ title: t('egos.title'), desc: t('egos.desc') }), h('div', { class: 'page' }, h('p', { class: 'hint' }, t('egos.fail'))));
  }
}

// --- page: save info ----------------------------------------------------------

async function pageSave() {
  document.title = 'OpenLethe — ' + t('save.title');

  // Profile state: userinfo is one opaque blob, so it is fetched whole and sent back whole.
  let userInfo = null;
  let ingameId = 1;
  let accountName = '';

  const uidInput = h('input', { class: 'input narrow', type: 'number', inputmode: 'numeric', value: '1' });
  const levelInput = h('input', { class: 'input narrow', type: 'number', inputmode: 'numeric' });
  const staminaInput = h('input', { class: 'input narrow', type: 'number', inputmode: 'numeric' });
  const expInput = h('input', { class: 'input narrow', type: 'number', inputmode: 'numeric' });

  const uidSave = h('button', { class: 'btn', type: 'button', onclick: saveUid }, t('save'));
  const profileSave = h('button', { class: 'btn', type: 'button', onclick: saveProfile }, t('save'));

  // Built once and re-filled: the account name arrives from a second request, after the page is
  // already on screen.
  const accountLink = h('a', { href: '/dashboard/items', 'data-link': '' }, t('items.title'));
  const nameLine = h('p', { class: 'hint' }, '—', ' · ', accountLink);

  mount(
    hero({ title: t('save.title'), desc: t('save.desc') }),
    h('div', { class: 'page' },
      section({ title: t('profile') },
        h('div', { class: 'card' },
          h('div', { class: 'btn-row' },
            h('label', { class: 'field' },
              h('span', { class: 'field-label' }, t('uid')),
              h('div', { class: 'btn-row' }, uidInput, uidSave)))),
        h('div', { class: 'card' },
          h('h3', null, t('name')),
          nameLine,
          h('div', { class: 'btn-row', style: 'margin-top:1rem' },
            h('label', { class: 'field' }, h('span', { class: 'field-label' }, t('level')), levelInput),
            h('label', { class: 'field' }, h('span', { class: 'field-label' }, t('stamina')), staminaInput),
            h('label', { class: 'field' }, h('span', { class: 'field-label' }, t('exp')), expInput),
            profileSave))),
      section({ title: t('resets'), desc: t('resetsDesc') },
        h('div', { class: 'card' },
          h('div', { class: 'btn-row' },
            resetButton(t('resetDungeon'), t('dungeonResetOk'), t('dungeonResetFail'), '/dashboard/md/reset'),
            chapterResetNode()))),
      section({ title: t('debug'), desc: t('debugDesc') },
        jsonEditor(t('mdState'), t('adv.md'), '/dashboard/md/get', '/dashboard/md/update', 'saveInfo'),
        jsonEditor(t('storyState'), t('adv.story'), '/dashboard/storydungeon/get', '/dashboard/storydungeon/update', 'data'),
        jsonEditor(t('storyMdState'), t('adv.storymd'), '/dashboard/storymirrordungeon/get', '/dashboard/storymirrordungeon/update', 'data'),
        jsonEditor(t('railwayState'), t('adv.railway'), '/dashboard/railway/get', '/dashboard/railway/update', 'data'))));

  function resetButton(label, okText, failText, path) {
    const button = h('button', { class: 'btn btn-ghost', type: 'button' }, label);
    button.addEventListener('click', () => busy(button, t('saving'), async () => {
      try {
        await api.post(path);
        toast(okText, 'ok');
      } catch (error) {
        toast(failText, 'err');
        fail(error);
      }
    }));
    return button;
  }

  function chapterResetNode() {
    const completed = h('input', { type: 'checkbox' });
    const button = h('button', { class: 'btn btn-ghost', type: 'button' }, t('resetChapter'));
    button.addEventListener('click', () => busy(button, t('saving'), async () => {
      try {
        await api.post(completed.checked ? '/dashboard/chapterstate/complete' : '/dashboard/chapterstate/reset');
        toast(t('chapterResetOk'), 'ok');
      } catch (error) {
        toast(t('chapterResetFail'), 'err');
        fail(error);
      }
    }));
    return h('div', { class: 'btn-row' },
      h('label', { class: 'check' }, completed, t('resetToCompleted')),
      button);
  }

  function jsonEditor(title, note, getPath, updatePath, field) {
    const area = h('textarea', { class: 'input', spellcheck: 'false', 'aria-label': title });
    const fetchButton = h('button', { class: 'btn btn-ghost btn-sm', type: 'button' }, t('load'));
    const updateButton = h('button', { class: 'btn btn-sm', type: 'button' }, t('update'));
    const formatButton = h('button', { class: 'btn btn-ghost btn-sm', type: 'button' }, t('format'));

    const load = () => busy(fetchButton, t('loading'), async () => {
      try {
        const state = await api.post(getPath);
        area.value = JSON.stringify(state, null, 2);
      } catch (error) {
        toast(t('fetchFail'), 'err');
        fail(error);
      }
    });

    fetchButton.addEventListener('click', load);

    formatButton.addEventListener('click', () => {
      try {
        area.value = JSON.stringify(JSON.parse(area.value || 'null'), null, 2);
      } catch {
        toast(t('badJson'), 'err');
      }
    });

    updateButton.addEventListener('click', () => busy(updateButton, t('saving'), async () => {
      let parsed;
      try {
        parsed = JSON.parse(area.value || 'null');
      } catch {
        toast(t('badJson'), 'err');
        return;
      }
      try {
        const echoed = await api.post(updatePath, { [field]: parsed });
        if (echoed !== null && echoed !== undefined) area.value = JSON.stringify(echoed, null, 2);
        toast(t('updateOk'), 'ok');
      } catch (error) {
        toast(t('updateFail'), 'err');
        fail(error);
      }
    }));

    // Start from whatever is stored: these editors are only useful pre-filled.
    load();

    return h('div', { class: 'card' },
      h('h3', null, title),
      h('p', { class: 'adv' }, h('b', null, 'advanced'), note),
      area,
      h('div', { class: 'btn-row', style: 'margin-top:0.75rem' }, fetchButton, updateButton, formatButton));
  }

  async function saveUid() {
    const value = Number(uidInput.value || 0);
    try {
      await busy(uidSave, t('saving'), async () => {
        const result = await api.post('/dashboard/ingameid/update', { ingameId: value });
        ingameId = result?.ingameId ?? value;
        uidInput.value = String(ingameId);
        toast(t('saved'), 'ok');
      });
    } catch (error) {
      toast(error?.status === 409 ? t('uidTaken') : t('fatal'), 'err');
    }
  }

  async function saveProfile() {
    if (!userInfo) return;
    const next = {
      ...userInfo,
      level: Number(levelInput.value || 0),
      stamina: Number(staminaInput.value || 0),
      exp: Number(expInput.value || 0),
    };
    try {
      await busy(profileSave, t('saving'), async () => {
        userInfo = await api.post('/dashboard/userinfo/update', { userInfo: next });
        fill();
        toast(t('saved'), 'ok');
      });
    } catch (error) {
      fail(error);
    }
  }

  function fill() {
    levelInput.value = String(userInfo?.level ?? 0);
    staminaInput.value = String(userInfo?.stamina ?? 0);
    expInput.value = String(userInfo?.exp ?? 0);
    uidInput.value = String(ingameId);
    nameLine.replaceChildren(accountName || '—', ' · ', accountLink);
  }

  try {
    const [userinfo, uid, account] = await Promise.all([
      api.post('/dashboard/userinfo'),
      api.post('/dashboard/ingameid'),
      api.post('/dashboard/account').catch(() => null),
    ]);
    userInfo = userinfo;
    ingameId = uid?.ingameId ?? 1;
    accountName = account?.name ?? '';
    fill();
  } catch (error) {
    fail(error);
    toast(t('profileFail'), 'err');
  }
}

// --- page: items & account ----------------------------------------------------

async function pageItems() {
  document.title = 'OpenLethe — ' + t('items.title');

  let account = { name: '', ingameId: 1, level: 0, exp: 0, stamina: 0, items: [] };
  let items = [];
  let catalog = [];                 // [{ id, name }] in the selected text language
  let catalogById = new Map();

  const nameInput = h('input', { class: 'input', type: 'text' });
  const levelInput = h('input', { class: 'input narrow', type: 'number', inputmode: 'numeric' });
  const staminaInput = h('input', { class: 'input narrow', type: 'number', inputmode: 'numeric' });
  const expInput = h('input', { class: 'input narrow', type: 'number', inputmode: 'numeric' });

  const tableBody = h('tbody');
  const saveButton = h('button', { class: 'btn', type: 'button', onclick: save }, t('saveAccount'));

  mount(
    hero({ title: t('items.title'), desc: t('items.desc') }),
    h('div', { class: 'page' },
      section({ title: t('account') },
        h('div', { class: 'card' },
          h('label', { class: 'field' }, h('span', { class: 'field-label' }, t('name')), nameInput),
          h('div', { class: 'btn-row', style: 'margin-top:0.75rem' },
            h('label', { class: 'field' }, h('span', { class: 'field-label' }, t('level')), levelInput),
            h('label', { class: 'field' }, h('span', { class: 'field-label' }, t('stamina')), staminaInput),
            h('label', { class: 'field' }, h('span', { class: 'field-label' }, t('exp')), expInput),
            saveButton))),
      section({ title: t('items.items'), desc: t('itemsHint') },
        h('div', { class: 'card' },
          h('table', { class: 'table' },
            h('thead', null,
              h('tr', null,
                h('th', null, t('itemId')),
                h('th', null, t('itemAmount')),
                h('th', null, t('itemLocked')),
                h('th', null, ''))),
            tableBody),
          h('div', { class: 'btn-row', style: 'margin-top:0.75rem' },
            h('button', {
              class: 'btn btn-ghost btn-sm', type: 'button',
              onclick: () => { items.push({ item_id: 0, num: 0, locked: false }); paintItems(); },
            }, t('addRow')),
            saveButton))),
      section({ title: t('bulk'), desc: t('bulkDesc') },
        h('div', { class: 'card' },
          h('div', { class: 'btn-row' },
            bulkButton(t('maxLevel'), t('confirmMaxLevel'), t('maxLevelOk'), '/dashboard/actions/max-level'),
            bulkButton(t('unlockAll'), t('confirmUnlockAll'), t('unlockAllOk'), '/dashboard/actions/unlock-all'))))));

  function bulkButton(label, confirmText, okText, path) {
    const button = h('button', { class: 'btn btn-ghost', type: 'button' }, label);
    button.addEventListener('click', () => {
      if (!window.confirm(confirmText)) return;
      busy(button, t('saving'), async () => {
        try {
          await api.post(path);
          toast(okText, 'ok');
          await load();
        } catch (error) {
          toast(t('bulkFail'), 'err');
          fail(error);
        }
      });
    });
    return button;
  }

  function paintCatalog() {
    // The catalogue lives in each row's <select> (see itemRow): a native select can be searched by
    // typing the name and shows the name as its face. A <datalist> cannot - it filters on the
    // option *value*, i.e. the digits - which is why the old box still felt like a raw id field.
  }

  /// One item row. Its face is the name; the id stays reachable through「自定义 ID」for entries the
  /// game's own tables do not name (an event grant such as 20051 has no text in any language).
  function itemRow(row) {
    const select = h('select', { class: 'input item-select' },
      h('option', { value: '' }, t('itemCustom')),
      ...catalog.map((entry) => h('option', { value: String(entry.id) }, `${entry.name} · #${entry.id}`)));

    const idInput = h('input', {
      class: 'input narrow', type: 'number', inputmode: 'numeric', value: String(row.item_id ?? 0),
      title: 'ID',
    });

    const note = h('span', { class: 'item-name' });

    const sync = () => {
      const id = Number(row.item_id ?? 0);
      const known = catalogById.has(id);
      if (known) {
        select.value = String(id);
        idInput.value = String(id);
        idInput.readOnly = true;
        note.textContent = '';
      } else {
        select.value = '';
        idInput.value = String(id);
        idInput.readOnly = false;
        note.textContent = id > 0 ? `${t('itemUnknown')} · #${id}` : '';
      }
    };

    select.addEventListener('change', () => {
      if (select.value === '') {
        idInput.readOnly = false;
        idInput.focus();
        return;
      }
      row.item_id = Number(select.value);
      sync();
    });

    idInput.addEventListener('input', () => {
      row.item_id = Number(idInput.value || 0);
      // A typed id the catalogue knows snaps the select to its name; an unknown one stays in
      // custom mode with the reason spelled out underneath.
      sync();
      if (!catalogById.has(row.item_id)) idInput.readOnly = false;
    });

    sync();

    return h('tr', null,
      h('td', null,
        select,
        h('div', { class: 'item-id-line' },
          h('span', { class: 'field-label' }, 'ID'), idInput),
        note),
      h('td', null, h('input', {
        class: 'input', type: 'number', inputmode: 'numeric', value: String(row.num ?? 0),
        oninput: (event) => { row.num = Number(event.target.value || 0); },
      })),
      // The startup lock: the server re-applies this amount every time it starts. The flag is
      // the editor's own - the game's {item_id,num} document has no room for it.
      h('td', null, h('label', { class: 'item-lock', title: t('itemLocked') },
        h('input', {
          type: 'checkbox',
          checked: Boolean(row.locked),
          onchange: (event) => { row.locked = Boolean(event.target.checked); },
        }))),
      h('td', null, h('button', {
        class: 'btn btn-ghost btn-sm', type: 'button',
        onclick: () => { items = items.filter((other) => other !== row); paintItems(); },
      }, t('remove'))));
  }

  function paintItems() {
    paintCatalog();
    tableBody.replaceChildren(...items.map(itemRow));

    if (items.length === 0) {
      tableBody.replaceChildren(h('tr', null, h('td', { colspan: '4', class: 'hint' }, '—')));
    }
  }

  function fill() {
    nameInput.value = account.name ?? '';
    levelInput.value = String(account.level ?? 0);
    staminaInput.value = String(account.stamina ?? 0);
    expInput.value = String(account.exp ?? 0);
    items = (account.items ?? []).map((row) => ({ ...row }));
    paintItems();
  }

  async function load() {
    // The catalogue is a nicety: if the localisation is missing the page still works with raw ids.
    const [accountData, catalogData] = await Promise.all([
      api.post('/dashboard/account'),
      api.post('/dashboard/items/catalog', { lang: currentTextLang() }).catch(() => []),
    ]);
    account = accountData;
    catalog = Array.isArray(catalogData) ? catalogData : [];
    catalogById = new Map(catalog.map((row) => [Number(row.id), row.name]));
    paintCatalog();
    fill();
  }

  async function save() {
    const payload = {
      name: nameInput.value.trim(),
      level: Number(levelInput.value || 0),
      exp: Number(expInput.value || 0),
      stamina: Number(staminaInput.value || 0),
      // A row without an id is the spare row at the bottom; the server ignores those too.
      // `locked` is what makes a row survive a restart: the server re-applies it on every start.
      items: items
        .filter((row) => Number(row.item_id) > 0)
        .map((row) => ({ item_id: Number(row.item_id), num: Number(row.num || 0), locked: Boolean(row.locked) })),
    };
    try {
      await busy(saveButton, t('saving'), async () => {
        account = await api.post('/dashboard/account/update', payload);
        fill();
        toast(t('accountOk'), 'ok');
      });
    } catch (error) {
      fail(error);
    }
  }

  try {
    await load();
  } catch (error) {
    fail(error);
    toast(t('accountFail'), 'err');
  }
}

// --- router -------------------------------------------------------------------

const ROUTES = {
  '/dashboard': pageIdentities,
  '/dashboard/': pageIdentities,
  '/dashboard/egos': pageEgos,
  '/dashboard/save': pageSave,
  '/dashboard/items': pageItems,
};

function currentPath() {
  const path = location.pathname.replace(/\/+$/, '');
  return ROUTES[path] ? path : (path === '' ? '/dashboard' : location.pathname);
}

function markNav(path) {
  for (const link of document.querySelectorAll('.nav a[data-page]')) {
    const target = link.getAttribute('href');
    const active = path === target;
    if (active) link.setAttribute('aria-current', 'page');
    else link.removeAttribute('aria-current');
  }
}

async function render() {
  const path = currentPath();
  const page = ROUTES[path] ?? ROUTES['/dashboard'];
  markNav(path === '/dashboard/' ? '/dashboard' : path);
  try {
    await ensureLanguages(); // the text language decides every name the page prints
    await ensureSettings();  // the artwork source decides how the pictures are fetched
    paintChrome();           // ... and the pickers that choose them
    await page();
  } catch (error) {
    view.replaceChildren(h('div', { class: 'page' }, h('p', { class: 'hint' }, t('fatal'))));
    fail(error);
  }
}

function navigate(path, { push = true } = {}) {
  if (push && path !== location.pathname) history.pushState({}, '', path);
  render();
}

document.addEventListener('click', (event) => {
  const link = event.target.closest('a[data-link]');
  if (!link) return;
  if (event.metaKey || event.ctrlKey || event.shiftKey || event.button !== 0) return;
  const url = new URL(link.href, location.href);
  if (url.origin !== location.origin) return;
  event.preventDefault();
  navigate(url.pathname);
});

window.addEventListener('popstate', () => render());

// --- options ------------------------------------------------------------------

const artSelect = document.getElementById('opt-art-source');
artSelect.addEventListener('change', () => {
  saveArtSource(artSelect.value);
  render(); // every frame is rebuilt with the new ladder
});

const textLangSelect = document.getElementById('opt-textlang');
textLangSelect.addEventListener('change', () => {
  textLang = textLangSelect.value;
  localStorage.setItem('ol.textlang', textLang);
  render(); // every name on the page comes from the new source
});

const langButton = document.getElementById('opt-lang');
langButton.addEventListener('click', () => {
  LANG = LANG === 'zh' ? 'en' : 'zh';
  langPinned = true; // an explicit choice; only this is remembered
  localStorage.setItem('ol.lang', LANG);
  document.documentElement.lang = LANG === 'zh' ? 'zh-Hans' : 'en';
  paintChrome();
  render();
});

/// Everything in the shell whose text depends on a setting: UI copy, the nav labels, and the
/// text-language options (which only exist after /dashboard/languages answered).
function paintChrome() {
  langButton.textContent = LANG === 'zh' ? 'EN' : '中文';
  document.documentElement.lang = LANG === 'zh' ? 'zh-Hans' : 'en';

  for (const node of document.querySelectorAll('[data-i18n]')) {
    node.textContent = t(`chrome.${node.dataset.i18n}`) ?? node.dataset.i18n;
  }
  for (const link of document.querySelectorAll('.nav a[data-page]')) {
    link.textContent = t(`nav.${link.dataset.page}`);
  }

  const artOptions = [['auto', t('artAuto')], ['local', t('artLocal')], ['mirror', t('artMirror')], ['off', t('artOff')]];
  artSelect.replaceChildren(...artOptions.map(([value, label]) => h('option', { value }, label)));
  artSelect.value = artSource;
  artSelect.disabled = artSourcePinned;
  artSelect.title = artSourcePinned ? t('artPinned') : '';

  const options = languages?.text ?? [];
  textLangSelect.hidden = options.length < 2;
  textLangSelect.replaceChildren(...options.map((entry) => h('option', { value: entry.id }, entry.label)));
  if (textLang) textLangSelect.value = textLang;
}

paintChrome();
render();


