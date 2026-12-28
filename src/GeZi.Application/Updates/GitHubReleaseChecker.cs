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
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;

namespace GeZi.Services
{
    /// <summary>
    /// 查 GitHub Releases 的「最新发布」。
    /// 🚨 0.0.13：api.github.com 未认证限流（60 次/小时/IP，共享出口
    /// 很容易被别人耗尽）会在真机上反复 403。改走不吃 API 配额的
    /// github.com 网页端点：① releases/latest 重定向 Location 解析 tag
    /// （语义与 API latest 一致，跳过预发布）；② releases.atom 解析
    /// 首条；③ 两者都失败才回退 API。版本比较逻辑不变。
    /// 国内访问 GitHub 偶发不通，整体 10 秒超时足够区分"慢"和"不通"；
    /// 代理走设置页的 NetworkOptions（与下载同一套显式代理配置）。
    /// fnOS 版查 rrall1985/GeZi-downloader-fnos（构造参数注入仓库）。
    /// </summary>
    public sealed class GitHubReleaseChecker
    {
        public string RepoOwner { get; }
        public string RepoName { get; }

        /// <summary>最新发布接口（GitHub 固定语义：永远指向 latest release）。
        /// 环境变量 GEZI_UPDATE_API_URL 可覆盖（自测/冒烟指向本地 mock）。</summary>
        public string LatestApiUrl =>
            Environment.GetEnvironmentVariable("GEZI_UPDATE_API_URL") is string overrideUrl
            && !string.IsNullOrWhiteSpace(overrideUrl)
                ? overrideUrl
                : "https://api.github.com/repos/" + RepoOwner + "/" + RepoName + "/releases/latest";

        /// <summary>仓库 Releases 列表页（API 失败时给用户的手动入口）。</summary>
        public string ReleasesPageUrl =>
            "https://github.com/" + RepoOwner + "/" + RepoName + "/releases";

        private string UserAgent =>
            "GeZi-Updater (https://github.com/" + RepoOwner + "/" + RepoName + ")";

        private readonly TimeSpan _timeout;

        public GitHubReleaseChecker(string repoOwner = "huaotem-bot",
            string repoName = "GeZi-downloader", TimeSpan? timeout = null)
        {
            RepoOwner = string.IsNullOrWhiteSpace(repoOwner) ? "huaotem-bot" : repoOwner.Trim();
            RepoName = string.IsNullOrWhiteSpace(repoName) ? "GeZi-downloader" : repoName.Trim();
            _timeout = timeout ?? TimeSpan.FromSeconds(10);
        }

        /// <summary>查最新发布。取不到 / 解析失败 / 版本号不认识时返回 null。</summary>
        public async Task<GitHubRelease> FindLatestAsync(CancellationToken ct = default(CancellationToken))
        {
            var (release, _) = await FindLatestWithErrorAsync(ct).ConfigureAwait(false);
            return release;
        }

        /// <summary>releases/latest 网页端点（302 到 /releases/tag/{tag}，不吃 API 配额）。</summary>
        public string LatestPageUrl =>
            "https://github.com/" + RepoOwner + "/" + RepoName + "/releases/latest";

        /// <summary>releases.atom 订阅端点（不吃 API 配额）。</summary>
        public string ReleasesAtomUrl =>
            "https://github.com/" + RepoOwner + "/" + RepoName + "/releases.atom";

        private bool HasApiOverride =>
            Environment.GetEnvironmentVariable("GEZI_UPDATE_API_URL") is string o
            && !string.IsNullOrWhiteSpace(o);

