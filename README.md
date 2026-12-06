# 聚合文件库（Aggregate File Library）

> 面向 Windows x64 的本地多来源文件聚合管理器：把分散在不同磁盘与文件夹中的图片、视频、音频和文档统一纳入一个只读索引库，进行跨目录检索、打标签、分组、去重与可选本地 AI 整理。

- **当前版本**：`0.8.5-rc2`（候选版）
- **运行平台**：Windows 10 / Windows 11（64 位，推荐 Windows 11）
- **开发栈**：.NET 10 WPF + SQLite + ONNX Runtime（可选）

---

## 界面预览

| 浅色三栏主视图（多来源聚合与智能列表） | 深色宽屏大图网格（隐藏侧栏专注浏览） |
| --- | --- |
| ![浅色三栏主视图](docs/images/demo-grid.png) | ![深色宽屏大图网格](docs/images/demo-dark-wide.png) |

---

## 核心特性与安全边界

- **跨磁盘统一索引**：把任意磁盘或文件夹作为「来源」接入同一个资料库，支持跨来源联合搜索、自然序排序、多关键词/引号/`-排除词` 检索与智能列表。
- **默认只读保护**：新接入的来源默认**只读**，不会改动磁盘原文件；仅在用户针对某来源显式开启写入权限后，才允许移动、重命名或移至 Windows 回收站。
- **子目录按需排除**：可在父来源下排除指定子文件夹（不删除原文件），或进入「隐私空间」隔离敏感目录的搜索与缩略图缓存（支持独立入口密码）。
- **本地离线优先**：索引、标签、收藏、人物聚类和缩略图缓存均保存在本机 SQLite 资料目录；可选 AI 整理与人物/角色识别均默认关闭，由用户自主决定是否启用。

```mermaid
flowchart LR
    A[磁盘 / 文件夹来源<br/>默认只读] -->|扫描索引| B[本地 SQLite 资料库]
    B --> C[多条件搜索与筛选]
    B --> D[标签 · 收藏 · 自定义分组]
    B --> E[隐私空间与子目录排除]
    B -. 可选扩展 .-> F[FFmpeg 视频封面 / 故事板]
    B -. 可选扩展 .-> G[本地 ONNX 人物与角色识别]
    B -. 可选扩展 .-> H[用户自配 OpenAI 兼容 AI 建议]
    C -->|仅在显式授权后| I[重命名 / 移动 / 移入回收站]
```

---

## 快速开始（普通用户）

1. 前往本仓库 **Releases** 页面下载便携压缩包（如无 FFmpeg 精简版 `AggregateFileLibrary-0.8.5-rc2-win-x64-portable-no-ffmpeg.zip`）。
2. 解压到具备写入权限的普通目录，直接双击运行 `AggregateFileLibrary.exe`：
   - **正式库**：直接打开，默认将索引存储在程序旁 `data/`（便携模式）或本机 `%LOCALAPPDATA%\AggregateFileLibrary`。
   - **安全试用演示库**：在命令行运行 `AggregateFileLibrary.exe --demo`，会自动生成独立合成素材，不影响正式库。
   - **指定独立目录**：`AggregateFileLibrary.exe --data-dir "D:\MyLibraryData"`。
3. 在界面左侧新建「分类」→ 点击「添加来源」选择文件夹 → 点击「全部刷新」即可开始检索。

> **候选版升级提示**：当前 `0.8.5-rc2` 为预发行候选版本（文件符号链接相关的两项边界用例待更高权限环境复核）。若用于打开既有旧版资料库，请先从系统托盘完全退出旧实例，并完整备份原资料目录后再启动。

---

## 依赖与缺失项清单（使用前必读）

为了遵守第三方许可协议与控制仓库体积，**公开源码仓库**及**无 FFmpeg 精简发布包**不包含部分外部二进制与模型文件。请参考下表按需准备：

