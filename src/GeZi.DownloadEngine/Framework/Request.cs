using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using GeZi.DownloadEngine.Transport;

// 0.0.6：探测路径与分片取流统一走 HttpConnectionPools 的
// SocketsHttpHandler 连接池（HTTP/1.1）。此前探测走旧版兼容层取流，
// 每次探测还要单独付一次握手且不复用分片池的连接；现在 Range 0-0
// 探测与后续分片共用同一池，连接直接复用。

namespace GeZi.DownloadEngine.Framework;

public class Request
{
    private const string GetRequestMethod = "GET";
    private const string HeaderContentLengthKey = "Content-Length";
    private const string HeaderContentDispositionKey = "Content-Disposition";
    private const string HeaderContentRangeKey = "Content-Range";
    private const string HeaderAcceptRangesKey = "Accept-Ranges";
    private readonly RequestConfiguration _configuration;
    private readonly Dictionary<string, string> _responseHeaders;
    private readonly Regex _contentRangePattern;
    public Uri Address { get; private set; }

    /// <summary>
    /// 把这条请求的地址换成新签发的直链（换链）。
    /// <para>
    /// 每次真正发请求时才读 <see cref="Address"/>（探测 / <c>BuildChunkRequest</c>），
    /// **已经在飞的那个请求**用的是它自己建好的请求消息，不受影响 ——
    /// 所以换链对用户是不可见的：老连接把手里的分片下完，新起的连接自动走新链。
    /// </para>
    /// </summary>
    public bool Redirect(string address)
    {
        if (string.IsNullOrEmpty(address)) return false;
        Uri uri;
        if (!Uri.TryCreate(address, UriKind.Absolute, out uri)) return false;
        // 同一条链返回 false，避免「换链」原地打转（上游 2026-12-23）。
        if (Address != null
            && Uri.Compare(Address, uri, UriComponents.AbsoluteUri, UriFormat.SafeUnescaped,
                StringComparison.Ordinal) == 0)
            return false;
        Address = uri;
        return true;
    }

    /// <summary>
    /// 本次请求使用的配置（取流层需要读 UA / Referer / Cookie 等头）。
    /// </summary>
    public RequestConfiguration Configuration
    {
        get { return _configuration; }
    }

    public Request(string address) : this(address, new RequestConfiguration())
    { }

