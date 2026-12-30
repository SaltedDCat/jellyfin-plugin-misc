# SaltedDCat Multi Source — 工作约定

## 版本递增与推送

- 前端与后端共用版本序列。每次准备新版本时，核对 `VERSION`、`src/*.csproj` 中的 `Version`、`src/meta.json`、`src/multi-source-web.js` 的版本头，以及远端最新的 `multi-source-v*` 发布标签。按数字分段比较，取最高版本并将最后一段加一。例如最新版本为 `0.1.0.11` 时，下一版为 `0.1.0.12`。用户明确指定版本时遵循用户要求。
- 只改前端时，更新 `VERSION` 并按下方流程重新生成前端资源。发布后端时，确保 `VERSION`、项目版本与 `src/meta.json` 一致。不要依据落后的后端版本单独递增，也不要给未改动的前端资源虚标新版本。
- 经用户授权推送时，使用 GitHub SSH 地址 `git@github.com:SaltedDCat/jellyfin-plugin-misc.git`。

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