| 组件 / 资产 | 状态 | 缺失时的影响 | 获取方式与放置位置 |
| --- | --- | --- | --- |
| **.NET 10 SDK (`10.0.401`)** | 仅源码构建必需 | **Releases 便携包已自包含运行环境，无需安装**；从源码编译时必须安装 `global.json` 锁定的 `10.0.401`（x64） | 从 [Microsoft .NET 10 下载页](https://dotnet.microsoft.com/download/dotnet/10.0) 安装 |
| **NuGet 托管包**（SQLite / ONNX Runtime / Tensors） | 构建时自动还原 | 无法从源码编译；无离线影响 | 首次运行 `scripts/build.ps1` 时由 `NuGet.Config` 从 `nuget.org` 自动拉取 |
| **FFmpeg**（`ffmpeg.exe`、`ffprobe.exe`） | 可选（精简包不含） | 图片、音频、文档浏览与 M3U8 导出**完全正常**；视频元数据探测、视频封面与故事板功能不可用 | 从 [FFmpeg 官网](https://ffmpeg.org/download.html) 获取 Windows x64 构建，将两个 `.exe` 放入程序旁的 `tools\` 目录 |
| **人物与角色识别模型**（`.onnx`） | 可选（均不含） | 不影响常规文件管理；仅「人物/角色识别」窗口需加载本地模型 | 在识别窗口点击「模型安装」查看对应路径并自行下载，详见 [可选功能设置](docs/optional-features.md) |
| **AI 建议接口与代理** | 可选（默认关闭） | 不启用则零外网请求；`ProxyUri` 默认留空 | 在「设置」中配置本地服务（如 LM Studio `http://127.0.0.1:1234/v1`）或自有 HTTPS API Key（通过 Windows DPAPI 本机加密保存） |
| **非公开装饰纹理与 foobar2000 接收器** | 公开版刻意排除 | 使用内置纯色主题与矢量徽章替代；音乐列表可导出通用 `.m3u8` | 仅限私有本地分发；公开仓库不含外部 foobar2000 SDK 组件 |

---

## 从源码构建与运行测试（开发者）

### 1. 构建自包含发布包

```powershell
# 前提：已安装 Windows x64 .NET 10 SDK 10.0.401
pwsh -NoProfile -File .\scripts\build.ps1
```

构建产物输出至 `publish\win-x64\`，同时会收集第三方声明到 `publish\win-x64\licenses\`。可使用合成演示数据启动：

```powershell
.\publish\win-x64\AggregateFileLibrary.exe --demo
```

### 2. 运行自动化测试与冒烟验证

媒体相关测试用例需要本机具备 `ffmpeg.exe` 与 `ffprobe.exe`：

```powershell
$env:FILE_LIBRARY_FFMPEG_DIR = "C:\path\to\ffmpeg\bin"
$env:FILE_LIBRARY_TEST_ROOT = [IO.Path]::GetTempPath()
dotnet run --project .\tests\FileLibrary.Tests.csproj -c Release --disable-build-servers
```

若要使用独立临时目录运行桌面 UI 冒烟验证（需先在 `publish\win-x64\tools\` 放入 FFmpeg 才会通过视频用例）：

```powershell
$evidence = Join-Path ([IO.Path]::GetTempPath()) ('filelib-smoke-' + [guid]::NewGuid().ToString('N').Substring(0,8))
.\publish\win-x64\AggregateFileLibrary.exe --smoke $evidence
```

---

## 更多文档

- [可选功能设置（FFmpeg、AI 建议与模型安装）](docs/optional-features.md)
- [0.8.5 索引排除规则与备份迁移说明](docs/V085_INDEX_EXCLUSIONS.md)
- [0.8.4 隐私空间与旧版回滚说明](docs/V084_MIGRATION_AND_ROLLBACK.md)
- [第三方组件与许可说明](THIRD_PARTY_NOTICES.md)

---

## 合规、隐私与许可声明

- **项目许可证**：本项目源码采用 [MIT License](LICENSE) 开源（`Copyright (c) 2026 Studio 8010`）。重新构建或分发自包含二进制时，必须随包保留 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 与 `licenses\` 中的第三方上游许可声明（涵盖 Apache-2.0 的 `SQLitePCLRaw`、`SQLite` 公有领域声明，以及 MIT 许可的 `.NET` 与 `ONNX Runtime`）。
- **AI 模型权重授权限制**：若您自行下载并启用可选的 InsightFace `buffalo_l`（`det_10g.onnx` / `w600k_r50.onnx`），请注意其官方预训练模型权重**仅限非商业学术研究用途**；动漫角色模型遵循各自上游的 MIT / OpenRAIL 协议。
- **FFmpeg 分发边界**：本源码库及精简包不随附 GPL 许可的 FFmpeg 二进制；如需重新分发包含 FFmpeg 的整合包，请自行遵守对应 GPL/LGPL 源码披露与许可随附义务。
- **隐私边界**：隐私空间入口密码仅限制本应用内部视图访问，**不等同于磁盘级或文件加密**；启用外部 AI 建议时，应用会把用户主动选中的文件名、标签及媒体摘要（开启视觉模式时含缩略图）发送至用户配置的接口地址。
