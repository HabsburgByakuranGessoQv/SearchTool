# SearchTool 开发与编译

[使用说明](usage/README.md) · [源码导览](../README.md) · [匹配引擎](../FileSearch/src/Search.Engine/README.md) · [文档读取](../FileSearch/reader-worker/README.md) · [系统操作](../FileSearch/src/Search.Worker/README.md)

## 目录约定

项目目录只存放代码、构建配置和文档。离线工具放在仓库同级的 `../_local/SearchTool/tools/`，编译缓存和封装输出放在 `../_local/SearchTool/build/`。

## 开发环境

在安装了 Windows SDK 的 Windows x64 环境下，从仓库根目录打开 PowerShell 7。以下命令使用项目现有的离线工具和依赖缓存。首次检出时，先按下表准备所需组件。

| 本地位置 | 内容 |
| --- | --- |
| `../_local/SearchTool/tools/rust-ui-lab/` | `toolchain/bin` 下的 Rust 1.100.0 和 Cargo、预填充的 `cargo-home`、`msvc` 下的 MSVC 14.52.37025 |
| `../_local/SearchTool/tools/dotnet/` | .NET SDK 10.0.402 和私有运行时 Microsoft.NETCore.App 10.0.13 |
| [NuGet.Config](../NuGet.Config) | 离线包源位于 `../_cache/nuget-feed/`，包缓存位于 `../_cache/nuget/`。两个路径都相对于仓库根目录，与 [dev.ps1](../dev.ps1) 共用同一缓存 |
| `../_local/SearchTool/tools/reader-production/` | `jdk.zip`、`payload/tika-app-3.3.3.jar` 和 zlib 包，版本与摘要见 [component-lock.json](../FileSearch/reader-worker/component-lock.json) |
| `../_local/SearchTool/tools/xz-5.8.4/` | 封装使用的 `xz-5.8.4-windows.zip` |

## 编译组件

只改桌面时运行第一条。修改启动器时运行第二条。两者共用已有的 Cargo 缓存。

```powershell
pwsh -NoProfile -File .\FileSearch\native\build-offline.ps1 -Component desktop
pwsh -NoProfile -File .\FileSearch\native\build-offline.ps1 -Component files
```

单独编译后台时，先准备读取器。如果本地已有匹配的 `payload`，可跳过第一条。开发脚本默认在 `FileSearch` 目录执行。

```powershell
pwsh -NoProfile -File .\FileSearch\reader-worker\build-reader.ps1
$sdk = (Resolve-Path ..\_local\SearchTool\tools\dotnet\dotnet.exe).Path
.\dev.ps1 -FilePath $sdk -Arguments @('restore', 'FileSearch.sln', '--locked-mode')
.\dev.ps1 -FilePath $sdk -Arguments @('build', 'FileSearch.sln', '--no-restore', '-c', 'Release')
```

## 生成便携 ZIP

先提交用于发行的代码，确保构建输入与当前提交一致。选择一个尚不存在的输出目录。封装入口会从同一提交组装后台和读取器，再将桌面、启动器与运行时摘要绑定。

```powershell
pwsh -NoProfile -File .\FileSearch\native\desktop\New-OrdinaryPreviewCandidate.ps1 -SameSource -Output "$PWD\..\_local\SearchTool\build\portable-build"
```

单独编译的桌面 EXE 缺少正式运行时绑定。分发时使用完整 ZIP，解压到新目录后运行 `SearchTool.exe`。采用压缩桌面资源的布局还需要经过校验的同源包、桌面资源及其摘要记录，参数见 [PortableLayout.ps1](../FileSearch/native/desktop/PortableLayout.ps1) 和[封装入口](../FileSearch/native/desktop/New-OrdinaryPreviewCandidate.ps1)。依赖声明改变后需重新生成同源包。

## 发布路径检查

使用上面的构建脚本编译。Rust 将源码、依赖、工具链和生成目录映射为固定前缀，.NET Release 构建关闭调试符号并映射路径。打包脚本会展开实际 ZIP 中的桌面和运行时镜像，检查本机目录和 SearchTool 程序中的源码路径。检查失败时禁止发布。第三方组件保留原始签名和许可。

~~~powershell
py -3 -B FileSearch/build/verify_build_paths.py $zipPath
~~~