        /// <summary>查最新发布并带中文失败原因（手动检查更新时展示）。</summary>
        public async Task<(GitHubRelease Release, string Error)> FindLatestWithErrorAsync(
            CancellationToken ct = default(CancellationToken))
        {
            // 整体 10 秒截止：三级回退共享同一预算，不叠成 30 秒
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(_timeout);
                var token = deadline.Token;
                string lastError = "";
                try
                {
                    if (!HasApiOverride)
                    {
                        // ① 重定向 Location（不跟随，只读 Location）
                        try
                        {
                            var rel = await FindViaRedirectAsync(token)
                                .ConfigureAwait(false);
                            if (rel != null) return (rel, "");
                            lastError = "GitHub 未返回最新发布信息（可能尚无正式发行版）";
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { lastError = ex.Message; }

                        // ② releases.atom
                        try
                        {
                            string atom = await GetStringAsync(
                                ReleasesAtomUrl, token, "application/atom+xml")
                                .ConfigureAwait(false);
                            var rel = ParseAtom(atom);
                            if (rel != null) return (rel, "");
                            lastError = "无法解析 GitHub 返回的最新发布信息";
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { lastError = ex.Message; }
                    }

                    // ③ 回退 API（或 GEZI_UPDATE_API_URL 覆盖时只走这里）
                    string json = await GetStringAsync(LatestApiUrl, token)
                        .ConfigureAwait(false);
                    if (string.IsNullOrEmpty(json))
                        return (null, "GitHub 未返回最新发布信息（可能尚无正式发行版）");
                    var release = Parse(json);
                    if (release == null)
                        return (null, "无法解析 GitHub 返回的最新发布信息");
                    return (release, "");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return (null, "检查更新超时（10 秒），请检查网络或在设置中配置代理后重试");
                }
                catch (HttpRequestException ex)
                {
                    return (null, "无法连接 GitHub 检查更新：" + ex.Message
                        + "（可检查网络，或在设置中配置代理后重试）");
                }
                catch (Exception ex)
                {
                    return (null, "检查更新失败："
                        + (string.IsNullOrEmpty(lastError) ? ex.Message : lastError));
                }
            }
        }

        /// <summary>
        /// GET releases/latest 且不跟随重定向，从 Location 解析 tag。
        /// 拿不到 Location / tag 不认识时返回 null（调用方回退 atom/API）。
        /// </summary>
        private async Task<GitHubRelease> FindViaRedirectAsync(CancellationToken ct)
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = _timeout,
                AllowAutoRedirect = false,
            };
            NetworkOptions.ApplyTo(handler);
            using (handler)
            using (var client = new HttpClient(handler, disposeHandler: false))
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
                using (var request = new HttpRequestMessage(HttpMethod.Get, LatestPageUrl))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                    using (var resp = await client.SendAsync(request,
                        HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false))
                    {
                        int code = (int)resp.StatusCode;
                        if (code < 300 || code >= 400)
                            throw new HttpRequestException(
                                "GitHub 发行版页面返回 HTTP " + code);
                        string location = resp.Headers.Location?.ToString() ?? "";
                        string tag = ParseTagFromRedirectLocation(location);
                        if (tag == null)
                            return null;
                        string htmlUrl = location.StartsWith("http",
                                StringComparison.OrdinalIgnoreCase)
                            ? location
                            : "https://github.com" + location;
                        return BuildReleaseFromTag(tag, htmlUrl);
                    }
                }
            }
        }

        /// <summary>从重定向 Location 里解析 tag（/releases/tag/{tag}）。</summary>
        internal static string ParseTagFromRedirectLocation(string location)
        {
            if (string.IsNullOrWhiteSpace(location))
                return null;
            var m = Regex.Match(location, @"/releases/tag/([^/?#\s]+)");
            if (!m.Success)
                return null;
            string tag = Uri.UnescapeDataString(m.Groups[1].Value).Trim();
            return tag.Length == 0 ? null : tag;
        }

        /// <summary>由 tag 构建发布信息（重定向/atom 路线没有 assets/body）。</summary>
        internal static GitHubRelease BuildReleaseFromTag(string tag, string htmlUrl)
        {
            if (!UpdateVersion.TryParse(tag, out var v) || v == null)
                return null;
            return new GitHubRelease
            {
                TagName = tag,
                Title = tag,
                Body = "",
                HtmlUrl = htmlUrl ?? "",
                Version = v,
            };
        }

        /// <summary>
        /// 解析 releases.atom 首条 entry：tag 取 link href 的
        /// /releases/tag/{tag}，标题取 title，时间取 updated。
        /// </summary>
        internal static GitHubRelease ParseAtom(string atom)
        {
            if (string.IsNullOrWhiteSpace(atom))
                return null;
            var entry = Regex.Match(atom, @"<entry>(.*?)</entry>",
                RegexOptions.Singleline);
            if (!entry.Success)
                return null;
            string body = entry.Groups[1].Value;
            var link = Regex.Match(body,
                @"<link[^>]*href=""([^""]*/releases/tag/[^""]+)""");
            if (!link.Success)
                return null;
            string htmlUrl = System.Net.WebUtility.HtmlDecode(link.Groups[1].Value);
            string tag = ParseTagFromRedirectLocation(htmlUrl);
            var rel = BuildReleaseFromTag(tag, htmlUrl);
            if (rel == null)
                return null;
            var title = Regex.Match(body, @"<title>(.*?)</title>",
                RegexOptions.Singleline);
            if (title.Success)
            {
                string t = System.Net.WebUtility.HtmlDecode(
                    Regex.Replace(title.Groups[1].Value, "<[^>]+>", "")).Trim();
                if (t.Length > 0)
                    rel.Title = t;
            }
            var updated = Regex.Match(body, @"<updated>([^<]+)</updated>");
            if (updated.Success
                && DateTime.TryParse(updated.Groups[1].Value,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var pub))
                rel.PublishedAt = pub;
            return rel;
        }

        /// <summary>
        /// GET 一个 URL 并返回响应体。走设置页代理（NetworkOptions），
        /// 10 秒超时；HTTP 非 2xx 抛 HttpRequestException 带状态码。
        /// </summary>
        private async Task<string> GetStringAsync(string url, CancellationToken ct,
            string accept = "application/vnd.github+json")
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = _timeout,
            };
            NetworkOptions.ApplyTo(handler);
            using (handler)
            using (var client = new HttpClient(handler, disposeHandler: false))
            {
                // 超时由调用方的整体 deadline token 控制（10 秒）
                client.Timeout = Timeout.InfiniteTimeSpan;
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                    request.Headers.TryAddWithoutValidation("Accept", accept);
                    using (var resp = await client.SendAsync(request,
                        HttpCompletionOption.ResponseContentRead, ct)
                        .ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            int code = (int)resp.StatusCode;
                            string hint = code == 403 || code == 429
                                ? "（可能触发 GitHub API 未认证限流，请稍后重试）" : "";
                            throw new HttpRequestException(
                                "GitHub 接口返回 HTTP " + code + hint);
                        }
                        return await resp.Content.ReadAsStringAsync(ct)
                            .ConfigureAwait(false);
                    }
                }
            }
        }

        /// <summary>把 GitHub 的 release JSON 解析成 <see cref="GitHubRelease"/>。</summary>
        internal static GitHubRelease Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                var ser = new DataContractJsonSerializer(typeof(ReleaseDto));
                using (var ms = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)))
                {
                    var dto = ser.ReadObject(ms) as ReleaseDto;
                    if (dto == null) return null;

                    var rel = new GitHubRelease
                    {
                        TagName = dto.tag_name ?? "",
                        Title = dto.name ?? "",
                        Body = dto.body ?? "",
                        HtmlUrl = dto.html_url ?? "",
                    };

                    UpdateVersion v;
                    if (!UpdateVersion.TryParse(dto.tag_name, out v) || v == null)
                        return null;   // tag 不符合 v主.次.补 → 当作没有（不误报）
                    rel.Version = v;

                    DateTime pub;
                    if (!string.IsNullOrEmpty(dto.published_at)
                        && DateTime.TryParse(dto.published_at,
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.RoundtripKind, out pub))
                        rel.PublishedAt = pub;

                    // assets 里挑 win64 安装包。
                    // 🚨 2026-11-15 修「永远找不到安装包」：
                    //   打包脚本 tools/package_release.py 生成的名字是 **GeZi-vX.Y.Z-win-x64.zip**，
                    //   而这里原来只认 "-win64.zip" ⇒ 一个都匹配不上 ⇒ AssetSize 恒 0、
                    //   「安装包大小」徽章不显示、也没法给「直接下载」入口。
                    //   ⇒ 判据统一走 Core 的 UpdateAsset（自检能直接断言），两种命名都认。
                    //   另外顺手把 browser_download_url 一起取下来（安装包直链）。
                    // fnOS 版优先 .fpk 安装包；上游仓库则挑 win64 包（UpdateAsset 判据）
                    AssetDto picked = null;
                    foreach (var a in NonNull(dto.assets))
                    {
                        if (a?.name != null
                            && a.name.EndsWith(".fpk", StringComparison.OrdinalIgnoreCase))
                        { picked = a; break; }
                    }
                    if (picked == null)
                    {
                        foreach (var a in NonNull(dto.assets))
                        {
                            if (a == null) continue;
                            if (!UpdateAsset.IsWindowsPackage(a.name)) continue;
                            picked = a;
                            break;
                        }
                    }
                    if (picked != null)
                    {
                        rel.AssetName = picked.name ?? "";
                        rel.AssetSize = picked.size;
                        rel.AssetUrl = picked.browser_download_url ?? "";
                    }
                    return rel;
                }
            }
            catch
            {
                return null;
            }
        }

        private static IEnumerable<AssetDto> NonNull(List<AssetDto> list)
        {
            return list ?? new List<AssetDto>();
        }

        /// <summary>GitHub release JSON 的最小字段集（snake_case → DataMember Name）。</summary>
        [DataContract]
        internal sealed class ReleaseDto
        {
            [DataMember(Name = "tag_name")] public string tag_name = null;
            [DataMember(Name = "name")] public string name = null;
            [DataMember(Name = "body")] public string body = null;
            [DataMember(Name = "html_url")] public string html_url = null;
            [DataMember(Name = "published_at")] public string published_at = null;
            [DataMember(Name = "assets")] public List<AssetDto> assets = null;
        }

        [DataContract]
        internal sealed class AssetDto
        {
            [DataMember(Name = "name")] public string name = null;
            [DataMember(Name = "size")] public long size = 0;

            /// <summary>安装包直链（GitHub 附件下载 URL）；取不到为空串。</summary>
            [DataMember(Name = "browser_download_url")] public string browser_download_url = null;
        }
    }
}
