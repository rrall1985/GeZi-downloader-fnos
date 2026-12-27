// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0>.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Support;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Providers.Shared;
using GeZi.Providers.Uc;

namespace GeZi.Providers.Qr
{
    /// <summary>
    /// 扫码登录轮询阶段。移植自 Python Flet 版的做法：
    /// 每轮把"当前处于哪一步"上报给界面，用户能看到扫码/确认的实时反馈，
    /// 而不是干等 300 秒然后突然成功或失败。
    /// </summary>
    public enum QrLoginStage
    {
        /// <summary>等待用户扫码（接口返回 50004001 "Query result is empty"）。</summary>
        WaitingScan,
        /// <summary>已扫码，等待手机上点确认（接口开始返回非空结果但尚无 ticket）。</summary>
        ScannedWaitConfirm,
        /// <summary>二维码已失效，本轮会立刻结束，不再空转到超时。</summary>
        Expired,
        /// <summary>拿到 service_ticket，可以换取登录态了。</summary>
        GotTicket,
    }

    /// <summary>一次轮询的结果：阶段 + 原始 status + 原始 message（未识别时可原样展示，不吞信息）。</summary>
    public struct QrPollResult
    {
        public QrLoginStage Stage;
        public long Status;
        public string Message;
        public string Ticket;
    }

    /// <summary>
    /// 夸克 / UC 扫码登录：两家是同一套 CAS 扫码协议（取 token → 手机扫码确认 →
    /// service_ticket → account/info 换 Cookie），差别只有 client_id、域名与扫码 URL。
    /// 夸克 client_id=532（uop.quark.cn），UC client_id=381（api.open.uc.cn，POST）。
    /// 默认夸克，保持既有调用方行为不变。
    /// </summary>
    public class LoginQrService : IDisposable
    {
        private readonly HttpClient _http;
        private readonly PanKind _kind;

        public LoginQrService(PanKind kind = PanKind.Quark)
        {
            _kind = kind == PanKind.Uc ? PanKind.Uc : PanKind.Quark;
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.None,
            };
            NetworkOptions.ApplyTo(handler);
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        public PanKind Kind { get { return _kind; } }
        private bool IsUc { get { return _kind == PanKind.Uc; } }
        private string ClientId { get { return IsUc ? "381" : "532"; } }
        private string CasBase
        {
            get { return IsUc ? "https://api.open.uc.cn/cas/ajax" : "https://uop.quark.cn/cas/ajax"; }
        }

        /// <summary>扫码 URL（纯函数，可离线测）。UC 的 uc_param_str / uc_biz_str 为官网固定值。</summary>
        public static string BuildScanUrl(PanKind kind, string token)
        {
            if (kind == PanKind.Uc)
            {
                return "https://su.uc.cn/1_n0ZCv"
                    + "?uc_param_str=dsdnfrpfbivesscpgimibtbmnijblauputogpintnwktprchmt"
                    + "&token=" + Uri.EscapeDataString(token ?? "")
                    + "&client_id=381&uc_biz_str=S%3Acustom%7CC%3Atitlebar_fix";
            }
            return QuarkConstants.QrLoginScanBase
                + "?token=" + Uri.EscapeDataString(token ?? "")
                + "&client_id=532&ssb=weblogin&uc_param_str="
                + "&uc_biz_str=S:custom|OPT:SAREA@0|OPT:IMMERSIVE@1|OPT:BACK_BTN_STYLE@0";
        }

        /// <summary>CAS 轮询状态映射（纯函数）：ticket 优先，其次失效码、等待码，其余视为已扫码待确认。</summary>
        public static QrLoginStage MapPollStatus(long status, string ticket)
        {
            if (!string.IsNullOrEmpty(ticket)) return QrLoginStage.GotTicket;
            if (status == QuarkConstants.QrStatusTokenNotFound
                || status == QuarkConstants.QrStatusTokenExpired)
                return QrLoginStage.Expired;
            if (status == QuarkConstants.QrStatusWaitingScan)
                return QrLoginStage.WaitingScan;
            return QrLoginStage.ScannedWaitConfirm;
        }

        /// <summary>解析 CAS 响应（纯函数）：取 status/message 与 data.members 里的 token/service_ticket。</summary>
        public static QrPollResult ParseCasResponse(string json, out string token)
        {
            token = "";
            var res = AsDict(Deserialize(json));
            var members = AsDict(Get(AsDict(Get(res, "data")), "members"));
            token = AsString(Get(members, "token")) ?? "";
            long status = AsLong(Get(res, "status"));
            string ticket = AsString(Get(members, "service_ticket")) ?? "";
            return new QrPollResult
            {
                Stage = MapPollStatus(status, ticket),
                Status = status,
                Message = AsString(Get(res, "message")),
                Ticket = ticket,
            };
        }

