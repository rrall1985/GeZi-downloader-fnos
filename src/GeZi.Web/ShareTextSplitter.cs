// GeZi Web — 批量导入：混排分享文案拆分（纯函数，不发网络请求）
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using GeZi.Core.Api;
using GeZi.Providers.Shared;

namespace GeZi.Web;

/// <summary>
/// 从混排文本（多链接 + 提取码 + 说明文字）拆出多个 <see cref="PanShareRef"/>。
/// 纯函数：只做文本识别，单条解析复用 <see cref="PanUrlParser.Parse"/>，
/// 不发任何网络请求（「粘贴即识别」与批量解析共用）。
///
/// 识别规则：
/// ① https?:// 链接，以及裸域名形态（八家：pan.quark.cn/s/...、drive.uc.cn/s/...、
///    www.alipan.com/s/...、pan.xunlei.com/s/...、yun.139.com/w/i/...、
///    115.com/s/...、cloud.189.cn/...、mypikpak.com/s/...）；
/// ② 提取码优先取 URL 参数（?pwd= 等，PanUrlParser 已处理），
///    否则在「该链接结束 → 下一链接开始」之间的文案里找
///    提取码/密码/访问码/分享码/口令 等关键词后的值，关联到该链接；
///    链接前的文案不关联（避免把上一条的提取码串到下一条）；
/// ③ 按 kind+shareId+startFid 去重（保留首次出现，含其提取码）；
/// ④ 上限 20 条，超出截断。
/// </summary>
public static class ShareTextSplitter
{
    public const int MaxItems = 20;

    // 带协议头的链接
    private static readonly Regex UrlWithScheme = new Regex(
        @"https?://[^\s""'<>，。；、）】\u3000-\u9fff\uff00-\uffef]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 裸域名形态：八家域名 + 分享路径（/s/ 为主；天翼是 /t/ 或 ?code=、
    // 移动云盘是 /w/i/、115 口令形式 /sw…-{pwd}/，避免把普通域名当链接）
    private static readonly Regex BareUrl = new Regex(
        @"(?:(?:[\w-]+\.)*(?:quark\.cn|uc\.cn|aliyundrive\.com|alipan\.com|xunlei\.com|115\.com|115cdn\.com|115rc\.com|anxia\.com|mypikpak\.com)/s/[^\s""'<>，。；、）】\u3000-\u9fff\uff00-\uffef]*"
        + @"|(?:[\w-]+\.)*189\.cn(?:/t/[^\s""'<>，。；、）】\u3000-\u9fff\uff00-\uffef]*|/[^\s""'<>，。；、）】\u3000-\u9fff\uff00-\uffef]*\?code=[^\s""'<>，。；、）】\u3000-\u9fff\uff00-\uffef]*)"
        + @"|(?:[\w-]+\.)*139\.com/[^\s""'<>，。；、）】\u3000-\u9fff\uff00-\uffef]*/w/i/[^\s""'<>，。；、）】\u3000-\u9fff\uff00-\uffef]*"
        + @"|(?:[\w-]+\.)*(?:115\.com|115cdn\.com|115rc\.com|anxia\.com)/sw[A-Za-z0-9]{8,}-[A-Za-z0-9]{4,8}/?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 链接后文案里的提取码（与 PanUrlParser 同款关键词；负向后顾防误伤 shareId）
    private static readonly Regex PasscodeCn = new Regex(
        @"(?<![/A-Za-z0-9])(?:提取码|提取碼|密码|密碼|访问码|訪問碼|分享码|口令)\s*[=:：]?\s*([A-Za-z0-9]{1,16})",
        RegexOptions.Compiled);

    private sealed class Candidate
    {
        public int Index;      // 在原文中的起始位置
        public int End;        // 结束位置（不含）
        public string Url;     // 规范化后的 URL（裸域名补 https://）
    }

    /// <summary>拆分混排文本。无可识别链接返回空列表。</summary>
    public static List<PanShareRef> Split(string text)
    {
        var result = new List<PanShareRef>();
        if (string.IsNullOrWhiteSpace(text))
            return result;

        var candidates = FindCandidates(text);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < candidates.Count && result.Count < MaxItems; i++)
        {
            var cand = candidates[i];
            // 单条解析复用 PanUrlParser（域名校验、shareId、子目录 fid、?pwd=）
            var shareRef = PanUrlParser.Parse(cand.Url);
            if (shareRef == null)
                continue;

            // 提取码：URL 参数已有则用之；否则看链接后到下一链接前的文案
            if (string.IsNullOrEmpty(shareRef.Passcode))
            {
                int segEnd = i + 1 < candidates.Count
                    ? candidates[i + 1].Index
                    : text.Length;
                if (segEnd > cand.End)
                {
                    string segment = text.Substring(cand.End, segEnd - cand.End);
                    var m = PasscodeCn.Match(segment);
                    if (m.Success)
                        shareRef.Passcode = m.Groups[1].Value;
                }
            }

            string key = shareRef.Kind + "|" + shareRef.ShareId + "|"
                + (string.IsNullOrEmpty(shareRef.StartFid) ? "0" : shareRef.StartFid);
            if (!seen.Add(key))
                continue;

            shareRef.RawUrl = cand.Url;
            result.Add(shareRef);
        }
        return result;
    }

    /// <summary>
    /// 找全部链接候选并按出现顺序排序。带协议头的链接内部包含裸域名形态，
    /// 因此裸域名候选若落在某个带协议头链接的区间内则丢弃，避免重复计数。
    /// </summary>
    private static List<Candidate> FindCandidates(string text)
    {
        var list = new List<Candidate>();
        foreach (Match m in UrlWithScheme.Matches(text))
        {
            string url = TrimTrailing(m.Value);
            if (url.Length == 0) continue;
            list.Add(new Candidate
            {
                Index = m.Index,
                End = m.Index + url.Length,
                Url = url,
            });
        }
        foreach (Match m in BareUrl.Matches(text))
        {
            string bare = TrimTrailing(m.Value);
            if (bare.Length == 0) continue;
            int start = m.Index;
            int end = m.Index + bare.Length;
            bool inside = false;
            foreach (var c in list)
            {
                if (start >= c.Index && start < c.End) { inside = true; break; }
            }
            if (inside) continue;
            // 裸域名前若紧跟字母数字/点/斜杠，多半是更长串的一部分（如邮箱、伪装域名），跳过
            if (start > 0)
            {
                char prev = text[start - 1];
                if (char.IsLetterOrDigit(prev) || prev == '.' || prev == '/' || prev == '@')
                    continue;
            }
            list.Add(new Candidate
            {
                Index = start,
                End = end,
                Url = "https://" + bare,
            });
        }
        list.Sort((a, b) => a.Index.CompareTo(b.Index));
        return list;
    }

    private static string TrimTrailing(string url)
        => url.TrimEnd('.', ',', ';', ')', ']', '}', '。', '，', '；');
}
