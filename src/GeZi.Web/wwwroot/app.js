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
    ['panToken', 'pan_token 或整串 Cookie（自动识别）'],
    ['xunleiRefreshToken', 'refresh_token（可选，有则自动续期）'],
    ['captchaToken', 'x-captcha-token（可选）'],
    ['deviceId', '设备 ID（可选）'],
  ],
  C139: [['c139Cookie', '移动云盘登录 Cookie（整串粘贴，自动识别）', 'textarea']],
  Pan115: [['pan115Cookie', '115 登录 Cookie（整串粘贴，自动识别 UID/CID/SEID）', 'textarea']],
  Tianyi: [['tianyiCookie', '天翼登录 Cookie（整串粘贴，自动识别 COOKIE_LOGIN_USER）', 'textarea']],
  PikPak: [
    ['pikpakAccount', 'PikPak 账号（邮箱 / 手机号，账号密码登录用）'],
    ['pikpakPassword', 'PikPak 密码（只用于本次登录，不保存）', 'password'],
    ['pikpakRefreshToken', '或粘贴 refresh_token（自动识别，与账密二选一）'],
  ],
};
const CRED_HINT = {
  Quark: 'Cookie 可从浏览器 F12 → Network → 任意 pan.quark.cn 请求头中复制；也支持扫码登录。',
  Uc: 'UC 网盘 Cookie（__puus），注意与夸克 Cookie 不同。',
  Aliyun: '网页登录后从浏览器存储或抓包获取 access_token；设备签名两项可选。',
  Xunlei: '从浏览器抓包获取 Authorization Bearer token；x-captcha-token 需过滑块验证。',
  C139: '步骤：① 浏览器打开 yun.139.com 登录移动云盘；② F12 → Network → 任意请求 → 复制请求头里的整串 Cookie（须含 authorization）；③ 粘贴到上方，自动识别。',
  Pan115: '步骤：① 浏览器打开 115.com 登录；② F12 → Network → 任意 115.com 请求 → 复制请求头里的整串 Cookie（须含 UID/CID/SEID）；③ 粘贴到上方，自动识别。',
  Tianyi: '步骤：① 浏览器打开 cloud.189.cn 登录天翼云盘（请在与 NAS 相同出口的网络下操作，Cookie 绑定登录 IP）；② F12 → Network → 任意 cloud.189.cn 请求 → 复制整串 Cookie（须含 COOKIE_LOGIN_USER）；③ 粘贴到上方，自动识别。登录态会自动续期回写。',
  PikPak: '填账号+密码点「保存账号」即登录（密码不保存）；也可粘贴 refresh_token。PikPak 是境外服务，直连不通时请先在「设置 → 代理」配置可用代理。',
};
const PAN_NAME = { Quark: '夸克网盘', Uc: 'UC 网盘', Aliyun: '阿里云盘', Xunlei: '迅雷云盘', C139: '移动云盘', Pan115: '115网盘', Tianyi: '天翼云盘', PikPak: 'PikPak' };
const QR_LOGIN_TEXT = {
  Quark: { title: '夸克网盘扫码登录', scan: '请用夸克 App 扫码登录' },
  Uc: { title: 'UC 网盘扫码登录', scan: '请用 UC 浏览器扫码登录' },
  Aliyun: { title: '阿里云盘扫码登录', scan: '请用阿里云盘 App 扫码登录' },
};
const STATE_TEXT = {
  queued: '排队中', downloading: '下载中', paused: '已暂停', pending: '待续传',
  completed: '已完成', cancelled: '已取消', error: '失败',
};
const TIPS = [
  '粘贴分享链接时会自动识别八家网盘（夸克 / UC / 阿里 / 迅雷 / 移动云盘 / 115 / 天翼 / PikPak），无需手动选择网盘。',
  '「自动」性能模式会按文件大小计算合适的连接数；机械盘会自动压低并发保护硬盘。',
  '中途暂停的任务可以随时继续，不会从头重下；「取消」会立刻清理本地残留。',
  '免转存直链下载不占用网盘空间，直链失效后任务会自动退避重试。',
  '夸克 / UC / 阿里云盘支持扫码登录，迅雷支持短信或账号密码，PikPak 支持账号密码；移动云盘 / 115 / 天翼粘贴浏览器 Cookie 登录。',
  '下载目录就是 NAS 的 downloads 共享目录，可在文件管理里直接查看。',
  '直链被服务端限流时会自动退避，空闲后自动恢复，不用一直盯着。',
  '账号凭据加密保存在 NAS 本地，不会上传到任何第三方。',
];

let accounts = [];
let currentShare = null;
let currentEntries = [];
let qrPollTimer = null;
let tipIdx = 0;

/* 分享页：单链接 / 批量两种结果形态共用文件列表与底部操作条 */
let shareMode = 'single';       // 'single' | 'batch'
let parseAccountId = '';        // 单链接解析时实际使用的账号
let batchGroups = null;         // parse-batch 的 results（按分享分组）

/* 我的网盘 */
let driveAccountId = '';
let drivePath = [{ fid: '', name: '根目录' }]; // 面包屑，末项为当前目录
let driveEntries = [];
let driveKeyword = '';
let driveLoaded = false;        // 是否已成功加载过（切到网盘页时懒加载）
let driveLoading = false;

/* 直链弹窗当前结果（供复制 / 导出） */
let currentLinks = { items: [], expiresHint: '' };

/* 运行日志 */
let logEntries = [];
let logLastSeq = 0;
let logLoaded = false;
let logTimer = null;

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

/* 灵动岛提示（解析 / 入队 / 登录结果在窗口顶部岛状反馈）
   队列逐条展示不互相覆盖；点击立即关闭看下一条；长文案停留更久 */