        /// <summary>获取二维码 token 和扫码 URL（把 qrUrl 展示给用户或打开浏览器即可）。</summary>
        public async Task<(bool ok, string token, string qrUrl, string error)> GetQrCodeAsync()
        {
            try
            {
                string requestId = Guid.NewGuid().ToString("N");
                string url = CasBase + "/getTokenForQrcodeLogin?client_id=" + ClientId
                    + "&v=1.2&request_id=" + requestId;
                // UC 官网走 POST；参数同时放 query 与表单体，服务端读哪边都成立。
                // 夸克保持既有 GET 不变。
                string raw = IsUc
                    ? await PostFormRawAsync(url, new Dictionary<string, string>
                        {
                            { "client_id", ClientId }, { "v", "1.2" }, { "request_id", requestId },
                        }).ConfigureAwait(false)
                    : await GetRawTextAsync(url).ConfigureAwait(false);
                var parsed = ParseCasResponse(raw, out string token);
                if (parsed.Status != 2000000 || string.IsNullOrEmpty(token))
                {
                    string msg = parsed.Message ?? "无 token";
                    return (false, "", "", "获取扫码登录二维码失败: " + msg);
                }
                return (true, token, BuildScanUrl(_kind, token), "");
            }
            catch (Exception ex)
            {
                return (false, "", "", "扫码登录接口连接失败: " + ex.Message);
            }
        }

        /// <summary>
        /// 带状态上报的轮询：每轮解析 status/message 并通过 <paramref name="onState"/> 回调，
        /// 让界面能显示"等待扫码 → 已扫码待确认 → 成功 / 已过期"的实时进度。
        /// 返回最终结果：GotTicket 表示拿到 ticket；Expired 表示二维码失效（**立即返回**，
        /// 不再空转到超时）；其余情况表示超时。
        /// 对未知 status 采取"不吞信息"策略：原样带回 status 与 message，由界面展示，
        /// 而不是假装还在等待 —— 免得下次接口又加新状态码时用户又看到"卡住"。
        /// </summary>
        public async Task<QrPollResult> PollForTicketWithStatusAsync(
            string token, int timeoutSeconds = 180,
            IProgress<QrPollResult> onState = null,
            CancellationToken cancel = default)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            long lastReported = long.MinValue;
            while (DateTime.UtcNow < deadline)
            {
                cancel.ThrowIfCancellationRequested();
                // 与官方网页版一致：2 秒一轮（官网 setInterval(..., 2e3)）。
                // 原来用 1200ms，比官网密 40%，除了多打请求没有任何收益。
                await Task.Delay(2000, cancel).ConfigureAwait(false);

                QrPollResult once;
                try
                {
                    once = await PollOnceAsync(token, cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // 单次轮询失败继续，不打扰界面
                    continue;
                }

                if (once.Stage == QrLoginStage.GotTicket || once.Stage == QrLoginStage.Expired)
                {
                    Report(onState, once);
                    return once;
                }

                // 同一状态不重复上报，避免界面闪烁刷新
                if (once.Status != lastReported)
                {
                    lastReported = once.Status;
                    Report(onState, once);
                }
            }
            return new QrPollResult { Stage = QrLoginStage.Expired, Status = -1, Message = "超时" };
        }

