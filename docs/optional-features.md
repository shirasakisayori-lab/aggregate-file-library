# 可选功能设置

## 视频信息、封面和故事板

从 FFmpeg 下载页列出的 Windows x64 构建中取得 `ffmpeg.exe` 和 `ffprobe.exe`。将二者放到 `AggregateFileLibrary.exe` 旁的 `tools` 子目录，然后重启应用。[FFmpeg 下载](https://ffmpeg.org/download.html)

## AI 建议

在「设置」打开 AI。选择本地或外部服务，填入服务的基础地址。使用 LM Studio 时，先启动本机服务并加载模型。本地地址使用回环 IP 和 HTTP，例如 `http://127.0.0.1:1234/v1`。使用外部 OpenAI 兼容接口时，填写服务商的 HTTPS 地址及自己的 API Key。测试连接后选择模型。

如果网络需要代理，勾选「使用代理」并填写自己的 HTTP、HTTPS 或 SOCKS5 URL，包含主机和端口。密钥从软件设置输入，由 Windows 为当前用户加密并保存在本机资料目录。

需要建议时，在已选文件上启动 AI 任务，审核结果后再应用。任务会把所需的文件名、目录名、标签及媒体摘要交给配置的服务。打开视觉选项时还可能发送缩略图或故事板。

## 人物与角色识别

右键文件夹或已选图片、视频，选择人物或角色识别。打开识别窗口中的「模型安装」，将同一种识别方式需要的两份模型放到窗口显示的目录。识别在本机运行。下载和使用前查看各模型来源的许可条款。

| 识别方式 | 资料目录及文件名 | 模型来源与许可说明 |
| --- | --- | --- |
| 真人 | `models/real/det_10g.onnx` 和 `models/real/w600k_r50.onnx` | InsightFace 的 `buffalo_l` 模型包。[InsightFace 模型发布](https://github.com/deepinsight/insightface/releases/tag/v0.7)（**合规注意**：代码为 MIT，但官方预训练模型权重**仅限非商业与学术研究用途**，商业使用需另行联系 InsightFace 获取商业授权） |
| 二次元角色 | `models/anime/head_detect_v2.0_s.onnx` 和 `models/anime/ccip-caformer-24-randaug-pruned.onnx` | 分别取 `head_detect_v2.0_s` 的 `model.onnx`（MIT）与 `ccip-caformer-24-randaug-pruned` 的 `model_feat.onnx`（OpenRAIL，须遵守负责任 AI 使用限制），按左栏改名。[头部检测](https://huggingface.co/deepghs/anime_head_detection) · [角色相似度](https://huggingface.co/deepghs/ccip_onnx) |

## 播放列表导出

公开源码版可导出 M3U8。依赖外部 foobar2000 SDK 的接收组件不包含在此仓库中。
