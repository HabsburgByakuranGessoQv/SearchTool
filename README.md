# SearchTool

Windows x64 本地文件检索工具。按文件名、正文和规则集查找，查看命中位置，导出结果或重开历史任务。

[使用说明](FileSearch/README.md) · [桌面源码](FileSearch/native/desktop/src/main.rs) · [界面布局](FileSearch/native/desktop/ui/main.slint) · [编译和封装](FileSearch/native/README.md)

## 代码导览

Rust 和 Slint 负责图形界面，Rust 启动器负责校验并加载便携包。搜索后台使用 .NET，文档读取器使用 Java。三部分共同组成当前的 Rust 桌面版。

| 目录 | 职责 |
| --- | --- |
| [native/desktop](FileSearch/native/desktop) | 窗口、交互、系统集成和运行时校验 |
| [native/file-pipeline](FileSearch/native/file-pipeline) | 便携启动器、运行时压缩与完整性检查 |
| [native/literal-core](FileSearch/native/literal-core) | 可选的 Rust 字面匹配和索引实现，默认搜索走托管引擎 |
| [src](FileSearch/src) | 搜索服务、引擎、索引、存储、命令行和 MCP |
| [reader-worker](FileSearch/reader-worker) | Office、PDF、邮件、压缩包等格式的内容读取 |
| [build](FileSearch/build) | 运行时组装、许可声明、发行校验与签名 |

## 从功能找到源码

桌面逻辑在 [src](FileSearch/native/desktop/src)，对应布局在 [ui](FileSearch/native/desktop/ui)。两者按功能使用相同的目录名。

| 功能 | 目录 |
| --- | --- |
| 查找条件、位置、索引 | `search`、`locations`、`index` |
| 规则集、词表编辑和导入 | `rules` |
| 结果、原文预览、报告和副本 | `results`、`preview`、`export` |
| 任务历史、工作区、设置 | `tasks`、`workspace`、`settings` |

后台项目用 [FileSearch.sln](FileSearch/FileSearch.sln) 打开。从 `Search.CoreHost` 进入服务，`Search.Application` 调度任务，`Search.Engine` 执行匹配，`Search.Infrastructure` 负责读取、索引与持久化。协议和客户端分别在 `Search.Contracts` 和 `Search.Client`。

## 开发环境

使用 Windows x64、PowerShell 7、Rust 1.100.0 和 MSVC，界面使用 Slint 1.19.0。后台使用 .NET SDK 10.0.402。文档解析使用 Temurin 21 和 Apache Tika 3.3.3。封装使用 Python 3.11 或更高版本。

仓库保留源代码、构建脚本、依赖锁、资源和必要的许可声明。离线工具链和运行时需单独准备，具体位置见[编译说明](FileSearch/native/README.md)。