        /// <summary>
        /// 单次轮询（Web 层每几秒调一次，不阻塞长轮询）。
        /// 网络异常不抛：返回 WaitingScan + 原因，会话保留等下一轮；
        /// 只有服务端明确回失效码才判 Expired。
        /// </summary>
        public async Task<QrPollResult> PollOnceAsync(string token, CancellationToken cancel = default)
        {
            try
            {
                // ⚠️ 必须带 client_id —— 2026-10-24 实测三轮 100% 复现（夸克）：
                //   只传 token               → {"status":50004002,"message":"Token Not Found"}
                //   token + client_id=532&v=1.2 → {"status":50004001,"message":"Query result is empty"}（正常等待扫码）
                // 原因：取码接口会下发客户端标识 Cookie，而本类用 UseCookies=false，
                // 轮询时若不显式带 client_id，服务端就认为这个 token 不属于任何客户端
                // → 直接判「不存在」，界面表现成「二维码刚出来就失效」。别删 client_id。
                string requestId = Guid.NewGuid().ToString("N");
                string url = CasBase + "/getServiceTicketByQrcodeToken?token="
                    + Uri.EscapeDataString(token ?? "") + "&client_id=" + ClientId
                    + "&v=1.2&request_id=" + requestId;
                string raw = IsUc
                    ? await PostFormRawAsync(url, new Dictionary<string, string>
                        {
                            { "token", token ?? "" }, { "client_id", ClientId },
                            { "v", "1.2" }, { "request_id", requestId },
                        }, cancel).ConfigureAwait(false)
                    : await GetRawTextAsync(url, cancel).ConfigureAwait(false);
                return ParseCasResponse(raw, out _);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new QrPollResult
                {
                    Stage = QrLoginStage.WaitingScan, Status = -1,
                    Message = "轮询暂时失败，继续等待：" + RootMessage(ex),
                };
            }
        }

        private static void Report(IProgress<QrPollResult> onState, QrPollResult r)
        {
            if (onState == null) return;
            try { onState.Report(r); } catch { /* 进度上报是旁路：UI 回调抛异常不能打断轮询；该状态的这次展示会丢，下一次状态变化仍会再报。 */ }
        }

