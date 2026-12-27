/* GeZi Web — 鸽子下载飞牛版前端（原版现代简约风重制）
   API 契约与后端 Program.cs 一致 */
const $ = (id) => document.getElementById(id);
const $$ = (sel) => [...document.querySelectorAll(sel)];

// 演示模式：file:// 直接打开或 ?demo=1 时使用模拟数据，便于脱离 NAS 预览界面
const DEMO = location.protocol === 'file:' || new URLSearchParams(location.search).has('demo');

const CRED_FIELDS = {
  Quark: [['quarkCookie', '夸克登录 Cookie（含 __puus）']],
  Uc: [['ucCookie', 'UC 网盘登录 Cookie（含 __puus）']],
  Aliyun: [
    ['refreshToken', 'refresh_token（可选）'],
    ['accessToken', 'access_token（网页登录获取）'],
    ['aliyunDeviceId', '设备 ID（可选）'],
    ['aliyunDevicePrivateKey', '设备私钥（64 hex，可选）'],
  ],
  Xunlei: [
    ['panToken', 'pan_token（Authorization Bearer）'],
    ['captchaToken', 'x-captcha-token（可选）'],
    ['deviceId', '设备 ID（可选）'],
  ],
};
const CRED_HINT = {
  Quark: 'Cookie 可从浏览器 F12 → Network → 任意 pan.quark.cn 请求头中复制；也支持扫码登录。',
  Uc: 'UC 网盘 Cookie（__puus），注意与夸克 Cookie 不同。',
  Aliyun: '网页登录后从浏览器存储或抓包获取 access_token；设备签名两项可选。',
  Xunlei: '从浏览器抓包获取 Authorization Bearer token；x-captcha-token 需过滑块验证。',
};
const PAN_NAME = { Quark: '夸克网盘', Uc: 'UC 网盘', Aliyun: '阿里云盘', Xunlei: '迅雷云盘' };
const STATE_TEXT = {
  queued: '排队中', downloading: '下载中', paused: '已暂停', pending: '待续传',
  completed: '已完成', cancelled: '已取消', error: '失败',
};
const TIPS = [
  '粘贴分享链接时会自动识别夸克 / UC / 阿里云盘 / 迅雷云盘，无需手动选择网盘。',
  '「自动」性能模式会按文件大小计算合适的连接数；机械盘会自动压低并发保护硬盘。',
  '中途暂停的任务可以随时继续，不会从头重下；「取消」会立刻清理本地残留。',
  '免转存直链下载不占用网盘空间，直链失效后任务会自动退避重试。',
  '夸克支持在手机 App 里扫码登录，无需手动抓 Cookie。',
  '下载目录就是 NAS 的 downloads 共享目录，可在文件管理里直接查看。',
  '直链被服务端限流时会自动退避，空闲后自动恢复，不用一直盯着。',
  '账号凭据加密保存在 NAS 本地，不会上传到任何第三方。',
];

let accounts = [];
let currentShare = null;
let currentEntries = [];
let qrPollTimer = null;
let tipIdx = 0;

