// GeZi —— 多网盘下载器 (Multi-cloud downloader, Linux 版)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 二维码解码（ZXing.Net + 纯托管 SixLabors.ImageSharp，无 System.Drawing / libgdiplus 依赖）。

using System;
using System.Collections.Generic;
using System.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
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

        public static Result DecodeFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return Fail("路径为空");
            if (!File.Exists(path))
                return Fail("文件不存在：" + path);
            try
            {
                using (var fs = File.OpenRead(path))
                using (var img = Image.Load<Rgba32>(fs))
                    return DecodeImage(img);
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
                using (var ms = new MemoryStream(bytes, writable: false))
                using (var img = Image.Load<Rgba32>(ms))
                    return DecodeImage(img);
            }
            catch (Exception ex)
            {
                return Fail("图片解析失败：" + ex.Message);
            }
        }

        private static Result DecodeImage(Image<Rgba32> src)
        {
            var attempts = new (string Name, Image<Rgba32> Img)[]
            {
                ("原图", CloneAndLimit(src)),
                ("放大 2×", CloneAndScale(src, 2.0f)),
                ("灰度增强", CloneAndGray(src)),
            };

            foreach (var (name, img) in attempts)
            {
                if (img == null) continue;
                using (img)
                {
                    var r = TryDecode(img, name);
                    if (r.Ok) return r;
                }
            }
            return Fail("未能识别出二维码或条码，请换一张更清晰的图片");
        }

        private static Result TryDecode(Image<Rgba32> img, string attempt)
        {
            try
            {
                var source = new ImageSharpLuminanceSource(img);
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

        private static Image<Rgba32> CloneAndLimit(Image<Rgba32> src)
        {
            var clone = src.Clone();
            long pixels = (long)clone.Width * clone.Height;
            if (pixels > 32L * 1024 * 1024 || Math.Max(clone.Width, clone.Height) > 4000)
            {
                double scale = Math.Min(4000.0 / Math.Max(clone.Width, clone.Height),
                    Math.Sqrt(32L * 1024 * 1024 / (double)pixels));
                clone.Mutate(o => o.Resize((int)(clone.Width * scale), (int)(clone.Height * scale)));
            }
            return clone;
        }

        private static Image<Rgba32> CloneAndScale(Image<Rgba32> src, float factor)
        {
            int w = (int)(src.Width * factor);
            int h = (int)(src.Height * factor);
            if (w <= 0 || h <= 0 || (long)w * h > 32L * 1024 * 1024)
                return null;
            var clone = src.Clone();
            clone.Mutate(o => o.Resize(w, h));
            return clone;
        }

        private static Image<Rgba32> CloneAndGray(Image<Rgba32> src)
        {
            var clone = src.Clone();
            clone.Mutate(o => o.Grayscale().Contrast(1.35f));
            return clone;
        }

        private static Result Fail(string msg)
            => new Result { Ok = false, Error = msg };

        private sealed class ImageSharpLuminanceSource : LuminanceSource
        {
            private readonly byte[] _luminances;

            public ImageSharpLuminanceSource(Image<Rgba32> img)
                : base(img.Width, img.Height)
            {
                _luminances = new byte[img.Width * img.Height];
                byte[] rgba = new byte[_luminances.Length * 4];
                img.CopyPixelDataTo(rgba);
                for (int i = 0; i < _luminances.Length; i++)
                {
                    int j = i * 4;
                    _luminances[i] = (byte)((rgba[j] * 299 + rgba[j + 1] * 587 + rgba[j + 2] * 114) / 1000);
                }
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