const islandQueue = [];
let islandShowing = false;
let islandGen = 0; // 代次守卫：点击/到点/悬停竞态时旧定时器不得再推进队列（防跳条/卡住）
function island(msg, type = 'info') {
  islandQueue.push({ msg: String(msg ?? ''), type });
  if (islandQueue.length > 6) islandQueue.splice(0, islandQueue.length - 6);
  if (!islandShowing) showNextIsland();
}
/* 上游 v2.5.0：停留时间按文案长度——≤10 字 2 秒，每多 10 字 +1 秒，最多 6 秒 */
function islandHoldMs(msg) {
  const len = String(msg ?? '').length;
  return (len <= 10 ? 2 : Math.min(6, 2 + Math.floor((len - 10) / 10))) * 1000;
}
function dismissIsland(gen) {
  if (gen !== islandGen || !islandShowing) return;
  islandGen++;
  clearTimeout(island._t);
  $('island').classList.remove('show');
  const nextGen = islandGen;
  setTimeout(() => { if (nextGen === islandGen) showNextIsland(); }, 180);
}
function showNextIsland() {
  const el = $('island');
  const item = islandQueue.shift();
  if (!item) { islandShowing = false; el.classList.remove('show'); return; }
  islandShowing = true;
  const gen = ++islandGen;
  el.textContent = item.msg;
  el.title = item.msg;
  el.className = 'island show ' + item.type;
  clearTimeout(island._t);
  island._t = setTimeout(() => dismissIsland(gen), islandHoldMs(item.msg));
}
$('island').addEventListener('click', () => dismissIsland(islandGen));
/* 悬停暂停自动撤下（上游同款），移开后按当前文案重新计时 */
$('island').addEventListener('mouseenter', () => clearTimeout(island._t));
$('island').addEventListener('mouseleave', () => {
  if (!islandShowing) return;
  const gen = islandGen;
  clearTimeout(island._t);
  island._t = setTimeout(() => dismissIsland(gen), islandHoldMs($('island').textContent));
});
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
  if (!res.ok) {
    const err = new Error(data.error || data.message || `请求失败 (${res.status})`);
    err.status = res.status;
    throw err;
  }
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
    { id: 't2', name: '演唱会现场.flac', status: 'completed', size: 891289600, downloaded: 891289600, speed: 0, percent: 100, fullPath: '/vol1/downloads/演唱会现场.flac', dirPath: '/vol1/downloads', fileExists: true, previewable: false },
    { id: 't4', name: '纪录片.mp4', status: 'completed', size: 1073741824, downloaded: 1073741824, speed: 0, percent: 100, fullPath: '/vol1/downloads/纪录片.mp4', dirPath: '/vol1/downloads', fileExists: true, previewable: true },
    { id: 't3', name: '设计素材包.zip', status: 'paused', size: 2147483648, downloaded: 644245094, speed: 0, percent: 30, phase: '已暂停 · 可继续' },
    { id: 't5', name: '失效分享-老电影.mkv', status: 'error', size: 3221225472, downloaded: 536870912, speed: 0, percent: 16.7, error: '直链过期，重新解析失败（演示）', fullPath: '/vol1/downloads/失效分享-老电影.mkv', dirPath: '/vol1/downloads', fileExists: false, previewable: false },
  ];
  const mockFiles = (prefix) => [
    { name: '4K纪录片合集.part01.rar', size: 5368709120 },
    { name: '4K纪录片合集.part02.rar', size: 5368709120 },
    { name: '演唱会现场.flac', size: 891289600 },
    { name: '设计素材包.zip', size: 2147483648 },
    { name: '说明文档.pdf', size: 1048576 },
  ].map((e, i) => ({
    fid: prefix + i, ...e, isDir: false, relativePath: e.name, depth: 0,
  }));
  const mockParse = () => ({
    share: { kind: 'Quark', kindName: '夸克网盘', shareId: 'demo', passcode: '', startFid: '', rawUrl: '' },
    entries: mockFiles('f'),
    truncated: false, errors: [],
  });
  /* 我的网盘演示目录树：parentId -> entries */
  const mockDriveTree = {
    '': [
      { fid: 'd-movie', name: '电影', isDir: true, size: 0 },
      { fid: 'd-music', name: '音乐收藏', isDir: true, size: 0 },
      { fid: 'd-doc', name: '工作文档', isDir: true, size: 0 },
      { fid: 'f-iso', name: 'fnOS-1.1.8.iso', isDir: false, size: 3758096384 },
      { fid: 'f-book', name: '三体全集.epub', isDir: false, size: 5242880 },
      { fid: 'f-photo', name: '旅行照片备份.zip', isDir: false, size: 1288490188 },
    ],
    'd-movie': [
      { fid: 'd-movie-4k', name: '4K原盘', isDir: true, size: 0 },
      { fid: 'f-m1', name: '流浪地球2.mkv', isDir: false, size: 16106127360 },
      { fid: 'f-m2', name: '深海.mkv', isDir: false, size: 7516192768 },
    ],
    'd-movie-4k': [
      { fid: 'f-m3', name: '奥本海默.2160p.mkv', isDir: false, size: 48318382080 },
      { fid: 'f-m4', name: '沙丘2.2160p.mkv', isDir: false, size: 42949672960 },
    ],
    'd-music': [
      { fid: 'f-s1', name: '演唱会现场.flac', isDir: false, size: 891289600 },
      { fid: 'f-s2', name: '无损精选集.zip', isDir: false, size: 2147483648 },
    ],
    'd-doc': [
      { fid: 'f-d1', name: '季度汇报.pptx', isDir: false, size: 15728640 },
      { fid: 'f-d2', name: '合同扫描件.pdf', isDir: false, size: 3145728 },
    ],
  };
  const mockDriveEntry = (e) => ({
    ...e, token: '', md5: '', relativePath: e.name, depth: 0,
  });
  const mockExpand = (picked) => {
    const out = [];
    const walk = (e, prefix) => {
      if (!e.isDir) { out.push({ ...e, relativePath: prefix + e.name }); return; }
      (mockDriveTree[e.fid] || []).forEach(c => walk(c, prefix + e.name + '/'));
    };
    (picked || []).forEach(e => walk(e, ''));
    return out;
  };
  const mockSplit = (text) => {
    const urls = String(text || '').match(/https?:\/\/[^\s，。；]+/g) || [];
    const kinds = [['Quark', '夸克网盘'], ['Aliyun', '阿里云盘'], ['Uc', 'UC 网盘'], ['Xunlei', '迅雷云盘']];
    return {
      count: urls.length,
      items: urls.map((u, i) => ({
        kind: kinds[i % kinds.length][0], kindName: kinds[i % kinds.length][1],
        shareId: 'demo' + (i + 1), hasPasscode: /提取码|密码|pwd=/.test(text),
      })),
    };
  };
  /* 保存目录演示：多根（默认下载目录 + 一个已授权目录），
     每根一棵演示树：相对路径 -> 子目录名（mkdir 会往里加） */
  const mockRoots = [
    { id: 'default', label: '默认下载目录', isDefault: true,
      displayPath: '/vol1/@appshare/gezi-downloader/downloads' },
    { id: 'demo1234', label: '电影库', isDefault: false,
      displayPath: '/vol2/电影库' },
  ];
  const mockDirTrees = {
    default: {
      '': ['电影', '音乐', '电视剧', '备份'],
      '电影': ['4K原盘', '纪录片'],
      '电影/4K原盘': [],
      '电影/纪录片': [],
      '音乐': ['无损'],
      '音乐/无损': [],
      '电视剧': [],
      '备份': ['照片'],
      '备份/照片': [],
    },
    demo1234: {
      '': ['4K', '纪录片', '合集'],
      '4K': ['原盘'],
      '4K/原盘': [],
      '纪录片': [],
      '合集': [],
    },
  };
  const mockRootOf = (rootId, path) => {
    // 与后端一致：root 缺省时 path 可为 "@<id>/相对" 或 NAS 显示路径
    let id = rootId || 'default';
    let rel = path || '';
    if (!rootId && rel.startsWith('@')) {
      const slash = rel.indexOf('/');
      id = slash < 0 ? rel.slice(1) : rel.slice(1, slash);
      rel = slash < 0 ? '' : rel.slice(slash + 1);
    } else if (!rootId && rel.startsWith('/')) {
      const hit = mockRoots
        .filter(r => rel === r.displayPath || rel.startsWith(r.displayPath + '/'))
        .sort((a, b) => b.displayPath.length - a.displayPath.length)[0];
      if (hit) { id = hit.id; rel = rel.slice(hit.displayPath.length).replace(/^\//, ''); }
      else rel = rel.replace(/^\/+/, '');
    }
    const root = mockRoots.find(r => r.id === id);
    if (!root) throw new Error('所选保存目录当前不可用，请重新选择保存目录');
    return { root, rel: rel.replace(/^\/+|\/+$/g, '') };
  };
  const mockStoredPath = (root, rel) =>
    root.isDefault ? rel : '@' + root.id + (rel ? '/' + rel : '');
  const mockBrowse = (rootId, path, strict, current) => {
    if (rootId === '__roots') return {
      ok: true, isRootList: true, rootId: '__roots', root: null,
      roots: mockRoots, hasAuthorizedRoots: true, authorizedHint: '',
      path: '', parent: null,
      breadcrumbs: [{ name: '全部目录', path: '' }],
      displayPath: '全部可保存目录', storedPath: '',
      writable: false, truncated: false,
      entries: mockRoots.map(r => ({ name: r.isDefault ? '默认下载目录' : r.label,
        path: '', rootId: r.id, displayPath: r.displayPath,
        isDefault: r.isDefault, writable: true, isSymlink: false,
        accessible: true })),
    };
    if (strict) {
      const input = (path || '').trim();
      if (input.startsWith('/')) {
        const hit = mockRoots
          .filter(r => input === r.displayPath
            || input.startsWith(r.displayPath + '/'))
          .sort((a, b) => b.displayPath.length - a.displayPath.length)[0];
        if (!hit) throw new Error('该目录未授权给本应用，不能选择：' + input
          + '。想保存到其他目录：飞牛应用中心→鸽子下载→应用设置→访问权限，'
          + '授权文件夹（读写）后稍等片刻（应用会自动重建容器使授权生效），再回来选择');
        rootId = hit.id;
        path = input.slice(hit.displayPath.length).replace(/^\//, '');
      } else if (input.startsWith('@')) {
        rootId = ''; path = input;
      } else {
        rootId = current || 'default'; path = input;
      }
      if (path.split('/').includes('..'))
        throw new Error('禁止访问保存目录之外的路径');
    }
    const { root, rel } = mockRootOf(rootId, path);
    const tree = mockDirTrees[root.id];
    if (!(rel in tree)) throw new Error('目录不存在：' + rel);
    const segs = rel ? rel.split('/') : [];
    return {
      ok: true, path: rel,
      parent: segs.length ? segs.slice(0, -1).join('/') : null,
      breadcrumbs: [{ name: root.isDefault ? '下载目录' : root.label, path: '' },
        ...segs.map((s, i) => ({ name: s, path: segs.slice(0, i + 1).join('/') }))],
      displayPath: root.displayPath + (rel ? '/' + rel : ''),
      writable: true, truncated: false, isRootList: false,
      rootId: root.id, root, roots: mockRoots,
      hasAuthorizedRoots: true, authorizedHint: '',
      storedPath: mockStoredPath(root, rel),
      entries: tree[rel].map(name => ({
        name, path: rel ? rel + '/' + name : name,
        writable: true, isSymlink: false, accessible: true,
      })),
    };
  };
  let mockLogSeq = 0;
  const mockQrPolls = {};
  let mockLogs = [];
  const mockLog = (level, category, message) => ({
    seq: ++mockLogSeq, at: new Date(Date.now() - (30 - mockLogSeq) * 47000).toISOString(),
    level, category, message,
  });
  mockLogs = [
    mockLog('Information', 'Startup', 'GeZi Web 服务已启动，监听网关 socket'),
    mockLog('Information', 'Accounts', '已加载 2 个网盘账号（夸克 / 阿里云盘）'),
    mockLog('Debug', 'Tls', 'OpenSSL 3.5.5 可用，TLS 指纹校验通过'),
    mockLog('Information', 'Share', '分享解析成功：夸克网盘，共 5 个文件'),
    mockLog('Warning', 'Download', '直链被服务端限流，退避 30 秒后自动重试'),
    mockLog('Information', 'Download', '任务完成：演唱会现场.flac（850 MB）'),
    mockLog('Error', 'Download', '任务失败：设计素材包.zip（直链过期，已自动重新解析）'),
    mockLog('Information', 'Drive', '我的网盘目录加载完成：根目录共 6 项'),
  ];
  let mockSettings = { downloadSubdir: '', downloadSubdirDisplay: '',
    maxBytesPerSecond: 0, maxConcurrentTasks: 3,
    defaultChunkCount: 0, globalConcurrency: 0, quarkConcurrency: 512,
    ucConcurrency: 256, aliyunConcurrency: 64, xunleiConcurrency: 16,
    c139Concurrency: 64, pan115Concurrency: 2048, tianyiConcurrency: 32, pikpakConcurrency: 64,
    proxyMode: 'none', proxyHost: '', proxyPort: 0, proxyUsername: '',
    hasProxyPassword: false, autoResume: false,
    completionNotify: 'island', historyLimit: 200, verifyHashOnComplete: true };
  api = async (path, opts = {}) => {
    await new Promise(r => setTimeout(r, 200));
    if (path === 'status') return {
      version: '0.0.14', opensslAvailable: true, opensslVersion: 'OpenSSL 3.5.5',
      viaGateway: true, webPasswordConfigured: false, standaloneNoPasswordWarning: false,
      recommendedGlobalConcurrency: 512, runningTasks: 1, accounts: 2, downloadRoot: '/downloads',
      pans: [
        { name: '夸克网盘', capabilities: ['免转存', '扫码登录'] },
        { name: 'UC 网盘', capabilities: ['免转存'] },
        { name: '阿里云盘', capabilities: [] },
        { name: '迅雷云盘', capabilities: [] },
        { name: '移动云盘', capabilities: [] },
        { name: '115网盘', capabilities: [] },
        { name: '天翼云盘', capabilities: [] },
        { name: 'PikPak', capabilities: [] },
      ],
    };
    if (path === 'update/check') return {
      ok: true, currentVersion: '0.0.14', latestVersion: '0.0.14', hasUpdate: false,
      releaseUrl: 'https://github.com/rrall1985/GeZi-downloader-fnos/releases',
      message: '已是最新版本 v0.0.14（演示模式）',
    };
    if (path === 'accounts') return mockAccounts;
    if (path === 'tasks') return mockTasks;
    if (path === 'settings') {
      if (opts.method === 'PUT') {
        const b = JSON.parse(opts.body);
        // 演示：把回填的显示路径/存储格式归一化回存储值 + 显示值
        try {
          const { root, rel } = mockRootOf('', b.downloadSubdir || '');
          b.downloadSubdir = mockStoredPath(root, rel);
          b.downloadSubdirDisplay = b.downloadSubdir
            ? root.displayPath + (rel ? '/' + rel : '') : '';
        } catch { b.downloadSubdirDisplay = b.downloadSubdir || ''; }
        mockSettings = { ...mockSettings, ...b };
      }
      return { ...mockSettings };
    }
    if (path.startsWith('settings/browse')) {
      const q = new URLSearchParams(path.slice(path.indexOf('?') + 1));
      return mockBrowse(q.get('root') || '', q.get('path') || '',
        q.get('strict') === '1', q.get('current') || '');
    }
    if (path === 'settings/mkdir') {
      const b = opts.body ? JSON.parse(opts.body) : {};
      const { root, rel: parent } = mockRootOf(b.root || '', b.path || '');
      const tree = mockDirTrees[root.id];
      const name = (b.name || '').trim();
      if (!name || /[/\\]/.test(name) || name === '.' || name === '..')
        throw new Error('文件夹名称不合法');
      if (!(parent in tree)) throw new Error('父目录不存在：' + parent);
      if (tree[parent].includes(name))
        throw new Error('已存在同名的文件或文件夹：' + name);
      tree[parent].push(name);
      const child = parent ? parent + '/' + name : name;
      tree[child] = [];
      return { ok: true, name, path: child, parent,
        displayPath: root.displayPath + '/' + child,
        rootId: root.id, root, roots: mockRoots,
        hasAuthorizedRoots: true, authorizedHint: '',
        storedPath: mockStoredPath(root, child) };
    }
    if (path === 'share/parse') return mockParse();
    if (path === 'download') { island('演示模式：任务已模拟创建', 'success'); return [{}]; }
    const body = opts.body ? JSON.parse(opts.body) : {};
    if (path === 'drive/list') {
      let entries = (mockDriveTree[body.parentId || ''] || []).map(mockDriveEntry);
      if (body.keyword) entries = entries.filter(e => e.name.includes(body.keyword));
      const acc = mockAccounts.find(a => a.id === body.accountId) || mockAccounts[0];
      return {
        accountId: acc.id, kind: acc.kind, kindName: acc.kindName,
        parentId: body.parentId || '', total: entries.length,
        truncated: false, entries,
      };
    }
    if (path === 'drive/expand')
      return { entries: mockExpand(body.entries), truncated: false, truncateReason: '', errors: [] };
    if (path === 'drive/download')
      return (body.files || []).map(f => ({ id: 'demo-' + f.fid, name: f.name }));
    if (path === 'links') {
      const items = (body.files || []).map((f, i) => ({
        fid: f.fid, name: f.name, size: f.size, relativePath: f.relativePath || f.name,
        url: 'https://cdn-demo.example.com/dl/' + encodeURIComponent(f.name)
          + '?token=demo' + i + '&expires=1893456000',
        error: null,
      }));
      return {
        items, okCount: items.length, failCount: 0,
        expiresHint: '直链通常数小时内有效，过期后请重新获取；请勿公开分享直链。',
      };
    }
    if (path === 'share/split') return mockSplit(body.text);
    if (path === 'share/parse-batch') {
      const split = mockSplit(body.text);
      const results = split.items.map((s, i) => i === 2
        ? { index: i, kind: s.kind, kindName: s.kindName, shareId: s.shareId,
            ok: false, error: '分享已失效或提取码不正确', accountId: '', share: null,
            entries: [], truncated: false, truncateReason: '', errors: [] }
        : { index: i, kind: s.kind, kindName: s.kindName, shareId: s.shareId,
            ok: true, error: null, accountId: 'a1',
            share: { kind: s.kind, kindName: s.kindName, shareId: s.shareId, passcode: '', startFid: '', rawUrl: '' },
            entries: [
              { fid: 'g' + i + '-dir', name: '合集文件夹', size: 0, isDir: true, relativePath: '合集文件夹', depth: 0 },
              ...mockFiles('g' + i + '-').slice(0, 3).map(e => ({
                ...e, relativePath: '合集文件夹/' + e.name, depth: 1,
              })),
            ],
            truncated: false, truncateReason: '', errors: [] });
      const ok = results.filter(r => r.ok);
      return {
        results, okCount: ok.length, failCount: results.length - ok.length,
        totalFiles: ok.reduce((n, r) => n + r.entries.filter(e => !e.isDir).length, 0),
      };
    }
    if (path.startsWith('logs?')) {
      const q = new URLSearchParams(path.slice('logs?'.length));
      const after = Number(q.get('after') || 0);
      const level = q.get('level') || '';
      if (after > 0 && after >= mockLogSeq)
        mockLogs.push(mockLog('Information', 'Heartbeat', '服务运行正常，1 个任务下载中'));
      const entries = mockLogs.filter(e =>
        e.seq > after && (!level || e.level === level));
      return { entries, lastSeq: mockLogSeq, total: mockLogs.length };
    }
    if (path === 'logs/clear') { mockLogs = []; return {}; }
    if (path === 'qr/start') {
      const kind = body.kind || 'Quark';
      return { ok: true, kind, token: 'demo-' + kind,
        qrUrl: 'https://example.com/demo-qr/' + kind };
    }
    if (path === 'qr/poll') {
      const n = (mockQrPolls[body.token] = (mockQrPolls[body.token] || 0) + 1);
      if (n === 1) return { ok: true, stage: 'WaitingScan' };
      if (n === 2) return { ok: true, stage: 'ScannedWaitConfirm' };
      return { ok: true, loggedIn: true, stage: 'LoggedIn', message: '演示模式：扫码登录成功' };
    }
    if (path === 'login/xunlei/sms/send') {
      // 演示：13800000000 触发安全验证引导向导预览
      if (body.mobile === '13800000000')
        return { ok: false, verificationRequired: true, error: '迅雷要求安全验证（演示）' };
      return { ok: true, sessionId: 'demo-sms', message: '验证码已发送（演示模式，任意验证码可登录）' };
    }
    if (path === 'login/xunlei/sms/verify' || path === 'login/xunlei/password')
      return { ok: true, loggedIn: true, message: '演示模式：迅雷登录成功' };
    if (path === 'login/pikpak/password')
      return { ok: true, loggedIn: true, message: '演示模式：PikPak 登录成功' };
    const mockTaskAct = (t, act) => {
      if (!t) return false;
      if (act === 'pause' && ['downloading', 'queued'].includes(t.status)) {
        t.status = 'paused'; t.speed = 0; t.phase = '已暂停 · 可继续';
      } else if ((act === 'resume' || act === 'retry')
          && ['paused', 'pending', 'error', 'cancelled'].includes(t.status)) {
        t.status = 'downloading'; t.speed = 8388608; t.error = '';
        t.phase = '演示：已继续下载';
      } else if (act === 'cancel'
          && ['downloading', 'queued', 'paused', 'pending'].includes(t.status)) {
        t.status = 'cancelled'; t.speed = 0; t.phase = '已取消（演示）';
      } else if (act === 'delete') {
        mockTasks.splice(mockTasks.indexOf(t), 1);
      } else return false;
      return true;
    };
    if (path === 'tasks/batch') {
      const ids = Array.isArray(body.ids) ? body.ids : [];
      let ok = 0;
      ids.forEach(id => { if (mockTaskAct(mockTasks.find(t => t.id === id), body.action)) ok++; });
      return { ok: true, action: body.action, total: ids.length, succeeded: ok, failed: ids.length - ok };
    }
    if (path === 'tasks/retry-failed') {
      const failed = mockTasks.filter(t => t.status === 'error');
      failed.forEach(t => mockTaskAct(t, 'retry'));
      return { ok: true, total: failed.length, succeeded: failed.length, failed: 0 };
    }
    if (path === 'settings/import') {
      if (!body.password) throw new Error('请输入备份口令');
      if (!body.content) throw new Error('备份文件为空');
      return { ok: true, mode: body.mergeStrategy || 'skip',
        message: '演示模式：备份已导入（' + (body.mergeStrategy === 'overwrite' ? '覆盖' : '跳过') + '已有）',
        accounts: 2, settings: true };
    }
    const taskActMatch = path.match(/^tasks\/([^/]+)\/(pause|resume|cancel)$/);
    if (taskActMatch) {
      const t = mockTasks.find(x => x.id === decodeURIComponent(taskActMatch[1]));
      if (!t) throw new Error('任务不存在');
      mockTaskAct(t, taskActMatch[2]);
      return { ok: true };
    }
    if (path.startsWith('tasks/') && opts.method === 'DELETE') {
      const id = decodeURIComponent(path.slice('tasks/'.length));
      const i = mockTasks.findIndex(x => x.id === id);
      if (i >= 0) mockTasks.splice(i, 1);
      return { ok: true };
    }
    if (path === 'accounts' && opts.method === 'POST') {
      mockAccounts.push({ id: 'demo-' + Date.now(), kind: body.kind,
        kindName: PAN_NAME[body.kind], label: body.label || PAN_NAME[body.kind],
        hasCredential: true });
      return { ok: true, warning: '' };
    }
    if (path.startsWith('accounts/') && opts.method === 'DELETE') {
      const id = decodeURIComponent(path.slice('accounts/'.length));
      const i = mockAccounts.findIndex(a => a.id === id);
      if (i >= 0) mockAccounts.splice(i, 1);
      return { ok: true };
    }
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
function switchView(name) {
  $$('.nav-item').forEach(b => b.classList.toggle('active', b.dataset.view === name));
  $$('.view').forEach(v => v.classList.add('hidden'));
  $('view-' + name).classList.remove('hidden');
  if (name === 'tasks') loadTasks();
  if (name === 'accounts') refreshAccountsView();
  if (name === 'settings') loadSettings();
}
$$('.nav-item').forEach(btn => btn.onclick = () => switchView(btn.dataset.view));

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
    const banner = $('securityBanner');
    if (s.standaloneNoPasswordWarning) {
      banner.textContent = '⚠ 当前为独立端口访问且未设置 Web 访问密码，'
        + '能直连此端口的人无需鉴权即可操作。请在飞牛应用设置中设置密码，'
        + '或改从飞牛桌面入口打开（由统一网关校验登录态）。';
      banner.classList.remove('hidden');
    } else {
      banner.classList.add('hidden');
    }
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
  // 八网盘列（原版登录页四列两行平铺 + 竖线分隔）
  $('panColumns').innerHTML = Object.keys(PAN_NAME).map(kind => {
    const mine = accounts.filter(a => a.kind === kind);
    const status = mine.length
      ? mine.map(a => `<div class="pan-col-status"><span class="${a.hasCredential ? 'ok' : 'miss'}">${a.hasCredential ? '已登录' : '凭据缺失'}</span> · ${esc(a.label || '未命名')}</div>`).join('')
      : '<div class="pan-col-status">未登录</div>';
    const loginBtn = kind === 'Xunlei'
      ? '<button class="btn secondary sm pan-col-login" data-login="Xunlei">短信 / 密码登录</button>'
      : kind === 'PikPak'
        ? '<button class="btn secondary sm pan-col-login" data-paste="PikPak">账号密码 / 粘贴登录</button>'
        : (kind === 'C139' || kind === 'Pan115' || kind === 'Tianyi')
          ? `<button class="btn secondary sm pan-col-login" data-paste="${kind}">粘贴 Cookie 登录</button>`
          : `<button class="btn secondary sm pan-col-login" data-qr="${kind}">扫码登录</button>`;
    return `<div class="pan-col"><div class="pan-col-name">${PAN_NAME[kind]}</div>${status}${loginBtn}</div>`;
  }).join('');
  $('panColumns').querySelectorAll('button[data-qr]').forEach(b =>
    b.onclick = () => startQrLogin(b.dataset.qr));
  $('panColumns').querySelectorAll('button[data-login]').forEach(b =>
    b.onclick = openXunleiLogin);
  $('panColumns').querySelectorAll('button[data-paste]').forEach(b =>
    b.onclick = () => {
      $('accountForm').classList.remove('hidden');
      $('accKind').value = b.dataset.paste;
      renderCredFields();
      $('accountForm').scrollIntoView({ behavior: 'smooth', block: 'center' });
    });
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
  // 我的网盘账号选择（默认第一个，切换重载；账号被删时回退到第一个）
  const dsel = $('driveAccount');
  dsel.innerHTML = accounts.map(a =>
    `<option value="${esc(a.id)}">${esc(a.kindName || PAN_NAME[a.kind] || a.kind)} · ${esc(a.label)}</option>`).join('');
  if (!accounts.length) {
    dsel.innerHTML = '<option value="">—— 请先添加账号 ——</option>';
    driveAccountId = '';
    driveLoaded = false;
    renderDriveEmpty();
  } else if (accounts.some(a => a.id === driveAccountId)) {
    dsel.value = driveAccountId;
  } else {
    driveAccountId = accounts[0].id;
    dsel.value = driveAccountId;
    drivePath = [{ fid: '', name: '根目录' }];
    driveKeyword = '';
    $('driveSearch').value = '';
    driveLoaded = false;
    if (!$('drivePanel').classList.contains('hidden')) loadDrive();
    else renderDriveBreadcrumb();
  }
}

function renderCredFields() {
  const kind = $('accKind').value;
  const defs = CRED_FIELDS[kind] || [];
  $('credFields').innerHTML = defs.map(([key, label, type]) => `
    <div class="field">
      <label for="f_${key}">${esc(label)}</label>
      ${type === 'textarea'
        ? `<textarea id="f_${key}" data-key="${key}" rows="3" autocomplete="off" class="input" placeholder="在此粘贴整串 Cookie"></textarea>`
        : `<input id="f_${key}" data-key="${key}" type="${type || 'text'}" autocomplete="off" class="input">`}
    </div>`).join('');
  $('credHint').textContent = CRED_HINT[kind] || '';
  // 粘贴自动识别提示：夸克/UC 检查 __pus/__puus，迅雷从 Cookie 串提取字段
  const cookieInput = $('f_quarkCookie') || $('f_ucCookie');
  if (cookieInput) cookieInput.oninput = () => {
    const v = cookieInput.value;
    if (!v.trim()) { $('credHint').textContent = CRED_HINT[kind]; return; }
    const hasPus = /__pus\s*=\s*[^;\s]+/.test(v);
    const hasPuus = /__puus\s*=\s*[^;\s]+/.test(v);
    $('credHint').textContent = hasPus && hasPuus
      ? '已识别完整 Cookie（__pus 与 __puus 齐全）。'
      : !hasPuus
        ? '未识别到 __puus（当前登录态），保存后可能无法使用；建议改用扫码登录。'
        : '缺少 __pus（长效凭证），登录态数小时后会失效；建议复制完整 Cookie 或改用扫码登录。';
  };
  const panInput = $('f_panToken');
  if (panInput) panInput.oninput = () => {
    const parsed = parseXunleiPaste(panInput.value);
    if (!panInput.value.trim()) { $('credHint').textContent = CRED_HINT.Xunlei; return; }
    if (parsed.panToken) {
      if (parsed.deviceId && $('f_deviceId') && !$('f_deviceId').value)
        $('f_deviceId').value = parsed.deviceId;
      if (parsed.captchaToken && $('f_captchaToken') && !$('f_captchaToken').value)
        $('f_captchaToken').value = parsed.captchaToken;
      $('credHint').textContent = '已识别 pan_token'
        + (parsed.deviceId ? ' 与 deviceid' : '（未识别到 deviceid，保存后可能需重新登录）') + '。';
    } else {
      $('credHint').textContent = '未识别到 pan_token，请粘贴登录后的完整 Cookie 串或 Authorization 头。';
    }
  };
  // 新四家粘贴识别提示（与后端各家 LoginPaste 同判据，只提示不改值，
  // 保存时后端再规范化一遍）
  const pasteChecks = {
    Pan115: ['f_pan115Cookie', v => {
      const has = k => new RegExp(k + '\\s*=\\s*[^;\\s]+', 'i').test(v);
      return has('UID') && has('CID') && has('SEID')
        ? '已识别 115 登录 Cookie（UID/CID/SEID 齐全）。'
        : '未识别全 UID/CID/SEID，请确认复制的是 115.com 登录后的整串 Cookie。';
    }],
    Tianyi: ['f_tianyiCookie', v =>
      /COOKIE_LOGIN_USER\s*=\s*[^;\s]+/.test(v) || /LOGIN_USER\s*=\s*[^;\s]+/.test(v)
        ? '已识别天翼登录 Cookie（含 COOKIE_LOGIN_USER）。注意 Cookie 绑定登录 IP，须与 NAS 同出口。'
        : '未识别到 COOKIE_LOGIN_USER，请确认复制的是 cloud.189.cn 登录后的整串 Cookie。'],
    C139: ['f_c139Cookie', v =>
      /authorization\s*=\s*[^;\s]+/i.test(v) || /auth_token\s*=\s*[^;\s]+/i.test(v)
        ? '已识别移动云盘登录 Cookie（含 authorization）。'
        : '未识别到 authorization，请确认复制的是 yun.139.com 登录后的整串 Cookie。'],
    PikPak: ['f_pikpakRefreshToken', v =>
      v.trim().length >= 16
        ? '已填写 refresh_token，保存时自动识别（网页令牌/打包串均可）。'
        : 'refresh_token 太短，请确认复制完整；或改用上方账号密码登录。'],
  };
  const pc = pasteChecks[kind];
  if (pc && $(pc[0])) $(pc[0]).oninput = () => {
    const v = $(pc[0]).value;
    $('credHint').textContent = v.trim() ? pc[1](v) : CRED_HINT[kind];
  };
}

/* 迅雷粘贴识别（与后端 LoginPasteParser 同规则） */
function parseXunleiPaste(text) {
  const s = String(text || '');
  const grab = (re) => { const m = s.match(re); return m ? m[1].trim() : ''; };
  let panToken = grab(/pan_token\s*=\s*([^;\s"']+)/i)
    || grab(/Bearer\s+([A-Za-z0-9_\-\.]+)/i);
  if (!panToken) {
    const jwt = s.match(/eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+/);
    if (jwt && !/[=;]/.test(s)) panToken = jwt[0];
  }
  return {
    panToken,
    deviceId: grab(/(?:deviceid|device_id)\s*=\s*([^;\s"']+)/i),
    captchaToken: grab(/(?:x-captcha-token|captcha_token)\s*[:=]\s*([^;\s"']+)/i),
  };
}
$('accKind').onchange = renderCredFields;
$('addAccountBtn').onclick = () => {
  $('accountForm').classList.toggle('hidden');
  renderCredFields();
};
$('cancelAccountBtn').onclick = () => $('accountForm').classList.add('hidden');
$('saveAccountBtn').onclick = async () => {
  const body = { kind: $('accKind').value, label: $('accLabel').value };
  $('credFields').querySelectorAll('[data-key]').forEach(i => body[i.dataset.key] = i.value.trim());
  try {
    // PikPak 填了账号+密码走账密登录端点（密码不落盘）；
    // 只填 refresh_token 走普通保存（后端粘贴识别）。
    if (body.kind === 'PikPak' && body.pikpakAccount && body.pikpakPassword) {
      const res = await post('login/pikpak/password',
        { account: body.pikpakAccount, password: body.pikpakPassword });
      if ($('f_pikpakPassword')) $('f_pikpakPassword').value = '';
      if (!res || res.ok === false) {
        island((res && res.error) || 'PikPak 登录失败', 'error');
        return;
      }
      $('accountForm').classList.add('hidden');
      $('accLabel').value = '';
      $('credFields').querySelectorAll('[data-key]').forEach(i => i.value = '');
      island(res.message || 'PikPak 登录成功', 'success');
      await refreshAll();
      return;
    }
    delete body.pikpakAccount;
    delete body.pikpakPassword;
    const saved = await post('accounts', body);
    if (saved && saved.warning) island(saved.warning, 'error');
    $('accountForm').classList.add('hidden');
    $('accLabel').value = '';
    $('credFields').querySelectorAll('[data-key]').forEach(i => i.value = '');
    island('账号已保存（凭据加密存储）', 'success');
    await refreshAll();
  } catch (e) { island(e.message, 'error'); }
};

/* ── 解析 ── */
async function parseShare() {
  // 上游 v2.5.0 百度链接明确提示（本版支持八家网盘）
  if (/pan\.baidu\.com/i.test($('shareText').value)) {
    island('暂不支持百度网盘，目前支持夸克 / UC / 阿里云盘 / 迅雷云盘 / 移动云盘 / 115网盘 / 天翼云盘 / PikPak', 'error');
    return;
  }
  if (!accounts.length) { island('请先在「登录」页添加账号', 'error'); return; }
  const btn = $('parseBtn');
  btn.disabled = true;
  try {
    const res = await post('share/parse', {
      text: $('shareText').value.trim(),
      passcode: $('passcode').value.trim(),
      accountId: $('parseAccount').value,
    });
    shareMode = 'single';
    batchGroups = null;
    parseAccountId = $('parseAccount').value;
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
    $('selectAll').checked = true;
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

/* ── 性能模式（三档 + 自动，持久化；分享页与我的网盘共享同一状态） ── */
let chunkCount = localStorage.getItem('gezi-chunk') ?? '';
function chunkVal() { return chunkCount ? Number(chunkCount) : null; }
$$('#speedMode .seg-item, #driveSpeedMode .seg-item').forEach(b => {
  b.classList.toggle('active', b.dataset.chunk === chunkCount);
  b.onclick = () => {
    chunkCount = b.dataset.chunk;
    localStorage.setItem('gezi-chunk', chunkCount);
    $$('#speedMode .seg-item, #driveSpeedMode .seg-item')
      .forEach(x => x.classList.toggle('active', x.dataset.chunk === chunkCount));
  };
});
/* 保存到：两个面板的输入框互相同步 */
$('destDir').addEventListener('input', e => { $('driveDestDir').value = e.target.value; });
$('driveDestDir').addEventListener('input', e => { $('destDir').value = e.target.value; });

/* ── 下载 ── */
/* 分享页当前勾选：单链接返回 [{share, accountId, files}] 一组，
   批量返回按分享分组的多组（各自 share + accountId 分别调 api/download） */
function pickedShareGroups() {
  const boxes = [...$('fileList').querySelectorAll('input[type=checkbox][data-i]:checked')];
  if (shareMode === 'batch' && batchGroups) {
    const byGroup = new Map();
    for (const c of boxes) {
      const g = batchGroups[Number(c.dataset.g)];
      if (!g || !g.ok) continue;
      if (!byGroup.has(g)) byGroup.set(g, []);
      byGroup.get(g).push(g.entries[Number(c.dataset.i)]);
    }
    return [...byGroup.entries()].map(([g, files]) => ({
      share: g.share, accountId: g.accountId || $('parseAccount').value, files,
    }));
  }
  return [{
    share: currentShare,
    accountId: parseAccountId || $('parseAccount').value,
    files: boxes.map(c => currentEntries[Number(c.dataset.i)]),
  }];
}
async function startDownload() {
  const groups = pickedShareGroups().filter(g => g.files.length);
  const total = groups.reduce((n, g) => n + g.files.length, 0);
  if (!total) return island('请先勾选文件', 'error');
  if (shareMode === 'single' && !currentShare)
    return island('请先解析分享链接', 'error');
  const btn = $('startDownloadBtn');
  btn.disabled = true;
  let created = 0;
  const failures = [];
  try {
    for (const g of groups) {
      try {
        const jobs = await post('download', {
          accountId: g.accountId,
          share: g.share,
          files: g.files,
          destDir: $('destDir').value.trim(),
          chunkCount: chunkVal(),
        });
        created += Array.isArray(jobs) ? jobs.length : g.files.length;
      } catch (e) { failures.push(e.message); }
    }
    if (created && !failures.length)
      island(`已创建 ${created} 个下载任务`, 'success');
    else if (created)
      island(`已创建 ${created} 个任务，${failures.length} 组失败：${failures[0]}`, 'error');
    else
      island(failures[0] || '创建任务失败', 'error');
    if (created) await loadTasks();
  } finally { btn.disabled = false; }
}
$('startDownloadBtn').onclick = startDownload;
$('downloadAllBtn').onclick = () => {
  $('fileList').querySelectorAll('input[type=checkbox]')
    .forEach(c => c.checked = true);
  $('selectAll').checked = true;
  startDownload();
};
function setMode(mode) {
  $$('#modeSeg .seg-item').forEach(x => x.classList.toggle('active', x.dataset.mode === mode));
  $('sharePanel').classList.toggle('hidden', mode !== 'share');
  $('drivePanel').classList.toggle('hidden', mode !== 'drive');
  if (mode === 'drive') ensureDriveLoaded();
}
$$('#modeSeg .seg-item').forEach(b => b.onclick = () => setMode(b.dataset.mode));

/* ── 任务 ── */
let taskFilter = 'all';
let lastTasks = [];
let taskSearchQuery = '';
const selectedTaskIds = new Set();
$$('#taskFilter .seg-item').forEach(b => b.onclick = () => {
  taskFilter = b.dataset.filter;
  $$('#taskFilter .seg-item').forEach(x => x.classList.toggle('active', x === b));
  renderTasks(lastTasks);
});
$('taskSearch').addEventListener('input', (e) => {
  taskSearchQuery = e.target.value.trim().toLowerCase();
  $('taskSearchClear').classList.toggle('hidden', !taskSearchQuery);
  renderTasks(lastTasks);
});
$('taskSearch').addEventListener('keydown', (e) => {
  if (e.key === 'Escape') { e.target.value = ''; e.target.dispatchEvent(new Event('input')); }
});
$('taskSearchClear').onclick = () => {
  $('taskSearch').value = '';
  $('taskSearch').dispatchEvent(new Event('input'));
  $('taskSearch').focus();
};
async function loadTasks() {
  let tasks;
  try { tasks = await api('tasks'); } catch { return; }
  const running = tasks.filter(t => t.status === 'downloading' || t.status === 'queued').length;
  const pending = tasks.filter(t => t.status === 'pending' || t.status === 'paused');
  const failed = tasks.filter(t => t.status === 'error');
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
  $('retryFailedBtn').classList.toggle('hidden', !failed.length);
  $('failedCount').textContent = failed.length;
  lastTasks = tasks;
  // 清掉已不存在任务的勾选（被删/清空历史后批量栏不残留幽灵选择）
  const alive = new Set(tasks.map(t => t.id));
  [...selectedTaskIds].forEach(id => { if (!alive.has(id)) selectedTaskIds.delete(id); });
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
function taskMatchesSearch(t) {
  if (!taskSearchQuery) return true;
  const hay = [t.name, t.fullPath, t.dirPath, t.error, STATE_TEXT[t.status]]
    .filter(Boolean).join(' ').toLowerCase();
  return taskSearchQuery.split(/\s+/).every(w => hay.includes(w));
}
function visibleTasks() {
  return lastTasks.filter(t => taskMatchesFilter(t) && taskMatchesSearch(t));
}
function updateBatchBar() {
  const n = selectedTaskIds.size;
  $('taskBatchBar').classList.toggle('hidden', !n);
  $('taskBatchCount').textContent = `已选 ${n} 个任务`;
  const vis = visibleTasks();
  const visSelected = vis.filter(t => selectedTaskIds.has(t.id)).length;
  const all = $('taskSelectAll');
  all.checked = vis.length > 0 && visSelected === vis.length;
  all.indeterminate = visSelected > 0 && visSelected < vis.length;
}
$('taskSelectAll').onchange = (e) => {
  visibleTasks().forEach(t =>
    e.target.checked ? selectedTaskIds.add(t.id) : selectedTaskIds.delete(t.id));
  renderTasks(lastTasks);
};
$('taskBatchClear').onclick = () => { selectedTaskIds.clear(); renderTasks(lastTasks); };

/* 单任务动作（行内按钮 / 右键菜单 / 批量兜底共用） */
async function taskAction(act, id) {
  if (act === 'delete')
    return api('tasks/' + encodeURIComponent(id), { method: 'DELETE' });
  // retry 在单任务 API 上等价于 resume（失败任务继续下载即重试）
  const single = act === 'retry' ? 'resume' : act;
  return post(`tasks/${encodeURIComponent(id)}/${single}`);
}
const BATCH_ACT_LABEL = { pause: '暂停', resume: '继续', retry: '重试', delete: '删除' };
/* 批量动作：优先新 API api/tasks/batch；后端未就绪（404/405/501）时
   逐个走已有单任务 API 兜底，单个失败不中断其余 */
async function batchTaskAction(action, ids) {
  if (!ids.length) return;
  if (action === 'delete'
      && !confirm(`删除选中的 ${ids.length} 条任务记录？已下载文件不会被删除。`)) return;
  const label = BATCH_ACT_LABEL[action] || action;
  try {
    const r = await post('tasks/batch', { action, ids });
    const okN = r?.succeeded ?? r?.ok ?? r?.count ?? ids.length;
    const failN = r?.failed ?? Math.max(0, ids.length - okN);
    island(failN ? `批量${label}：${okN} 个成功，${failN} 个失败`
                 : `已批量${label} ${okN} 个任务`, failN ? 'error' : 'success');
  } catch (e) {
    if (![404, 405, 501].includes(e.status)) { island(e.message, 'error'); return; }
    let okN = 0; const failures = [];
    for (const id of ids) {
      try { await taskAction(action, id); okN++; }
      catch (err) { failures.push(err.message); }
    }
    island(failures.length
      ? `批量${label}：${okN} 个成功，${failures.length} 个失败（${failures[0]}）`
      : `已批量${label} ${okN} 个任务`, failures.length ? 'error' : 'success');
  }
  if (action === 'delete') ids.forEach(id => selectedTaskIds.delete(id));
  await loadTasks();
}
$$('#taskBatchBar [data-batch-act]').forEach(b => b.onclick = () =>
  batchTaskAction(b.dataset.batchAct, [...selectedTaskIds]));
/* 失败一键重试全部：优先 api/tasks/retry-failed，未就绪时对失败任务批量 retry */
$('retryFailedBtn').onclick = async () => {
  const failedIds = lastTasks.filter(t => t.status === 'error').map(t => t.id);
  if (!failedIds.length) return island('没有失败任务', 'info');
  try {
    const r = await post('tasks/retry-failed');
    const n = r?.succeeded ?? r?.started ?? r?.count ?? failedIds.length;
    island(`已重试 ${n} 个失败任务`, 'success');
    await loadTasks();
  } catch (e) {
    if ([404, 405, 501].includes(e.status)) await batchTaskAction('retry', failedIds);
    else island(e.message, 'error');
  }
};

function renderTasks(all) {
  const tasks = all.filter(t => taskMatchesFilter(t) && taskMatchesSearch(t));
  const box = $('taskList');
  updateBatchBar();
  if (!tasks.length) {
    const filterEmpty = {
      active: ['暂无进行中的任务', '下载中 / 排队 / 已暂停的任务会出现在这里'],
      failed: ['暂无失败或跳过的任务', '失败的任务会出现在这里，可一键重试'],
      completed: ['暂无已完成的任务', '下载完成的任务会出现在这里'],
    }[taskFilter] || ['没有符合筛选的任务', '切换上方筛选可查看其他任务'];
    box.innerHTML = all.length
      ? `<div class="empty"><div class="empty-title">${taskSearchQuery ? '没有符合筛选的任务' : filterEmpty[0]}</div>`
        + `<div class="empty-sub">${taskSearchQuery
          ? `搜索「${esc(taskSearchQuery)}」无结果，可清除搜索或切换筛选`
          : filterEmpty[1]}</div>`
        + '</div>'
      : '<div class="empty"><div class="empty-title">暂无下载任务</div>'
        + '<div class="empty-sub">在「下载」页解析链接并选择文件后，任务会出现在这里</div></div>';
    return;
  }
  box.innerHTML = tasks.map(t => {
    const cls = t.status === 'completed' ? 'done' : t.status === 'error' ? 'err' : '';
    const selected = selectedTaskIds.has(t.id);
    const fileActions = (t.fullPath
      ? `<button class="btn ghost" data-file-act="path" data-id="${esc(t.id)}">路径</button>` : '')
      + (t.status === 'completed' && t.previewable && t.fileExists
      ? `<button class="btn ghost" data-file-act="preview" data-id="${esc(t.id)}">预览</button>` : '');
    const actions = fileActions + (t.status === 'downloading' || t.status === 'queued'
      ? `<button class="btn ghost" data-act="pause" data-id="${esc(t.id)}">暂停</button>
         <button class="btn danger" data-act="cancel" data-id="${esc(t.id)}">取消</button>`
      : t.status === 'paused' || t.status === 'pending'
      ? `<button class="btn ghost" data-act="resume" data-id="${esc(t.id)}">继续下载</button>
         <button class="btn danger" data-act="cancel" data-id="${esc(t.id)}">取消</button>
         <button class="btn danger" data-act="delete" data-id="${esc(t.id)}">删除</button>`
      : t.status === 'error'
      ? `<button class="btn ghost" data-act="retry" data-id="${esc(t.id)}">重试</button>
         <button class="btn danger" data-act="delete" data-id="${esc(t.id)}">删除</button>`
      : `<button class="btn danger" data-act="delete" data-id="${esc(t.id)}">删除</button>`);
    return `<div class="task-item${selected ? ' selected' : ''}" data-task-id="${esc(t.id)}" title="右键查看更多操作">
      <div class="task-row">
        <input type="checkbox" class="task-check" data-check-id="${esc(t.id)}" ${selected ? 'checked' : ''} title="勾选后可批量操作">
        <span class="tname" title="${esc(t.name)}">${esc(t.name)}</span>
        <span class="tsize">${fmtSize(t.downloaded)} / ${fmtSize(t.size)} · ${fmtSpeed(t.speed)}</span>
        <span class="state ${esc(t.status)}">${esc(STATE_TEXT[t.status] || t.status)}</span>
        <span class="task-actions">${actions}</span>
      </div>
      <div class="progress-row">
        <div class="progress ${cls}"><div style="width:${Math.min(100, t.percent || 0).toFixed(1)}%"></div></div>
        <span class="percent">${(t.percent || 0).toFixed(1)}%</span>
      </div>
      ${t.error ? `<div class="task-hint err">${esc(t.error)}</div>` : ''}
      ${t.phase ? `<div class="task-hint">${esc(t.phase)}</div>` : ''}
      ${t.status === 'completed' && t.fullPath
        ? `<div class="task-path" title="NAS 完整路径">${esc(t.fullPath)}</div>` : ''}
    </div>`;
  }).join('');
  box.querySelectorAll('input[data-check-id]').forEach(c => c.onchange = () => {
    c.checked ? selectedTaskIds.add(c.dataset.checkId)
              : selectedTaskIds.delete(c.dataset.checkId);
    c.closest('.task-item')?.classList.toggle('selected', c.checked);
    updateBatchBar();
  });
  box.querySelectorAll('button[data-file-act]').forEach(b => b.onclick = () => {
    const task = lastTasks.find(x => x.id === b.dataset.id);
    if (!task) return;
    if (b.dataset.fileAct === 'path') openPathModal(task);
    else if (b.dataset.fileAct === 'preview') openPreview(task);
  });
  box.querySelectorAll('button[data-act]').forEach(b => b.onclick = async () => {
    try {
      if (b.dataset.act === 'delete'
          && !confirm('删除这条任务记录？已下载文件不会被删除。')) return;
      await taskAction(b.dataset.act, b.dataset.id);
      await loadTasks();
    } catch (e) { island(e.message, 'error'); }
  });
}
$('refreshTasksBtn').onclick = loadTasks;

/* ── 任务右键菜单 ── */
function closeTaskCtxMenu() { $('taskCtxMenu').classList.add('hidden'); }
function openTaskCtxMenu(task, x, y) {
  const menu = $('taskCtxMenu');
  const items = [];
  if (['downloading', 'queued'].includes(task.status))
    items.push(['pause', '暂停']);
  if (['paused', 'pending', 'cancelled'].includes(task.status))
    items.push(['resume', '继续下载']);
  if (task.status === 'error') items.push(['retry', '重试']);
  if (['downloading', 'queued', 'paused', 'pending'].includes(task.status))
    items.push(['cancel', '取消']);
  items.push(['-', '']);
  items.push(['copyPath', '复制完整路径', !task.fullPath]);
  items.push(['copyDir', '复制所在目录', !task.dirPath]);
  items.push(['path', '查看路径', !task.fullPath]);
  if (task.status === 'completed' && task.previewable && task.fileExists)
    items.push(['preview', '预览']);
  items.push(['-', '']);
  items.push(['delete', '删除记录', false, true]);
  menu.innerHTML = items.map(([act, label, disabled, danger]) => act === '-'
    ? '<div class="ctx-sep"></div>'
    : `<button type="button" role="menuitem" class="ctx-item${danger ? ' danger' : ''}"
         data-ctx-act="${act}" ${disabled ? 'disabled' : ''}>${esc(label)}</button>`).join('');
  menu.classList.remove('hidden');
  // 定位并夹在视口内
  const r = menu.getBoundingClientRect();
  menu.style.left = Math.max(4, Math.min(x, innerWidth - r.width - 8)) + 'px';
  menu.style.top = Math.max(4, Math.min(y, innerHeight - r.height - 8)) + 'px';
  menu.querySelectorAll('[data-ctx-act]').forEach(b => b.onclick = async () => {
    closeTaskCtxMenu();
    const act = b.dataset.ctxAct;
    try {
      if (act === 'copyPath') return copyText(task.fullPath || '', '完整路径');
      if (act === 'copyDir') return copyText(task.dirPath || '', '所在目录');
      if (act === 'path') return openPathModal(task);
      if (act === 'preview') return openPreview(task);
      if (act === 'delete'
          && !confirm('删除这条任务记录？已下载文件不会被删除。')) return;
      await taskAction(act, task.id);
      await loadTasks();
    } catch (e) { island(e.message, 'error'); }
  });
}
$('taskList').addEventListener('contextmenu', (e) => {
  const row = e.target.closest('.task-item[data-task-id]');
  if (!row) return;
  const task = lastTasks.find(t => t.id === row.dataset.taskId);
  if (!task) return;
  e.preventDefault();
  openTaskCtxMenu(task, e.clientX, e.clientY);
});
document.addEventListener('click', (e) => {
  if (!$('taskCtxMenu').contains(e.target)) closeTaskCtxMenu();
});
document.addEventListener('keydown', (e) => {
  if (e.key === 'Escape') closeTaskCtxMenu();
});
addEventListener('resize', closeTaskCtxMenu);
document.addEventListener('scroll', closeTaskCtxMenu, true);

/* ── 任务文件：路径复制与视频预览 ── */
let pathModalTask = null;
async function copyText(text, label) {
  try {
    await navigator.clipboard.writeText(text);
    island(label + '已复制', 'success');
  } catch {
    // 非安全上下文（http 直连）剪贴板 API 不可用时走 execCommand 兜底
    const ta = document.createElement('textarea');
    ta.value = text;
    document.body.appendChild(ta);
    ta.select();
    try { document.execCommand('copy'); island(label + '已复制', 'success'); }
    catch { island('复制失败，请长按/选中路径手动复制', 'error'); }
    ta.remove();
  }
}
function openPathModal(task) {
  pathModalTask = task;
  $('pathFull').textContent = task.fullPath || '';
  $('pathDir').textContent = task.dirPath || '';
  $('pathModal').classList.remove('hidden');
}
$('closePathBtn').onclick = () => $('pathModal').classList.add('hidden');
$('copyPathBtn').onclick = () => pathModalTask && copyText(pathModalTask.fullPath || '', '完整路径');
$('copyDirBtn').onclick = () => pathModalTask && copyText(pathModalTask.dirPath || '', '所在目录');
function openPreview(task) {
  $('previewTitle').textContent = task.name || '预览';
  const video = $('previewVideo');
  // 相对路径走网关前缀；后端 Range 流式，支持拖动进度
  video.src = 'api/tasks/' + encodeURIComponent(task.id) + '/preview';
  $('previewModal').classList.remove('hidden');
  video.play().catch(() => { /* 自动播放被拦时等用户点播放 */ });
}
function closePreview() {
  const video = $('previewVideo');
  video.pause();
  video.removeAttribute('src');
  video.load();
  $('previewModal').classList.add('hidden');
}
$('closePreviewBtn').onclick = closePreview;

/* ── 检查更新（关于页） ── */
$('checkUpdateBtn').onclick = async () => {
  const btn = $('checkUpdateBtn');
  const result = $('updateResult');
  btn.disabled = true;
  result.textContent = '正在检查…';
  try {
    const r = await api('update/check');
    if (!r.ok) {
      result.innerHTML = esc(r.message || r.error || '检查更新失败')
        + (r.releaseUrl
          ? ` <a href="${esc(r.releaseUrl)}" target="_blank" rel="noopener">手动查看发行版</a>` : '');
      return;
    }
    result.innerHTML = esc(r.message || '')
      + (r.hasUpdate && r.releaseUrl
        ? ` <a href="${esc(r.releaseUrl)}" target="_blank" rel="noopener">前往下载 v${esc(r.latestVersion)}</a>`
        : '');
    if (r.hasUpdate) island('发现新版本 v' + r.latestVersion + '，请在飞牛应用中心更新', 'success');
  } catch (e) {
    result.textContent = '检查更新失败：' + e.message;
  } finally {
    btn.disabled = false;
  }
};

$('pendingBtn').onclick = () => $('resumePendingBtn').click();

/* ── 扫码登录（夸克 / UC / 阿里云盘共用弹窗，文案按网盘切换） ── */
let qrKind = 'Quark';
let qrPolling = false;
let qrStartAt = 0;
async function startQrLogin(kind = 'Quark') {
  // onclick 与事件委托兜底可能同一次点击双触发，1 秒内同网盘只启动一次
  const now = Date.now();
  if (now - qrStartAt < 1000 && QR_LOGIN_TEXT[kind] && kind === qrKind
      && !$('qrModal').classList.contains('hidden')) return;
  qrStartAt = now;
  qrKind = QR_LOGIN_TEXT[kind] ? kind : 'Quark';
  const text = QR_LOGIN_TEXT[qrKind];
  $('qrTitle').textContent = text.title;
  $('qrModal').classList.remove('hidden');
  $('qrCanvas').innerHTML = '';
  $('qrRefreshBtn').classList.add('hidden');
  $('qrStatus').textContent = '正在获取二维码…';
  clearInterval(qrPollTimer);
  try {
    const r = await post('qr/start', { kind: qrKind });
    if (!r.ok) throw new Error(r.error || '获取二维码失败');
    const qr = qrcode(0, 'M');
    qr.addData(r.qrUrl);
    qr.make();
    $('qrCanvas').innerHTML = qr.createSvgTag({ cellSize: 5, margin: 2 });
    $('qrStatus').textContent = text.scan;
    qrPollTimer = setInterval(async () => {
      if (qrPolling) return;
      qrPolling = true;
      try {
        const p = await post('qr/poll', { token: r.token, kind: qrKind });
        if (p.loggedIn) {
          clearInterval(qrPollTimer);
          $('qrModal').classList.add('hidden');
          island(p.message || (PAN_NAME[qrKind] + '扫码登录成功'), 'success');
          await refreshAll();
        } else if (p.stage === 'Expired') {
          clearInterval(qrPollTimer);
          $('qrStatus').textContent = p.error || '二维码已过期，请重新获取';
          $('qrRefreshBtn').classList.remove('hidden');
        } else if (p.stage === 'ScannedWaitConfirm') {
          $('qrStatus').textContent = '已扫码，请在手机上点确认…';
        } else if (p.error) {
          clearInterval(qrPollTimer);
          $('qrStatus').textContent = p.error;
          $('qrRefreshBtn').classList.remove('hidden');
        }
      } catch (e) {
        clearInterval(qrPollTimer);
        $('qrStatus').textContent = e.message;
        $('qrRefreshBtn').classList.remove('hidden');
      } finally {
        qrPolling = false;
      }
    }, 2500);
  } catch (e) {
    $('qrStatus').textContent = e.message;
    $('qrRefreshBtn').classList.remove('hidden');
  }
}
$('qrLoginBtn').onclick = () => startQrLogin('Quark');
$('qrLoginBtn2').onclick = () => startQrLogin('Quark');
// 兜底：直接绑定若因脚本局部错误未执行，事件委托仍能响应三个扫码入口
document.addEventListener('click', (e) => {
  const qrBtn = e.target.closest?.('button[data-qr]');
  if (qrBtn) { startQrLogin(qrBtn.dataset.qr); return; }
  if (e.target.closest?.('#qrLoginBtn, #qrLoginBtn2')) startQrLogin('Quark');
});
$('qrRefreshBtn').onclick = () => startQrLogin(qrKind);
$('closeQrBtn').onclick = () => {
  clearInterval(qrPollTimer);
  $('qrModal').classList.add('hidden');
};

/* ── 迅雷登录（短信 / 账号密码 + 安全验证向导 + 粘贴兜底） ── */
let xlSmsSessionId = '';
let xlCountdownTimer = null;
function xlSetStatus(msg, isError) {
  const el = $('xlStatus');
  el.textContent = msg || '';
  el.className = 'login-status' + (isError ? ' err' : '');
}
function xlShowVerifyGuide(show) {
  $('xlVerifyGuide').classList.toggle('hidden', !show);
  if (show) $('xlPasteBox').classList.remove('hidden');
}
function openXunleiLogin() {
  $('xunleiModal').classList.remove('hidden');
  xlSetStatus('');
  xlShowVerifyGuide(false);
}
function closeXunleiLogin() {
  $('xunleiModal').classList.add('hidden');
  $('xlPassword').value = '';
  clearInterval(xlCountdownTimer);
  $('xlSendCodeBtn').disabled = false;
  $('xlSendCodeBtn').textContent = '发送验证码';
}
$('closeXunleiBtn').onclick = closeXunleiLogin;
function xlSwitchTab(sms) {
  $('xlTabSms').classList.toggle('active', sms);
  $('xlTabPassword').classList.toggle('active', !sms);
  $('xlSmsForm').classList.toggle('hidden', !sms);
  $('xlPasswordForm').classList.toggle('hidden', sms);
  xlSetStatus('');
}
$('xlTabSms').onclick = () => xlSwitchTab(true);
$('xlTabPassword').onclick = () => xlSwitchTab(false);

async function xlHandleResult(r) {
  if (r && r.verificationRequired) {
    xlSetStatus(r.error || '迅雷要求安全验证', true);
    xlShowVerifyGuide(true);
    return;
  }
  if (r && r.loggedIn) {
    closeXunleiLogin();
    island(r.message || '迅雷云盘登录成功', 'success');
    await refreshAll();
    return;
  }
  xlSetStatus((r && (r.error || r.message)) || '登录失败，请重试', true);
}

$('xlSendCodeBtn').onclick = async () => {
  const mobile = $('xlMobile').value.trim();
  if (!/^1\d{10}$/.test(mobile.replace(/^\+?86/, ''))) {
    xlSetStatus('请输入正确的手机号（11 位，1 开头）', true);
    return;
  }
  const btn = $('xlSendCodeBtn');
  btn.disabled = true;
  xlSetStatus('正在发送验证码…');
  try {
    const r = await post('login/xunlei/sms/send', { mobile });
    if (r.ok) {
      xlSmsSessionId = r.sessionId;
      xlSetStatus(r.message || '验证码已发送');
      xlShowVerifyGuide(false);
      let left = 60;
      btn.textContent = left + ' 秒后重发';
      clearInterval(xlCountdownTimer);
      xlCountdownTimer = setInterval(() => {
        left--;
        if (left <= 0) {
          clearInterval(xlCountdownTimer);
          btn.disabled = false;
          btn.textContent = '发送验证码';
        } else {
          btn.textContent = left + ' 秒后重发';
        }
      }, 1000);
      $('xlCode').focus();
    } else {
      btn.disabled = false;
      await xlHandleResult(r);
    }
  } catch (e) {
    btn.disabled = false;
    xlSetStatus(e.message, true);
  }
};
$('xlSmsLoginBtn').onclick = async () => {
  const code = $('xlCode').value.trim();
  if (!xlSmsSessionId) { xlSetStatus('请先发送验证码', true); return; }
  if (!code) { xlSetStatus('请输入短信验证码', true); return; }
  const btn = $('xlSmsLoginBtn');
  btn.disabled = true;
  xlSetStatus('正在登录…');
  try {
    await xlHandleResult(await post('login/xunlei/sms/verify',
      { sessionId: xlSmsSessionId, code }));
  } catch (e) {
    xlSetStatus(e.message, true);
  } finally {
    btn.disabled = false;
  }
};
$('xlPasswordLoginBtn').onclick = async () => {
  const account = $('xlAccount').value.trim();
  const password = $('xlPassword').value;
  if (!account || !password) { xlSetStatus('请输入迅雷账号和密码', true); return; }
  const btn = $('xlPasswordLoginBtn');
  btn.disabled = true;
  xlSetStatus('正在登录…');
  try {
    await xlHandleResult(await post('login/xunlei/password', { account, password }));
  } catch (e) {
    xlSetStatus(e.message, true);
  } finally {
    $('xlPassword').value = '';
    btn.disabled = false;
  }
};
$('xlPasteToggle').onclick = () => $('xlPasteBox').classList.toggle('hidden');
$('xlPasteText').oninput = () => {
  const parsed = parseXunleiPaste($('xlPasteText').value);
  $('xlPasteHint').textContent = !$('xlPasteText').value.trim() ? ''
    : parsed.panToken
      ? '已识别 pan_token' + (parsed.deviceId ? ' 与 deviceid' : '（未识别到 deviceid）')
        + '，点「识别并保存」即可。'
      : '未识别到 pan_token，请粘贴登录后的完整 Cookie 串。';
};
$('xlPasteSaveBtn').onclick = async () => {
  const parsed = parseXunleiPaste($('xlPasteText').value);
  if (!parsed.panToken) {
    xlSetStatus('未识别到 pan_token，请粘贴登录后的完整 Cookie 串', true);
    return;
  }
  try {
    const saved = await post('accounts', {
      kind: 'Xunlei', label: '迅雷云盘（粘贴登录）',
      panToken: parsed.panToken, deviceId: parsed.deviceId,
      captchaToken: parsed.captchaToken,
    });
    if (saved && saved.warning) island(saved.warning, 'error');
    $('xlPasteText').value = '';
    closeXunleiLogin();
    island('迅雷账号已保存（粘贴登录态约 2 小时有效，过期后请重新粘贴或用短信登录）', 'success');
    await refreshAll();
  } catch (e) {
    xlSetStatus(e.message, true);
  }
};


/* ── 复制（clipboard API + 旧浏览器 fallback） ── */
async function copyText(text, okMsg) {
  try {
    if (navigator.clipboard && window.isSecureContext) {
      await navigator.clipboard.writeText(text);
    } else {
      const ta = document.createElement('textarea');
      ta.value = text;
      ta.style.position = 'fixed';
      ta.style.opacity = '0';
      document.body.appendChild(ta);
      ta.select();
      const ok = document.execCommand('copy');
      ta.remove();
      if (!ok) throw new Error('copy failed');
    }
    island(okMsg || '已复制到剪贴板', 'success');
    return true;
  } catch {
    island('复制失败，请手动选中复制', 'error');
    return false;
  }
}

const FOLDER_SVG = '<svg viewBox="0 0 24 24" class="file-icon"><path d="M3 6.5A1.5 1.5 0 014.5 5H9l2 2.5h8.5A1.5 1.5 0 0121 9v9a1.5 1.5 0 01-1.5 1.5h-15A1.5 1.5 0 013 18z"/></svg>';
const FILE_SVG = '<svg viewBox="0 0 24 24" class="file-icon"><path d="M6 22a2 2 0 01-2-2V4a2 2 0 012-2h8a2.4 2.4 0 011.7.7l3.6 3.6A2.4 2.4 0 0120 8v12a2 2 0 01-2 2zM14 2v5a1 1 0 001 1h5"/></svg>';
const CHEVRON_SVG = '<svg viewBox="0 0 24 24" class="drive-enter"><path d="M9 5l7 7-7 7"/></svg>';

/* ══════ 我的网盘 ══════ */
function ensureDriveLoaded() {
  if (!accounts.length) { renderDriveEmpty(); return; }
  if (!driveLoaded && !driveLoading) loadDrive();
}
function renderDriveBreadcrumb() {
  $('driveBreadcrumb').innerHTML = drivePath.map((p, i) => {
    const last = i === drivePath.length - 1;
    return (i ? '<span class="crumb-sep">/</span>' : '')
      + `<button class="crumb${last ? ' current' : ''}" data-crumb="${i}" title="${esc(p.name)}" ${last ? 'disabled' : ''}>${esc(p.name)}</button>`;
  }).join('') + (driveKeyword
    ? `<span class="crumb-search">搜索「${esc(driveKeyword)}」的结果</span>` : '');
  $('driveBreadcrumb').querySelectorAll('[data-crumb]').forEach(b => b.onclick = () => {
    drivePath = drivePath.slice(0, Number(b.dataset.crumb) + 1);
    clearDriveSearch(false);
    loadDrive();
  });
}
function renderDriveEmpty() {
  renderDriveBreadcrumb();
  $('driveTitle').textContent = '我的网盘';
  $('driveFileList').innerHTML = `
    <div class="file-empty">
      <div class="file-empty-title">还没有登录任何网盘账号</div>
      <div class="file-empty-sub">登录后即可在这里浏览自己的网盘文件，勾选下载或获取直链</div>
      <button class="btn solid sm drive-goto-login" id="driveGotoLoginBtn">去登录</button>
    </div>`;
  $('driveMeta').textContent = '';
  $('driveSelectAll').checked = false;
  const btn = $('driveGotoLoginBtn');
  if (btn) btn.onclick = () => switchView('accounts');
}
function drivePicked() {
  return [...$('driveFileList').querySelectorAll('input[type=checkbox][data-i]:checked')]
    .map(c => driveEntries[Number(c.dataset.i)]);
}
function updateDriveMeta(extra) {
  const dirs = driveEntries.filter(e => e.isDir).length;
  const files = driveEntries.length - dirs;
  const picked = drivePicked().length;
  let text = `共 ${driveEntries.length} 项（${dirs} 个文件夹 · ${files} 个文件）`;
  if (picked) text += ` · 已选 ${picked} 项`;
  if (extra) text += ' · ' + extra;
  $('driveMeta').innerHTML = esc(text)
    + (updateDriveMeta._truncated
      ? ' <span class="meta-warn">目录条目过多，已截断显示，请用搜索缩小范围</span>' : '');
  const all = $('driveSelectAll');
  all.checked = driveEntries.length > 0 && picked === driveEntries.length;
  all.indeterminate = picked > 0 && picked < driveEntries.length;
}
function renderDriveList() {
  const box = $('driveFileList');
  if (!driveEntries.length) {
    box.innerHTML = `
      <div class="file-empty">
        <div class="file-empty-title">${driveKeyword ? '没有找到匹配的文件' : '这个文件夹是空的'}</div>
        <div class="file-empty-sub">${driveKeyword ? '换个关键词试试，或清除搜索查看全部' : '点面包屑可以回到上级目录'}</div>
      </div>`;
  } else {
    box.innerHTML = driveEntries.map((e, i) => `
      <div class="file-item drive-item${e.isDir ? ' dir-item' : ''}">
        <input type="checkbox" data-i="${i}">
        ${e.isDir ? FOLDER_SVG : FILE_SVG}
        ${e.isDir
          ? `<button class="fname drive-name" data-enter="${i}" title="打开 ${esc(e.name)}">${esc(e.name)}</button>${CHEVRON_SVG}`
          : `<span class="fname" title="${esc(e.relativePath || e.name)}">${esc(e.name)}</span>`}
        <span class="fsize">${e.isDir ? '' : fmtSize(e.size)}</span>
      </div>`).join('');
    box.querySelectorAll('[data-enter]').forEach(b => b.onclick = () => {
      const e = driveEntries[Number(b.dataset.enter)];
      // 防连点重复入栈（面包屑同层重叠的 Web 等价修复）
      if (drivePath[drivePath.length - 1]?.fid === e.fid) return;
      drivePath.push({ fid: e.fid, name: e.name });
      clearDriveSearch(false);
      loadDrive();
    });
    box.querySelectorAll('input[type=checkbox]').forEach(c =>
      c.onchange = () => updateDriveMeta());
  }
  updateDriveMeta();
}
let driveLoadSeq = 0;
async function loadDrive() {
  if (!accounts.length) { renderDriveEmpty(); return; }
  if (!driveAccountId) driveAccountId = accounts[0].id;
  const seq = ++driveLoadSeq; // 快速进退目录时只认最后一次请求，旧响应不得覆盖当前层
  driveLoading = true;
  renderDriveBreadcrumb();
  $('driveFileList').innerHTML =
    '<div class="file-empty"><div class="file-empty-title loading-text">正在加载目录…</div></div>';
  $('driveMeta').textContent = '';
  $('driveRefreshBtn').disabled = true;
  try {
    const parent = drivePath[drivePath.length - 1];
    const body = { accountId: driveAccountId, parentId: parent.fid };
    if (driveKeyword) body.keyword = driveKeyword;
    const res = await post('drive/list', body);
    if (seq !== driveLoadSeq) return;
    driveEntries = res.entries || [];
    driveLoaded = true;
    updateDriveMeta._truncated = !!res.truncated;
    const acc = accounts.find(a => a.id === driveAccountId);
    $('driveTitle').textContent =
      `${res.kindName || acc?.kindName || PAN_NAME[res.kind] || '我的网盘'} · ${parent.name}`;
    renderDriveList();
    if (res.truncated)
      island(`目录共 ${res.total ?? driveEntries.length} 项，已截断显示`, 'error');
  } catch (e) {
    if (seq !== driveLoadSeq) return;
    driveEntries = [];
    $('driveFileList').innerHTML = `
      <div class="file-empty">
        <div class="file-empty-title">加载失败</div>
        <div class="file-empty-sub">${esc(e.message)}</div>
        <button class="btn secondary sm drive-goto-login" id="driveRetryBtn">重试</button>
      </div>`;
    $('driveMeta').textContent = '';
    const btn = $('driveRetryBtn');
    if (btn) btn.onclick = loadDrive;
  } finally {
    if (seq === driveLoadSeq) {
      driveLoading = false;
      $('driveRefreshBtn').disabled = false;
    }
  }
}
function clearDriveSearch(reload = true) {
  driveKeyword = '';
  $('driveSearch').value = '';
  $('driveClearSearchBtn').classList.add('hidden');
  if (reload) loadDrive();
}
$('driveAccount').onchange = (e) => {
  driveAccountId = e.target.value;
  drivePath = [{ fid: '', name: '根目录' }];
  clearDriveSearch(false);
  driveLoaded = false;
  loadDrive();
};
$('driveRefreshBtn').onclick = loadDrive;
function doDriveSearch() {
  driveKeyword = $('driveSearch').value.trim();
  $('driveClearSearchBtn').classList.toggle('hidden', !driveKeyword);
  loadDrive();
}
$('driveSearchBtn').onclick = doDriveSearch;
$('driveSearch').onkeydown = (e) => { if (e.key === 'Enter') doDriveSearch(); };
$('driveClearSearchBtn').onclick = () => clearDriveSearch(true);
$('driveSelectAll').onchange = (e) => {
  $('driveFileList').querySelectorAll('input[type=checkbox][data-i]')
    .forEach(c => c.checked = e.target.checked);
  updateDriveMeta();
};

/* 勾选展开：文件夹递归展开成文件（下载 / 直链共用） */
async function expandDrivePicked() {
  const picked = drivePicked();
  if (!picked.length) { island('请先勾选文件或文件夹', 'error'); return null; }
  const res = await post('drive/expand', {
    accountId: driveAccountId,
    entries: picked.map(e => ({
      fid: e.fid, name: e.name, isDir: !!e.isDir, size: e.size || 0,
      relativePath: e.relativePath || e.name,
    })),
  });
  const files = (res.entries || []).filter(e => !e.isDir);
  if (res.errors && res.errors.length)
    island(`${res.errors.length} 个文件夹展开失败：${res.errors[0].error || ''}`, 'error');
  if (res.truncated)
    island(`展开已截断：${res.truncateReason || '文件过多'}`, 'error');
  if (!files.length) { island('勾选内容里没有可下载的文件', 'error'); return null; }
  return files;
}
$('driveDownloadBtn').onclick = async () => {
  const btn = $('driveDownloadBtn');
  btn.disabled = true;
  try {
    const files = await expandDrivePicked();
    if (!files) return;
    const jobs = await post('drive/download', {
      accountId: driveAccountId,
      files,
      destDir: $('driveDestDir').value.trim(),
      chunkCount: chunkVal(),
    });
    island(`已创建 ${Array.isArray(jobs) ? jobs.length : files.length} 个下载任务`, 'success');
    await loadTasks();
  } catch (e) { island(e.message, 'error'); }
  finally { btn.disabled = false; }
};
$('driveLinksBtn').onclick = async () => {
  const btn = $('driveLinksBtn');
  btn.disabled = true;
  try {
    const files = await expandDrivePicked();
    if (!files) return;
    const res = await post('links', {
      accountId: driveAccountId, source: 'own', share: null, files,
    });
    showLinks(res, '我的网盘 · 直链');
  } catch (e) { island(e.message, 'error'); }
  finally { btn.disabled = false; }
};

/* ══════ 获取直链 ══════ */
/* 文件类型图标（上游 v2.5.0 直链卡片：图标 + 文件名 + 大小） */
const FILE_TYPE_ICONS = [
  [/\.(mp4|mkv|avi|mov|webm|flv|wmv|m4v|ts|rmvb)$/i, '视频', '<path d="M4 5a2 2 0 012-2h12a2 2 0 012 2v14a2 2 0 01-2 2H6a2 2 0 01-2-2z"/><path d="M10 9l5 3-5 3z"/>'],
  [/\.(mp3|flac|wav|aac|ogg|m4a|ape)$/i, '音频', '<path d="M9 18V5l12-2v13"/><circle cx="6" cy="18" r="3"/><circle cx="18" cy="16" r="3"/>'],
  [/\.(jpg|jpeg|png|gif|webp|bmp|svg|heic|tiff?)$/i, '图片', '<rect x="3" y="3" width="18" height="18" rx="2"/><circle cx="8.5" cy="8.5" r="1.5"/><path d="M21 15l-5-5L5 21"/>'],
  [/\.(zip|rar|7z|tar|gz|bz2|xz|iso)$/i, '压缩包', '<path d="M21 8v13H3V8M1 3h22v5H1zM10 12h4"/>'],
  [/\.(pdf|doc|docx|xls|xlsx|ppt|pptx|txt|md|epub|mobi)$/i, '文档', '<path d="M14 2H6a2 2 0 00-2 2v16a2 2 0 002 2h12a2 2 0 002-2V8z"/><path d="M14 2v6h6M9 13h6M9 17h6"/>'],
  [/\.(exe|msi|dmg|apk|ipa|deb|rpm|appimage)$/i, '安装包', '<path d="M21 15v4a2 2 0 01-2 2H5a2 2 0 01-2-2v-4M7 10l5 5 5-5M12 15V3"/>'],
];
function fileTypeIcon(name) {
  const hit = FILE_TYPE_ICONS.find(([re]) => re.test(name || ''));
  const label = hit ? hit[1] : '文件';
  const paths = hit ? hit[2]
    : '<path d="M6 22a2 2 0 01-2-2V4a2 2 0 012-2h8a2.4 2.4 0 011.7.7l3.6 3.6A2.4 2.4 0 0120 8v12a2 2 0 01-2 2zM14 2v5a1 1 0 001 1h5"/>';
  return `<span class="link-file-icon" title="${label}"><svg viewBox="0 0 24 24" class="file-icon">${paths}</svg></span>`;
}
function showLinks(res, title) {
  currentLinks = { items: res.items || [], expiresHint: res.expiresHint || '' };
  const ok = currentLinks.items.filter(i => i.url);
  $('linksTitle').textContent =
    `${title || '直链'}（成功 ${res.okCount ?? ok.length} · 失败 ${res.failCount ?? (currentLinks.items.length - ok.length)}）`;
  $('linksHint').textContent = currentLinks.expiresHint;
  $('linksHint').classList.toggle('hidden', !currentLinks.expiresHint);
  $('linksList').innerHTML = currentLinks.items.length
    ? currentLinks.items.map((it, i) => `
      <div class="link-item${it.url ? '' : ' failed'}">
        ${fileTypeIcon(it.name)}
        <div class="link-main">
          <div class="link-name" title="${esc(it.relativePath || it.name)}">${esc(it.name)}
            <span class="fsize">${fmtSize(it.size)}</span></div>
          ${it.url
            ? `<div class="link-url" title="${esc(it.url)}">${esc(it.url)}</div>`
            : `<div class="link-error">获取失败：${esc(it.error || '未知原因')}</div>`}
        </div>
        ${it.url ? `<button class="btn ghost sm" data-copy-link="${i}">复制</button>` : ''}
      </div>`).join('')
    : '<div class="file-empty"><div class="file-empty-title">没有可获取直链的文件</div></div>';
  $('linksList').querySelectorAll('[data-copy-link]').forEach(b => b.onclick = () =>
    copyText(currentLinks.items[Number(b.dataset.copyLink)].url, '直链已复制'));
  $('copyAllLinksBtn').disabled = !ok.length;
  $$('#linksModal [data-export]').forEach(b => b.disabled = !ok.length);
  $('linksModal').classList.remove('hidden');
}
$('closeLinksBtn').onclick = () => $('linksModal').classList.add('hidden');
$('linksModal').addEventListener('click', (e) => {
  if (e.target === $('linksModal')) $('linksModal').classList.add('hidden');
});
$('copyAllLinksBtn').onclick = () => {
  const urls = currentLinks.items.filter(i => i.url).map(i => i.url);
  if (!urls.length) return island('没有可复制的直链', 'error');
  copyText(urls.join('\n'), `已复制 ${urls.length} 条直链`);
};

/* 导出四格式：后端生成文本文件，fetch blob 保存（演示模式本地生成） */
function demoExportText(format, items) {
  const ok = items.filter(i => i.url);
  if (format === 'txt') return ok.map(i => i.url).join('\n') + '\n';
  if (format === 'urls') return ok.map(i => `${i.name}\n${i.url}`).join('\n\n') + '\n';
  if (format === 'curl') return ok.map(i =>
    `curl -L -o "${(i.relativePath || i.name).replace(/"/g, '\\"')}" "${i.url}"`).join('\n') + '\n';
  return ok.map(i => `${i.url}\n  out=${i.relativePath || i.name}`).join('\n') + '\n';
}
async function exportLinks(format) {
  const items = currentLinks.items.filter(i => i.url)
    .map(i => ({ name: i.name, size: i.size, relativePath: i.relativePath || i.name, url: i.url }));
  if (!items.length) return island('没有可导出的直链', 'error');
  const ext = { txt: 'txt', urls: 'txt', curl: 'sh', aria2: 'txt' }[format] || 'txt';
  try {
    let blob, filename = `gezi-links.${ext}`;
    // 上游 v2.5.0：导出弹保存对话框选位置/文件名（File System Access API，
    // 需在用户手势内先打开）；不支持的浏览器回退普通下载。取消保存静默返回。
    let saveHandle = null;
    if (window.showSaveFilePicker) {
      try {
        saveHandle = await window.showSaveFilePicker({
          suggestedName: filename,
          types: [{ description: '直链导出文件',
            accept: { 'text/plain': ['.' + ext] } }],
        });
      } catch (e) {
        if (e?.name === 'AbortError') return;
        saveHandle = null; // 选择器不可用时回退普通下载
      }
    }
    if (DEMO) {
      blob = new Blob([demoExportText(format, items)], { type: 'text/plain;charset=utf-8' });
    } else {
      const res = await fetch('api/links/export', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ format, items }),
      });
      if (!res.ok) {
        let msg = `导出失败 (${res.status})`;
        try { msg = (await res.json()).error || msg; } catch { /* 非 JSON 错误体 */ }
        throw new Error(msg);
      }
      const cd = res.headers.get('Content-Disposition') || '';
      const m = cd.match(/filename\*?=(?:UTF-8'')?"?([^";]+)"?/i);
      if (m) filename = decodeURIComponent(m[1]);
      blob = await res.blob();
    }
    if (saveHandle) {
      const writable = await saveHandle.createWritable();
      await writable.write(blob);
      await writable.close();
      island('已导出 ' + (saveHandle.name || filename), 'success');
      return;
    }
    const a = document.createElement('a');
    a.href = URL.createObjectURL(blob);
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(a.href), 4000);
    island('已导出 ' + filename, 'success');
  } catch (e) { island(e.message, 'error'); }
}
$$('#linksModal [data-export]').forEach(b => b.onclick = () => exportLinks(b.dataset.export));

/* 分享页获取直链：单链接一组 / 批量按组分别调 api/links 再汇总 */
$('getLinksBtn').onclick = async () => {
  const groups = pickedShareGroups().filter(g => g.files.length);
  const total = groups.reduce((n, g) => n + g.files.length, 0);
  if (!total) return island('请先勾选文件', 'error');
  if (shareMode === 'single' && !currentShare)
    return island('请先解析分享链接', 'error');
  const btn = $('getLinksBtn');
  btn.disabled = true;
  btn.textContent = '获取中…';
  try {
    const items = [];
    const hints = [];
    let okCount = 0, failCount = 0;
    for (const g of groups) {
      try {
        const res = await post('links', {
          accountId: g.accountId, source: 'share', share: g.share, files: g.files,
        });
        items.push(...(res.items || []));
        okCount += res.okCount ?? (res.items || []).filter(i => i.url).length;
        failCount += res.failCount ?? (res.items || []).filter(i => !i.url).length;
        if (res.expiresHint && !hints.includes(res.expiresHint)) hints.push(res.expiresHint);
      } catch (e) {
        for (const f of g.files)
          items.push({ fid: f.fid, name: f.name, size: f.size,
            relativePath: f.relativePath || f.name, url: null, error: e.message });
        failCount += g.files.length;
      }
    }
    showLinks({ items, okCount, failCount, expiresHint: hints.join(' ') }, '分享文件 · 直链');
  } finally {
    btn.disabled = false;
    btn.innerHTML = '<svg viewBox="0 0 24 24" class="bi"><path d="M10 14a5 5 0 007.54.54l3-3a5 5 0 00-7.07-7.07l-1.72 1.71M14 10a5 5 0 00-7.54-.54l-3 3a5 5 0 007.07 7.07l1.71-1.71"/></svg> 获取直链';
  }
};

/* ══════ 批量导入 ══════ */
function renderBatchResult(res) {
  shareMode = 'batch';
  batchGroups = res.results || [];
  currentShare = null;
  currentEntries = [];
  $('resultTitle').textContent =
    `批量解析 · ${batchGroups.length} 个分享 · 共 ${res.totalFiles ?? 0} 个文件`
    + `（成功 ${res.okCount ?? 0} · 失败 ${res.failCount ?? 0}）`;
  $('fileList').innerHTML = batchGroups.map((g, gi) => {
    const kindName = g.kindName || PAN_NAME[g.kind] || g.kind || '未知网盘';
    if (!g.ok) return `
      <div class="group-head failed">
        <span class="group-title">${gi + 1}. ${esc(kindName)}${g.shareId ? ' · ' + esc(g.shareId) : ''}</span>
        <span class="group-error">解析失败：${esc(g.error || '未知原因')}</span>
      </div>`;
    const files = (g.entries || []).filter(e => !e.isDir).length;
    const dirs = (g.entries || []).length - files;
    const rows = (g.entries || []).map((e, i) => {
      const indent = `style="padding-left:${10 + (e.depth || 0) * 18}px"`;
      if (e.isDir) return `
      <div class="file-item dir-item" ${indent}>
        ${FOLDER_SVG}
        <span class="fname" title="${esc(e.relativePath || e.name)}">${esc(e.name)}</span>
        <span class="fsize"></span>
      </div>`;
      return `
      <label class="file-item" ${indent}>
        <input type="checkbox" data-g="${gi}" data-i="${i}" checked>
        ${FILE_SVG}
        <span class="fname" title="${esc(e.relativePath || e.name)}">${esc(e.name)}</span>
        <span class="fsize">${fmtSize(e.size)}</span>
      </label>`;
    }).join('');
    return `
      <div class="group-head">
        <label class="group-check"><input type="checkbox" data-group-all="${gi}" checked></label>
        <span class="group-title">${gi + 1}. ${esc(kindName)}${g.shareId ? ' · ' + esc(g.shareId) : ''}</span>
        <span class="group-meta">${files} 个文件${dirs ? ` · ${dirs} 个文件夹` : ''}</span>
        ${g.truncated ? `<span class="meta-warn">已截断：${esc(g.truncateReason || '条目过多')}</span>` : ''}
        ${g.errors && g.errors.length ? `<span class="meta-warn">${g.errors.length} 个文件夹展开失败</span>` : ''}
      </div>
      ${rows || '<div class="group-empty">这个分享里没有文件</div>'}`;
  }).join('') || '<div class="file-empty"><div class="file-empty-title">没有识别到分享链接</div></div>';
  $('fileList').querySelectorAll('[data-group-all]').forEach(c => c.onchange = () => {
    $('fileList').querySelectorAll(`input[type=checkbox][data-g="${c.dataset.groupAll}"]`)
      .forEach(x => x.checked = c.checked);
  });
  $('selectAll').checked = true;
  $('parseResult').scrollIntoView({ behavior: 'smooth', block: 'nearest' });
}
async function parseBatch(text) {
  const trimmed = String(text || '').trim();
  if (!trimmed) { island('请先粘贴分享链接', 'error'); return false; }
  const res = await post('share/parse-batch', {
    text: trimmed,
    accountId: $('parseAccount').value || undefined,
  });
  renderBatchResult(res);
  if (res.failCount && res.okCount)
    island(`批量解析完成：${res.okCount} 个成功，${res.failCount} 个失败，共 ${res.totalFiles} 个文件`, 'error');
  else if (res.okCount)
    island(`批量解析成功：${res.okCount} 个分享，共 ${res.totalFiles} 个文件`, 'success');
  else
    island('批量解析全部失败，请检查链接与提取码', 'error');
  return true;
}
$('batchImportBtn').onclick = () => {
  $('batchModal').classList.remove('hidden');
  $('batchText').focus();
};
function closeBatch() { $('batchModal').classList.add('hidden'); }
$('closeBatchBtn').onclick = closeBatch;
$('cancelBatchBtn').onclick = closeBatch;
$('batchModal').addEventListener('click', (e) => {
  if (e.target === $('batchModal')) closeBatch();
});
let batchSplitTimer = null;
$('batchText').addEventListener('input', () => {
  clearTimeout(batchSplitTimer);
  const text = $('batchText').value.trim();
  if (!text) { $('batchCount').textContent = ''; return; }
  batchSplitTimer = setTimeout(async () => {
    try {
      const r = await post('share/split', { text });
      $('batchCount').textContent = r.count
        ? `已识别 ${r.count} 个链接` + (r.items?.length
          ? '（' + r.items.map(i => i.kindName || PAN_NAME[i.kind] || i.kind).join('、') + '）' : '')
        : '未识别到分享链接';
    } catch { $('batchCount').textContent = ''; }
  }, 400);
});
$('startBatchBtn').onclick = async () => {
  const btn = $('startBatchBtn');
  btn.disabled = true;
  btn.textContent = '解析中…';
  try {
    if (await parseBatch($('batchText').value)) closeBatch();
  } catch (e) { island(e.message, 'error'); }
  finally { btn.disabled = false; btn.textContent = '开始解析'; }
};

/* 粘贴即识别：多链接自动转批量解析；单链接自动提取提取码填入提取码框；
   在页面任意非输入区粘贴分享文本也会自动送进解析框 */
function extractPasscode(text) {
  const s = String(text || '');
  const m = s.match(/(?:提取码|访问码|密码|passcode|pwd)\s*[:：=]?\s*([A-Za-z0-9]{4,8})/i)
    || s.match(/[?&#]pwd=([A-Za-z0-9]{4,8})/i);
  return m ? m[1] : '';
}
function extractUrls(text) {
  return String(text || '').match(/https?:\/\/[^\s，。；、"'<>）)]+/g) || [];
}
async function handlePastedShareText(text) {
  const trimmed = String(text || '').trim();
  if (!trimmed) return false;
  let count = 0;
  try { count = (await post('share/split', { text: trimmed })).count || 0; }
  catch { count = extractUrls(trimmed).length; } // split 未就绪时本地数链接兜底
  if (count > 1) {
    $('shareText').value = extractUrls(trimmed)[0] || '';
    island(`识别到 ${count} 个分享链接，已自动批量解析`, 'success');
    try { await parseBatch(trimmed); }
    catch (err) { island(err.message, 'error'); }
    return true;
  }
  if (count === 1) {
    const url = extractUrls(trimmed)[0];
    const code = extractPasscode(trimmed);
    $('shareText').value = url;
    if (code) {
      $('passcode').value = code;
      island('已识别分享链接与提取码 ' + code + '，点「解析」即可', 'success');
    }
    $('shareText').focus();
    return true;
  }
  return false;
}
$('shareText').addEventListener('paste', (e) => {
  const text = (e.clipboardData || window.clipboardData)?.getData('text') || '';
  if (!text.trim()) return;
  e.preventDefault();
  (async () => {
    if (await handlePastedShareText(text)) return;
    // 非分享文本：按普通粘贴处理（替换选中内容）
    const el = $('shareText');
    const { selectionStart: s0, selectionEnd: en } = el;
    el.value = el.value.slice(0, s0) + text.trim() + el.value.slice(en);
    el.focus();
  })();
});
/* 页面级粘贴：焦点不在输入控件时，粘贴含分享链接的文本直接进解析框 */
document.addEventListener('paste', (e) => {
  const t = e.target;
  if (t && (t.tagName === 'INPUT' || t.tagName === 'TEXTAREA'
      || t.tagName === 'SELECT' || t.isContentEditable)) return;
  const text = (e.clipboardData || window.clipboardData)?.getData('text') || '';
  if (!extractUrls(text).length) return;
  e.preventDefault();
  switchView('home');
  setMode('share');
  handlePastedShareText(text);
});

/* ══════ 运行日志 ══════ */
function logLevelClass(level) {
  const l = String(level || '').toLowerCase();
  if (l.includes('error') || l.includes('critical') || l.includes('fatal')) return 'error';
  if (l.includes('warn')) return 'warning';
  if (l.includes('debug') || l.includes('trace')) return 'debug';
  return 'info';
}
const LOG_LEVEL_TEXT = {
  trace: '跟踪', debug: '调试', information: '信息', info: '信息',
  warning: '警告', warn: '警告', error: '错误', critical: '严重', fatal: '严重',
};
function fmtLogTime(at) {
  const d = new Date(at);
  if (isNaN(d)) return String(at ?? '');
  const p = (n) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} `
    + `${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}`;
}
function logLineText(e) {
  return `[${fmtLogTime(e.at)}] [${e.level || ''}]`
    + (e.category ? ` [${e.category}]` : '') + ` ${e.message || ''}`;
}
function renderLogs() {
  const box = $('logList');
  if (!logEntries.length) {
    box.innerHTML = '<div class="log-empty">暂无日志</div>';
  } else {
    box.innerHTML = logEntries.map(e => `
      <div class="log-line">
        <span class="log-time">${esc(fmtLogTime(e.at))}</span>
        <span class="log-badge ${logLevelClass(e.level)}">${esc(LOG_LEVEL_TEXT[String(e.level || '').toLowerCase()] || e.level || '')}</span>
        ${e.category ? `<span class="log-cat">${esc(e.category)}</span>` : ''}
        <span class="log-msg">${esc(e.message)}</span>
      </div>`).join('');
  }
  $('logMeta').textContent = logEntries.length
    ? `显示 ${logEntries.length} 条` + ($('logLevel').value ? '（已按级别过滤）' : '')
    : '';
}
async function loadLogs(reset = false) {
  if (reset) { logEntries = []; logLastSeq = 0; }
  const level = $('logLevel').value;
  const res = await api(
    `logs?after=${logLastSeq}&level=${encodeURIComponent(level)}&limit=500`);
  const fresh = res.entries || [];
  if (fresh.length) {
    logEntries.push(...fresh);
    if (logEntries.length > 1000) logEntries = logEntries.slice(-1000);
  }
  if (res.lastSeq != null) logLastSeq = res.lastSeq;
  else if (fresh.length) logLastSeq = fresh[fresh.length - 1].seq;
  logLoaded = true;
  const box = $('logList');
  const nearBottom = box.scrollHeight - box.scrollTop - box.clientHeight < 60;
  renderLogs();
  if (reset || nearBottom) box.scrollTop = box.scrollHeight;
}
function stopLogAutoRefresh() {
  clearInterval(logTimer);
  logTimer = null;
}
$('logsToggleBtn').onclick = async () => {
  const body = $('logsBody');
  const opening = body.classList.contains('hidden');
  body.classList.toggle('hidden', !opening);
  $('logsToggleBtn').textContent = opening ? '收起' : '展开';
  if (opening) {
    if (!logLoaded) {
      $('logList').innerHTML = '<div class="log-empty">正在加载日志…</div>';
      try { await loadLogs(true); }
      catch (e) { $('logList').innerHTML = `<div class="log-empty">加载失败：${esc(e.message)}</div>`; }
    }
    if ($('logAutoRefresh').checked) $('logAutoRefresh').dispatchEvent(new Event('change'));
  } else {
    stopLogAutoRefresh();
  }
};
$('logLevel').onchange = async () => {
  try { await loadLogs(true); } catch (e) { island(e.message, 'error'); }
};
$('logAutoRefresh').onchange = (e) => {
  stopLogAutoRefresh();
  if (e.target.checked && !$('logsBody').classList.contains('hidden')) {
    logTimer = setInterval(() => loadLogs().catch(() => {}), 3000);
  }
};
$('logRefreshBtn').onclick = async () => {
  try { await loadLogs(); island('日志已刷新', 'success'); }
  catch (e) { island(e.message, 'error'); }
};
$('logCopyBtn').onclick = () => {
  if (!logEntries.length) return island('暂无日志可复制', 'error');
  copyText(logEntries.map(logLineText).join('\n'), `已复制 ${logEntries.length} 条日志`);
};
$('logClearBtn').onclick = async () => {
  if (!confirm('清空全部运行日志？')) return;
  try {
    await post('logs/clear');
    logEntries = [];
    logLastSeq = 0;
    renderLogs();
    island('日志已清空', 'success');
    await loadLogs().catch(() => {});
  } catch (e) { island(e.message, 'error'); }
};
$('diagBtn').addEventListener('click', (e) => {
  if (DEMO) {
    e.preventDefault();
    island('演示模式：诊断包为模拟入口，真实环境会下载 zip', 'success');
  }
  // 真实环境走 <a href="api/diagnostics" download>，相对路径自动带网关 base
});

/* ── 设置页 ── */
let currentSettings = null;
const prevTaskStatus = new Map();
let firstTaskLoad = true;
function notifyCompletions(tasks) {
  const mode = currentSettings?.completionNotify || 'island';
  for (const t of tasks) {
    const prev = prevTaskStatus.get(t.id);
    prevTaskStatus.set(t.id, t.status);
    if (firstTaskLoad || prev === t.status) continue;
    // 只有从其他状态跃迁进来才通知；首次加载的历史完成/失败不刷屏
    if (t.status === 'completed' && prev !== undefined) {
      if (mode === 'none') continue;
      if (mode === 'browser' && 'Notification' in window
          && Notification.permission === 'granted') {
        try {
          const n = new Notification('鸽子下载完成', {
            body: t.name, icon: 'logo.png', tag: 'gezi-' + t.id,
          });
          n.onclick = () => { window.focus(); switchView('tasks'); n.close(); };
          continue;
        } catch { /* 通知构造失败时回退灵动岛 */ }
      }
      island('下载完成：' + t.name, 'success');
    } else if (t.status === 'error' && prev !== undefined && mode !== 'none') {
      island('下载失败：' + t.name + (t.error ? '（' + t.error + '）' : ''), 'error');
    }
  }
  // 清掉已删除任务的状态记录
  const alive = new Set(tasks.map(t => t.id));
  [...prevTaskStatus.keys()].forEach(id => { if (!alive.has(id)) prevTaskStatus.delete(id); });
  firstTaskLoad = false;
}
/* 浏览器通知授权入口（设置页） */
function refreshNotifyAuthState() {
  const btn = $('notifyAuthBtn'), state = $('notifyAuthState');
  if (!('Notification' in window)) {
    btn.disabled = true;
    state.textContent = '当前浏览器不支持通知';
    return;
  }
  if (!window.isSecureContext) {
    btn.disabled = true;
    state.textContent = '非安全上下文（HTTP 直连）无法授权，请从飞牛桌面入口（HTTPS 网关）打开';
    return;
  }
  const perm = Notification.permission;
  btn.disabled = perm === 'granted';
  btn.textContent = perm === 'granted' ? '已授权' : '授权通知';
  state.textContent = perm === 'granted' ? '已授权，任务完成时弹出系统通知'
    : perm === 'denied' ? '已被浏览器拒绝，请在浏览器站点设置中重新允许'
    : '尚未授权';
}
$('notifyAuthBtn').onclick = async () => {
  if (!('Notification' in window)) return;
  try {
    const perm = await Notification.requestPermission();
    refreshNotifyAuthState();
    if (perm === 'granted') {
      island('浏览器通知已授权', 'success');
      // 顺手把通知方式切到浏览器通知（未保存，保存设置后生效）
      if ($('setCompletionNotify').value === 'island')
        $('setCompletionNotify').value = 'browser';
    } else island('未获得通知授权，将继续用页面内提示', 'error');
  } catch (e) { island('通知授权失败：' + e.message, 'error'); }
};
refreshNotifyAuthState();

async function loadSettings() {
  try {
    const s = await api('settings');
    currentSettings = s;
    // 输入框显示可读 NAS 路径（保存时后端映射回存储格式）；
    // 旧后端无 display 字段时回退存储值
    $('setDownloadSubdir').value =
      s.downloadSubdirDisplay ?? s.downloadSubdir ?? '';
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
    $('setC139Concurrency').value = s.c139Concurrency ?? 64;
    $('setPan115Concurrency').value = s.pan115Concurrency ?? 2048;
    $('setTianyiConcurrency').value = s.tianyiConcurrency ?? 32;
    $('setPikPakConcurrency').value = s.pikpakConcurrency ?? 64;
    $('setAutoResume').checked = !!s.autoResume;
    $('setCompletionNotify').value = s.completionNotify || 'island';
    const hasVerify = Object.prototype.hasOwnProperty.call(s, 'verifyHashOnComplete');
    $('setVerifyChecksumRow').classList.toggle('hidden', !hasVerify);
    if (hasVerify) $('setVerifyChecksum').checked = !!s.verifyHashOnComplete;
    refreshNotifyAuthState();
    $('setProxyMode').value = s.proxyMode || 'none';
    $('setProxyHost').value = s.proxyHost || '';
    $('setProxyPort').value = s.proxyPort || 0;
    $('setProxyUsername').value = s.proxyUsername || '';
    $('setProxyPassword').value = '';
    $('setProxyPassword').placeholder = s.hasProxyPassword
      ? '已保存（留空保持不变）' : '未设置';
    $('setClearProxyPassword').checked = false;
    if (s.downloadSubdir) {
      const shown = s.downloadSubdirDisplay || s.downloadSubdir;
      $('destDir').placeholder = shown + '（设置中的默认目录）';
      $('driveDestDir').placeholder = shown + '（设置中的默认目录）';
    }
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
    c139Concurrency: num('setC139Concurrency'),
    pan115Concurrency: num('setPan115Concurrency'),
    tianyiConcurrency: num('setTianyiConcurrency'),
    pikpakConcurrency: num('setPikPakConcurrency'),
    autoResume: $('setAutoResume').checked,
    completionNotify: $('setCompletionNotify').value,
    // 校验开关仅在后端已支持（GET 返回该字段）时回传，避免旧后端拒绝未知字段
    ...(currentSettings
      && Object.prototype.hasOwnProperty.call(currentSettings, 'verifyHashOnComplete')
      ? { verifyHashOnComplete: $('setVerifyChecksum').checked } : {}),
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
/* ── 保存目录选择器（多根：默认下载目录 + 已授权目录，确认回填 NAS 路径） ── */
let dirBrowseState = null; // 最近一次 browse 结果（含 roots/rootId/path/displayPath）
async function loadDirBrowse(rootId, rel, opts) {
  opts = opts || {};
  if (!opts.keepList)
    $('dirList').innerHTML = '<div class="file-empty"><div class="file-empty-sub">正在加载目录…</div></div>';
  try {
    let url = 'settings/browse?root=' + encodeURIComponent(rootId || '')
      + '&path=' + encodeURIComponent(rel || '');
    if (opts.strict)
      url += '&strict=1&current=' + encodeURIComponent(opts.current || '');
    const r = await api(url);
    dirBrowseState = r;
    renderDirBrowse();
  } catch (e) {
    // 地址栏前往失败：留在当前目录，只提示原因（未授权/不存在等）
    if (opts.strict) { island(e.message, 'error'); return; }
    // 手填了不存在/不合法/已取消授权的目录时打开选择器：回退默认根并提示
    if (rel || (rootId && rootId !== 'default')) {
      island(e.message + '，已回到默认下载目录', 'error');
      return loadDirBrowse('default', '');
    }
    dirBrowseState = null;
    $('dirRoots').innerHTML = '';
    $('dirAuthHint').classList.add('hidden');
    $('dirCrumbs').innerHTML = '';
    $('dirDisplayPath').value = '';
    $('dirList').innerHTML = `<div class="file-empty"><div class="file-empty-title">目录加载失败</div>`
      + `<div class="file-empty-sub">${esc(e.message)}</div></div>`;
    $('dirUpBtn').disabled = false;
    $('confirmDirBtn').disabled = true;
  }
}
function renderDirBrowse() {
  const r = dirBrowseState;
  if (!r) return;
  // 顶部根目录切换：默认下载目录 + 各授权目录（显示 NAS 路径）
  const roots = r.roots || [];
  $('dirRoots').innerHTML = roots.map(root => `
    <button class="dir-root-btn${root.id === r.rootId ? ' active' : ''}"
      data-dir-root="${esc(root.id)}" type="button">
      ${esc(root.isDefault ? '默认下载目录' : root.label)}
      <span class="dir-root-path">${esc(root.displayPath)}</span>
    </button>`).join('');
  $('dirRoots').querySelectorAll('[data-dir-root]').forEach(b =>
    b.onclick = () => { if (b.dataset.dirRoot !== r.rootId) loadDirBrowse(b.dataset.dirRoot, ''); });
  // 无授权目录时显示授权引导
  const hint = $('dirAuthHint');
  if (r.authorizedHint) {
    hint.textContent = r.authorizedHint;
    hint.classList.remove('hidden');
  } else {
    hint.textContent = '';
    hint.classList.add('hidden');
  }
  $('dirCrumbs').innerHTML = (r.breadcrumbs || []).map((c, i, arr) => {
    const last = i === arr.length - 1;
    return (i ? '<span class="crumb-sep">/</span>' : '')
      + `<button class="crumb${last ? ' current' : ''}" data-dir-crumb="${esc(c.path)}" ${last ? 'disabled' : ''}>${esc(c.name)}</button>`;
  }).join('');
  $('dirCrumbs').querySelectorAll('[data-dir-crumb]').forEach(b =>
    b.onclick = () => loadDirBrowse(r.rootId, b.dataset.dirCrumb));
  $('dirDisplayPath').value = r.isRootList ? '' : (r.displayPath || '');
  // 返回上级永不置灰：子目录逐级上行；根层回全部目录列表；
  // 已在全部目录列表时点击给出提示。单根时列表里只有默认根 +
  // 授权引导，不再是无反应的灰按钮。
  const atRoot = r.parent === null || r.parent === undefined;
  $('dirUpBtn').disabled = false;
  $('dirUpBtn').title = r.isRootList
    ? '已在全部目录列表（顶层）'
    : atRoot ? '返回全部目录列表（切换已授权目录）' : '返回上级目录';
  $('confirmDirBtn').disabled = !!r.isRootList;
  $('confirmDirBtn').title = r.isRootList
    ? '先进入某个目录再选择' : '选择当前目录';
  const entries = r.entries || [];
  $('dirList').innerHTML = entries.length
    ? entries.map(e => `
      <div class="file-item dir-item${e.accessible ? '' : ' inaccessible'}" data-dir-path="${esc(e.path)}" data-dir-root-id="${esc(e.rootId || '')}" ${e.accessible ? '' : 'title="该目录指向当前根目录之外，不能选择"'}>
        ${FOLDER_SVG}
        <span class="fname" title="${esc(e.displayPath || e.path)}">${esc(e.name)}${e.displayPath ? `<span class="dir-root-path">${esc(e.displayPath)}</span>` : ''}</span>
        ${e.isSymlink ? '<span class="dir-tag">链接</span>' : ''}
        ${e.accessible && !e.writable ? '<span class="dir-tag">只读</span>' : ''}
        ${e.accessible ? CHEVRON_SVG : ''}
      </div>`).join('')
      + (r.truncated ? '<div class="file-empty"><div class="file-empty-sub">子目录过多，仅显示前 1000 个</div></div>' : '')
    : '<div class="file-empty"><div class="file-empty-title">此目录下没有子文件夹</div>'
      + '<div class="file-empty-sub">可直接选择此目录，或新建一个文件夹</div>'
      + '<div class="dir-empty-actions">'
      + '<button class="btn secondary sm" type="button" data-dir-empty="mkdir">新建文件夹</button>'
      + '<button class="btn solid sm" type="button" data-dir-empty="confirm">选择此目录</button>'
      + '</div></div>';
  $('dirList').querySelectorAll('[data-dir-path]').forEach(el => {
    el.onclick = () => {
      const entry = entries.find(e => e.path === el.dataset.dirPath
        && (!r.isRootList || e.rootId === el.dataset.dirRootId));
      if (!entry) return;
      if (r.isRootList) loadDirBrowse(entry.rootId, '');
      else if (entry.accessible) loadDirBrowse(r.rootId, entry.path);
      else island('该目录指向当前根目录之外，不能选择', 'error');
    };
  });
  $('dirList').querySelectorAll('[data-dir-empty]').forEach(b => {
    b.onclick = () => {
      if (b.dataset.dirEmpty === 'mkdir') $('dirNewName').focus();
      else $('confirmDirBtn').click();
    };
  });
}
function closeDirModal() { $('dirModal').classList.add('hidden'); }
$('browseDirBtn').onclick = () => {
  $('dirModal').classList.remove('hidden');
  $('dirNewName').value = '';
  // 输入框现值（NAS 显示路径 / 存储格式 / 相对路径）由后端解析定位；
  // 留空 = 默认下载目录根
  loadDirBrowse('', $('setDownloadSubdir').value.trim());
};
$('closeDirBtn').onclick = closeDirModal;
$('cancelDirBtn').onclick = closeDirModal;
$('dirModal').addEventListener('click', (e) => {
  if (e.target === $('dirModal')) closeDirModal();
});
$('dirUpBtn').onclick = () => {
  const r = dirBrowseState;
  if (!r) return loadDirBrowse('__roots', '');
  if (r.isRootList)
    return island('已在全部目录列表（顶层），点任意目录进入', 'info');
  if (r.parent !== null && r.parent !== undefined)
    return loadDirBrowse(r.rootId, r.parent);
  // 已在某个授权根的根层：回全部目录列表切换其他根
  loadDirBrowse('__roots', '');
};
function dirGoto() {
  const input = $('dirDisplayPath').value.trim();
  if (!input) return island('请输入目录地址', 'error');
  const current = dirBrowseState && !dirBrowseState.isRootList
    ? dirBrowseState.rootId : '';
  loadDirBrowse('', input, { strict: true, current, keepList: true });
}
$('dirGotoBtn').onclick = dirGoto;
$('dirDisplayPath').addEventListener('keydown', (e) => {
  if (e.key === 'Enter') dirGoto();
});
$('confirmDirBtn').onclick = () => {
  if (!dirBrowseState) return;
  if (dirBrowseState.isRootList)
    return island('先进入某个目录，再点「选择此目录」', 'info');
  // 回填可读 NAS 路径；保存设置时后端映射回 "@<rootId>/相对" 存储格式。
  // 默认下载目录根回填留空（与设置留空语义一致，placeholder 有说明）。
  const isDefaultRoot = dirBrowseState.storedPath === '';
  $('setDownloadSubdir').value = isDefaultRoot
    ? '' : (dirBrowseState.displayPath || '');
  closeDirModal();
  island(isDefaultRoot
    ? '已选择默认下载目录根（保存设置后生效）'
    : '已选择保存目录：' + (dirBrowseState.displayPath || '')
      + '（保存设置后生效）', 'success');
};
async function dirMkdir() {
  const name = $('dirNewName').value.trim();
  if (!name) return island('请输入文件夹名称', 'error');
  if (!dirBrowseState) return island('目录尚未加载完成', 'error');
  if (dirBrowseState.isRootList)
    return island('先进入某个目录，再新建文件夹', 'info');
  try {
    const created = await post('settings/mkdir',
      { root: dirBrowseState.rootId, path: dirBrowseState.path || '', name });
    $('dirNewName').value = '';
    island('已新建文件夹：' + created.displayPath, 'success');
    await loadDirBrowse(dirBrowseState.rootId, created.path);
  } catch (e) { island(e.message, 'error'); }
}
$('dirMkdirBtn').onclick = dirMkdir;
$('dirNewName').addEventListener('keydown', (e) => {
  if (e.key === 'Enter') dirMkdir();
});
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

/* ── 备份导出 / 导入 ── */
function backupFileNameFromDisposition(cd) {
  if (!cd) return '';
  const star = cd.match(/filename\*=UTF-8''([^;]+)/i);
  if (star) { try { return decodeURIComponent(star[1]); } catch { /* 落到普通 filename */ } }
  const plain = cd.match(/filename="?([^";]+)"?/i);
  return plain ? plain[1] : '';
}
function downloadBlob(blob, filename) {
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = filename;
  document.body.appendChild(a);
  a.click();
  setTimeout(() => { URL.revokeObjectURL(a.href); a.remove(); }, 4000);
}
$('backupExportBtn').onclick = async () => {
  const password = $('backupExportPassword').value;
  if (!password || password.length < 8) return island('备份口令至少 8 位', 'error');
  const btn = $('backupExportBtn');
  btn.disabled = true;
  try {
    if (DEMO) {
      const blob = new Blob([JSON.stringify(
        { demo: true, app: 'gezi-downloader', version: '0.0.14' }, null, 2)],
        { type: 'application/octet-stream' });
      downloadBlob(blob, 'gezi-backup-demo.bak');
      $('backupHint').textContent = '演示模式：已生成模拟备份文件';
      island('演示模式：备份已导出', 'success');
      return;
    }
    const res = await fetch('api/settings/export', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ password }),
    });
    if (!res.ok) {
      let msg = `导出失败 (${res.status})`;
      try { const d = await res.json(); msg = d.error || d.message || msg; } catch { /* 非 JSON 错误体 */ }
      if ([404, 405, 501].includes(res.status)) msg = '当前后端版本尚不支持备份导出';
      throw new Error(msg);
    }
    const blob = await res.blob();
    const ts = new Date().toISOString().slice(0, 19).replace(/[:T]/g, '-');
    const name = backupFileNameFromDisposition(res.headers.get('Content-Disposition'))
      || `gezi-backup-${ts}.bak`;
    downloadBlob(blob, name);
    $('backupHint').textContent = '已导出 ' + name + '，请妥善保管文件与口令';
    island('备份已导出：' + name, 'success');
  } catch (e) { island(e.message, 'error'); }
  finally { btn.disabled = false; }
};
function arrayBufferToBase64(buf) {
  const bytes = new Uint8Array(buf);
  let bin = '';
  const CHUNK = 0x8000;
  for (let i = 0; i < bytes.length; i += CHUNK)
    bin += String.fromCharCode.apply(null, bytes.subarray(i, i + CHUNK));
  return btoa(bin);
}
$('backupImportBtn').onclick = async () => {
  const file = $('backupImportFile').files?.[0];
  const password = $('backupImportPassword').value;
  const mode = $('backupImportMode').value === 'overwrite' ? 'overwrite' : 'skip';
  if (!file) return island('请先选择备份文件', 'error');
  if (!password) return island('请输入备份口令', 'error');
  if (mode === 'overwrite'
      && !confirm('覆盖模式：同名账号与设置将以备份为准，确定导入？')) return;
  const btn = $('backupImportBtn');
  btn.disabled = true;
  try {
    const content = await file.text();
    const r = await post('settings/import', { password, mergeStrategy: mode, content, applySettings: true });
    const detail = r?.message
      || ('新增账号 ' + (r?.accountsAdded ?? 0) + '、覆盖 ' + (r?.accountsOverwritten ?? 0)
        + '、跳过 ' + (r?.accountsSkipped ?? 0) + '，新增任务 ' + (r?.jobsAdded ?? 0)
        + (r?.settingsApplied ? '，设置已恢复' : '') + (r?.warning ? '；' + r.warning : ''));
    $('backupHint').textContent = '导入完成：' + detail;
    island('备份导入完成：' + detail, 'success');
    await refreshAll();
    await loadSettings();
  } catch (e) {
    island([404, 405, 501].includes(e.status)
      ? '当前后端版本尚不支持备份导入' : e.message, 'error');
  } finally { btn.disabled = false; }
};

/* ── 书签脚本：按当前访问地址（网关前缀/独立端口）推导应用根地址 ── */
function appBaseUrl() {
  // document.baseURI 已由 index.html 头部脚本按网关前缀修正
  const u = new URL(document.baseURI);
  u.search = ''; u.hash = '';
  if (!u.pathname.endsWith('/')) u.pathname += '/';
  return u.href;
}
function buildBookmarklet() {
  const base = appBaseUrl();
  const code = "javascript:(function(){"
    + "var s=String(window.getSelection?window.getSelection():'');"
    + "var u=location.href;"
    + "window.open(" + JSON.stringify(base)
    + "+'?url='+encodeURIComponent(u)"
    + "+'&title='+encodeURIComponent(document.title||'')"
    + "+'&text='+encodeURIComponent(s),'_blank');"
    + "})();";
  return code;
}
function refreshBookmarklet() {
  const link = $('bookmarkletLink');
  link.href = buildBookmarklet();
  $('bookmarkletHint').textContent =
    '书签脚本指向：' + appBaseUrl() + '（按当前访问地址生成，换入口访问时请重新拖拽）';
}
$('bookmarkletLink').addEventListener('click', (e) => {
  e.preventDefault();
  island('把这个按钮拖到浏览器书签栏，之后在分享页点它即可', 'info');
});
$('bookmarkletCopyBtn').onclick = () =>
  copyText(buildBookmarklet(), '书签脚本（新建书签后粘贴为网址）');
refreshBookmarklet();

/* ── PWA：Service Worker 注册（容错）+ share_target / 书签脚本参数解析 ── */
function registerServiceWorker() {
  if (DEMO) return; // 演示模式不注册，避免缓存干扰预览
  if (!('serviceWorker' in navigator)) return;
  if (!/^https?:$/.test(location.protocol)) return;
  // 相对路径：作用域自动落在网关前缀 /app/gezi-downloader/（或独立端口 /）下；
  // 网关/HTTPS 限制导致注册失败时静默降级，不影响正常使用
  navigator.serviceWorker.register('sw.js?v=0.0.14', { updateViaCache: 'none' }).catch(() => { /* 静默容错 */ });
}
let deferredInstallPrompt = null;
addEventListener('beforeinstallprompt', (e) => {
  e.preventDefault();
  deferredInstallPrompt = e;
  $('pwaState').textContent = '可安装：点浏览器菜单「安装应用」';
});
addEventListener('appinstalled', () => {
  deferredInstallPrompt = null;
  $('pwaState').textContent = '已安装为应用';
});
if (matchMedia('(display-mode: standalone)').matches || navigator.standalone)
  $('pwaState').textContent = '正以已安装应用方式运行';
/* 解析 ?title=&text=&url=（PWA share_target 与书签脚本共用）：
   填入解析框并在账号就绪后自动解析；处理后清掉地址栏参数防刷新重复解析 */
function consumeShareParams() {
  const q = new URLSearchParams(location.search);
  const title = q.get('title') || '';
  const text = q.get('text') || '';
  const url = q.get('url') || '';
  if (!title && !text && !url) return null;
  q.delete('title'); q.delete('text'); q.delete('url');
  const rest = q.toString();
  history.replaceState(null, '',
    location.pathname + (rest ? '?' + rest : '') + location.hash);
  // 组合候选文本：url 优先，其次 text 里找链接，再退回整段文本
  const combined = [url, text, title].filter(Boolean).join('\n');
  const urls = extractUrls(combined);
  return { combined, urls, passcode: extractPasscode(combined) };
}
async function applyShareParams(share) {
  if (!share) return;
  switchView('home');
  setMode('share');
  if (share.urls.length === 1) {
    $('shareText').value = share.urls[0];
    if (share.passcode) $('passcode').value = share.passcode;
  } else if (share.urls.length > 1) {
    $('shareText').value = share.urls[0];
    if (share.passcode) $('passcode').value = share.passcode;
  } else {
    $('shareText').value = share.combined.trim();
    if (share.passcode) $('passcode').value = share.passcode;
  }
  if (!accounts.length) {
    island('已收到分享链接，请先在「登录」页添加账号后再解析', 'error');
    return;
  }
  island('已收到分享链接，正在自动解析…', 'info');
  try {
    if (share.urls.length > 1) await parseBatch(share.combined);
    else if (share.urls.length === 1) await parseShare();
    else island('分享内容里没有识别到链接，已填入解析框请确认', 'error');
  } catch (e) { island(e.message, 'error'); }
}

/* ── 启动 ── */
async function refreshAll() {
  await Promise.all([loadStatus(), loadAccounts(), loadTasks()]);
}
applyTheme();
showTip();
resetTipTimer();
registerServiceWorker();
const pendingShare = consumeShareParams();
refreshAll().then(() => loadSettings())
  .then(() => applyShareParams(pendingShare))
  .catch(e => island(e.message, 'error'));
setInterval(() => loadTasks().catch(() => {}), 1500);
