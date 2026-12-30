# SaltedDCat Multi Source

兼容 Jellyfin Server **12.1–12.4**（`net10.0`，无 Harmony 依赖）的多播放源插件。

通过 `.nstrm` 等伴生文件为**同一个视频版本**提供多个镜像播放源（例如本地、115 网盘、123 网盘），并在 Web 详情页中提供**独立于“版本”的“播放源”下拉框**：

- **版本（Version）**：仍由 Jellyfin 原生管理（如 `1080p` / `4K` / 导演剪辑版）。
- **播放源（Source）**：每个版本各自拥有主源与多个伴生镜像源，切换版本时播放源列表自动刷新；若当前版本只有一个源，则自动隐藏“播放源”下拉框。

## 工作原理

1. **忽略入库，按伴生文件索引**：将备用源后缀改为 `.nstrm`（可自定义多个），Jellyfin 原生扫描器会忽略这些文件，避免重复入库、重复刮削与进度割裂。
2. **最长前缀精确匹配**：同一目录下按“完整文件名 → 去扩展名 stem → `.strm` 去掉源标签后的 stem”的最长前缀并校验分隔符边界（`.`、`-`、`_`、空格、`[`、`(`），确保 `Episode 1.mkv` 不会误匹配 `Episode 10.115.nstrm`，且多版本之间互不串源。
3. **克隆主源媒体流信息**：默认认为镜像源与主源是同一视频文件的备份，克隆主源已探测的 `MediaStreams`（含本地外挂字幕路径）、时长、码率与容器信息，并默认禁止 `ffprobe` 探测网盘链接，防止限流或风控。
4. **原生接口 + 轻量 Web 注入**：
   - 使用官方 `IMediaSourceProvider` 提供虚拟镜像 `MediaSource`。
   - 提供 `GET /MultiSource/Items/{itemId}` 返回按版本分组的播放源清单。
   - 向 Jellyfin Web 注入轻量 `multi-source-web.js`，在详情页“版本”下方与视频播放器 OSD 的“版本”栏内添加独立的“播放源”选择入口，并在播放时向 `PlaybackInfo` 附带所选源参数，由服务端中间件透明改写 `MediaSourceId`。
   - 自动将对虚拟镜像 ID 的 `GET /Items/{mirrorId}` 请求回落至主版本，避免前端 404 并保留章节与 Trickplay 预览图。

## 镜像索引

- 首次启动在后台建立索引。升级时先加载原有的 `multi-source/index.json`，完整扫描成功后从 Jellyfin 数据目录下的 `multi-source/index.db` 恢复。旧文件保留供回退使用。数据库和旧缓存可能包含带凭据的 URL 和请求头，请限制文件访问权限。
- SQLite 按目录记录视频清单（含无镜像的视频）、镜像源、目录修改时间和扫描时间。媒体库新增、更新、移动或删除视频时，插件在后台合并事件并重扫相关目录。媒体库扫描结束时还会检查目录时间戳和已知镜像文件，处理仅伴生文件变化的情况。
- 播放时直接从内存查找镜像源。单独编辑伴生文件后，若时间戳未改变或需要立即生效，请在插件管理页面执行「立即扫描镜像文件」。每日定时任务也会重建完整索引。

## `.nstrm` 命名与格式

### 命名示例

单版本电影/剧集：

```text
Show S01E01.mkv              # 主源（Jellyfin 正常入库）
Show S01E01.chi.ass          # 外挂字幕（所有镜像源共用）
Show S01E01.115.nstrm        # 镜像源：115网盘
Show S01E01.123.nstrm        # 镜像源：123网盘
```

多版本电影（不同版本各自拥有独立源）：

```text
Movie - 1080p.mkv
Movie - 1080p.115.nstrm      # 仅挂载到 1080p 版本
Movie - 1080p.123.nstrm      # 仅挂载到 1080p 版本
Movie - 4K.mkv
Movie - 4K.115.nstrm         # 仅挂载到 4K 版本
```

也支持 `Movie.mkv.115.nstrm`、`Movie.strm115.nstrm`，以及主源为 `.strm`（如 `Show S01E01.115.strm` 配 `Show S01E01.123.nstrm`）。

### 文件内容格式

基础纯文本格式（与 `.strm` 相同，忽略空行与 `#` 注释）：

