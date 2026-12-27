// GeZi Web — 内嵌登录会话（扫码 / 迅雷短信）
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using GeZi.Core.Api;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Qr;
using GeZi.Providers.Xunlei;

namespace GeZi.Web;

/// <summary>
/// 带过期清理的内存会话存储：登录会话只活在服务端内存，
/// 过期自动移除并 Dispose（扫码 token、短信 creditkey 都不落盘）。
/// 时钟可注入，便于离线测过期逻辑。
/// </summary>
public sealed class ExpiringSessionStore<T> where T : class, IDisposable
{
    private sealed class Entry
    {
        public T Value;
        public DateTimeOffset ExpiresAt;
    }

    private readonly ConcurrentDictionary<string, Entry> _map = new();
    private readonly Func<DateTimeOffset> _now;

    public ExpiringSessionStore(Func<DateTimeOffset> now = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public int Count => _map.Count;

    public void Put(string id, T value, TimeSpan ttl)
    {
        Sweep();
        if (_map.TryRemove(id, out var old))
            SafeDispose(old.Value);
        _map[id] = new Entry { Value = value, ExpiresAt = _now().Add(ttl) };
    }

    public bool TryGet(string id, out T value)
    {
        value = null;
        if (string.IsNullOrEmpty(id))
            return false;
        if (!_map.TryGetValue(id, out var entry))
            return false;
        if (entry.ExpiresAt <= _now())
        {
            Remove(id);
            return false;
        }
        value = entry.Value;
        return true;
    }

    public bool Remove(string id)
    {
        if (string.IsNullOrEmpty(id))
            return false;
        if (_map.TryRemove(id, out var entry))
        {
            SafeDispose(entry.Value);
            return true;
        }
        return false;
    }

    /// <summary>清理全部过期会话，返回清理个数。每次 Put/TryGet 路径都会顺手扫。</summary>
    public int Sweep()
    {
        var now = _now();
        int removed = 0;
        foreach (var kv in _map)
        {
            if (kv.Value.ExpiresAt <= now && Remove(kv.Key))
                removed++;
        }
        return removed;
    }

    private static void SafeDispose(IDisposable d)
    {
        try { d?.Dispose(); } catch { /* 会话清理不应抛 */ }
    }
}

/// <summary>
/// 一次扫码登录会话：夸克/UC 共用 CAS 服务，阿里用 passport 服务（t+ck 只存服务端，
/// 前端只拿到不透明会话 id，不接触 ck）。成功/过期/超时后即销毁。
/// </summary>
public sealed class QrLoginSession : IDisposable
{
    public PanKind Kind;
    public LoginQrService CasService;      // Quark / Uc
    public string CasToken = "";           // Quark / Uc 的二维码 token
    public AliyunQrLoginService AliyunService;
    public string AliyunT = "";
    public string AliyunCk = "";
    /// <summary>防并发轮询重复换态/重复建号（Interlocked 占用标记）。</summary>
    public int Polling;

    public void Dispose()
    {
        try { CasService?.Dispose(); } catch { }
        try { AliyunService?.Dispose(); } catch { }
    }
}

/// <summary>迅雷短信登录会话：creditkey 等中间态只在 XunleiLoginService 实例里。</summary>
public sealed class XunleiSmsSession : IDisposable
{
    public XunleiLoginService Service;
    public string MobileMasked = "";

    public void Dispose()
    {
        try { Service?.Dispose(); } catch { }
    }
}
