# SaltedDCat No Person Avatar

禁止 Jellyfin Server 12.1–12.4 保存演职员头像，并提供后台设置开关与一键清理已有演职员图片功能。

## 功能

- **全面拦截演职员头像保存（默认开启，可随时开关，无需重启）**：
  - 禁用 `Person` 类型的图片刮削器（阻止定时任务「刷新人员」与手动刷新拉取远程演职员头像）。
  - 拦截 `IProviderManager.SaveImage` 写入 `Person` 头像到磁盘（远程 URL、数据流、本地文件三个重载均拦截）。
  - 拦截 `IProviderManager.GetAvailableRemoteImages` 与 `GetRemoteImageProviderInfo` 对 `Person` 返回远程头像候选。
  - 在 `GET`/`HEAD` 图片接口中拦截尚未落盘的 `Person` 远程头像 URL，避免客户端浏览影片详情页时触发按需下载落盘。
  - 监听 `ILibraryManager.ItemAdded` / `ItemUpdated`，自动剥离新写入 `Person` 的远程头像 URL。
- **统计与一键清理**：
  - 展示数据库中有图片记录的演职员数量、本地头像文件数、占用空间和演职员元数据目录路径。
  - 支持一键清空演职员图片记录，删除 `metadata/People` 下的图片文件（`.jpg`、`.jpeg`、`.png`、`.webp`、`.gif`、`.bmp`、`.tbn`、`.avif`），并清理空子目录（保留 `person.nfo` 等非图片文件）。

## 使用

安装后重启 Jellyfin，进入 **控制台 → 插件 → SaltedDCat No Person Avatar**：

- 勾选/取消勾选 **禁止保存演职员头像** 并点击 **保存**（立即生效）。
- 点击 **刷新统计** 查看当前演职员图片数量与占用空间。
- 点击 **一键清理已有演职员图片** 并确认，执行清理。

## API（需要管理员权限）

- `GET /NoPersonAvatar/Stats`：获取统计信息。
- `POST /NoPersonAvatar/Cleanup`：执行清理。