```text
https://example.com/115/Show.S01E01.mkv
```

可选 JSON 扩展格式（以 `{` 开头时启用）：

```json
{
  "url": "https://example.com/115/Show.S01E01.mkv",
  "name": "115 直连",
  "key": "115",
  "priority": 10,
  "headers": {
    "User-Agent": "CustomAgent/1.0"
  }
}
```

## 插件配置

在 **控制台 → 插件 → SaltedDCat Multi Source** 中可配置：

- **启用多源插件** / **Web 详情页注入独立“播放源”选择器**
- **前端脚本加载策略（`WebAssetMode`）**：
  - `Auto`（默认）：比较 Jellyfin Web 目录（`assets/plugins/multi-source-web.js` 或 `multi-source-web.js`）中的 `@multi-source-web-version` 与插件内置版本，若前端资源版本更新则优先加载前端资源。
  - `PreferWeb`：始终优先加载前端目录资源（便于测试）。
  - `EmbeddedOnly`：仅使用插件内置资源。
- **前端脚本 Override 路径或 URL（`WebAssetOverridePath`）**：留空按上述策略加载；支持服务器本地文件路径、相对 Jellyfin Web 目录路径，或脚本 URL（如 `/web/assets/plugins/multi-source-web.js`）。
- **记住 Web 端偏好的播放源标签**（连播下一集自动尝试沿用同一网盘源）
- **伴生文件后缀名**（默认 `.nstrm`，多个用逗号分隔）
- **本地主源 / STRM 主源显示名称**
- **默认播放源策略**：`PrimaryOnly`（始终主源）、`PriorityOrder`（按优先级）、`LanPrimaryWanPriority`（内网主源、外网按优先级）
- **主源无媒体流信息时允许探测镜像源**（默认关闭）
- **源标签与优先级规则**（如 `local`、`115`、`123`）
- 手动触发 **立即扫描镜像文件**（同时也提供每日 04:00 定时任务 `扫描多源镜像文件 (NSTRM)`）

## 前端单文件构建

前端源码位于 `web/multi-source-web.js` 与 `web/multi-source-web.css`。运行以下脚本可将 JS 与 CSS 合并为带版本头的单个 JS 文件：

```bash
node jellyfin-plugin-multi-source/scripts/build-web.mjs --copy-to ../jellyfin-web/src/assets/plugins/multi-source-web.js
```

### 索引诊断与失效记录维护

管理页的「诊断详情」支持筛选、导出 CSV。相同路径的多个条目各有独立播放源 ID，镜像文件按路径计数。目录异常时保留上次已知镜像，单独列出受影响条目。升级旧索引后首次启动会自动重建诊断数据。

以下接口仅供管理员使用。扫描和诊断操作均不会自动清理媒体库。

- `GET /MultiSource/Admin/Diagnostics` 返回缺失视频、重复路径、目录失败及未索引镜像详情。
- `POST /MultiSource/Admin/Missing/Review` 接受 1 至 100 个包含 `ItemId` 与完整 `Path` 的对象组成的数组。先核对挂载状态、原片去向、主版本和关联，遇到存储离线应先恢复存储。
- `POST /MultiSource/Admin/Missing/Remove?backupDate=...` 使用相同数组与最近两小时内的数据库备份时间（URL 编码的 `DateCreated`）。仅在确认记录已淘汰且检查备份后使用。服务端逐项复查目录、数据库路径、依赖项、用户数据和手动引用。任一项未通过则整批拒绝。该操作通过 Jellyfin 持久化服务移除数据库记录及其版本关联，不调用媒体文件删除接口。成功后重启 Jellyfin 并执行多源全量扫描以刷新缓存。
- `POST /MultiSource/Admin/Missing/Migrate` 接收 `Source`（含 `ItemId` 和 `Path`）及 `DestinationId`。默认只预检，显式指定 `apply=true` 和上面的 `backupDate` 才迁移。限失效记录与相同 TMDb 编号的现存电影。按用户合并收藏、最高播放次数、最近进度，评分或喜好冲突时保留原数据。只转移已确认的合集与播放列表引用。用户数据在事务内回读验证，手动引用随后通过 Jellyfin 服务迁移。发生中断时请重新预检。迁移后仍需独立复核并执行 Remove，最后重启并重扫。
