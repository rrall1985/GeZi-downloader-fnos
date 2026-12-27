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
using System.Net;
using System.Net.Http;
using System.Threading;

namespace GeZi.Core.Support
{
    /// <summary>
    /// 出站连接的网络开关（进程级，静态）。
    /// 程序默认**强制直连** —— <see cref="QuarkSession"/> 与
    /// <c>SegmentedDownloader</c> 构造 <see cref="System.Net.Http.HttpClientHandler"/> 时
    /// 显式写了 <c>Proxy = null, UseProxy = false</c>。这么做的理由见各处的注释
    /// （本机代理软件常把夸克接口劫持到 127.0.0.1；代理会改变 TLS ClientHello 指纹，
    /// 而 pan.quark.cn 的 WAF 对指纹敏感）。
    /// 但**强制直连**对一部分用户是致命的：公司网络 / 只能经代理出口的环境里，
    /// 直连根本出不去，程序完全不可用。所以这里提供一个**显式开关**，
    /// 由设置页控制（<c>AppSettings.UseSystemProxy</c>）。
    /// ⚠️ 默认 **false = 直连**，与旧版本行为完全一致（零回归）。
    /// ⚠️ 开关只影响**此后新建**的 handler；已发起的请求不受影响。
    ///    下载连接池按 <see cref="ProxyGeneration"/> 分池，改完设置后
    ///    新分片请求自动走新代理；API 层长驻 handler 要新建任务 / 重新登录。
    /// </summary>
    public static class NetworkOptions
    {
        private static volatile bool _useSystemProxy;

        // 显式代理（fnOS Web 设置页注入）：mode=none/http/socks5/system。
        // 非 null 时优先于 UseSystemProxy；密码只存内存，绝不进日志。
        private static volatile IWebProxy _explicitProxy;
        private static volatile string _explicitMode = "";

        // 代理代次：代理配置真正变化时递增。连接池（HttpConnectionPools）
        // 把代次编进池键，于是改完设置后新请求自动落到按新代理建的池，
        // 旧池在飞请求不受影响、闲置后释放 —— 不必重启、也不必等新任务。
        // 同值重复注入（ApplyToRuntime 在启动/保存设置时都会调）不递增，
        // 否则每次保存设置都把连接池打回重建、空付一轮握手。
        private static int _proxyGeneration;
        private static volatile string _explicitFingerprint = "";

        /// <summary>当前代理代次（只增不减；连接池分池用）。</summary>
        public static int ProxyGeneration
        {
            get { return Volatile.Read(ref _proxyGeneration); }
        }

        /// <summary>
        /// 配置显式代理。mode=none 强制直连；system 跟随环境变量/系统代理；
        /// http/socks5 用给定主机端口与可选凭据。只影响此后新建的 handler，
        /// 已发起请求不受影响。密码不落日志。
        /// </summary>
        public static void ConfigureProxy(string mode, string host, int port,
            string username, string password)
        {
            mode = (mode ?? "none").Trim().ToLowerInvariant();
            // 指纹只在内存里比对「这次注入与上次是否相同」，不进日志。
            string fingerprint = mode + "|" + (host ?? "").Trim() + "|" + port
                + "|" + (username ?? "") + "|" + (password ?? "");
            bool changed = !string.Equals(fingerprint, _explicitFingerprint,
                StringComparison.Ordinal);
            _explicitFingerprint = fingerprint;
            _explicitMode = mode;
            if (mode == "http" || mode == "socks5")
            {
                var uri = new Uri(mode + "://" + host.Trim() + ":" + port);
                var proxy = new WebProxy(uri);
                if (!string.IsNullOrEmpty(username))
                    proxy.Credentials = new NetworkCredential(username, password ?? "");
                _explicitProxy = proxy;
            }
            else
            {
                _explicitProxy = null;
            }
            if (changed)
                Interlocked.Increment(ref _proxyGeneration);
            ApplyGlobal();
        }

        /// <summary>当前显式代理模式（诊断用，不含主机与凭据）。</summary>
        public static string ProxyMode => _explicitMode;

        /// <summary>
        /// 是否跟随 Windows 系统代理（WinINET 设置，含 PAC 脚本）。
        /// 由 UI 层在启动与设置变更时写入。
        /// </summary>
        public static bool UseSystemProxy
        {
            get { return _useSystemProxy; }
            set
            {
                if (_useSystemProxy != value)
                {
                    _useSystemProxy = value;
                    Interlocked.Increment(ref _proxyGeneration);
                }
                ApplyGlobal();
            }
        }

        /// <summary>
        /// 显式直连用的代理对象：<see cref="IWebProxy.IsBypassed"/> 恒 <c>true</c>，等价于"不走代理"。
        ///
        /// <para>
        /// 为什么不用 <c>null</c> 表示直连：handler 的 <c>Proxy</c> 为 <c>null</c> 且
        /// <c>UseProxy=true</c> 时会回落到进程默认代理（系统代理），不是直连；
        /// 而默认代理本身也需要一个「恒直连」的对象来钉死（见 <see cref="ApplyGlobal"/>）。
        /// 这里用一个最小实现同时满足两处。
        /// </para>
        /// </summary>
        private sealed class DirectProxy : IWebProxy
        {
            public static readonly DirectProxy Instance = new DirectProxy();

            public ICredentials Credentials { get; set; }

            public Uri GetProxy(Uri destination)
            {
                return destination;
            }

