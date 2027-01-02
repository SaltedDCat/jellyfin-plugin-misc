# SaltedDCat Image Language

Configures preferred remote image languages per library in Jellyfin, without changing metadata language settings.

[Install the plugin](../README.md#installation), then open **Dashboard → Plugins → SaltedDCat Image Language**.

## Features

- **Per-library priority lists**: Set comma-separated language priority orders for each library (for example, `ja, zh, en, none`). Unconfigured libraries keep Jellyfin's native behavior.
- **Special tokens**:
  - `original` (alias `orig`): Matches the item's original language (inheriting from parent series/season when empty). Regional original codes such as `ja-JP` also match base codes such as `ja`.
  - `preferred` (alias `metadata`): Matches the item's effective metadata language.
  - `none` (aliases `null`, `blank`, `textless`, `empty`, `xx`): Matches language-neutral / textless artwork.
- **Per-image-type overrides**: Optionally override the priority list for specific image types (`Primary`, `Logo`, `Thumb`, `Backdrop`, `Banner`, `Art`, `Disc`).
- **Manual search integration**: When enabled, manual image searches with "All languages" unchecked fetch all candidates internally and filter/rank them using the library rule.
- **Primary subtag matching**: A language token without a region (such as `zh`) matches regional variants (such as `zh-CN` and `zh-TW`). Within the same language rank, images remain ordered by rounded community rating and vote count.
