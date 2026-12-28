# GeZi（鸽子下载）Windows → fnOS 飞牛套件移植工作流

> 对象：上游 `huaotem-bot/GeZi-downloader` v2.4.5（.NET Framework 4.8 + WPF，Windows 专用）
> → 本仓库 fnOS 版（版本体系 **0.0.x 递增**，与上游 2.4.x 独立；最新发行版 v0.0.2，内嵌登录为 0.0.3，本批工程加固为 **0.0.4**，`fpk/manifest`、`src/GeZi.Web/Program.cs` 的 `Version`、关于页三处对齐）。
> 口径：八家网盘全部保留（夸克 / UC / 阿里云盘 / 迅雷云盘 / 移动云盘 / 115网盘 / 天翼云盘 / PikPak，0.0.13 起）、功能尽量全部保留（形态可换为 Web/NAS 等价实现），个人自用、不上架应用中心。
> 本文是**可执行的工作流**：每阶段给目标、产出、验收；踩坑一节全部来自本次真实移植；检查清单可直接复用到下一个 Windows 工具的 fnOS 移植。
> 配套评估：`~/workspace/your_files/GeZi-飞牛套件完整移植评估.md`（仓库外）；上游源码快照在 `~/workspace/research/GeZi-downloader/`。
>
> **状态标注约定**：✅ 已完成并验证 / 🟡 已实现未真机或未真账号验证 / 🚧 进行中或计划。内嵌登录批次（0.0.3）正在并行开发，本文按「计划/进行中」描述；如与代码现状不符，以代码为准。

---

## 0. 一页总览

| 阶段 | 一句话目标 | 关键产出 | 决策门 / 验收 |
|---|---|---|---|
| 1 评估审计 | 先分清「能搬的」和「要重做的」 | 耦合点清单、工时估算 | 核心/UI 分离度结论 |
| 2 风险验证 spike（阶段 0） | 在承诺排期前杀掉最大单点风险 | TLS/登录换态真机结论 | 不通则改架构，不硬排期 |
| 3 核心移植 | net48 → net8.0 编译清零、自测基线建立 | `src/GeZi.Core` 等四项目 | SelfTest 全过（基线见 §8） |
| 4 Web UI 重建 | WPF 界面按原版视觉 1:1 还原为 Web | `src/GeZi.Web/wwwroot/` 三件套 | 五导航截图对照原版 |
| 5 fnOS 打包 | Docker 形式 fpk + 统一网关入口 | `fpk/`、`Dockerfile`、CI | 真机从飞牛桌面打开可用 |
| 6 功能补齐 | 按批次补持久化/设置/我的网盘/登录等 | 每批次一提交 + 自测增量 | 每批次验收清单（§7） |
| 7 真机验证 | 每批次都在真机冒烟，不攒到最后 | 冒烟记录、截图 | §8 清单逐项 |
| 8 发布升级 | tag 触发 CI 出镜像 + fpk + Release | GHCR 镜像、`.fpk` | 升级后数据/图标/任务不丢 |

**三条贯穿全程的纪律**

1. **先验证风险，再写功能。** 本项目最大风险不是代码量，而是 TLS 指纹与登录换态（§3）。spike 结论直接决定要不要长期维护原生库。
2. **每批次 = 一个可独立验收的提交 + 自测基线只增不减。** 本次基线演进 1066 → 1092 → 1111 → 1160（§8.2），任何批次让数字变小都视为回归。
3. **凭据永不进仓库、日志、诊断包、截图。** 红线见 §9；踩过一次就要把检查写进自测（如 `tests/GeZi.SelfTest/WebPortTests.cs` 的 `writeback.encrypted_at_rest`）。

---

## 1. 阶段一：评估审计

### 1.1 目标

在动代码前回答四个问题：上游结构长什么样、UI 与核心分离度如何、平台耦合点有哪些、完整移植要多少人日。产出是一份评估报告（本次为仓库外的《GeZi-飞牛套件完整移植评估》），而不是代码。

### 1.2 上游结构（审计实测）

上游 `~/workspace/research/GeZi-downloader/`（v2.4.5，约 7.8 万行，见其 `AGENTS.md` 与 `README.md`）：

```
src/
├── GeZi/                  # WPF 界面层（约 43k 行，MainWindow.xaml(.cs)、Resources/Colors.Light.xaml 等）—— 不可复用
├── GeZi.Application/      # 应用服务层（约 1.3k 行；根命名空间必须是 GeZi.Services，见上游 AGENTS.md）
├── GeZi.DownloadEngine/   # 下载引擎（约 15k 行：调度、并发、共写落盘、断点续传）
├── GeZi.Providers/        # 四网盘 Provider（约 12k 行，IPanProvider 统一契约）
└── GeZi.Core/             # 核心逻辑（约 5.8k 行，无 UI 依赖）
tests/GeZi.SelfTest/       # 零 NuGet 控制台断言自测
lib/net48/                 # 固化 DLL；唯一 NuGet 依赖 Microsoft.Web.WebView2（内嵌登录）
```

分层单向引用：`Core ← DownloadEngine ← Providers ← Application ← GeZi`，且 `DownloadEngine` 与 `Providers` 零引用。**这是能移植的前提**：四家网盘协议几乎都是纯 HTTP，`IPanProvider` 契约已存在；下载引擎是纯托管逻辑，`.geziresume` 续传格式甚至可与 Windows 版互认。真正不可复用的是约 5 万行 WPF 界面与 WebView2 内嵌登录。

### 1.3 平台耦合点清单（审计时逐项登记，移植时逐项销账）