            public bool IsBypassed(Uri host)
            {
                return true;
            }
        }

        /// <summary>
        /// 按当前开关解析出应使用的代理对象（直连时返回 <see cref="DirectProxy"/>）。
        /// </summary>
        private static IWebProxy ResolveProxy()
        {
            if (_explicitProxy != null)
                return _explicitProxy;
            if (_explicitMode == "none")
                return DirectProxy.Instance;
            if (!_useSystemProxy && _explicitMode != "system")
                return DirectProxy.Instance;

            try
            {
                var proxy = WebRequest.GetSystemWebProxy();
                if (proxy == null)
                    return DirectProxy.Instance;

                // 系统代理可能要身份验证（企业环境常见）。DefaultCredentials 会在
                // 需要时带上当前 Windows 凭据，不需要时也不会有副作用。
                try { proxy.Credentials = CredentialCache.DefaultCredentials; }
                catch { /* 某些代理实现不允许设置，忽略即可 */ }

                return proxy;
            }
            catch
            {
                // 取系统代理失败 → 退回直连，绝不让设置项把程序变成不可用。
                return DirectProxy.Instance;
            }
        }

        /// <summary>
        /// 把当前开关应用到**进程级**默认代理（<see cref="WebRequest.DefaultWebProxy"/>，
        /// .NET 10 上即 <c>HttpClient.DefaultProxy</c>）。
        ///
        /// <para>
        /// 🚨 这是最后一道兜底，0.0.6 迁移后仍然保留：任何漏调
        /// <see cref="ApplyTo(System.Net.Http.HttpClientHandler)"/> /
        /// <see cref="ApplyTo(SocketsHttpHandler)"/> 的 handler，只要
        /// <c>UseProxy</c> 保持默认 <c>true</c> 且 <c>Proxy</c> 为 <c>null</c>，
        /// 就会回落到这个进程默认代理 —— 默认值是系统代理（环境变量/系统设置），
        /// 本机代理软件会从那里渗进来劫持/限速 CDN 请求并改变 TLS 指纹。
        /// 这里一次性把全局默认值钉成当前策略，漏网的新代码也跟随这个结果。
        /// 已显式配置过的 handler（下载连接池、各网盘 API 层）不读它，不受影响。
        /// </para>
        ///
        /// <para>
        /// 启动时调一次；<see cref="ConfigureProxy"/> 与 <see cref="UseSystemProxy"/>
        /// 的 setter 也会自动调它，所以设置页改完开关立刻生效。
        /// </para>
        /// </summary>
        public static void ApplyGlobal()
        {
            try
            {
                WebRequest.DefaultWebProxy = ResolveProxy();
            }
            catch
            {
                // 绝不让代理配置把程序变成不可用。
                try { WebRequest.DefaultWebProxy = DirectProxy.Instance; } catch { }
            }
        }

        /// <summary>
        /// 按当前开关给 handler 配置代理。**所有**构造 HttpClientHandler 的地方都应调它，
        /// 保证 API 层与下载层行为一致（否则会出现"能解析但下不动"这种半通状态）。
        /// </summary>
        public static void ApplyTo(System.Net.Http.HttpClientHandler handler)
        {
            if (handler == null)
                return;

            if (_explicitProxy != null)
            {
                handler.Proxy = _explicitProxy;
                handler.UseProxy = true;
                return;
            }
            if (_explicitMode == "none" || (!_useSystemProxy && _explicitMode != "system"))
            {
                // 保持既有行为：不读系统代理。
                handler.Proxy = null;
                handler.UseProxy = false;
                return;
            }

            try
            {
                var proxy = WebRequest.GetSystemWebProxy();
                if (proxy == null)
                {
                    handler.Proxy = null;
                    handler.UseProxy = false;
                    return;
                }

                // 系统代理可能要身份验证（企业环境常见）。DefaultCredentials 会在
                // 需要时带上当前 Windows 凭据，不需要时也不会有副作用。
                try { proxy.Credentials = CredentialCache.DefaultCredentials; }
                catch { /* 某些代理实现不允许设置，忽略即可 */ }

                handler.Proxy = proxy;
                handler.UseProxy = true;
            }
            catch
            {
                // 取系统代理失败 → 退回直连，绝不让设置项把程序变成不可用。
                handler.Proxy = null;
                handler.UseProxy = false;
            }
        }
        /// <summary>
        /// 给 SocketsHttpHandler 配置代理（H2 传输层用）。语义同上：
        /// 显式代理优先，none 直连，system 跟随环境变量/系统代理。
        /// SOCKS5 由 SocketsHttpHandler 原生支持。
        /// </summary>
        public static void ApplyTo(SocketsHttpHandler handler)
        {
            if (handler == null)
                return;
            try
            {
                if (_explicitProxy != null)
                {
                    handler.Proxy = _explicitProxy;
                    handler.UseProxy = true;
                    return;
                }
                if (_explicitMode == "none" || (!_useSystemProxy && _explicitMode != "system"))
                {
                    handler.Proxy = null;
                    handler.UseProxy = false;
                    return;
                }
                var proxy = WebRequest.GetSystemWebProxy();
                if (proxy == null)
                {
                    handler.Proxy = null;
                    handler.UseProxy = false;
                    return;
                }
                handler.Proxy = proxy;
                handler.UseProxy = true;
            }
            catch
            {
                try { handler.Proxy = null; handler.UseProxy = false; } catch { }
            }
        }

    }
}
