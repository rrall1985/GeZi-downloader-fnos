# GeZi 鸽子下载 · 飞牛 fnOS 版 (Linux / amd64 + arm64)
# SPDX-License-Identifier: AGPL-3.0-or-later
#
# .NET 10 + Ubuntu 26.04 LTS（resolute）基础镜像，不再自编译 OpenSSL：
# - .NET 10 官方镜像无 Debian/trixie 变体；默认 10.0 为 Ubuntu noble
#   （OpenSSL 3.0），而 10.0-resolute 自带 libssl3t64 = OpenSSL 3.5.5，
#   与此前自编译的 3.5.7 同属 3.5 线，ClientHello supported_groups 含
#   X25519MLKEM768 后量子混合组（夸克 pan.quark.cn ALB 指纹过滤所需）。
# - 阶段 0 已在飞牛真机用 .NET 10 + 系统 OpenSSL 3.0.20 的原生
#   SocketsHttpHandler 完成夸克扫码换态全流程，证明 Linux 原生栈可通过
#   指纹过滤；resolute 的 3.5.5 只会更接近原版指纹。
# - UC API/CDN 仍走 OpenSslTls P/Invoke 桥（src/GeZi.Core/Support/OpenSslTls.cs），
#   桥保留不删，只是加载系统 libssl.so.3（resolute 即 3.5.5）。
# 因此删除旧的 OpenSSL 3.5.7 编译阶段与 LD_LIBRARY_PATH/ldconfig 替换，
# 镜像构建更快、少维护一份原生库的 CVE。

FROM mcr.microsoft.com/dotnet/sdk:10.0-resolute AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/GeZi.Web/GeZi.Web.csproj -c Release -o /app/publish --nologo /p:UseAppHost=false
# Web logo 以 base64 文本存放在 assets/（推送通道不支持二进制），构建时解码还原
RUN base64 -d assets/logo-512.png.b64 > /app/publish/wwwroot/logo.png

FROM mcr.microsoft.com/dotnet/aspnet:10.0-resolute
ENV DEBIAN_FRONTEND=noninteractive \
    TZ=Asia/Shanghai \
    GEZI_STATE_DIR=/data \
    GEZI_DOWNLOAD_ROOT=/downloads \
    ASPNETCORE_URLS=http://+:8080

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish /app
RUN mkdir -p /data /downloads
WORKDIR /app
EXPOSE 8080
ENTRYPOINT ["dotnet", "GeZi.Web.dll"]
