# 图标资源

鸽子下载赛博朋克图标（戴霓虹护目镜的圆滚滚白鸽举着下载箭头，深色电路底），2026-12-27 生成。

由于当前推送通道只支持文本文件，PNG 以 base64 文本形式存放在本目录，
构建时解码还原：

- `icon-64.png.b64` → `fpk/ICON.PNG`、`fpk/app/ui/images/icon_64.png`
- `icon-256.png.b64` → `fpk/ICON_256.PNG`、`fpk/app/ui/images/icon_256.png`
- `logo-512.png.b64` → `src/GeZi.Web/wwwroot/logo.png`（Docker 构建时解码）

Dockerfile 负责 Web logo 解码（已生效）。fpk 图标需要 CI 增加 “Materialize icon PNGs” 步骤解码，该 workflow 改动因 GitHub App 无 workflows 权限尚未推送（本地已备好）；在此之前仓库内旧 PNG 保留，fpk 图标仍为旧图。
本地手动打包前先执行：

```sh
base64 -d assets/icon-64.png.b64 > fpk/ICON.PNG
base64 -d assets/icon-64.png.b64 > fpk/app/ui/images/icon_64.png
base64 -d assets/icon-256.png.b64 > fpk/ICON_256.PNG
base64 -d assets/icon-256.png.b64 > fpk/app/ui/images/icon_256.png
base64 -d assets/logo-512.png.b64 > src/GeZi.Web/wwwroot/logo.png
```

将来能用普通 git 推送二进制时，可把解码出的 PNG 直接提交回原路径，
并删除本目录与上述解码步骤。