| # | 耦合点 | Windows 原版 | Linux/fnOS 等价物 | 本仓库落点 |
|---|---|---|---|---|
| 1 | TLS 指纹通道 | 固化 OpenSSL 3.5.7 Windows DLL（`src/GeZi.Core/lib/OpenSSL/`）绕过夸克/UC 的 ClientHello 过滤 | 先 spike 验证原生 HttpClient；不行再自带 `.so` | `Dockerfile` 现仍编译 OpenSSL 3.5.7（取舍见 §3.3） |
| 2 | 内嵌登录 | WebView2 打开官方登录页抓 Cookie/token | 常驻无头 Chromium + 每账号隔离 profile + CDP + noVNC，或纯 HTTP 登录（扫码/短信） | 🚧 0.0.3 批次进行中（§7.3） |
| 3 | 凭据加密 | DPAPI | AES-256-GCM + 密钥文件；旧密文不可迁移，用户需重新登录 | `src/GeZi.Core/Support/SecretProtector.cs`、`src/GeZi.Web/GeZiState.cs` |
| 4 | JSON | `JavaScriptSerializer` | `System.Text.Json` 兼容垫片（数字/字典形态要金标准测试） | `src/GeZi.Core/Api/PanJson.cs` |
| 5 | 二维码 | ZXing + `System.Drawing` | ZXing.Net/ImageSharp 或前端渲染；入口改上传/粘贴图片 | `src/GeZi.Providers/Qr/`、`src/GeZi.Web/wwwroot/vendor/qrcode.js` |
| 6 | 设备签名 | 阿里 secp256k1 用 Windows `ECDsaCng` | 纯托管 BigInteger 点运算（已有实现可复用） | `src/GeZi.Providers/Aliyun/AliyunSignature.cs` |
| 7 | HTTP 传输 | `WinHttpHandler`（H2）+ OpenSSL 同步阻塞传输 | `SocketsHttpHandler`；连接池逻辑改造；CDN 接受度实测 | `src/GeZi.DownloadEngine/Transport/`（`H2ChunkTransport.cs`、`OpenSslChunkTransport.cs` 等） |
| 8 | 磁盘检测 | kernel32 seek penalty（IOCTL） | `/proc/mounts` + `/sys/block/*/queue/rotational`，RAID/LVM 递归 slaves；判定不了「未知按 HDD」 | `src/GeZi.DownloadEngine/Storage/DiskMedia.cs`（坑见 §3/§10） |
| 9 | 预分配 | NTFS 共写预分配 | btrfs 上是稀疏文件不真占空间，需 `fallocate` 或下载前空间检查兜底 | `src/GeZi.DownloadEngine/Storage/` |
| 10 | 代理 | 系统代理/PAC | 显式代理配置（PAC 无等价物，已知差异，写进设置页说明） | `src/GeZi.Web/GeZiSettings.cs`、`src/GeZi.Core/Support/NetworkOptions.cs` |
| 11 | 托盘/悬浮窗/剪贴板监听 | WPF/Win32 | 后端常驻天然成立；PiP 迷你窗、页面 Toast、粘贴即解析替代；剪贴板监听是唯一无法 1:1 还原项 | `src/GeZi.Web/wwwroot/app.js`（灵动岛提示等） |
| 12 | 边下边播 | VLC 读本地文件 | 带鉴权 HTTP Range 流端点；未下载区间阻塞等待，不能喂零填充 | 🟡 引擎侧 moov 优先已具备（`src/GeZi.DownloadEngine/Media/Mp4Moov.cs`），流端点待补 |
| 13 | 路径语义 | `C:\`、反斜杠、大小写不敏感、保留名 | POSIX 路径、大小写敏感、挂载点/共享目录权限 | `src/GeZi.Core/Support/PathUtil.cs`、`ShareRelPath.cs`；SelfTest 曾有 4 个 DiskMedia 相关失败（§4.2） |
| 14 | 并发默认值 | 夸克 512 / UC 256 / 阿里 64 / 迅雷 16，超载档 4096 | NAS 弱 CPU 要按 cgroup 内存/CPU 夹取、抬高 `NOFILE`、每连接缓冲预算 | `src/GeZi.Core/Support/ConcurrencyBudget.cs`、`/api/status` 暴露推荐值 |

### 1.4 产出与验收

- 产出：评估报告（含四网盘逐家难度表、功能保留映射、打包路线对比、70–110 人日估算，见 §12）。
- 验收：每个耦合点都有「等价物或已知差异」结论；没有结论的点必须进入阶段 0 spike 清单，不许带着未知排期。

---

## 2. 阶段划分总览（与实际执行顺序的对应）

实际执行与评估计划略有出入，值得记录：评估建议「核心 → 后端 → UI → Chromium 登录 → 打包浸泡」，实际是**先有了一个能跑的 Docker fpk 骨架**（早期移植尝试，Web UI 有问题），再按批次逐个修：网关入口 → 凭据回写+递归 → 持久化+设置+图标 → UI 改版 → 我的网盘/直链/批量/日志 → 内嵌登录（进行中）。教训：**骨架先行、真机先行**是对的——网关、Socket 权限、图标物化这类问题只有装到真机上才暴露；但骨架期的「能跑」不能当「功能完整」，必须用 §7 的批次清单逐项销账。

---

## 3. 阶段二：风险验证 spike（阶段 0）

### 3.1 目标

在承诺任何排期前，用最小原型在**目标真机**上验证最大单点风险。本项目 P0 清单：

1. **P0-① TLS 指纹**：夸克换登录态、UC 全部 API 被服务端按 TLS ClientHello 指纹过滤，原版靠固化 OpenSSL 3.5.7 DLL 绕过。Linux 原生栈能否通过，决定夸克/UC 是「低难度」还是「长期维护原生库」。
2. **P0-② 登录换态全流程**：扫码 → ticket → 换 Cookie → drive API 校验，必须端到端真账号走通，只探活域名不算数。
3. 其余：Chromium profile 登录/续期（UC/阿里/迅雷）、阿里纯托管签名自检、JSON 垫片金标准测试——无对应真账号时明确标 🟡，不假装验证过。

### 3.2 阶段 0 结论（2026-12-27，真机实测 ✅）

- 环境：rrall 的 fnOS 真机（x86_64，系统 OpenSSL **3.0.20**，Docker 28.5.2），经 Tailscale SSH 登录（节点 `fnos-rrall`，用户 `rrall`，Tailscale SSH 无需另配密钥）。
- 原型：.NET 10 控制台程序，**纯 `SocketsHttpHandler`（原生 HttpClient）**，不带任何自编译 OpenSSL。原型代码在真机 `~/gezi-spike`（含本地 .NET 10 SDK）与本机 `~/workspace/gezi-spike`。
- TLS 探测四域名全部正常、无指纹 RST：`pan.quark.cn`、`drive.uc.cn` 返回 200；`pc-api.uc.cn`、`drive-pc.quark.cn` 返回 401（未登录的正常业务拒绝，不是连接被掐）。
- 真账号扫码端到端成功：扫码 → `service_ticket` → `pan.quark.cn/account/info` 换态成功，`__pus` / `__puus` 均下发，drive API 校验 `code=0`。原型 Cookie 已丢弃、未保存。
- **结论：Linux 上不需要捆绑 OpenSSL 3.5.7 原生库，夸克登录链路可直接用 .NET 原生 HttpClient。** UC 域名 TLS 探测同样通过，但无 UC 真账号，登录未验证（🟡）；阿里/迅雷同样无真账号，只能代码完整 + 协议层自检。

为什么 Windows 上不行、Linux 上行：过滤针对的是 ClientHello 的 `supported_groups` 等指纹特征；Windows SChannel 的指纹被夸克 ALB 拒绝（需 OpenSSL 3.5+ 的 X25519MLKEM768 后量子混合组才放行，见 `Dockerfile` 头注释），而 Linux .NET 走系统 OpenSSL 的指纹恰好不在黑名单里。**这类结论只能真机实测，不能从文档推导**——换一台机器、换一个 OpenSSL 版本都可能翻转，所以 spike 必须在目标机型上做，且结论要写明环境版本。

### 3.3 遗留取舍：Docker 自编译 OpenSSL 3.5.7（0.0.4 已移除）

`Dockerfile` 目前仍是多阶段构建：第一阶段 `debian:bookworm-slim` 里从源码编译 OpenSSL **3.5.7**（`--prefix=/opt/openssl`），运行时镜像把 `libssl.so.3*`/`libcrypto.so.3*` 拷入并写 `/etc/ld.so.conf.d/openssl.conf` + `LD_LIBRARY_PATH=/opt/openssl/lib`，.NET 进程实际加载的是这份 3.5.7 而非系统 3.0。

| 选项 | 好处 | 代价 |
|---|---|---|
| 保留自编译 3.5.7（现状） | 与 Windows 原版指纹最接近；`src/GeZi.Core/Support/OpenSslTls.cs` 的 OpenSSL 通道（`PanAccountBridge` 换态、UC 同步传输）在 Linux 上有对应 `.so` 可 P/Invoke；服务端哪天收紧指纹时多一层保险 | 镜像构建慢（双架构各编译一遍，靠 CI `cache-from/to: type=gha` 缓解）；多一份要跟 CVE 的原生库；与阶段 0 结论「不需要」不一致，容易让后人误判为必需 |
| 移除，纯系统 OpenSSL | 镜像更小、构建更快、少维护一份原生库；与 spike 结论一致 | 需先确认 `OpenSslTls` 通道在无自带库时能干净降级（`/api/status` 已暴露 `opensslAvailable`/`opensslVersion`，可观测）；夸克扫码换态要改走纯 HttpClient 路径并真机回归 |

**建议**：保留现状直到内嵌登录批次落地并真机回归一轮，再单独一个批次做「移除自编译 OpenSSL」的 A/B：同一真机、同一账号，扫码换态 + UC 接口探测 + 大文件下载各跑一遍，全部通过才合入。不要在功能批次里顺手删——指纹问题一旦复发，定位成本远高于省下的构建时间。

**0.0.4 落地**：全项目升 net10.0，Dockerfile 改 `sdk:10.0-resolute` / `aspnet:10.0-resolute`（Ubuntu 26.04 LTS，含 arm64）。resolute 自带 libssl3t64 = OpenSSL **3.5.5**，与自编译 3.5.7 同属 3.5 线、supported_groups 含 X25519MLKEM768；加上阶段 0 已用 .NET 10 + 系统 OpenSSL 3.0.20 原生换态成功，故删除 OpenSSL 编译阶段与 `LD_LIBRARY_PATH`/ldconfig 替换。`OpenSslTls` P/Invoke 桥保留，改加载系统 `libssl.so.3`（UC API/CDN 仍走桥）。resolute 镜像首次 CI 拉取/双架构构建仍需发版时验证。

### 3.4 spike 的通用做法（可复用）

1. 原型只做一件事（如「扫码换态」），不接 UI、不接持久化，凭据用完即弃、不落盘。
2. 在**目标真机/同架构容器**里跑，不在开发机上跑——指纹、磁盘、权限类问题都与机器绑定。
3. 探测要分层记录：DNS/TCP/TLS 握手/HTTP 状态码/业务 code，逐层留证；401 是业务拒绝、RST 是指纹过滤，两者结论完全相反。
4. 结论写进评估报告并标注环境（架构、OpenSSL 版本、Docker 版本、日期），过期结论要能被识别。

---

## 4. 阶段三：核心移植（net48 → net8.0）

### 4.1 目标与落点

把上游四项目搬到 .NET 8 并在 Linux 上编译清零、跑通自测；WPF 项目 `src/GeZi` 整体丢弃，由新建的 `src/GeZi.Web`（ASP.NET Core，`src/GeZi.Web/GeZi.Web.csproj` 目标框架 `net8.0`，引用 Core/Providers/DownloadEngine/Application 四项目）替代。

本仓库 `src/` 现状：

| 项目 | 职责 | 移植要点 |
|---|---|---|
| `src/GeZi.Core/` | 模型、API 契约（`Api/PanProvider.cs`）、支撑类（`Support/` 下连接预算、限速、脱敏、路径等） | DPAPI→`SecretProtector.cs`；JSON 垫片 `Api/PanJson.cs` |
| `src/GeZi.DownloadEngine/` | 调度/并发/落盘/续传（`Framework/`、`Resume/`、`Storage/`、`Transport/`、`Planning/`） | 传输层换 `SocketsHttpHandler`；`Storage/DiskMedia.cs` Linux 化；`Resume/FileResumeStore.cs` 必须真正启用（§10.3） |
| `src/GeZi.Providers/` | 八网盘实现：`Quark/`、`Uc/`、`Aliyun/`、`Xunlei/`、`C139/`、`Pan115/`、`Tianyi/`、`PikPak/`、`Qr/`（扫码登录）、`Shared/`（凭据快照、分享树展开等） | 每家一个子目录 + `PanProviderRegistry.cs` 注册；八家等价原则（§11） |
| `src/GeZi.Application/` | 诊断包、直链导出、更新检查（`Diagnostics/`、`Export/`、`Updates/`） | 根命名空间保持 `GeZi.Services` 的历史约束在 Web 版已无 WPF 冲突，但改名要全仓同步，勿顺手改 |
| `src/GeZi.Web/` | ASP.NET Core 宿主 + API + 静态前端 | `Program.cs`（路由/网关/鉴权）、`DownloadManager.cs` + `DownloadManager.Features.cs`、`GeZiState.cs`（持久化）、`GeZiSettings.cs`、`PersistedJob.cs`、`WebLog.cs`、`wwwroot/` |

注意仓库内仍留有 Windows 固化件：`lib/net48/*.dll`、`src/GeZi.Core/lib/OpenSSL/*.dll`、`src/GeZi.Providers/lib/ZXing/zxing.dll`。它们在 Linux 上不参与运行，保留是为了对照上游与可能的回移植；清理时要确认 csproj 无引用再删，单独提交。

### 4.2 路径语义与 DiskMedia 的 4 个 SelfTest 失败

核心移植期自测曾出现 **4 个与 `DiskMedia`/路径语义相关的失败**，典型成因（也是 Windows→Linux 移植的通用雷区）：

- Windows 版按盘符（`C:`）问 seek penalty；Linux 无盘符概念，`DiskMedia.DetectForPath` 改走 `/proc/mounts` 最长挂载点前缀匹配 + `/sys/block/<base>/queue/rotational`。自测里写死 Windows 路径/盘符的断言在 Linux 上必然失败——**这类失败要改断言的语义（测「判定不了返回 Unknown 且调用方保守处理」），而不是改实现去迎合断言**。
- 路径分隔符与大小写：`Path.GetFullPath`、相对路径拼接、分享内相对路径（`RelativePath`）在 Windows 上容忍反斜杠与大小写差异，Linux 上不容忍；`src/GeZi.Core/Support/PathUtil.cs` 与 `ShareRelPath.cs` 是统一收口处，禁止各 Provider 自己拼路径。
- 分区名剥离：`sda1 → sda`、`nvme0n1p3 → nvme0n1`（`DiskMedia.TrimPartition`），`/dev/mapper/*`（LVM/加密卷）无直接 rotational 文件时返回 `Unknown`，调用方按 HDD 保守参数——「未知」必须是合法结果，不是异常。

处理原则：**先分清失败是「断言写死了 Windows 假设」还是「实现真的错了」**。前者改断言并注明平台语义，后者修实现；两者都不许用删断言蒙混——基线数字（§8.2）就是为此存在的。

### 4.3 验收

- `dotnet publish src/GeZi.Web/GeZi.Web.csproj -c Release`（与 `Dockerfile` 构建阶段同一命令）0 错误。
- `tests/GeZi.SelfTest`（`Program.cs` 约 6900 行 + `WebPortTests.cs` 约 700 行 + `MockHttpServer.cs`）全过，退出码 0；新增功能必须带离线自测（假凭据 + mock，不发真实账号请求，见 `WebPortTests.cs` 头注释）。
- 四网盘逐家核对能力矩阵（节流、退避、401 刷新、取链隔离、转存清理、完成校验），缺一家即 bug（上游 `AGENTS.md` 的四网盘等价原则，移植后继续有效）。

---

## 5. 阶段四：Web UI 重建

### 5.1 还原方法：读 XAML，不凭感觉画

原版视觉的唯一事实来源是上游 `src/GeZi/Resources/Colors.Light.xaml` / `Colors.Dark.xaml`（各 36 个键）与 `MainWindow.xaml` 的布局规格。做法：

1. **设计令牌逐键翻译**：XAML 颜色键 → CSS 变量，写在 `src/GeZi.Web/wwwroot/style.css` 的 `:root` 与 `[data-theme="dark"]` 里，文件头注释标明来源。关键令牌：应用底色 `--app-bg: #EBEEF5`、主色 `--primary: #4F6BED`（深色 `#5B74F0`）、卡片白 `--surface: #FFFFFF`、深色底 `#1A1D23`。不要自创配色——用户对「像不像原版」的判断首先来自底色与主色。
2. **布局规格照抄数字**：36px 标题栏 + **220px 白色侧栏**（无硬分隔线，靠底色差）+ 浅灰内容区（页面边距 24）；8px 栅格；圆角卡片 12 / 按钮 8 / 输入框 10 / 徽章 6 / 导航 8；字体 `Microsoft YaHei UI` 优先。选中导航是「浅灰底 + 左侧 3px 深色竖条」，不是蓝色块——这类细节只能从 XAML/截图读，猜不出来。
3. **五导航与原版一一对应**：下载 / 任务 / 设置 / 登录 / 关于（`src/GeZi.Web/wwwroot/index.html` 的 `.nav`，`data-view` 分别为 home/tasks/settings/accounts/about），侧栏底部保留小贴士卡；下载页保留分段控件（分享链接 / 我的网盘）、解析行（一行排布：链接输入 + 扫码 + 提取码 + 解析）、文件列表卡常驻空状态、底部操作条；灵动岛提示（`.island`）替代原版顶部岛状反馈；三态主题（亮/深/跟随系统）。
4. **前端三件套、无构建链**：`index.html`（约 560 行）+ `style.css`（约 620 行）+ `app.js`（约 1440 行）+ `vendor/qrcode.js`，由 ASP.NET Core 静态文件直接托管。NAS 自用场景下零构建链意味着改完刷新即验、镜像里没有 node 依赖；代价是 `app.js` 变大后要靠分节注释维持可读性。
5. **相对路径引用**：`index.html` 用相对路径引 `style.css`、`app.js`、`api/...`，且头部有一段注入 `<base>` 的双保险脚本——这是网关前缀下能工作的前提，坑见 §10.1。**禁止把 API 地址写成绝对路径 `/api/...`**，那会逃出网关前缀。

### 5.2 与后端的契约

`src/GeZi.Web/Program.cs` 用 minimal hosting 直接 `MapGet/MapPost` 出全部 API（`/api/status`、`/api/accounts`、`/api/share/parse`、`/api/download`、`/api/tasks/*`、`/api/settings`、`/api/drive/*`、`/api/links*`、`/api/share/split`、`/api/share/parse-batch`、`/api/logs`、`/api/diagnostics`、`/api/qr/*`、`/api/health`）。约定：

- 错误统一 `{ ok:false, error:"中文消息（已脱敏）" }` + 400，前端读 `error` 展示（`Program.cs` 的 `ApiError`）。
- 账号 DTO 只回 `hasCredential` 等公开字段（`GeZiState.AccountRecord.ToPublicDto`），凭据明文永不下发前端。
- 任务进度靠轮询 `/api/tasks`（自用规模够用；要上 WebSocket 推送时注意网关对长连接的支持，先真机验）。

### 5.3 验收

- 与原版截图逐页对照：五导航、下载页、任务页、设置页、登录页、关于页，亮/深两主题。
- 网关入口两种 URL（带/不带末尾斜杠）都能打开且接口不 404（§10.1/§10.2 的回归项）。
- 窄窗口（飞牛桌面里 iframe 尺寸）下侧栏与内容区不重叠、操作条可达。

---

## 6. 阶段五：fnOS 打包（Docker 形式 fpk）

### 6.1 为什么 Docker 形式

原生 fpk 要按 x86/arm 分别出包且 OpenSSL/Chromium 等依赖逐架构自备；Docker 形式一份多架构镜像 + 一份 fpk 通吃，依赖锁进镜像。代价是安装时拉镜像、体积数百 MB、必须对齐 uid/gid 否则下载文件属主与飞牛文件管理器权限对不上。自用场景选 Docker（评估报告 §打包路线）。

### 6.2 fpk 结构（本仓库 `fpk/`）

```
fpk/
├── manifest                    # appname=gezi-downloader, version=0.0.3, platform=all,
│                               # os_min_version=1.1.3100, desktop_uidir=ui,
│                               # desktop_applaunchname=gezi-downloader.main, ctl_stop=true
├── ICON.PNG / ICON_256.PNG     # 包图标（新图标经 base64 物化，见 §10.7）
├── app/
│   ├── ui/config               # 桌面入口：iframe + gatewayPrefix=/app/gezi-downloader
│   │                           # + gatewaySocket=app.sock + url=/app/gezi-downloader/（带斜杠！）
│   ├── ui/images/icon_64.png / icon_256.png（+ .b64 副本随包）
│   └── docker/docker-compose.yaml
├── cmd/                        # main（status 查容器）、install/upgrade_callback（图标物化）、
│                               # 其余 install_init/uninstall_*/config_* 为占位 exit 0
└── config/
    ├── privilege               # run-as=package，专用用户 gezi-downloader
    └── resource                # docker-project（path=docker）+ data-share（gezi-downloader/downloads）
