# SaltedDCat Multi Source — 工作约定

## 前端改动 vs 后端改动部署流程

- **仅前端改动**（仅修改 `web/multi-source-web.js`、`web/multi-source-web.css` 等前端资源）：
  1. 递增前端资源版本号（可通过 `--version <ver>` 指定或更新 `VERSION`），执行构建脚本将 JS 与 CSS 合并为带版本注释头及 `window.__saltedDCatMultiSourceWebVersion` 的单文件，并复制到 `jellyfin-web`：
     ```bash
     node jellyfin-plugin-multi-source/scripts/build-web.mjs --copy-to ../jellyfin-web/src/assets/plugins/multi-source-web.js
     ```
  2. 自动进入 `../jellyfin-web` 执行 `bash catbuild.sh` 编译并部署（遵守 `../jellyfin-web/AGENTS.md`，报告本次构建版本号、编译耗时与部署耗时）。
  3. 插件默认 `WebAssetMode = Auto` 会自动对比 Jellyfin Web 目录中的资源版本与内置版本，前端版本更新时自动加载前端资源，无需更新后端插件或重启服务器。

- **包含后端改动**（修改 `src/*.cs`、`src/config.html`、`*.csproj` 等）：
  - 必须明确通知用户需要构建、推送并更新后端插件后重启 Jellyfin 服务器（不可仅通过前端部署生效）。
