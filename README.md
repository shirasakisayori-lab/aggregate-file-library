# 聚合文件库（Aggregate File Library）

面向 Windows x64 的本地多来源文件聚合管理器，将分散在不同磁盘和文件夹中的图片、视频、音频和文档纳入统一索引库，支持跨目录检索、标签、分组、去重与可选本地 AI 整理。

- **运行平台**：Windows 10 / Windows 11（64 位）
- **技术栈**：.NET 10 WPF · SQLite · ONNX Runtime（可选）
- **许可证**：[Apache License 2.0](LICENSE)

## 界面预览

| 三栏主视图 | 深色宽屏网格视图 |
| --- | --- |
| ![三栏主视图](docs/images/demo-grid.png) | ![深色宽屏网格视图](docs/images/demo-dark-wide.png) |

## 主要功能

- **多来源统一索引**：接入任意磁盘或文件夹作为来源，支持跨目录联合检索、自然序排序、引号精确匹配、`-排除词` 与智能列表。
- **按来源控制写入权限**：新增来源默认为只读，不改动原文件；仅在为来源手动开启写入权限后，才允许移动、重命名或移入回收站。
- **灵活整理与隔离**：支持标签、收藏、自定义分组、子目录排除，以及带独立入口密码的隐私空间。
- **本地扩展能力**：可选接入 FFmpeg 生成视频封面与故事板、本地 ONNX 模型进行人物/角色识别，或接入 OpenAI 兼容接口获取整理建议。

## 快速开始

1. 前往本仓库 **Releases** 页面下载 Windows x64 便携包并解压到可写目录。
2. 双击 `AggregateFileLibrary.exe` 启动，按需使用以下启动方式：
   - 直接启动：使用默认资料库（程序旁 `data/` 或 `%LOCALAPPDATA%\AggregateFileLibrary`）。
   - `AggregateFileLibrary.exe --demo`：使用自动生成的演示数据试用，不影响正式库。
   - `AggregateFileLibrary.exe --data-dir "D:\MyLibraryData"`：指定独立资料库目录。
3. 在左侧新建分类、添加来源文件夹并刷新即可开始浏览与检索。

## 可选组件

以下组件不随源码仓库或便携包分发，可按需配置：

| 组件 | 用途 | 配置方式 |
| --- | --- | --- |
| **FFmpeg**（`ffmpeg.exe`、`ffprobe.exe`） | 视频元数据读取、封面与故事板生成 | 从 [FFmpeg 官网](https://ffmpeg.org/download.html) 获取 Windows x64 构建，放入程序旁的 `tools\` 目录 |
| **人物 / 角色识别模型**（`.onnx`） | 本地人物与动漫角色识别 | 在识别窗口点击「模型安装」查看路径并下载，详见 [可选功能设置](docs/optional-features.md) |
| **AI 整理建议接口** | 标签与分组建议 | 在「设置」中配置本地服务（如 LM Studio `http://127.0.0.1:1234/v1`）或自定义 HTTPS API（API Key 使用 Windows DPAPI 本地加密保存） |

## 从源码构建

### 构建发布包

需要 Windows x64 **.NET 10 SDK (`10.0.401`)**（与 `global.json` 一致，NuGet 包会在构建时自动还原）：

```powershell
pwsh -NoProfile -File .\scripts\build.ps1
```

产物输出至 `publish\win-x64\`，可用以下命令以演示模式启动：

```powershell
.\publish\win-x64\AggregateFileLibrary.exe --demo
```

### 运行测试

媒体相关测试需要提供包含 `ffmpeg.exe` 和 `ffprobe.exe` 的目录：

```powershell
$env:FILE_LIBRARY_FFMPEG_DIR = "C:\path\to\ffmpeg\bin"
$env:FILE_LIBRARY_TEST_ROOT = [IO.Path]::GetTempPath()
dotnet run --project .\tests\FileLibrary.Tests.csproj -c Release --disable-build-servers
```

运行桌面 UI 冒烟检查（视频用例需先在 `publish\win-x64\tools\` 放入 FFmpeg）：

```powershell
$evidence = Join-Path ([IO.Path]::GetTempPath()) ('filelib-smoke-' + [guid]::NewGuid().ToString('N').Substring(0,8))
.\publish\win-x64\AggregateFileLibrary.exe --smoke $evidence
```

## 相关文档

- [可选功能设置（FFmpeg、AI 建议与模型安装）](docs/optional-features.md)
- [索引排除规则与备份迁移说明](docs/V085_INDEX_EXCLUSIONS.md)
- [隐私空间与旧版回滚说明](docs/V084_MIGRATION_AND_ROLLBACK.md)
- [第三方组件与许可说明](THIRD_PARTY_NOTICES.md)

## 许可与说明

- 本项目源码以 [Apache License 2.0](LICENSE) 开源（`Copyright 2026 Studio 8010`）。重新构建或分发二进制包时，需随包保留 [LICENSE](LICENSE)、[NOTICE](NOTICE)、[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 与 `licenses\` 中的第三方声明。
- 本仓库及发布包不包含 FFmpeg 二进制；如需打包分发含 FFmpeg 的版本，请自行遵守对应的 GPL/LGPL 条款。
- 可选的 InsightFace `buffalo_l`（`det_10g.onnx` / `w600k_r50.onnx`）官方预训练权重仅限非商业研究用途；其余动漫角色模型遵循各自上游的 MIT / OpenRAIL 协议。
- 隐私空间密码仅用于限制应用内视图访问，不等同于磁盘加密；启用外部 AI 接口时，会将选中项的文件名、标签及媒体摘要（视觉模式下含缩略图）发送至所配置的服务地址。