        /// <summary>
        /// 用 service_ticket 换取登录 Cookie（<c>__pus</c> / <c>__puus</c>）。
        /// <para></para>
        /// <list type="number">
        /// <item><b>首选：OpenSSL 桥</b>（<see cref="PanAccountBridge"/>，P/Invoke 项目自带的
        ///       OpenSSL 3.5.7）。登录态只能由 <c>pan.quark.cn/account/info?st=</c> 下发，
        ///       而该域把 .NET 的 SChannel 全部 RST 掉（按 ClientHello 指纹过滤）。
        ///       这是唯一能真正拿到 <c>__pus</c> 的正路。**软件里没有 Python 进程**，
        ///       通道不可用时是 OpenSSL 的两个 DLL 没加载起来（见 <see cref="OpenSslTls"/>）。</item>
        /// <item><b>回退：纯 .NET</b>。OpenSSL 通道不可用时，退到 uop 域尝试（只能拿到
        ///       <c>_UP_*</c> 系列，通常无法完成登录），并如实说明原因。</item>
        /// </list>
        /// </summary>
        public async Task<(bool ok, string cookie, string error)> ExchangeTicketAsync(string ticket)
        {
            if (IsUc)
                return await ExchangeUcTicketAsync(ticket).ConfigureAwait(false);

            // ---- 路径 1：OpenSSL 桥（正路） ----
            var viaBridge = await ExchangeViaBridgeAsync(ticket).ConfigureAwait(false);
            if (viaBridge.HasValue)
            {
                var r = viaBridge.Value;
                if (r.Ok) return (true, r.Cookie, "");
                // 桥可用但换失败 → 带上原因继续走回退，让错误信息更完整
                _bridgeFailure = r.Error + (string.IsNullOrEmpty(r.Detail) ? "" : "（" + r.Detail + "）");
            }
            else
            {
                // 2026-12-06（用户要求）：这里原来写「本机未找到可用的 Python」——
                // 软件早就没有 Python 了，真实原因是 libssl/libcrypto 没加载起来。
                // 直接把探测原因带出来，用户才知道是缺 DLL 还是缺 VC++ 运行库。
                _bridgeFailure = "OpenSSL 通道不可用（缺 libssl-3-x64.dll / libcrypto-3-x64.dll，"
                    + "或缺 VC++ 2015-2022 运行库）：" + OpenSslTls.ProbeError;
            }

            // ---- 路径 2：纯 .NET 回退 ----
            try
            {
                var jar = new CookieContainer { Capacity = 500, PerDomainCapacity = 200 };
                var handler = new HttpClientHandler
                {
                    CookieContainer = jar,
                    UseCookies = true,
                    AllowAutoRedirect = true,
                    AutomaticDecompression = DecompressionMethods.None,
                };
                NetworkOptions.ApplyTo(handler);
                using (handler)
                using (var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan })
                {
                    // 收集每一步的失败原因，最终拼进错误信息 —— 不再笼统报"发送请求时出错"。
                    var problems = new List<string>();
                    string stQ = Uri.EscapeDataString(ticket);

                    // 1a) 用 service_ticket 在 uop 域激活登录态。
                    // `uop.quark.cn` 在 .NET 里可达，且实测同样接受 service_ticket 并下发
                    // 一整套 `.quark.cn` 域的登录 Cookie（`_UP_*` 系列）。
                    // 把它放第一位，是因为下面 1b 的 pan.quark.cn 在 .NET 栈**必然失败**。
                    try
                    {
                        await GetRawAsync(http, QuarkConstants.CasLoginUrl + "?st=" + stQ + "&lw=scan",
                            new Dictionary<string, string>
                            {
                                { "Origin", "https://pan.quark.cn" },
                                { "Accept", "text/html,application/xhtml+xml,*/*;q=0.8" },
                            }, 20).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        problems.Add("uop.quark.cn/cas/login 失败: " + RootMessage(ex));
                    }

                    // 1b) 官方主入口。.NET 下会因 TLS 指纹被 RST，失败**不算错**。
                    try
                    {
                        await GetRawAsync(http, QuarkConstants.AccountUrl + "?st=" + stQ + "&lw=scan",
                            new Dictionary<string, string>
                            {
                                { "Origin", "https://pan.quark.cn" },
                                { "Accept", "text/html,application/xhtml+xml,*/*;q=0.8" },
                            }, 20).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // 只记录，不返回 —— 关键 Cookie 可能已由 1a 那步拿到，
                        // 且后续 enrich 仍有机会补全。
                        problems.Add("pan.quark.cn 激活登录态失败（该域在本机 .NET 栈不可达，属已知限制）: " + RootMessage(ex));
                    }

                    // 2) 补全网盘/下载接口所需 Cookie（__puus 等）
                    string[] enrich =
                    {
                        "https://pan.quark.cn/list",
                        "https://drive-pc.quark.cn/1/clouddrive/file/sort?pr=ucpro&fr=pc&uc_param_str=&pdir_fid=0&_page=1&_size=50&_fetch_total=1&_sort=file_type:asc,updated_at:desc",
                        "https://drive.quark.cn/1/clouddrive/member?pr=ucpro&fr=pc&uc_param_str=&fetch_subscribe=true",
                    };
                    foreach (var u in enrich)
                    {
                        try
                        {
                            await GetRawAsync(http, u, new Dictionary<string, string>
                            {
                                { "User-Agent", QuarkConstants.DlUa },
                                { "Origin", "https://pan.quark.cn" },
                            }, 20).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            problems.Add(new Uri(u).Host + " 失败: " + RootMessage(ex));
                        }
                    }

                    // 3) 汇总所有 *.quark.cn 域的 Cookie
                    var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    string[] domains =
                    {
                        "https://pan.quark.cn", "https://drive-pc.quark.cn", "https://drive.quark.cn",
                        "https://uop.quark.cn", "https://su.quark.cn",
                    };
                    foreach (var d in domains)
                    {
                        try
                        {
                            foreach (Cookie c in jar.GetCookies(new Uri(d)))
                                dict[c.Name] = c.Value;
                        }
                        catch { /* 这几个域名是写死的，GetCookies 正常只返回子集；这里兜 URI/容器异常，跳过该域不影响 __puus 判据。 */ }
                    }
                    string cookie = JoinCookies(dict);

                    // 4) 判定是否拿到了关键登录 Cookie（`__puus`）。
                    // 这里**只认 `__puus`**，不把 `_UP_*` 系列当成功证据 ——
                    // 实测：即使 st 完全无效，`uop.quark.cn/cas/login` 也会照常下发
                    // `_UP_F7E_8D_` / `_UP_A4A_11_` / `_UP_D_` 等 Cookie，且 `_UP_D_` 的值
                    // 在真假票据下并不稳定（假票据有时也回 `pc`）。**没有可靠的"看起来像成功"
                    // 的信号**，所以不能靠猜 —— 判据必须保守，否则会把失败伪装成成功。
                    // 真正的"是否登录成功"由调用方的 ApplyLoginAsync → ValidateAsync 判定：
                    // 它会拿这份 Cookie 去调可达的 `drive-pc.quark.cn` 业务接口，
                    // 用真实返回码说话（那才是唯一能自证的判据）。
                    if (dict.ContainsKey(QuarkConstants.LoginCookieKey))
                        return (true, cookie, "");

                    // 纯 .NET 回退也失败。把"为什么正路没走通"讲清楚 —— 用户最需要知道的是
                    // "缺什么、怎么办"，而不是一句笼统的"未取回关键登录态"。
                    string detail = problems.Count > 0 ? ("；明细: " + string.Join(" | ", problems)) : "";
                    return (false, cookie, BuildExchangeFailureMessage(detail));
                }
            }
            catch (Exception ex)
            {
                return (false, "", BuildExchangeFailureMessage("；异常: " + RootMessage(ex)));
            }
        }

