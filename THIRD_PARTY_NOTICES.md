# 第三方组件说明

构建使用 Windows Desktop .NET、Microsoft.Data.Sqlite、SQLitePCLRaw、SQLite、System.Numerics.Tensors 和 ONNX Runtime。包版本及校验值见项目的 `packages.lock.json`。组件许可由各自的上游项目提供。

- Windows Desktop .NET 随 .NET 发布，Microsoft.Data.Sqlite 通过 NuGet.org 还原。[.NET Runtime](https://github.com/dotnet/runtime) · [Windows Desktop](https://github.com/dotnet/wpf) · [Microsoft.Data.Sqlite](https://www.nuget.org/packages/Microsoft.Data.Sqlite)
- SQLitePCLRaw 采用 Apache License 2.0。[许可全文](docs/licenses/SQLitePCLRaw-LICENSE.txt)
- SQLite 原生库使用 SQLite 的版权声明。[SQLite Copyright](https://sqlite.org/copyright.html)
- System.Numerics.Tensors 和 ONNX Runtime 各自保留上游声明。[System.Numerics.Tensors](https://www.nuget.org/packages/System.Numerics.Tensors) · [ONNX Runtime](https://onnxruntime.ai/)

FFmpeg 与识别模型由使用者按需取得及配置；foobar2000 SDK 与接收组件不随本仓库分发。重新分发构建产物时，随包提供所包含依赖的相应许可和通知。[可选功能设置](docs/optional-features.md)