```

`docker-compose.yaml` 要点：镜像 `ghcr.io/rrall1985/gezi-downloader:<版本>`（仓库内现为 2.4.5，CI 发版时自动同步，见 §6.5）；`user: "${TRIM_UID:-1000}:${TRIM_GID:-1000}"` 对齐飞牛用户；环境变量 `GEZI_STATE_DIR=/data`、`GEZI_DOWNLOAD_ROOT=/downloads`、`GATEWAY_PREFIX=/app/gezi-downloader`、`GATEWAY_SOCKET=/app/target/app.sock`；卷映射 `${TRIM_PKGVAR}:/data`（状态）、`${TRIM_DATA_SHARE_PATHS}:/downloads`（下载目录）、`${TRIM_APPDEST}:/app/target`（Socket 所在目录，必须可写）。**不映射宿主机端口**——入口只走统一网关（早期版本曾有 `service_port` + 端口映射，已改为 gateway-only）。

### 6.3 统一网关 Unix Socket

飞牛统一网关把 `/app/gezi-downloader/*` 转发到应用的 Unix Socket。服务端在 `src/GeZi.Web/Program.cs` 中：读 `GATEWAY_SOCKET` 环境变量 → Kestrel `ListenUnixSocket`（先删残留 Socket 文件、建目录）；同时仍监听 `ASPNETCORE_URLS`（默认 `http://+:8080`，容器内独立端口模式 + Basic 鉴权兜底）。两个必须记住的细节：

- **Socket 权限要在 `ApplicationStarted` 后再 chmod**：Socket 文件在服务器绑定时才创建，启动前 chmod 会因文件不存在静默失败，曾导致权限停留在 755、网关连不上。默认 **666**：真机实测网关为 nginx `www-data`（gid 712）、socket 属主为应用包用户且不同组，660 会使网关连不上（502），故不默认收紧。`GEZI_GATEWAY_SOCKET_MODE` 可覆盖；对齐属组（compose `group_add` 网关 gid + `GEZI_GATEWAY_SOCKET_GID` 指定组尝试 chgrp，失败只记日志）后可设 660。
- **网关已校验 NAS 登录态**，通过 `X-Trim-Userid` 头传递身份。0.0.4 起信任边界收紧：**只有 Unix socket 连接才信任该头**；standalone TCP 连接忽略该头，设了 `GEZI_WEB_PASSWORD` 必须 Basic 鉴权，未设时启动日志 + 界面横幅明确警告。安装/配置向导（`fpk/wizard/install`、`fpk/wizard/config`，字段 `gezi_web_password`）可设该密码，经 compose 注入 `GEZI_WEB_PASSWORD`；网关模式不加密码。残余风险：同机能连上 socket 的进程/容器可冒充网关注入该头，靠 socket 权限（对齐属组后可 660）与目录不共享收口。自用单用户可接受；多用户隔离是上架前必做项。

### 6.4 Dockerfile

两阶段（0.0.4 起）：① `dotnet/sdk:10.0-resolute` 里 `dotnet publish src/GeZi.Web/GeZi.Web.csproj -c Release -o /app/publish --nologo /p:UseAppHost=false`，并把 `assets/logo-512.png.b64` 解码为 `wwwroot/logo.png`；② `dotnet/aspnet:10.0-resolute` 运行时（自带 OpenSSL 3.5.5，取舍见 §3.3），`TZ=Asia/Shanghai`、`GEZI_STATE_DIR=/data`、`GEZI_DOWNLOAD_ROOT=/downloads`，入口 `dotnet GeZi.Web.dll`。二维码解码的 ImageSharp 3.1.12（NU1902/NU1903 漏洞，修复线需许可证密钥）已换 StbImageSharp。

### 6.5 CI 与发版（`.github/workflows/build.yml`）

- 触发：`push tags: ["v*"]` 或 `workflow_dispatch` 手动。权限 `contents: write` + `packages: write`。
- 步骤：checkout → （图标不经 CI 解码：GitHub App 无 workflows 权限改不了 workflow，靠 fpk install/upgrade callback 在安装后 base64 物化，见踩坑清单）→ 镜像名转小写 `ghcr.io/<owner>/<repo>`（GHCR 要求小写）→ 版本号：**tag 触发发版，tag 版本覆盖 manifest**（tag `v0.0.3` → `0.0.3`，CI 用 sed 同步 manifest 与 compose 镜像标签）；手动触发则读 `fpk/manifest` 现有版本，只出 artifact 不发 Release → QEMU + Buildx → 登录 GHCR → metadata 生成标签（版本标签恒有，`latest` 仅 tag 触发）→ **多架构构建推送 `linux/amd64,linux/arm64`**（GHA 缓存）→ **同步 fpk**：`sed` 把 compose 的 `image:` 与 manifest 的 `version=` 改成本次版本（保证包内引用与镜像严格一致，仓库里 compose 写旧版本号是常态、不是 bug）→ 安装 fnpack 1.3.4 → `fnpack build --nosign -d fpk` → 上传 artifact → tag 触发时附到 GitHub Release（`softprops/action-gh-release`）。
- 发版流程（人工部分）：① 改 `fpk/manifest` 版本 + `Program.cs` 的 `Version` 字符串；② 自测全过、真机冒烟；③ 打 tag `vX.Y.Z` 推送 → CI 出镜像 + fpk + Release；④ 真机从 Release 下载 fpk 升级安装，验数据/任务/图标；⑤ 写版本演进表（§13）。
- 注意：CI 目前**不跑 SelfTest**（上游 CI 有「0 警告 + 自测全过」门禁，本仓库 build.yml 只有构建打包）。自测靠本地/真机手动跑并记录基线；把自测加进 CI 是已知待办，但受 §10.8 的 workflows 权限限制，改 workflow 文件本身有通道问题，先确认推送方式再动。

### 6.6 验收

- 全新安装：飞牛桌面出现「鸽子下载」图标（新图标）、点击打开 UI、`/api/status` 正常。
- 升级安装：账号、设置、任务历史、下载目录文件全部保留；图标被 callback 物化为新版。
- 容器重启后 Socket 重建、权限 666（或覆盖值）、网关可达；`fpk/cmd/main status` 与容器状态一致。

---

## 7. 阶段六：功能补齐顺序

### 7.1 顺序原则

先修「打开就能用」（网关），再修「用了不丢数据」（凭据回写、持久化），再补「功能面」（我的网盘、直链、批量、日志），最后做「最难的登录」（内嵌登录）。每批次独立提交、独立验收、自测基线只增。

### 7.2 已完成批次（与提交历史对应）

| 批次 | 内容 | 关键文件 | 自测基线 |
|---|---|---|---|
| 骨架 | 核心移植 + Web UI 初版 + Docker fpk + 网关 Socket | `src/GeZi.Web/Program.cs`、`fpk/`、`Dockerfile` | 1066 |
| 网关修复 | 入口无斜杠 301、PathBase+UseRouting、Socket chmod 时机、gateway-only | `Program.cs`、`wwwroot/index.html`（`<base>` 双保险） | — |
| 凭据回写 + 递归 | 续期凭据回写落盘（`MergeNonEmptyFrom`）、分享文件夹递归展开（`ShareTreeExpander`） | `src/GeZi.Providers/Shared/`、`GeZiState.UpdateCredential`、`/api/share/parse` 的 `recursive` 缺省 true | 1092 |
| 持久化 + 设置 + 图标 | 任务持久化与重启续传、设置页、赛博朋克鸽子图标（base64 物化） | `PersistedJob.cs`、`GeZiSettings.cs`、`assets/`、`fpk/cmd/install_callback` | 1111 |
| UI 改版 | 按原版 XAML 还原（配色/220px 侧栏/五导航/灵动岛/三态主题） | `wwwroot/index.html`、`style.css`、`app.js` | — |
| 我的网盘/直链/批量/日志 | 自有目录浏览与下载、直链获取与三格式导出、批量导入拆分与解析、日志环形缓冲+落盘轮转、诊断包 | `DownloadManager.Features.cs`、`LinkExportText.cs`、`ShareTextSplitter.cs`、`WebLog.cs`、`DiagnosticsPack.cs` | 1160 |

### 7.3 进行中批次：内嵌登录（0.0.3，🚧）

目标：UC/阿里/迅雷无可用扫码接口（夸克已有扫码，`/api/qr/start|poll`），原版靠 WebView2 内嵌官方登录页抓凭据；fnOS 版需等价物。两条路线（评估报告已分析，实施时二选一或混合）：

- **纯 HTTP 登录**：迅雷账号短信/密码登录可纯 HTTP；阿里 refresh_token 粘贴纯 HTTP 长期稳定；UC 无扫码接口、纯 HTTP 登录难。
- **常驻无头 Chromium**：每账号隔离 profile + CDP 读 Cookie/localStorage + noVNC 人工过滑块/短信；阿里靠 profile 会话自动续期，迅雷 captcha 必须同 profile 读回（§10.12）。代价：镜像体积、风控、profile 互斥队列、会话失效显性告警。

验收标准（先写后做）：四家逐家给出「登录 → 校验 → 过期续期 → 失效告警」全链路结论；无真账号的家明确标 🟡 未验证；凭据只进 `GeZiState` 加密落盘，profile 目录按账号隔离且不进诊断包。

### 7.4 后续候选（未排期）

边下边播 Range 流端点、WebSocket 进度推送、CI 加 SelfTest 门禁、移除自编译 OpenSSL（§3.3）、多用户隔离、SQLite（当前 JSON 状态文件量级百条级，`PersistedJob.cs` 注释已论证无必要，勿提前引入）。

---

## 8. 阶段七：真机验证

### 8.1 通道与环境

- 经 Tailscale SSH 登录真机（节点 `fnos-rrall`，用户 `rrall`）；不在真机上改代码，只部署、看日志、跑冒烟。
- 部署物只有两种：CI 产出的 fpk（正式）或本地构建镜像（调试）。部署前确认版本号三处一致：`fpk/manifest`、`Program.cs` 的 `Version`、compose 镜像标签（CI 同步后）。
- **绝不覆盖真机上的状态目录**（`${TRIM_PKGVAR}` 下的 `gezi.state.json`）与下载目录；升级验证就是验它们不丢。

### 8.2 构建/自测基线演进

| 时点 | SelfTest 断言数 | 说明 |
|---|---|---|
| 骨架期 | 1066 | 核心移植 + 初版 Web |
| 凭据回写 + 递归批次后 | 1092 | +26（`WebPortTests.cs` 的 credmerge/writeback/递归 mock） |
| 持久化 + 设置批次后 | 1111 | +19（任务状态机、设置校验等） |
| 我的网盘/直链/批量/日志批次后 | 1160 | +49（导出格式、拆分、日志过滤等） |

规则：每批次汇报必须写「基线 X → Y」；数字变小或断言被删必须单独说明理由（如 §4.2 的平台语义修正）。自测全部离线（假凭据 + `MockHttpServer.cs`），真账号验证走真机冒烟，两者不可互相替代。

### 8.3 每批次冒烟清单（真机）

- [ ] 飞牛桌面打开套件：图标正确、UI 加载、标题栏状态正常（无斜杠入口也试一次）。
- [ ] `/api/status`：版本、OpenSSL 可用性、下载根目录、账号数、任务数正确。
- [ ] 夸克扫码登录 → 解析一个分享 → 下载一个小文件 → 文件落在下载目录且属主正确。
- [ ] 暂停 → 重启容器 → 任务变 pending → 一键续传完成（验持久化 + `.geziresume`）。
- [ ] 设置改一项（如限速）→ 重启容器 → 设置保留。
- [ ] 日志页有本次操作记录且无凭据明文；诊断包可下载且不含凭据。
- [ ] 截图：五导航各一张（亮色），与原版对照；截图前确认画面无账号昵称等敏感信息外泄风险（自用也要养成习惯）。

---

## 9. 凭据安全红线

1. **凭据只存一处**：`GeZiState` 的 `gezi.state.json`，敏感字段经 `SecretProtector`（AES-256-GCM）加密落盘（Cookie、refresh/access token、阿里设备私钥、迅雷 pan/captcha token、分享提取码、文件 token）；`device_id` 等非密钥标识可明文。状态文件原子写（临时文件 + `Flush(true)` + `File.Move` 覆盖），崩溃不断档。
2. **永不下发前端**：账号 API 只回公开 DTO；直链导出不含 Cookie/token（`LinkExportText` 入参本身就没有）；批量拆分接口不回传提取码明文（只回 `hasPasscode`）。
3. **日志与诊断包先脱敏**：`WebLog` 写入时脱敏、落盘 `logs/gezi-web.log`（2MB 轮转保留 3 份）；`src/GeZi.Core/Support/LogRedactor.cs`、`PackRedactor.cs` 是统一收口；错误消息回前端前经 `WebLog.RedactExtra`。
4. **不进仓库**：任何真实 Cookie/token/密码不进 git、不进本文档、不进截图。环境变量名（如 `GEZI_WEB_PASSWORD`）可以写，值不可以；compose 里如需密码走飞牛应用设置注入，不要硬编码进 `docker-compose.yaml` 提交——若历史上硬编码过，按已泄漏处理并轮换。
5. **spike 凭据用完即弃**：阶段 0 原型 Cookie 未保存；后续任何真账号调试同理，调试脚本不落盘凭据。
6. **续期回写是安全问题也是可用性问题**：阿里 refresh_token 单次轮换（§10.11），回写失败等于账号被锁死在旧 token 上；回写路径必须有自测（加密落盘、无变化不写盘、空字段不清空）。

---

## 10. 本次真实踩坑与解法

> 每条格式：现象 → 根因 → 解法（落点文件）→ 防回归。

### 10.1 网关入口无末尾斜杠，打开套件跳飞牛系统 UI

- 现象：从飞牛桌面打开套件，有时落到飞牛自己的界面而非应用 UI。
- 根因：入口 URL 恰为 `/app/gezi-downloader`（无末尾斜杠）时，浏览器以父目录 `/app/` 为基准解析相对资源（`style.css`、`api/...`），请求逃出网关前缀，落到飞牛系统 UI。
- 解法：三层保险——`fpk/app/ui/config` 的 `url` 写带斜杠的 `/app/gezi-downloader/`；`Program.cs` 对「路径恰等于网关前缀的 GET/HEAD」做 301 到带斜杠地址（保留 query string，不动 POST 语义）；`index.html` 头部脚本在加载资源前注入 `<base>` 兜底旧缓存入口。
- 防回归：冒烟清单固定试无斜杠入口（§8.3）。

### 10.2 PathBase + UseRouting 顺序错误，`/api/*` 全 404 但页面能开

- 现象：静态页面正常，所有 API 404。
- 根因：minimal hosting 下端点路由在用户中间件之前就已按原始路径选好端点；在中间件里事后改 `Request.Path` 剥前缀不会重新匹配，`/app/gezi-downloader/api/*` 匹配不到 `/api/*` 端点。静态文件按执行时路径匹配，所以「页面能开、接口全挂」。
- 解法：用 `app.UsePathBase(gatewayPrefix)` 剥离前缀，且**显式 `app.UseRouting()` 固定在 `UsePathBase` 之后**（见 `Program.cs` 注释）。早期还有一版「前缀剥离后空路径导致 301 跳站点根」的坑，空路径要归一化为 `/`。
- 防回归：网关模式与独立端口模式各测一遍 `/api/health`；改中间件顺序必须真机验。

### 10.3 断点续传 ResumeStore 未启用

- 现象：暂停/重启后任务从头下载，`.geziresume` 不生效。
- 根因：引擎有 `IResumeStore` 抽象（`src/GeZi.DownloadEngine/Resume/`，含 `FileResumeStore.cs` 与 `NullResumeStore.cs`），Web 层组装时用了空实现或未注入，等于续传被静默关闭——不报错、只是每次重下，极难察觉。
- 解法：Web 层显式注入 `FileResumeStore`，续传快照落目标文件旁 `.geziresume`；任务持久化只存分享引用与文件条目（直链不落盘、会过期，续传时重新取链），进度靠 `.geziresume`（见 `PersistedJob.cs` 注释）。
- 防回归：冒烟固定「暂停 → 重启容器 → 续传」；自测覆盖 `ResumeGuard`/`ResumeSnapshotPolicy`。

### 10.4 凭据续期不回写

- 现象：登录后几小时失效、阿里续期后下次启动又要重新登录。
- 根因：Provider 内部续期拿到新 Cookie/token 后只更新了内存快照，没有回写到 `GeZiState` 落盘；重启即回到旧凭据。夸克/UC 的 `__puus` 约 3 小时过期、阿里 access_token 约 2 小时、refresh_token 还会轮换（§10.11），不回写等于定时失效。
- 解法：`PanCredential.MergeNonEmptyFrom` 合并语义（空值不覆盖、相同值不算变化、返回变化字段名）+ `GeZiState.UpdateCredential` 锁内合并、加密、原子落盘；无变化不写盘防抖。`tests/GeZi.SelfTest/WebPortTests.cs` 的 `TestCredentialMerge/TestCredentialWriteback` 全覆盖（含落盘无明文断言）。
- 防回归：新增任何凭据字段，必须同步 `MergeNonEmptyFrom`、`AccountRecord.FromCredential/ToCredential` 与自测。

### 10.5 文件夹不递归

- 现象：分享里有子文件夹时只解析出第一层，文件夹里的文件下不了。
- 根因：初版解析只列根目录一层，未递归展开目录树，也未维护相对路径，下载后目录结构丢失。
- 解法：`src/GeZi.Providers/Shared/ShareTreeExpander.cs` 递归展开（防环、防单目录失败拖垮整树），条目带 `RelativePath`；`/api/share/parse` 的 `recursive` 缺省 true、显式 false 保持旧单层行为；我的网盘侧对应 `/api/drive/expand`。
- 防回归：`WebPortTests.cs` 的 mock 目录树（含 `boom` 抛错目录、`loop` 指回根目录）。

### 10.6 任务不持久化

- 现象：容器/服务重启后任务列表清空，下载进度全丢。
- 根因：初版任务只存内存 `DownloadManager`，状态文件只有账号。
- 解法：`PersistedJob` 存入 `gezi.state.json` 的 Jobs 节点（与账号同文件复用原子写；百条级量级不用 SQLite）；重启状态机：downloading/queued → pending、paused 保持、终态作历史（`PersistedJob.StatusAfterRestart`）；设置开启时启动自动续传（`Program.cs` 后台 `ResumePendingAsync`，不阻塞服务就绪）；只存账号 id 不存凭据，提取码与文件 token 加密，`StoredIds` 记录转存临时文件以便中断恢复后仍能清理。
- 防回归：冒烟重启项 + 自测状态机断言。

### 10.7 图标二进制推送限制与 base64 物化 + install/upgrade callback

- 现象：新图标 PNG 推不上仓库（推送通道只支持文本），包里一直是旧图标。
- 解法（三层物化，见 `assets/README.md`）：PNG 以 base64 文本存 `assets/icon-64.png.b64`、`icon-256.png.b64`、`logo-512.png.b64`；① Dockerfile 构建时解码 logo 到 `wwwroot/logo.png`；② CI 的 Materialize 步骤解码五处图标；③ **fpk 的 `cmd/install_callback` 与 `cmd/upgrade_callback` 在安装/升级后把随包的 `.b64` 副本解码覆盖** `${TRIM_APPDEST}/ui/images/` 与 `/var/apps/gezi-downloader/ICON*.PNG`——这样即使 CI 没物化、包内是旧 PNG，装到真机也会变新图标。仓库内旧 PNG 保留仅为满足 fnpack 打包要求。本地手动打包前按 `assets/README.md` 的命令先解码。
- 注意：本地工作区里图标 PNG 的修改不要随手提交/覆盖，物化以 `.b64` 为准；将来能正常推二进制时，把 PNG 提交回原路径并删掉解码步骤（`assets/README.md` 已写明退出路径）。

### 10.8 GitHub App 无 workflows 权限（用户加不了）

- 现象：通过 GitHub App 通道推送 `.github/workflows/build.yml` 的修改被拒；用户侧也无法给该 App 补 workflows 权限。
- 影响：CI 改进（如图标物化步骤、自测门禁）一度推不上去，只能靠 install/upgrade callback 在真机侧兜底（§10.7）；`assets/README.md` 里「CI 增加 Materialize 步骤可让包内直接是新图标，但暂未推送」就是这段历史（当前 build.yml 已含该步骤，说明后来经其他通道落地）。
- 解法/纪律：改 workflow 前先确认当前推送通道是否有权限；没有就把等价逻辑放到能推的地方（Dockerfile、fpk callback、构建脚本），并在文档里注明 CI 侧待办，避免后人以为 CI 已覆盖。

### 10.9 snapshot push 只支持 UTF-8 文本

- 现象：以快照方式推送仓库时，二进制文件（PNG、DLL）推不上去或被破坏。
- 解法：二进制资产一律 base64 文本化（§10.7）；代码与文档保持 UTF-8；大文件不进仓库。判断标准：凡是「推上去再拉下来字节会变」的文件，都不能走这条通道。
- 防回归：新增资产先问「这是文本吗」，不是就走 `.b64` + 物化步骤，并更新 `assets/README.md`。

### 10.10 OpenSSL / TLS 指纹过滤

- 现象：Windows 上 .NET 原生栈请求 `pan.quark.cn` 被 RST；换 OpenSSL 3.5.7 通道即通。
- 根因：夸克 ALB 按 ClientHello 的 `supported_groups` 过滤，需要 OpenSSL 3.5+ 的 X25519MLKEM768 混合组；SChannel 指纹不在放行名单。
- 解法：Windows 原版固化 OpenSSL DLL + `PanAccountBridge` 桥；Linux 真机 spike 证明系统 OpenSSL 3.0.20 + 原生 HttpClient 可达（§3.2），Docker 现仍自编译 3.5.7 作保险（§3.3）。排查时分清 RST（指纹）与 401/403（业务/鉴权），不要混为一谈。

### 10.11 UC API 主机：`pc-api.uc.cn` vs `drive.uc.cn` 返回 SPA HTML

- 现象：UC 接口返回 HTTP 200 + 一堆 HTML，JSON 解析失败，看起来像接口坏了。
- 根因：UC 网页前端在 `drive.uc.cn`，业务 API 在 `pc-api.uc.cn`；请求 `drive.uc.cn/1/clouddrive/...` 命中 SPA fallback 返回 `index.html`。同理 `drive.uc.cn/account/info` 是网页域接口、按 UA 分身份（API UA 返回 AUTH_ERROR，普通 Chrome UA 正常）。
- 解法：`src/GeZi.Providers/Uc/UcConstants.cs` 固化结论：`ApiBase=https://pc-api.uc.cn`、`WebBase=https://drive.uc.cn`、产品代号 `pr=UCBrowser`、CSRF 头 `x-csrf-token`（取 `ctoken` Cookie）、`__puus` 刷新走 `pc-api.uc.cn/1/clouddrive/config`。文件头注释留了实测证据，改 UC 端点前先读它。
- 通用教训：**200 + HTML = 打错主机/路径命中了前端路由**，先查主机分工，别先怀疑鉴权。

### 10.12 阿里 refresh_token 单次轮换与并发

- 现象：阿里账号偶发「续期成功但下次又失效」，多任务并发时更明显。
- 根因：阿里 refresh_token 是**单次使用、每次换发新 token**（轮换）；两个并发请求拿同一旧 token 去换，一个成功、另一个把旧 token 作废后失败，若失败方又把状态写回，就会覆盖掉成功方的新 token，账号彻底锁死。
- 解法：续期必须串行化（同账号一把锁/单飞），换发成功立即回写落盘（§10.4 的合并回写），失败方不得用旧快照覆盖；access_token 约 2 小时过期、提前刷新。设备签名（secp256k1）与 device_id 一并持久化，换设备要重新建会话（`AliyunConstants.DeviceSessionPath`）。
- 防回归：自测模拟轮换回写（`writeback` 系列）；并发续期场景在内嵌登录批次验收里单列。

### 10.13 迅雷 device_id 必须与签发设备一致

- 现象：迅雷 token 换个环境就失效、captcha token 校验不过。
- 根因：迅雷 `device_id` 与 captcha、pan_token 成对绑定签发时的设备/profile；网页 token 只认网页签发的 captcha，必须同 profile 无头重开读取。把 token 抄到另一台机器/另一个 profile 用，服务端直接拒绝。
- 解法：`device_id` 与凭据一起持久化（`AccountRecord.DeviceId`），登录、取 captcha、取链全程用同一 device_id；内嵌登录的 Chromium profile 按账号隔离且不可迁移（§7.3）。另注意迅雷无通用免转存：分享文件要先转存到自己网盘再取链、取完清理转存副本（`XunleiConstants.ShareRestorePath`），删除是移入回收站、列表默认含回收站文件（列目录要过滤）。
- 防回归：四家矩阵里迅雷单列 device/captcha 绑定项；无真账号时标 🟡。

### 10.14 夸克扫码轮询必须带 `client_id`

- 现象：二维码刚出来就显示失效（`Token Not Found`）。
- 根因：取码接口下发客户端标识 Cookie，而 `LoginQrService` 用 `UseCookies=false`；轮询只传 token 时服务端认为 token 不属于任何客户端。实测：只传 token → `50004002 Token Not Found`；带 `client_id=532&v=1.2` → `50004001` 正常等待扫码。
- 解法：`src/GeZi.Providers/Qr/LoginQrService.cs` 轮询 URL 固定带 `client_id=532&v=1.2`，注释里写明「曾经删掉过、那是错的、别再删」；轮询 2 秒一轮（与官网一致），状态分 WaitingScan/ScannedWaitConfirm/Expired/GotTicket 上报前端，未知 status 原样带回不吞信息。
- 通用教训：**无 Cookie 客户端要把 Cookie 里隐含的上下文显式参数化**；删参数前先查它替代了哪个 Cookie。

### 10.15 其他小坑（速查）

| 坑 | 解法落点 |
|---|---|
| Socket chmod 太早静默失败、权限停留 755 | `Program.cs` 在 `ApplicationStarted` 后设权限（默认 666，可覆盖；660 需先对齐网关属组） |
| GHCR 镜像名含大写被拒 | build.yml 里 `tr '[:upper:]' '[:lower:]'` |
| compose 镜像版本与 manifest 不一致 | CI 发版时 `sed` 同步两处（§6.5） |
| 阿里直链 Referer 写错域 → 403 签名错误 | 下载 Referer 必须 `https://www.alipan.com/`（`AliyunConstants.DownloadReferer`，签名含 Referer） |
| UC 渠道写成夸克的 `pckk_other_ch` 自证身份 | UC 用 `ucpan_other_ch`（`UcConstants.ApiUa` 注释） |
| 迅雷分享子目录缺 `pass_code_token` 被拒 | `XunleiConstants.ShareDetailPath` 注释，进子目录必带 |
| 状态文件写一半崩溃 | 原子写：临时文件 + Flush(true) + Move 覆盖（`GeZiState.Save`） |

---

## 11. 可复用检查清单：移植新 Windows 工具到 fnOS

> 用法：新项目立项时复制本节逐项打勾；每项标注「GeZi 的对应落点」供对照。打不了勾的项必须写明是「已知差异」还是「待 spike」。

### 11.1 评估与协议层

- [ ] 上游结构摸清：UI/核心/引擎/适配层各多少行、引用方向、唯一 NuGet/固化 DLL 清单。
- [ ] 核心与 UI 分离度结论：能搬的、要重写的、要丢弃的分别列明。
- [ ] 平台耦合点清单（TLS、加密、JSON、签名、磁盘、代理、托盘等）逐项有等价物或已知差异。
- [ ] 协议层逐家/逐服务核对：API 主机与网页主机是否分离（§10.11）、UA/渠道/Referer 一致性、CSRF 机制、分页与限流、错误码语义（RST vs 401 vs 业务 code）。
- [ ] 最大单点风险已 spike：真机、真账号、端到端，结论标注环境版本与日期。
- [ ] 许可证核查：AGPL 等传染性许可证对分发/网络服务的要求，包内附 LICENSE 与第三方声明（本仓库 `LICENSE`、`THIRD-PARTY-NOTICES.md`）。

### 11.2 登录

- [ ] 每家登录形态定版：扫码 / 短信 / token 粘贴 / 内嵌浏览器，及各自兜底。
- [ ] 换态链路端到端验证（不只探活域名）；轮询参数与 Cookie 上下文对齐（§10.14）。
- [ ] 凭据字段清单：哪些加密、哪些明文标识、device_id/captcha 绑定关系（§10.13）。
- [ ] 续期策略：过期时长、提前刷新、单次轮换串行化（§10.12）、回写落盘（§10.4）、失效显性告警。
- [ ] 无真账号的服务明确标未验证，不假装通过。

### 11.3 文件系统

- [ ] 路径语义：分隔符、大小写、保留名、超长路径、相对路径收口到统一工具类。
- [ ] 下载/数据目录映射：共享目录权限、uid/gid 对齐、文件属主验证。
- [ ] 磁盘类型检测 Linux 化，判定不了时保守默认（§4.2）；预分配在 btrfs 上的真实占空间策略。
- [ ] 空间检查、残留清理（`.parts`/临时文件清扫）、取消即清理 vs 暂停保留的语义。
- [ ] 状态文件原子写 + 崩溃恢复；旧格式导入/迁移路径。

### 11.4 并发与限速

- [ ] 并发预算按服务实测拐点定默认值，NAS 弱 CPU 下按 cgroup 夹取；`NOFILE` 与每连接缓冲内存预算。
- [ ] 限速自适应：被限流退避、空闲恢复；全局限速与单任务限速的叠加语义。
- [ ] 慢连接看门狗、直链失效刷新、退避重试轮次上限；四家/多服务等价核对。
- [ ] 传输层：H2/连接池在新栈上的行为实测；同步阻塞传输占线程的并发上限。

### 11.5 持久化与设置

- [ ] 任务持久化：重启状态机、自动续传开关、直链不落盘重新取链、转存副本清理记录。
- [ ] 账号/设置/历史的存储位置与格式（JSON vs SQLite 按量级选，勿提前引入）。
- [ ] 设置项全量映射原版：并发、限速、代理、目录、通知、历史上限；密码类设置「空=保持、显式清除」语义。
- [ ] 升级不丢数据：真机升级验证账号/设置/任务/文件。

### 11.6 日志与脱敏

- [ ] 日志环形缓冲 + 落盘轮转 + 级别过滤 + 增量拉取；写入时脱敏、回前端前脱敏。
- [ ] 诊断包不含凭据/profile；导出文件（直链等）不含 Cookie/token。
- [ ] 错误消息中文可读、带真实原因（缺什么、怎么办），不吞未知状态码。

### 11.7 打包与网关

- [ ] fpk 结构齐全：manifest、ui/config（入口带末尾斜杠）、cmd/*、config/privilege、config/resource、图标双尺寸。
- [ ] 统一网关：gatewayPrefix/gatewaySocket 一致、Socket 权限时机、PathBase 顺序、无斜杠入口 301（§10.1/§10.2）。
- [ ] 不暴露宿主机端口（或暴露时有鉴权）；网关用户头与独立密码的信任边界写明。
- [ ] Docker 多架构（amd64/arm64）、镜像名小写、compose 与 manifest 版本 CI 同步。
- [ ] 二进制资产通道确认：推不了就 base64 物化 + install/upgrade callback（§10.7）。

### 11.8 CI 与发版

- [ ] 触发方式：tag 发版 + 手动触发；版本号来源单一（tag 或 manifest）。
- [ ] CI 权限确认：workflows 权限、packages 权限（§10.8）；改不了 CI 时等价逻辑放 Dockerfile/callback。
- [ ] 产物：GHCR 镜像（版本标签 + latest 策略）、fpk artifact、Release 附件。
- [ ] 自测门禁：CI 跑不了就本地跑并记录基线，基线只增不减。
- [ ] 发版清单：改版本三处 → 自测 → 真机冒烟 → 打 tag → 升级验证 → 写演进表。

### 11.9 安全

- [ ] 凭据加密落盘、永不下发前端、永不进仓库/日志/诊断包/截图（§9）。
- [ ] 密码不硬编码进 compose；历史硬编码按泄漏轮换。
- [ ] 多用户隔离预留 owner 字段；上架前完成隔离 + 签名 + 审核确认。
- [ ] spike/调试凭据用完即弃；真机状态目录不覆盖、不外带。

---

## 12. 工时估算

### 12.1 两个口径

| 口径 | 估算 | 含义 |
|---|---|---|
| 从零完整移植 | **70–110 人日**（单人全职约 3.5–5.5 个月） | 评估报告口径：四网盘全保留、全部功能保留、含内嵌登录 Chromium 组件与真机浸泡；迅雷风控与 Chromium 部分有不可压缩不确定性 |
| 基于现有仓库补齐 | **35–60 人日** | 本仓库骨架（核心+Web+fpk）已存在的前提下，补齐到「全部功能等价」：含内嵌登录、边下边播流端点、多用户隔离预留、长期浸泡与文档 |

### 12.2 批次范围与人日对照（人工估算）

| 批次 | 范围 | 人日（人工） | 状态 |
|---|---|---|---|
| 网关修复 | 无斜杠 301、PathBase 顺序、Socket 权限、gateway-only、真机回归 | 2–4 | ✅ |
| 凭据回写 + 递归 | MergeNonEmptyFrom、UpdateCredential、ShareTreeExpander、四家核对、自测 | 4–7 | ✅ |
| 持久化 + 设置 | PersistedJob 状态机、重启续传、设置页全量、图标物化 | 5–8 | ✅ |
| UI 改版 | XAML 令牌翻译、五导航、灵动岛、三态主题、截图对照 | 6–10 | ✅ |
| 我的网盘/直链/批量/日志 | drive 浏览下载、直链三格式导出、批量拆分解析、日志+诊断包 | 6–10 | ✅ |
| 内嵌登录 | UC/阿里/迅雷登录等价物（纯 HTTP 和/或无头 Chromium+noVNC）、续期、captcha、失效告警、真机验证 | 12–20 | 🚧 进行中（0.0.3） |
| 收尾（估算内） | 边下边播流端点、CI 自测门禁、OpenSSL 移除 A/B、浸泡、文档 | 5–10 | 🟡 待排 |

已完成五批次人工估算合计约 23–39 人日；加上内嵌登录与收尾，落在「基于现有仓库补齐 35–60 人日」区间内自洽。

### 12.3 AI 辅助实际节奏与人工估算的区别

- 本次实际节奏：评估、spike、五批次补齐在数天内以 AI 辅助编码 + 人工真机配合（扫码、装包、截图确认）完成，远快于上表人工人日。压缩的主要是**纯编码与文档**部分：读 XAML 翻令牌、写 CRUD API、补自测、写批次代码。
- 压不掉的部分：**真账号验证**（只有夸克账号，UC/阿里/迅雷至今 🟡）、**真机装包冒烟**（每批次都要人在飞牛上操作）、**风控类不确定性**（迅雷 captcha、登录页滑块、服务端指纹变化）。这些环节的人日估算不能按 AI 速度打折。
- 因此对外承诺排期时用人工口径（70–110 / 35–60），对内排批次时可用 AI 节奏，但每批次仍要预留真机验证时间；把「代码写完」当「批次完成」是本次最容易犯的错，验收标准（§7/§8）就是为此设的。

---

## 13. 版本演进（上游基线 2.4.5；fnOS 版 0.0.x）

fnOS 版不跟随上游版本号，采用 **0.0.x 递增**：每批功能升一个 patch，tag `v0.0.x` 触发 CI 发版且 tag 版本覆盖 `fpk/manifest`。下表「内部批次」为开发期曾用的 2.4.x 标记，仅作对照。

| 版本 | 内容 | 状态 |
|---|---|---|
| 上游 2.4.5 | 上游 Windows 版基线（WPF 现代简约风重做、账号按真实 ID 识别）；fnOS 骨架期 compose 镜像标签亦为 2.4.5，核心移植 + 初版 Web UI + Docker fpk + 网关 Socket，自测基线 1066 | ✅ 基线 |
| 0.0.1 前后（内部 2.4.6） | 网关入口修复（无斜杠 301、PathBase+UseRouting、Socket chmod 时机、gateway-only）；凭据续期回写 + 文件夹递归解析，自测 1092 | ✅ |
| 0.0.2 前后（内部 2.4.7） | 任务持久化与重启续传、设置页、赛博朋克鸽子图标（base64 物化 + install/upgrade callback）；UI 按原版 XAML 改版（#EBEEF5/#4F6BED、220px 侧栏、五导航），自测 1111 | ✅ |
| v0.0.2（内部 2.4.8） | 我的网盘浏览/下载、直链获取与导出、批量导入（拆分+解析）、日志页与诊断包，自测 1160 | ✅ 最新发行版 |
| 0.0.3 | 内嵌登录批次：UC 扫码、阿里扫码、迅雷短信/密码登录（路线见 §7.3）；manifest/status/关于页统一 0.0.3 | ✅ 已落地 |
| 0.0.4 | 工程加固：net10.0 + resolute 镜像（系统 OpenSSL 3.5.5，删自编译）、ImageSharp→StbImageSharp、DiskMedia Windows 路径修复、安装向导 Web 密码 + 网关信任边界 + socket 权限可配、检查更新（GitHub Releases）、任务路径复制 + 视频 Range 预览；SelfTest 1237 全绿 | 🟡 本地提交未发版；登录扫码与 resolute 镜像 CI 拉取待复验 |

注：版本号三处同步（`fpk/manifest`、`src/GeZi.Web/Program.cs` 的 `Version`、CI 同步后的 compose 镜像标签）；仓库内 compose 标签滞后于 manifest 是 CI 同步机制的常态（§6.5），不要手动改 compose 冒充发版。

---

## 14. 附录：关键文件速查

| 想改什么 | 先读 |
|---|---|
| 网关/路由/鉴权/API 清单 | `src/GeZi.Web/Program.cs` |
| 任务调度与功能 API | `src/GeZi.Web/DownloadManager.cs`、`DownloadManager.Features.cs` |
| 账号/设置/任务持久化 | `src/GeZi.Web/GeZiState.cs`、`GeZiSettings.cs`、`PersistedJob.cs` |
| 前端三件套 | `src/GeZi.Web/wwwroot/index.html`、`style.css`、`app.js` |
| 八网盘端点与实测结论 | `src/GeZi.Providers/Quark/`、`Uc/UcConstants.cs`、`Aliyun/AliyunConstants.cs`、`Xunlei/XunleiConstants.cs`、`C139/C139Constants.cs`、`Pan115/Pan115Constants.cs`、`Tianyi/TianyiConstants.cs`、`PikPak/PikPakConstants.cs` |
| 扫码登录 | `src/GeZi.Providers/Qr/LoginQrService.cs` |
| 凭据合并/快照 | `src/GeZi.Providers/Shared/CredentialSnapshot.cs`、`PanCredential.MergeNonEmptyFrom`（`src/GeZi.Core/Api/PanProvider.cs` 一带） |
| 下载引擎续传/落盘 | `src/GeZi.DownloadEngine/Resume/`、`Storage/DiskMedia.cs` |
| 打包 | `fpk/manifest`、`fpk/app/ui/config`、`fpk/app/docker/docker-compose.yaml`、`fpk/cmd/*`、`Dockerfile` |
| CI/发版 | `.github/workflows/build.yml` |
| 图标物化 | `assets/README.md`、`fpk/cmd/install_callback`、`fpk/cmd/upgrade_callback` |
| 自测 | `tests/GeZi.SelfTest/Program.cs`、`WebPortTests.cs`、`MockHttpServer.cs` |

> 仓库目前无根目录 README；新接手者先读本文 + `assets/README.md` + 上游 `AGENTS.md`/`README.md`。补一份根 README（构建、部署、发版三命令）是已知待办。

---

## 15. 上游跟进记录

### v2.5.0（2026-12-27，上游 2f9efc9）→ fnOS 0.0.12

上游 v2.4.5..v2.5.0 共 201 提交。移植映射（四网盘范围）：

| 上游变更 | fnOS 状态 |
|---|---|
| 卡99%收尾自适应/低速中止/0B/s换链 | 已移植 DownloadService，阈值按文件大小自适应 |
| 限速自适应降并发 | 已移植，独立 _throttleCap 与公平配额取小 |
| 暂停不再建连/断在途、收尾守卫、失败不清续传、续传归档.stale | 已移植 |
| 长度不符不重试不判失败 | 已移植（行为变更：完成+提示，文件保留） |
| 迅雷续期/App设备号分离/转存去重/BatchDelete顺序/503熔断 | 已移植，未真机验证（无迅雷账号） |
| 阿里静默续期、UC校验本地判据、口令UC形态、提取码错不判失效、百度链接提示 | 已移植；阿里/UC 未真机验证 |
| 直链卡片列表/导出保存框/灵动岛停留公式/面包屑竞态/任务空状态/设置文案 | Web 等价已移植 |
| 夸克512只跑256 | 核实与现有实现一致，不改 |
| 新网盘 115/天翼/PikPak/139 | 0.0.12 时未移植；0.0.13 已逐家移植并整合（见下） |
| 托盘/边下边看/内存优化/磁盘缓存滑块/更新包下载 | Windows 专属，不做（Web 有预览/应用中心更新等价） |
| 账号库LiteDB/账号互相污染UI编排 | fnOS 自有状态体系，部分等价；污染类问题后续观察 |

基线更新：上游基线自此为 v2.5.0；下次跟进 diff v2.5.0..新版。

### fnOS 0.0.13（2026-12-28）：八网盘整合

上游 v2.5.0 的四家新网盘（移动云盘 C139=4 / 115 Pan115=5 / 天翼 Tianyi=6 /
PikPak=7，枚举数值与上游一致）并行移植后整合进共享层与 Web 前端：

| 网盘 | 登录方式（fnOS 无内嵌 WebView 的等价路线） | 下载头口径 | 并发默认 |
|---|---|---|---|
| 移动云盘 | 粘贴 Cookie 自动识别（yun.139.com，含 authorization） | 禁 Cookie/Authorization，PC UA + Referer/Origin | 64（保守，未实测） |
| 115网盘 | 粘贴 Cookie 自动识别（115.com，含 UID/CID/SEID） | 必须带 Cookie（GuestCookie 优先）+ 115Browser UA；单链并发按直链 c 参数封顶 | 2048（上游） |
| 天翼云盘 | 粘贴 Cookie 自动识别（cloud.189.cn，含 COOKIE_LOGIN_USER，绑定登录 IP，须与 NAS 同出口复制） | 不带 Cookie | 32（上游） |
| PikPak | 账号密码纯协议登录（密码不保存）或粘贴 refresh_token；境外服务，代理为 none 时 UI 提示 | 只带安卓 UA，禁 Cookie/Authorization/Referer/Origin | 64（保守，未实测） |

整合要点：`PanKind`/`PanCredential`（C139Cookie/Pan115Cookie/TianyiCookie/
PikPakRefreshToken/PikPakDeviceId，Clone/Merge/HasAny）/注册表/凭据快照
（四家轮换回写，天翼约 13 分钟一轮、PikPak refresh_token 轮换是关键）/
`PanUrlParser`（天翼分支在通用 code= 提取码正则之前委托）/客户端档案/
下载头注入与 115 并发封顶/连接预算 PanCount=8/设置页八项并发/账号存储与
加密备份字段/任务持久化 kind 按名兼容。`GuestCookie`/`MaxConnections`
按上游加进 Core `DownloadLink`（删 115 子类）。登录页八家卡片（四列两行）、
账号选择/我的网盘/直链导出/批量导入对八家可用。

验证状态：SelfTest 全绿（含四家新增与整合回归）；真机 Release 构建与
临时端口冒烟通过。🟡 未验证：四家真实账号登录/取链/下载全链路
（无 115/天翼/PikPak/139 测试账号），PikPak/139 并发默认值待实测校准。
