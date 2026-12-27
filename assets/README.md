# 图标资源

鸽子下载赛博朋克图标（戴霓虹护目镜的圆滚滚白鸽举着下载箭头，深色电路底），2026-12-27 生成。

由于当前推送通道只支持文本文件，PNG 以 base64 文本形式存放在本目录，
构建时解码还原：

- `icon-64.png.b64` → `fpk/ICON.PNG`、`fpk/app/ui/images/icon_64.png`
- `icon-256.png.b64` → `fpk/ICON_256.PNG`、`fpk/app/ui/images/icon_256.png`
- `logo-512.png.b64` → `src/GeZi.Web/wwwroot/logo.png`（Docker 构建时解码）

Dockerfile 负责 Web logo 解码。fpk 图标由 install_callback / upgrade_callback 在安装、升级后解码覆盖（b64 副本随包放在 fpk/app/ui/images/），仓库内旧 PNG 保留仅为满足 fnpack 打包要求。CI 增加 “Materialize icon PNGs” 步骤可让 fpk 包内直接是新图标，但 GitHub App 无 workflows 权限，暂未推送。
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