        /// <summary>
        /// UC 换态：GET drive.uc.cn/account/info?st=&amp;lw=scan 收集 Set-Cookie
        /// （__pus/__puus），再 enrich pc-api.uc.cn config 补齐会话 Cookie。
        /// Linux 纯 .NET 栈对 drive.uc.cn / pc-api.uc.cn 已实证可达（无 TLS 指纹 RST），
        /// 不需要夸克那条 OpenSSL 桥。判据认 __puus；缺 __pus 时仍保存但给出警告
        /// （__pus 是长效凭证，缺了登录态数小时后会失效且无法自动续期）。
        /// </summary>
        private async Task<(bool ok, string cookie, string error)> ExchangeUcTicketAsync(string ticket)
        {
            try
            {
                var jar = new CookieContainer { Capacity = 500, PerDomainCapacity = 200 };
                var handler = new HttpClientHandler
                {
                    CookieContainer = jar,
                    UseCookies = true,
                    AllowAutoRedirect = true,
                    AutomaticDecompression = DecompressionMethods.None,
                };
                NetworkOptions.ApplyTo(handler);
                using (handler)
                using (var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan })
                {
                    var problems = new List<string>();
                    string stQ = Uri.EscapeDataString(ticket ?? "");

                    try
                    {
                        await GetRawAsync(http, UcConstants.AccountInfoUrl + "?st=" + stQ + "&lw=scan",
                            new Dictionary<string, string>
                            {
                                { "User-Agent", UcConstants.WebUa },
                                { "Origin", UcConstants.Origin },
                                { "Referer", UcConstants.Referer },
                                { "Accept", "text/html,application/xhtml+xml,*/*;q=0.8" },
                            }, 20).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        problems.Add("drive.uc.cn/account/info 失败: " + RootMessage(ex));
                    }

                    string[] enrich =
                    {
                        UcConstants.ConfigUrl,
                        UcConstants.ApiBase + "/1/clouddrive/file/sort?pr=" + UcConstants.Pr
                            + "&fr=pc&uc_param_str=&pdir_fid=0&_page=1&_size=50&_fetch_total=1"
                            + "&_sort=file_type:asc,updated_at:desc",
                    };
                    foreach (var u in enrich)
                    {
                        try
                        {
                            await GetRawAsync(http, u, new Dictionary<string, string>
                            {
                                { "User-Agent", UcConstants.ApiUa },
                                { "Origin", UcConstants.Origin },
                                { "Referer", UcConstants.Referer },
                            }, 20).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            problems.Add(new Uri(u).Host + " 失败: " + RootMessage(ex));
                        }
                    }

                    var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    string[] domains =
                    {
                        "https://drive.uc.cn", "https://pc-api.uc.cn",
                        "https://api.open.uc.cn", "https://su.uc.cn",
                    };
                    foreach (var d in domains)
                    {
                        try
                        {
                            foreach (Cookie c in jar.GetCookies(new Uri(d)))
                                dict[c.Name] = c.Value;
                        }
                        catch { /* 写死域名，跳过异常域不影响 __puus 判据 */ }
                    }
                    string cookie = JoinCookies(dict);

                    if (dict.ContainsKey(UcConstants.CookiePuus))
                    {
                        string warning = dict.ContainsKey(UcConstants.CookiePus)
                            ? ""
                            : "未取回长效凭证 __pus，登录态可能数小时后失效；"
                              + "失效后请重新扫码，或在「添加账号」里粘贴完整 Cookie。";
                        return (true, cookie, warning);
                    }

                    string detail = problems.Count > 0
                        ? "；明细: " + string.Join(" | ", problems) : "";
                    return (false, cookie,
                        "UC 扫码登录未能取回登录态（未拿到 __puus）" + detail
                        + "。可重试扫码，或到「登录」页粘贴 UC Cookie 手动添加。");
                }
            }
            catch (Exception ex)
            {
                return (false, "",
                    "UC 扫码登录换取登录态失败：" + RootMessage(ex)
                    + "。可重试扫码，或手动粘贴 UC Cookie。");
            }
        }

        // 上一次 OpenSSL 桥的失败原因（通道不可用时也会填）。用于拼装最终错误文案。
        private string _bridgeFailure;

        /// <summary>调用 OpenSSL 桥换 Cookie。返回 null 表示"通道不可用，此路不通"。</summary>
        private static Task<PanAccountBridge.ExchangeOutcome?> ExchangeViaBridgeAsync(string ticket)
        {
            // 探测 + 进程调用都是阻塞式的，放到线程池跑，避免卡住 UI。
            return Task.Run<PanAccountBridge.ExchangeOutcome?>(() =>
            {
                try
                {
                    return PanAccountBridge.Exchange(ticket);
                }
                catch (Exception ex)
                {
                    return new PanAccountBridge.ExchangeOutcome
                    {
                        Ok = false,
                        Error = "OpenSSL 桥调用异常: " + ex.Message,
                    };
                }
            });
        }

        /// <summary>拼装"两条路都失败"时的用户可读错误信息。</summary>
        private string BuildExchangeFailureMessage(string netDetail)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("扫码登录未能取回登录态");
            if (!string.IsNullOrEmpty(_bridgeFailure))
                sb.Append("；OpenSSL 通道: ").Append(_bridgeFailure);
            sb.Append("；.NET 通道: 未取回 ")
              .Append(QuarkConstants.LoginCookieKey).Append(netDetail)
              .Append("。可到「登录」页用「导入并登录」手动粘贴 Cookie。");
            return sb.ToString();
        }

        /// <summary>取最内层异常的消息 —— 外层往往只是"发送请求时出错"，真正原因在里面。</summary>
        private static string RootMessage(Exception ex)
        {
            var e = ex;
            int guard = 0;
            while (e.InnerException != null && guard++ < 8)
                e = e.InnerException;
            return e.GetType().Name + ": " + e.Message;
        }

        // ---------------- 工具 ----------------

        private void ApplyCasHeaders(HttpRequestMessage req)
        {
            req.Headers.TryAddWithoutValidation("User-Agent",
                IsUc ? UcConstants.WebUa : QuarkConstants.ApiUa);
            req.Headers.TryAddWithoutValidation("Referer",
                IsUc ? UcConstants.Referer : QuarkConstants.Referer);
            if (IsUc)
                req.Headers.TryAddWithoutValidation("Origin", UcConstants.Origin);
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        }

        private async Task<string> GetRawTextAsync(string url, CancellationToken cancel = default)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                ApplyCasHeaders(req);
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(15));
                    using (var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false))
                        return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
        }

        private async Task<string> PostFormRawAsync(string url,
            Dictionary<string, string> form, CancellationToken cancel = default)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Post, url))
            {
                ApplyCasHeaders(req);
                req.Content = new FormUrlEncodedContent(form);
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(15));
                    using (var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false))
                        return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
        }

        private static async Task GetRawAsync(HttpClient http, string url, Dictionary<string, string> headers, int timeoutSeconds)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                if (!headers.ContainsKey("User-Agent")) headers["User-Agent"] = QuarkConstants.ApiUa;
                if (!headers.ContainsKey("Referer")) headers["Referer"] = QuarkConstants.Referer;
                if (!headers.ContainsKey("Accept")) headers["Accept"] = "application/json, text/plain, */*";
                if (!headers.ContainsKey("Accept-Language")) headers["Accept-Language"] = "zh-CN,zh;q=0.9";
                foreach (var kv in headers)
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
                using (var resp = await http.SendAsync(req, cts.Token).ConfigureAwait(false))
                {
                    await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                }
            }
        }

        private static object Deserialize(string json)
            => GeZi.Core.Api.PanJson.Deserialize(json);

        private static Dictionary<string, object> AsDict(object o) => o as Dictionary<string, object>;

        private static object Get(Dictionary<string, object> d, string key)
        {
            if (d != null && d.TryGetValue(key, out var v))
                return v;
            return null;
        }

        private static string AsString(object o) => o as string;

        private static long AsLong(object o)
        {
            if (o is long) return (long)o;
            if (o is int) return (int)o;
            if (o is double) return (long)(double)o;
            if (o is decimal) return (long)(decimal)o;
            if (o is string s) { long v; return long.TryParse(s, out v) ? v : 0; }
            return 0;
        }

        private static string JoinCookies(Dictionary<string, string> d)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in d)
            {
                if (sb.Length > 0) sb.Append("; ");
                sb.Append(kv.Key).Append('=').Append(kv.Value);
            }
            return sb.ToString();
        }

        public void Dispose() => _http.Dispose();
    }
}
