# GeZi 鸽子下载 · 飞牛 fnOS 版 (Linux / amd64 + arm64)
# SPDX-License-Identifier: AGPL-3.0-or-later

# 夸克 pan.quark.cn 的 ALB 按 TLS ClientHello 的 supported_groups 过滤，
# 需要 OpenSSL 3.5+（X25519MLKEM768 后量子混合组）才能通过扫码登录。
# 基础镜像自带 OpenSSL 3.0，因此这里编译并替换 3.5.7。
FROM debian:bookworm-slim AS openssl-build
ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install -y --no-install-recommends \
        build-essential perl wget ca-certificates \
    && rm -rf /var/lib/apt/lists/*
ARG OPENSSL_VER=3.5.7
RUN wget -q "https://www.openssl.org/source/openssl-${OPENSSL_VER}.tar.gz" -O /tmp/openssl.tar.gz \
    && tar -xzf /tmp/openssl.tar.gz -C /tmp \
    && cd "/tmp/openssl-${OPENSSL_VER}" \
    && ./config --prefix=/opt/openssl --openssldir=/opt/openssl --libdir=lib shared no-tests no-docs \
    && make -j"$(nproc)" >/dev/null \
    && make install_sw >/dev/null

FROM mcr.microsoft.com/dotnet/sdk:8.0-bookworm-slim AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/GeZi.Web/GeZi.Web.csproj -c Release -o /app/publish --nologo /p:UseAppHost=false
# Web logo 以 base64 文本存放在 assets/（推送通道不支持二进制），构建时解码还原
RUN base64 -d assets/logo-512.png.b64 > /app/publish/wwwroot/logo.png

FROM mcr.microsoft.com/dotnet/aspnet:8.0-bookworm-slim
ENV DEBIAN_FRONTEND=noninteractive \
    TZ=Asia/Shanghai \
    GEZI_STATE_DIR=/data \
    GEZI_DOWNLOAD_ROOT=/downloads \
    ASPNETCORE_URLS=http://+:8080 \
    LD_LIBRARY_PATH=/opt/openssl/lib

COPY --from=openssl-build /opt/openssl/lib/libssl.so.3* /opt/openssl/lib/libcrypto.so.3* /opt/openssl/lib/
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates \
    && echo "/opt/openssl/lib" > /etc/ld.so.conf.d/openssl.conf \
    && ldconfig \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish /app
RUN mkdir -p /data /downloads
WORKDIR /app
EXPOSE 8080
ENTRYPOINT ["dotnet", "GeZi.Web.dll"]