/* ── 工具 ── */
function esc(s) {
  return String(s ?? '').replace(/[&<>"']/g, c =>
    ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}
function fmtSize(n) {
  if (!n || n <= 0) return '—';
  const u = ['B', 'KB', 'MB', 'GB', 'TB'];
  let i = 0, v = n;
  while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; }
  return v.toFixed(i === 0 ? 0 : 1) + ' ' + u[i];
}
function fmtSpeed(n) { return n > 0 ? fmtSize(n) + '/s' : '—'; }

/* 灵动岛提示（解析 / 入队 / 登录结果在窗口顶部岛状反馈） */
function island(msg, type = 'info') {
  const el = $('island');
  el.textContent = msg;
  el.className = 'island show ' + type;
  clearTimeout(island._t);
  island._t = setTimeout(() => el.classList.remove('show'), 3800);
}
const toast = island; // 兼容命名

/* ── API ── */
async function api(path, opts = {}) {
  const res = await fetch('api/' + path, {
    headers: { 'Content-Type': 'application/json' },
    ...opts,
  });
  const text = await res.text();
  let data;
  try { data = text ? JSON.parse(text) : {}; } catch { data = { error: text }; }
  if (!res.ok) throw new Error(data.error || data.message || `请求失败 (${res.status})`);
  return data;
}
function post(path, body) {
  return api(path, { method: 'POST', body: JSON.stringify(body || {}) });
}

/* ── 演示模式模拟数据 ── */
if (DEMO) {
  const mockAccounts = [
    { id: 'a1', kind: 'Quark', kindName: '夸克网盘', label: '主号', hasCredential: true },
    { id: 'a2', kind: 'Aliyun', kindName: '阿里云盘', label: '备用号', hasCredential: true },
  ];
  const mockTasks = [
    { id: 't1', name: '4K纪录片合集.part01.rar', status: 'downloading', size: 5368709120, downloaded: 3221225472, speed: 18874368, percent: 60, phase: '32 连接 · 已用 4 分 12 秒' },
    { id: 't2', name: '演唱会现场.flac', status: 'completed', size: 891289600, downloaded: 891289600, speed: 0, percent: 100 },
    { id: 't3', name: '设计素材包.zip', status: 'paused', size: 2147483648, downloaded: 644245094, speed: 0, percent: 30, phase: '已暂停 · 可继续' },
  ];
  const mockParse = () => ({
    share: { kind: 'Quark', kindName: '夸克网盘', shareId: 'demo' },
    entries: [
      { name: '4K纪录片合集.part01.rar', size: 5368709120 },
      { name: '4K纪录片合集.part02.rar', size: 5368709120 },
      { name: '演唱会现场.flac', size: 891289600 },
      { name: '设计素材包.zip', size: 2147483648 },
      { name: '说明文档.pdf', size: 1048576 },
    ].map((e, i) => ({ fid: 'f' + i, ...e })),
  });
  api = async (path, opts = {}) => {
    await new Promise(r => setTimeout(r, 200));
    if (path === 'status') return {
      version: '2.4.5-fnos.1', opensslAvailable: true, opensslVersion: 'OpenSSL 3.5.7',
      recommendedGlobalConcurrency: 512, runningTasks: 1, accounts: 2, downloadRoot: '/downloads',
      pans: [
        { name: '夸克网盘', capabilities: ['免转存', '扫码登录'] },
        { name: 'UC 网盘', capabilities: ['免转存'] },
        { name: '阿里云盘', capabilities: [] },
        { name: '迅雷云盘', capabilities: [] },
      ],
    };
    if (path === 'accounts') return mockAccounts;
    if (path === 'tasks') return mockTasks;
    if (path === 'settings') return opts.method === 'PUT'
      ? JSON.parse(opts.body)
      : { downloadSubdir: '', maxBytesPerSecond: 0, maxConcurrentTasks: 3,
          defaultChunkCount: 0, globalConcurrency: 0, quarkConcurrency: 512,
          ucConcurrency: 256, aliyunConcurrency: 64, xunleiConcurrency: 16,
          proxyMode: 'none', proxyHost: '', proxyPort: 0, proxyUsername: '',
          hasProxyPassword: false, autoResume: false,
          completionNotify: 'island', historyLimit: 200 };
    if (path === 'share/parse') return mockParse();
    if (path === 'download') { island('演示模式：任务已模拟创建', 'success'); return [{}]; }
    if (path === 'qr/start') return { ok: false, error: '演示模式不支持扫码' };
    if (opts.method === 'DELETE') { mockAccounts.length = 0; return {}; }
    return {};
  };
}

/* ── 主题（亮色 / 深色 / 跟随系统，三态循环） ── */
const THEME_SEQ = ['light', 'dark', 'auto'];
const THEME_LABEL = { light: '亮色', dark: '深色', auto: '跟随系统' };
let themeMode = localStorage.getItem('gezi-theme') || 'auto';
if (!THEME_SEQ.includes(themeMode)) themeMode = 'auto';
const mq = matchMedia('(prefers-color-scheme: dark)');
function applyTheme() {
  const dark = themeMode === 'dark' || (themeMode === 'auto' && mq.matches);
  document.documentElement.dataset.theme = dark ? 'dark' : 'light';
  $$('#themeSeg .seg-item').forEach(b =>
    b.classList.toggle('active', b.dataset.themeMode === themeMode));
}
mq.addEventListener?.('change', () => { if (themeMode === 'auto') applyTheme(); });
$$('#themeSeg .seg-item').forEach(b => b.onclick = () => {
  themeMode = b.dataset.themeMode;
  localStorage.setItem('gezi-theme', themeMode);
  applyTheme();
  island('已切换为' + THEME_LABEL[themeMode] + '主题');
});

/* ── 侧栏视图切换 ── */
$$('.nav-item').forEach(btn => btn.onclick = () => {
  $$('.nav-item').forEach(b => b.classList.toggle('active', b === btn));
  $$('.view').forEach(v => v.classList.add('hidden'));
  $('view-' + btn.dataset.view).classList.remove('hidden');
  if (btn.dataset.view === 'tasks') loadTasks();
  if (btn.dataset.view === 'accounts') refreshAccountsView();
  if (btn.dataset.view === 'settings') loadSettings();
});

/* ── 小贴士（12 秒轮换） ── */
function showTip() {
  $('tipsText').textContent = TIPS[tipIdx];
  $('tipsDots').innerHTML = TIPS.map((_, i) =>
    `<i class="${i === tipIdx ? 'on' : ''}"></i>`).join('');
}
$('tipsNext').onclick = () => { tipIdx = (tipIdx + 1) % TIPS.length; showTip(); resetTipTimer(); };
let tipTimer;
function resetTipTimer() { clearInterval(tipTimer); tipTimer = setInterval(() => { tipIdx = (tipIdx + 1) % TIPS.length; showTip(); }, 12000); }

/* ── 状态 ── */
async function loadStatus() {
  try {
    const s = await api('status');
    const ver = (s.opensslVersion || '').startsWith('OpenSSL') ? s.opensslVersion : 'OpenSSL ' + (s.opensslVersion || '3.5+');
    $('statusBadge').textContent =
      `${s.opensslAvailable ? ver : 'OpenSSL 不可用'} · 全局并发 ${s.recommendedGlobalConcurrency ?? '—'} · v${s.version || ''}`;
    renderPanMatrix(s.pans);
    $$('.about-version').forEach(el =>
      el.textContent = 'v' + (s.version || '?'));
  } catch (e) {
    $('statusBadge').textContent = '服务连接异常';
  }
}
function renderPanMatrix(pans) {
  if (!pans || !pans.length) return;
  $('panMatrix').innerHTML = pans.map(p => {
    let cap = p.capabilities;
    let capText;
    if (Array.isArray(cap)) capText = cap.length ? cap.map(esc).join(' · ') : '基础下载';
    else if (cap && typeof cap === 'object') capText = Object.entries(cap).map(([k, v]) => `${esc(k)} ${v ? '✓' : '✗'}`).join(' · ');
    else capText = esc(cap ?? '基础下载');
    return `<div class="pan-cell"><div class="pan-name">${esc(p.name)}</div><div class="pan-cap">${capText}</div></div>`;
  }).join('');
}

/* ── 账号 ── */
async function loadAccounts() {
  accounts = await api('accounts');
  refreshAccountsView();
}
function refreshAccountsView() {
  // 四网盘列（原版登录页四列平铺 + 竖线分隔）
  $('panColumns').innerHTML = Object.keys(PAN_NAME).map(kind => {
    const mine = accounts.filter(a => a.kind === kind);
    const status = mine.length
      ? mine.map(a => `<div class="pan-col-status"><span class="${a.hasCredential ? 'ok' : 'miss'}">${a.hasCredential ? '已登录' : '凭据缺失'}</span> · ${esc(a.label || '未命名')}</div>`).join('')
      : '<div class="pan-col-status">未登录</div>';
    return `<div class="pan-col"><div class="pan-col-name">${PAN_NAME[kind]}</div>${status}</div>`;
  }).join('');
  // 账号卡片
  const list = $('accountList');
  if (!accounts.length) {
    list.innerHTML = '';
  } else {
    list.innerHTML = accounts.map(a => {
      const initial = (a.label || PAN_NAME[a.kind] || '?').trim().charAt(0).toUpperCase();
      return `<div class="account-card">
        <div class="avatar">${esc(initial)}</div>
        <div class="acc-info">
          <div class="acc-name">${esc(a.label || '未命名')}</div>
          <div class="acc-meta">${esc(a.kindName || PAN_NAME[a.kind] || a.kind)}
            · <span class="${a.hasCredential ? 'acc-ok' : 'acc-miss'}">${a.hasCredential ? '凭据已加密保存' : '凭据缺失'}</span></div>
        </div>
        <button class="btn danger sm" data-id="${esc(a.id)}">删除</button>
      </div>`;
    }).join('');
    list.querySelectorAll('button[data-id]').forEach(b => b.onclick = async () => {
      if (!confirm('确认删除这个账号？')) return;
      await api('accounts/' + encodeURIComponent(b.dataset.id), { method: 'DELETE' });
      island('已删除账号', 'success');
      await refreshAll();
    });
  }
  // 解析页账号选择
  const sel = $('parseAccount');
  const old = sel.value;
  sel.innerHTML = accounts.map(a =>
    `<option value="${esc(a.id)}">${esc(a.kindName || PAN_NAME[a.kind] || a.kind)} · ${esc(a.label)}</option>`).join('');
  if (!accounts.length) sel.innerHTML = '<option value="">—— 请先添加账号 ——</option>';
  else if (accounts.some(a => a.id === old)) sel.value = old;
  else sel.selectedIndex = 0;
}

function renderCredFields() {
  const kind = $('accKind').value;
  const defs = CRED_FIELDS[kind] || [];
  $('credFields').innerHTML = defs.map(([key, label]) => `
    <div class="field">
      <label for="f_${key}">${esc(label)}</label>
      <input id="f_${key}" data-key="${key}" type="text" autocomplete="off" class="input">
    </div>`).join('');
  $('credHint').textContent = CRED_HINT[kind] || '';
}
$('accKind').onchange = renderCredFields;
$('addAccountBtn').onclick = () => {
  $('accountForm').classList.toggle('hidden');
  renderCredFields();
};
$('cancelAccountBtn').onclick = () => $('accountForm').classList.add('hidden');
$('saveAccountBtn').onclick = async () => {
  const body = { kind: $('accKind').value, label: $('accLabel').value };
  $('credFields').querySelectorAll('input[data-key]').forEach(i => body[i.dataset.key] = i.value.trim());
  try {
    await post('accounts', body);
    $('accountForm').classList.add('hidden');
    $('accLabel').value = '';
    $('credFields').querySelectorAll('input').forEach(i => i.value = '');
    island('账号已保存（凭据加密存储）', 'success');
    await refreshAll();
  } catch (e) { island(e.message, 'error'); }
};

/* ── 解析 ── */
async function parseShare() {
  if (!accounts.length) { island('请先在「登录」页添加账号', 'error'); return; }
  const btn = $('parseBtn');
  btn.disabled = true;
  try {
    const res = await post('share/parse', {
      text: $('shareText').value.trim(),
      passcode: $('passcode').value.trim(),
      accountId: $('parseAccount').value,
    });
    currentShare = res.share;
    // 递归解析结果是先序扁平列表（含目录项）：目录行只展示层级不可勾选，
    // 文件行按 depth 缩进、显示相对路径，勾选后按相对路径保持目录结构落盘
    currentEntries = res.entries;
    const fileCount = currentEntries.filter(e => !e.isDir).length;
    const dirCount = currentEntries.length - fileCount;
    $('resultTitle').textContent =
      `${res.share.kindName || PAN_NAME[res.share.kind] || ''} · 共 ${fileCount} 个文件`
      + (dirCount ? ` · ${dirCount} 个文件夹` : '');
    $('fileList').innerHTML = currentEntries.map((e, i) => {
      const indent = `style="padding-left:${10 + (e.depth || 0) * 18}px"`;
      if (e.isDir) return `
      <div class="file-item dir-item" ${indent}>
        <svg viewBox="0 0 24 24" class="file-icon"><path d="M3 6.5A1.5 1.5 0 014.5 5H9l2 2.5h8.5A1.5 1.5 0 0121 9v9a1.5 1.5 0 01-1.5 1.5h-15A1.5 1.5 0 013 18z"/></svg>
        <span class="fname" title="${esc(e.relativePath || e.name)}">${esc(e.name)}</span>
        <span class="fsize"></span>
      </div>`;
      return `
      <label class="file-item" ${indent}>
        <input type="checkbox" data-i="${i}" checked>
        <svg viewBox="0 0 24 24" class="file-icon"><path d="M6 22a2 2 0 01-2-2V4a2 2 0 012-2h8a2.4 2.4 0 011.7.7l3.6 3.6A2.4 2.4 0 0120 8v12a2 2 0 01-2 2zM14 2v5a1 1 0 001 1h5"/></svg>
        <span class="fname" title="${esc(e.relativePath || e.name)}">${esc(e.name)}</span>
        <span class="fsize">${fmtSize(e.size)}</span>
      </label>`;
    }).join('');
    $('parseResult').classList.remove('hidden');
    if (res.truncated) island(`解析已截断：${res.truncateReason || '条目过多'}`, 'error');
    else if (res.errors && res.errors.length)
      island(`解析成功：${fileCount} 个文件，${res.errors.length} 个文件夹展开失败`, 'error');
    else island(`解析成功：${fileCount} 个文件`, 'success');
    $('parseResult').scrollIntoView({ behavior: 'smooth', block: 'nearest' });
  } catch (e) { island(e.message, 'error'); }
  finally { btn.disabled = false; }
}
$('parseBtn').onclick = parseShare;
$('shareText').onkeydown = (e) => { if (e.key === 'Enter') parseShare(); };
$('passcode').onkeydown = (e) => { if (e.key === 'Enter') parseShare(); };
$('selectAll').onchange = (e) => {
  $('fileList').querySelectorAll('input[type=checkbox]').forEach(c => c.checked = e.target.checked);
};

/* ── 性能模式（三档 + 自动，持久化） ── */
let chunkCount = localStorage.getItem('gezi-chunk') ?? '';
$$('#speedMode .seg-item').forEach(b => {
  b.classList.toggle('active', b.dataset.chunk === chunkCount);
  b.onclick = () => {
    chunkCount = b.dataset.chunk;
    localStorage.setItem('gezi-chunk', chunkCount);
    $$('#speedMode .seg-item').forEach(x => x.classList.toggle('active', x === b));
  };
});

/* ── 下载 ── */
async function startDownload() {
  const picked = [...$('fileList').querySelectorAll('input[type=checkbox]:checked')]
    .map(c => currentEntries[Number(c.dataset.i)]);
  if (!picked.length) return island('请先勾选文件', 'error');
  try {
    const jobs = await post('download', {
      accountId: $('parseAccount').value,
      share: currentShare,
      files: picked,
      destDir: $('destDir').value.trim(),
      chunkCount: chunkCount ? Number(chunkCount) : null,
    });
    island(`已创建 ${Array.isArray(jobs) ? jobs.length : picked.length} 个下载任务`, 'success');
    await loadTasks();
  } catch (e) { island(e.message, 'error'); }
}
$('startDownloadBtn').onclick = startDownload;
$('downloadAllBtn').onclick = () => {
  $('fileList').querySelectorAll('input[type=checkbox]')
    .forEach(c => c.checked = true);
  $('selectAll').checked = true;
  startDownload();
};
$$('#modeSeg .seg-item').forEach(b => b.onclick = () => {
  $$('#modeSeg .seg-item').forEach(x => x.classList.toggle('active', x === b));
  $('sharePanel').classList.toggle('hidden', b.dataset.mode !== 'share');
  $('drivePanel').classList.toggle('hidden', b.dataset.mode !== 'drive');
});

/* ── 任务 ── */
let taskFilter = 'all';
let lastTasks = [];
$$('#taskFilter .seg-item').forEach(b => b.onclick = () => {
  taskFilter = b.dataset.filter;
  $$('#taskFilter .seg-item').forEach(x => x.classList.toggle('active', x === b));
  renderTasks(lastTasks);
});
async function loadTasks() {
  let tasks;
  try { tasks = await api('tasks'); } catch { return; }
  const running = tasks.filter(t => t.status === 'downloading' || t.status === 'queued').length;
  const pending = tasks.filter(t => t.status === 'pending' || t.status === 'paused');
  const banner = $('pendingBanner');
  banner.classList.toggle('hidden', !pending.length);
  if (pending.length)
    $('pendingText').textContent =
      `有 ${pending.length} 个任务等待续传（服务重启中断或已暂停），断点进度已保留。`;
  notifyCompletions(tasks);
  const badge = $('navTaskCount');
  badge.classList.toggle('hidden', !running);
  badge.textContent = running || '';
  $('pendingBtn').classList.toggle('hidden', !pending.length);
  $('pendingCount').textContent = pending.length;
  lastTasks = tasks;
  renderTasks(tasks);
}
function taskMatchesFilter(t) {
  if (taskFilter === 'active')
    return ['downloading', 'queued', 'paused', 'pending'].includes(t.status);
  if (taskFilter === 'failed')
    return ['error', 'cancelled'].includes(t.status);
  if (taskFilter === 'completed') return t.status === 'completed';
  return true;
}
function renderTasks(all) {
  const tasks = all.filter(taskMatchesFilter);
  const box = $('taskList');
  if (!tasks.length) {
    box.innerHTML = all.length
      ? '<div class="empty"><div class="empty-title">没有符合筛选的任务</div></div>'
      : '<div class="empty"><div class="empty-title">暂无下载任务</div>'
        + '<div class="empty-sub">在「下载」页解析链接并选择文件后，任务会出现在这里</div></div>';
    return;
  }
  box.innerHTML = tasks.map(t => {
    const cls = t.status === 'completed' ? 'done' : t.status === 'error' ? 'err' : '';
    const actions = t.status === 'downloading' || t.status === 'queued'
      ? `<button class="btn ghost" data-act="pause" data-id="${t.id}">暂停</button>
         <button class="btn danger" data-act="cancel" data-id="${t.id}">取消</button>`
      : t.status === 'paused' || t.status === 'pending'
      ? `<button class="btn ghost" data-act="resume" data-id="${t.id}">继续下载</button>
         <button class="btn danger" data-act="cancel" data-id="${t.id}">取消</button>
         <button class="btn danger" data-act="delete" data-id="${t.id}">删除</button>`
      : t.status === 'error'
      ? `<button class="btn ghost" data-act="resume" data-id="${t.id}">重试</button>
         <button class="btn danger" data-act="delete" data-id="${t.id}">删除</button>`
      : `<button class="btn danger" data-act="delete" data-id="${t.id}">删除</button>`;
    return `<div class="task-item">
      <div class="task-row">
        <span class="tname" title="${esc(t.name)}">${esc(t.name)}</span>
        <span class="tsize">${fmtSize(t.downloaded)} / ${fmtSize(t.size)} · ${fmtSpeed(t.speed)}</span>
        <span class="state ${t.status}">${STATE_TEXT[t.status] || t.status}</span>
        <span class="task-actions">${actions}</span>
      </div>
      <div class="progress-row">
        <div class="progress ${cls}"><div style="width:${Math.min(100, t.percent || 0).toFixed(1)}%"></div></div>
        <span class="percent">${(t.percent || 0).toFixed(1)}%</span>
      </div>
      ${t.error ? `<div class="task-hint err">${esc(t.error)}</div>` : ''}
      ${t.phase ? `<div class="task-hint">${esc(t.phase)}</div>` : ''}
    </div>`;
  }).join('');
  box.querySelectorAll('button[data-act]').forEach(b => b.onclick = async () => {
    try {
      if (b.dataset.act === 'delete') {
        if (!confirm('删除这条任务记录？已下载文件不会被删除。')) return;
        await api('tasks/' + encodeURIComponent(b.dataset.id), { method: 'DELETE' });
      } else {
        await post(`tasks/${encodeURIComponent(b.dataset.id)}/${b.dataset.act}`);
      }
      await loadTasks();
    } catch (e) { island(e.message, 'error'); }
  });
}
$('refreshTasksBtn').onclick = loadTasks;
$('pendingBtn').onclick = () => $('resumePendingBtn').click();

/* ── 夸克扫码登录（两个入口共用） ── */
async function startQrLogin() {
  $('qrModal').classList.remove('hidden');
  $('qrCanvas').innerHTML = '';
  $('qrStatus').textContent = '正在获取二维码…';
  try {
    const r = await post('qr/start');
    if (!r.ok) throw new Error(r.error || '获取二维码失败');
    const qr = qrcode(0, 'M');
    qr.addData(r.qrUrl);
    qr.make();
    $('qrCanvas').innerHTML = qr.createSvgTag({ cellSize: 5, margin: 2 });
    $('qrStatus').textContent = '请用夸克 App 扫码并在手机上确认';
    clearInterval(qrPollTimer);
    qrPollTimer = setInterval(async () => {
      try {
        const p = await post('qr/poll', { token: r.token });
        if (p.loggedIn) {
          clearInterval(qrPollTimer);
          $('qrModal').classList.add('hidden');
          island('夸克扫码登录成功', 'success');
          await refreshAll();
        } else if (p.stage === 'Expired') {
          clearInterval(qrPollTimer);
          $('qrStatus').textContent = '二维码已过期，请关闭后重试';
        } else if (p.stage === 'ScannedWaitConfirm') {
          $('qrStatus').textContent = '已扫码，请在手机上点确认…';
        } else if (p.error) {
          clearInterval(qrPollTimer);
          $('qrStatus').textContent = p.error;
        }
      } catch (e) {
        clearInterval(qrPollTimer);
        $('qrStatus').textContent = e.message;
      }
    }, 3000);
  } catch (e) {
    $('qrStatus').textContent = e.message;
  }
}
$('qrLoginBtn').onclick = startQrLogin;
$('qrLoginBtn2').onclick = startQrLogin;
$('closeQrBtn').onclick = () => {
  clearInterval(qrPollTimer);
  $('qrModal').classList.add('hidden');
};


/* ── 设置页 ── */
let currentSettings = null;
const completedSeen = new Set();
let firstTaskLoad = true;
function notifyCompletions(tasks) {
  const mode = currentSettings?.completionNotify || 'island';
  for (const t of tasks) {
    if (t.status !== 'completed') continue;
    if (!completedSeen.has(t.id)) {
      completedSeen.add(t.id);
      if (firstTaskLoad || mode === 'none') continue;
      if (mode === 'browser' && 'Notification' in window
          && Notification.permission === 'granted') {
        new Notification('鸽子下载完成', { body: t.name });
      } else {
        island('下载完成：' + t.name, 'success');
      }
    }
  }
  firstTaskLoad = false;
}
async function loadSettings() {
  try {
    const s = await api('settings');
    currentSettings = s;
    $('setDownloadSubdir').value = s.downloadSubdir || '';
    $('setMaxConcurrentTasks').value = s.maxConcurrentTasks;
    $('setRateLimitMB').value = s.maxBytesPerSecond
      ? (s.maxBytesPerSecond / 1048576) : 0;
    $('setDefaultChunkCount').value = s.defaultChunkCount;
    $('setGlobalConcurrency').value = s.globalConcurrency;
    $('setHistoryLimit').value = s.historyLimit;
    $('setQuarkConcurrency').value = s.quarkConcurrency;
    $('setUcConcurrency').value = s.ucConcurrency;
    $('setAliyunConcurrency').value = s.aliyunConcurrency;
    $('setXunleiConcurrency').value = s.xunleiConcurrency;
    $('setAutoResume').checked = !!s.autoResume;
    $('setCompletionNotify').value = s.completionNotify || 'island';
    $('setProxyMode').value = s.proxyMode || 'none';
    $('setProxyHost').value = s.proxyHost || '';
    $('setProxyPort').value = s.proxyPort || 0;
    $('setProxyUsername').value = s.proxyUsername || '';
    $('setProxyPassword').value = '';
    $('setProxyPassword').placeholder = s.hasProxyPassword
      ? '已保存（留空保持不变）' : '未设置';
    $('setClearProxyPassword').checked = false;
    if (s.downloadSubdir)
      $('destDir').placeholder = s.downloadSubdir + '（设置中的默认目录）';
  } catch (e) { island(e.message, 'error'); }
}
$('saveSettingsBtn').onclick = async () => {
  const num = (id) => Number($(id).value) || 0;
  const body = {
    downloadSubdir: $('setDownloadSubdir').value.trim(),
    maxConcurrentTasks: num('setMaxConcurrentTasks'),
    maxBytesPerSecond: Math.round(num('setRateLimitMB') * 1048576),
    defaultChunkCount: num('setDefaultChunkCount'),
    globalConcurrency: num('setGlobalConcurrency'),
    historyLimit: num('setHistoryLimit'),
    quarkConcurrency: num('setQuarkConcurrency'),
    ucConcurrency: num('setUcConcurrency'),
    aliyunConcurrency: num('setAliyunConcurrency'),
    xunleiConcurrency: num('setXunleiConcurrency'),
    autoResume: $('setAutoResume').checked,
    completionNotify: $('setCompletionNotify').value,
    proxyMode: $('setProxyMode').value,
    proxyHost: $('setProxyHost').value.trim(),
    proxyPort: num('setProxyPort'),
    proxyUsername: $('setProxyUsername').value.trim(),
    proxyPassword: $('setProxyPassword').value,
    clearProxyPassword: $('setClearProxyPassword').checked,
  };
  if ((body.proxyMode === 'http' || body.proxyMode === 'socks5')
      && (!body.proxyHost || body.proxyPort < 1 || body.proxyPort > 65535)) {
    island('请填写有效的代理主机与端口', 'error');
    return;
  }
  try {
    if (body.completionNotify === 'browser' && 'Notification' in window
        && Notification.permission === 'default') {
      await Notification.requestPermission();
    }
    currentSettings = await api('settings', {
      method: 'PUT', body: JSON.stringify(body),
    });
    $('setProxyPassword').value = '';
    island('设置已保存并生效', 'success');
    await loadSettings();
  } catch (e) { island(e.message, 'error'); }
};
$('resumePendingBtn').onclick = async () => {
  try {
    const r = await post('tasks/resume-pending');
    island(r.started ? `已继续 ${r.started} 个任务` : '没有可继续的任务',
      r.started ? 'success' : 'error');
    await loadTasks();
  } catch (e) { island(e.message, 'error'); }
};
$('clearFinishedBtn').onclick = async () => {
  if (!confirm('清空已完成/失败/取消的任务历史？已下载文件不会被删除。')) return;
  try {
    const r = await post('tasks/clear-finished');
    island(`已清空 ${r.deleted ?? 0} 条历史`, 'success');
    await loadTasks();
  } catch (e) { island(e.message, 'error'); }
};

/* ── 启动 ── */
async function refreshAll() {
  await Promise.all([loadStatus(), loadAccounts(), loadTasks()]);
}
applyTheme();
showTip();
resetTipTimer();
refreshAll().then(() => loadSettings()).catch(e => island(e.message, 'error'));
setInterval(() => loadTasks().catch(() => {}), 1500);