    public Request(string address, RequestConfiguration config)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out Uri uri) == false)
        {
            uri = new Uri(new Uri("http://localhost"), address);
        }

        Address = uri;
        _configuration = config ?? new RequestConfiguration();
        _responseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _contentRangePattern = new Regex(@"bytes\s*((?<from>\d*)\s*-\s*(?<to>\d*)|\*)\s*\/\s*(?<size>\d+|\*)", RegexOptions.Compiled);
    }

    /// <summary>
    /// 按配置拼一次探测请求消息。
    /// <para>
    /// 只映射真正影响探测语义的字段：Headers / Accept / Referer /
    /// UserAgent / IfModifiedSince。旧配置里其余字段（CachePolicy、
    /// ClientCertificates、CookieContainer、Credentials、Proxy 等）
    /// 在连接池模型下是 handler 级或无对应物，且全仓无人设置 ——
    /// Cookie 走 Headers["Cookie"]、代理走 NetworkOptions，
    /// 与分片取流口径一致。字段保留在 RequestConfiguration 上兼容调用方。
    /// </para>
    /// </summary>
    private HttpRequestMessage BuildProbeMessage(bool addRange)
    {
        var msg = new HttpRequestMessage(HttpMethod.Get, Address);
        msg.Version = HttpVersion.Version11;
        msg.VersionPolicy = HttpVersionPolicy.RequestVersionExact;

        if (_configuration.Headers != null)
        {
            foreach (string key in _configuration.Headers.AllKeys)
            {
                if (string.IsNullOrEmpty(key)) continue;
                // Range 由探测自己控制，配置里混进来的不能覆盖。
                if (string.Equals(key, "Range", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(key, "Host", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                msg.Headers.TryAddWithoutValidation(key, _configuration.Headers[key]);
            }
        }
        if (!string.IsNullOrEmpty(_configuration.Accept))
            msg.Headers.TryAddWithoutValidation("Accept", _configuration.Accept);
        if (!string.IsNullOrEmpty(_configuration.Referer))
            msg.Headers.TryAddWithoutValidation("Referer", _configuration.Referer);
        if (!string.IsNullOrEmpty(_configuration.UserAgent))
            msg.Headers.TryAddWithoutValidation("User-Agent", _configuration.UserAgent);
        if (_configuration.IfModifiedSince.HasValue)
        {
            msg.Headers.TryAddWithoutValidation("If-Modified-Since",
                _configuration.IfModifiedSince.Value.ToUniversalTime().ToString("R"));
        }

        if (addRange) // to check the content range supporting
            msg.Headers.TryAddWithoutValidation("Range", "bytes=0-0"); // first byte

        return msg;
    }

    private async Task FetchResponseHeaders(bool addRange = true)
    {
        if (_responseHeaders.Any())
        {
            return;
        }

        // 与分片取流共用同一连接池（按 host 分池、代理代次自动跟随）：
        // 探测建好的连接后续分片直接复用，省一轮 TCP+TLS 握手。
        // 连接上限不指定（0）：池已有更大预算时保持，探测不降预算。
        using (HttpConnectionPools.Lease lease = HttpConnectionPools.Acquire(
            Address.Host, 0, _configuration.Timeout, _configuration.AllowAutoRedirect))
        using (HttpRequestMessage msg = BuildProbeMessage(addRange))
        using (HttpResponseMessage response = await HttpChunkTransport.SendForHeadersAsync(
            lease.Client, msg, _configuration.Timeout, System.Threading.CancellationToken.None)
            .ConfigureAwait(false))
        {
            int status = (int)response.StatusCode;

            // 416：服务端不接受 Range 0-0（空文件/区间不合法的 CDN 常见）。
            // 与旧版语义一致：允许重定向的配置下去掉 Range 重探一次，
            // 拿 Content-Length 兜底判大小；否则按错误状态抛出。
            if (status == 416 && addRange && _configuration.AllowAutoRedirect)
            {
                await FetchResponseHeaders(addRange: false).ConfigureAwait(false);
                return;
            }

            // 非 2xx/3xx 一律抛带状态码的 HttpRequestException，与旧版
            // 「错误状态抛异常」的调用方语义兼容（GetFileSize 上抛给
            // FusionDownloader 按状态码分类换链/重试）。消息里带
            // 「HTTP 403」字样，旧的字符串分类兜底也能认。
            if (status >= 400)
            {
                throw new HttpRequestException(
                    "HTTP " + status + " " + response.ReasonPhrase,
                    null, response.StatusCode);
            }

            // 重定向后把 Address 更新成最终地址：后续分片直接打最终
            // 节点，不必每个分片都再付一次 302 往返。
            Uri finalUri = response.RequestMessage != null
                ? response.RequestMessage.RequestUri
                : null;
            if (finalUri != null && !finalUri.Equals(Address))
            {
                Address = finalUri;
            }
            else if (!_configuration.AllowAutoRedirect
                && status >= 300 && status < 400
                && response.Headers.Location != null)
            {
                // 不跟随重定向时旧版也会把 Address 换成 Location 再缓存
                // 这次响应头，保持一致（相对地址按当前 Address 解析）。
                Address = new Uri(Address, response.Headers.Location);
            }

            // 合并 response 头与 content 头缓存：Content-Length /
            // Content-Range / Content-Disposition / Last-Modified 在
            // content 头里，ETag / Accept-Ranges 在 response 头里，
            // 只看一边都会漏。键大小写不敏感，值多值时逗号合并，
            // 与旧版 WebHeaderCollection 的口径一致。
            CacheHeaders(response.Headers);
            CacheHeaders(response.Content.Headers);
        }
    }

    private void CacheHeaders(System.Net.Http.Headers.HttpHeaders headers)
    {
        foreach (KeyValuePair<string, IEnumerable<string>> header in headers)
        {
            _responseHeaders[header.Key] = string.Join(", ", header.Value);
        }
    }

    /// <summary>
    /// 从**已经抓过**的响应头里取资源标识（强 ETag 优先，回退 Last-Modified）。
    ///
    /// <para>
    /// 为什么要这个方法：<see cref="GetFileSize"/> 会先发一次 <c>Range: bytes=0-0</c>
    /// 把响应头缓存进 <c>_responseHeaders</c>，ETag / Last-Modified 此时已经在手里。
    /// 下载器随后为了做 If-Range 又单独发一次**完全相同**的探测请求 —— 等于多付一次
    /// TCP+TLS 握手（OpenSSL 桥实测 200~600ms，夸克 CDN 慢时 1~2 秒）。
    /// 直接读缓存即可，省掉一次往返。
    /// </para>
    ///
    /// <para>返回空串表示「缓存里没有」，调用方应回退到真实探测。</para>
    /// </summary>
    public string GetCachedValidator()
    {
        if (_responseHeaders == null || _responseHeaders.Count == 0)
        {
            return "";
        }

        string etag = GetResponseHeader("ETag");
        // 弱 ETag（W/"..."）不能用于 If-Range（RFC 7232），跳过
        if (string.IsNullOrEmpty(etag) == false &&
            etag.StartsWith("W/", StringComparison.OrdinalIgnoreCase) == false)
        {
            return etag;
        }

        string lastModified = GetResponseHeader("Last-Modified");
        return string.IsNullOrEmpty(lastModified) ? "" : lastModified;
    }

    /// <summary>按名字取响应头（大小写不敏感；HTTP 头名本身不区分大小写）。</summary>
    public string GetResponseHeader(string key)
    {
        if (_responseHeaders == null || _responseHeaders.Count == 0 || string.IsNullOrEmpty(key))
        {
            return null;
        }

        if (_responseHeaders.TryGetValue(key, out string exact))
        {
            return exact;
        }

        foreach (KeyValuePair<string, string> kv in _responseHeaders)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }

        return null;
    }

    public async Task<long> GetFileSize()
    {
        if (await IsSupportDownloadInRange())
        {
            return GetTotalSizeFromContentRange(_responseHeaders);
        }

        return GetTotalSizeFromContentLength(_responseHeaders);
    }

    public async Task ThrowIfIsNotSupportDownloadInRange()
    {
        var isSupport = await IsSupportDownloadInRange().ConfigureAwait(false);
        if (isSupport == false)
        {
            throw new NotSupportedException("The downloader cannot continue downloading because the network or server failed to download in range.");
        }
    }

    public async Task<bool> IsSupportDownloadInRange()
    {
        await FetchResponseHeaders().ConfigureAwait(false);

        // https://www.w3.org/Protocols/rfc2616/rfc2616-sec14.html#sec14.5
        if (_responseHeaders.TryGetValue(HeaderAcceptRangesKey, out string acceptRanges) &&
            acceptRanges.ToLower() == "none")
        {
            return false;
        }

        // https://www.w3.org/Protocols/rfc2616/rfc2616-sec14.html#sec14.16
        if (_responseHeaders.TryGetValue(HeaderContentRangeKey, out string contentRange))
        {
            if (string.IsNullOrWhiteSpace(contentRange) == false)
            {
                return true;
            }
        }

        return false;
    }

    public long GetTotalSizeFromContentRange(Dictionary<string, string> headers)
    {
        if (headers.TryGetValue(HeaderContentRangeKey, out string contentRange) &&
            string.IsNullOrWhiteSpace(contentRange) == false &&
            _contentRangePattern.IsMatch(contentRange))
        {
            var match = _contentRangePattern.Match(contentRange);
            var size = match.Groups["size"].Value;
            //var from = match.Groups["from"].Value;
            //var to = match.Groups["to"].Value;

            return long.TryParse(size, out var totalSize) ? totalSize : -1L;
        }

        return -1L;
    }

    public long GetTotalSizeFromContentLength(Dictionary<string, string> headers)
    {
        if (headers.TryGetValue(HeaderContentLengthKey, out string contentLengthText) &&
            long.TryParse(contentLengthText, out long contentLength))
        {
            return contentLength;
        }

        return -1L;
    }

    public async Task<string> GetFileName()
    {
        var filename = await GetUrlDispositionFilenameAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(filename))
        {
            filename = GetFileNameFromUrl();
            if (string.IsNullOrWhiteSpace(filename))
            {
                filename = Guid.NewGuid().ToString("N");
            }
        }

        return filename;
    }

    public string GetFileNameFromUrl()
    {
        string filename = Path.GetFileName(Address.LocalPath);
        int queryIndex = filename.IndexOf("?", StringComparison.Ordinal);
        if (queryIndex >= 0)
        {
            filename = filename.Substring(0, queryIndex);
        }

        return filename;
    }

    public async Task<string> GetUrlDispositionFilenameAsync()
    {
        try
        {
            if (Address?.IsWellFormedOriginalString() == true
                && Address?.Segments.Length > 1)
            {
                await FetchResponseHeaders().ConfigureAwait(false);
                if (_responseHeaders.TryGetValue(HeaderContentDispositionKey, out string disposition))
                {
                    string unicodeDisposition = ToUnicode(disposition);
                    if (string.IsNullOrWhiteSpace(unicodeDisposition) == false)
                    {
                        string filenameStartPointKey = "filename=";
                        string[] dispositionParts = unicodeDisposition.Split(';');
                        string filenamePart = dispositionParts.FirstOrDefault(part => part.Trim()
                            .StartsWith(filenameStartPointKey, StringComparison.OrdinalIgnoreCase));
                        if (string.IsNullOrWhiteSpace(filenamePart) == false)
                        {
                            string filename = filenamePart.Replace(filenameStartPointKey, "")
                                .Replace("\"", "").Trim();

                            return filename;
                        }
                    }
                }
            }
        }
        catch (HttpRequestException)
        {
            // No matter in this point（探测失败就退回从 URL 猜文件名）
        }

        return null;
    }

    public string ToUnicode(string otherEncodedText)
    {
        // decode 'latin-1' to 'utf-8'
        string unicode = Encoding.UTF8.GetString(Encoding.GetEncoding("iso-8859-1").GetBytes(otherEncodedText));
        return unicode;
    }
}