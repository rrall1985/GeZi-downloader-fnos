// GeZi —— 多网盘下载器 (Multi-cloud downloader, Linux 版)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 二维码解码（ZXing.Net + 纯托管 StbImageSharp 位图，无 System.Drawing / libgdiplus 依赖）。
// 原 SixLabors.ImageSharp 3.1.12 存在 NU1902/NU1903 已知漏洞，修复线 3.2+/4.x
// 直接引用需构建期许可证密钥；StbImageSharp 是 stb_image 的纯托管移植
// （Unlicense），支持 PNG/JPEG/BMP/GIF/TGA，足够覆盖二维码截图/验证码图片。

using System;
using System.Collections.Generic;
using System.IO;
using StbImageSharp;
using ZXing;
using ZXing.Common;

namespace GeZi.Providers.Qr
{
    public static class QrDecoder
    {
        public sealed class Result
        {
            public bool Ok;
            public string Text;
            public string Format;
            public string Error;
            public string Attempt;
        }

        private static readonly List<BarcodeFormat> Formats = new List<BarcodeFormat>
        {
            BarcodeFormat.QR_CODE,
            BarcodeFormat.CODE_128,
        };

        // 防解压炸弹：与旧 ImageSharp 实现一致的像素上限
        private const long MaxPixels = 32L * 1024 * 1024;
        private const int MaxSide = 4000;

        public static Result DecodeFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return Fail("路径为空");
            if (!File.Exists(path))
                return Fail("文件不存在：" + path);
            try
            {
                return DecodeBytes(File.ReadAllBytes(path));
            }
            catch (Exception ex)
            {
                return Fail("图片读取失败：" + ex.Message);
            }
        }

        public static Result DecodeBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
                return Fail("图片数据为空");
            try
            {
                var img = ImageResult.FromMemory(bytes, ColorComponents.RedGreenBlueAlpha);
                if (img == null || img.Width <= 0 || img.Height <= 0 || img.Data == null)
                    return Fail("图片解析失败：无法识别的图片格式");
                if ((long)img.Width * img.Height > MaxPixels * 4)
                    return Fail("图片过大，请换一张较小的图片");
                return DecodeLuminance(ToLuminance(img), img.Width, img.Height);
            }
            catch (Exception ex)
            {
                return Fail("图片解析失败：" + ex.Message);
            }
        }

        private static byte[] ToLuminance(ImageResult img)
        {
            var lum = new byte[img.Width * img.Height];
            byte[] rgba = img.Data;
            for (int i = 0; i < lum.Length; i++)
            {
                int j = i * 4;
                // 透明像素按白底处理，避免黑底透明二维码被误判
                int a = rgba[j + 3];
                int r = (rgba[j] * a + 255 * (255 - a)) / 255;
                int g = (rgba[j + 1] * a + 255 * (255 - a)) / 255;
                int b = (rgba[j + 2] * a + 255 * (255 - a)) / 255;
                lum[i] = (byte)((r * 299 + g * 587 + b * 114) / 1000);
            }
            return lum;
        }

        private static Result DecodeLuminance(byte[] lum, int width, int height)
        {
            var attempts = new List<(string Name, byte[] Lum, int W, int H)>();
            var (limited, lw, lh) = Limit(lum, width, height);
            attempts.Add(("原图", limited, lw, lh));
            var scaled = Scale(lum, width, height, 2);
            if (scaled.Lum != null)
                attempts.Add(("放大 2×", scaled.Lum, scaled.W, scaled.H));
            attempts.Add(("灰度增强", Contrast(limited, 1.35), lw, lh));

            foreach (var (name, data, w, h) in attempts)
            {
                var r = TryDecode(data, w, h, name);
                if (r.Ok) return r;
            }
            return Fail("未能识别出二维码或条码，请换一张更清晰的图片");
        }

        private static Result TryDecode(byte[] lum, int width, int height, string attempt)
        {
            try
            {
                var source = new LuminanceSourceImpl(lum, width, height);
                var reader = new BarcodeReaderGeneric
                {
                    Options = new DecodingOptions
                    {
                        PossibleFormats = Formats,
                        TryHarder = true,
                        TryInverted = true,
                    },
                };
                var res = reader.Decode(source);
                if (res == null) return Fail(attempt + "：未命中");
                return new Result
                {
                    Ok = true,
                    Text = res.Text,
                    Format = res.BarcodeFormat.ToString(),
                    Attempt = attempt,
                };
            }
            catch (Exception ex)
            {
                return Fail(attempt + "：" + ex.Message);
            }
        }

        /// <summary>超限时最近邻降采样到 MaxSide / MaxPixels 内。</summary>
        private static (byte[] Lum, int W, int H) Limit(byte[] lum, int width, int height)
        {
            long pixels = (long)width * height;
            if (pixels <= MaxPixels && Math.Max(width, height) <= MaxSide)
                return (lum, width, height);
            double scale = Math.Min(MaxSide / (double)Math.Max(width, height),
                Math.Sqrt(MaxPixels / (double)pixels));
            int w = Math.Max(1, (int)(width * scale));
            int h = Math.Max(1, (int)(height * scale));
            return (ResizeNearest(lum, width, height, w, h), w, h);
        }

        private static (byte[] Lum, int W, int H) Scale(byte[] lum, int width, int height, int factor)
        {
            int w = width * factor;
            int h = height * factor;
            if (w <= 0 || h <= 0 || (long)w * h > MaxPixels)
                return (null, 0, 0);
            return (ResizeNearest(lum, width, height, w, h), w, h);
        }

        private static byte[] ResizeNearest(byte[] src, int sw, int sh, int dw, int dh)
        {
            var dst = new byte[dw * dh];
            for (int y = 0; y < dh; y++)
            {
                int sy = (int)((long)y * sh / dh);
                int srcRow = sy * sw;
                int dstRow = y * dw;
                for (int x = 0; x < dw; x++)
                    dst[dstRow + x] = src[srcRow + (int)((long)x * sw / dw)];
            }
            return dst;
        }

        private static byte[] Contrast(byte[] lum, double factor)
        {
            var dst = new byte[lum.Length];
            for (int i = 0; i < lum.Length; i++)
            {
                double v = (lum[i] - 128) * factor + 128;
                dst[i] = (byte)Math.Clamp(v, 0, 255);
            }
            return dst;
        }

        private static Result Fail(string msg)
            => new Result { Ok = false, Error = msg };

        private sealed class LuminanceSourceImpl : LuminanceSource
        {
            private readonly byte[] _luminances;

            public LuminanceSourceImpl(byte[] luminances, int width, int height)
                : base(width, height)
            {
                _luminances = luminances;
            }

            public override byte[] getRow(int y, byte[] row)
            {
                if (y < 0 || y >= Height) throw new ArgumentOutOfRangeException(nameof(y));
                if (row == null || row.Length < Width) row = new byte[Width];
                Buffer.BlockCopy(_luminances, y * Width, row, 0, Width);
                return row;
            }

            public override byte[] Matrix => _luminances;
        }
    }
}
