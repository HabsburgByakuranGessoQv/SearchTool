# 文档读取器

读取器负责从文档、邮件和归档中提取可搜索的文字，并为结果提供原文位置。面向用户的格式说明见[使用说明](../../docs/usage/README.md)。

## 编译与依赖

在项目根运行 `pwsh -File FileSearch/reader-worker/build-reader.ps1`。构建使用 `../_local/SearchTool/tools/reader-production/jdk.zip` 和 `../_local/SearchTool/tools/reader-production/payload/tika-app-3.3.3.jar` 中与锁文件摘要一致的本地依赖。运行时由应用直接启动随包的 `reader/jre/bin/javaw.exe`。

构建从锁定的 Temurin 归档提取 `javaw.exe`，在随包副本的 Windows 资源清单中加入进程级 UTF-8 设置，使读取器可在不同 Windows 系统区域设置下处理含中文和空格的路径。交付的启动器是派生文件，由构建清单记录摘要。上游源码和许可证位置见 `component-lock.json`，派生步骤见 `ReaderLauncherManifest.cs`。包含补充平面字符的读取目录由 `classes/reader-bootstrap.jar` 以文件 URI 加载解析器。JVM 启动时仍会安装同一离线防护，Windows 沙箱继续限制子进程与访问范围。

宿主项目导入 `reader-worker.targets`，将 `../_local/SearchTool/tools/reader-production/payload` 中的运行时、JAR、类、许可证和摘要清单复制到输出的 `reader/`。源代码 `src/runtime/DocumentWorker.java` 与 `component-lock.json` 一并保留在源码仓库中；包内 `file-manifest.json` 列出全部构建产物的 SHA256。

依赖版本和摘要见 [component-lock.json](component-lock.json)。更新 Temurin 或 Apache Tika 时，需要同步更新锁文件并重新生成运行时与[压缩资源](parser-transport/README.md)。

Temurin 按 GPLv2 + Classpath Exception 提供，完整运行时各模块法律文本保留在 `jre/legal/`，Temurin NOTICE 位于 `licenses/`，对应 OpenJDK 源码链接见锁文件。Apache Tika 及其内置解析组件的许可证与第三方通知保留在 JAR 中，主 LICENSE/NOTICE 另提取至 `licenses/`。构建时核对摘要，未验证 PGP 签名。

## 进程隔离与资源限制

C# 宿主以无网络能力的 AppContainer 启动读取器，仅允许读取暂存输入，输出写入独立的低完整性目录。Java 工作者进一步限制套接字、域名查询、网络共享路径和可用盘符。无法建立隔离或确认盘符时，返回未读取。原生代码和运行时变化的磁盘映射仍需系统级隔离。

Job Object 限制单进程内存为 768 MiB、进程树内存为 1 GiB，最多允许 8 个进程。每次读取限时 20 秒，JSON 输出上限为 8 MiB。宿主校验协议、请求标识、内容块、位置、读取范围和结束标记。超时、损坏或缺帧的结果不能判定为不匹配。

每次读取、旧记录预览和源文件元数据复核，先经过统一的 `LocalSourcePathPolicy` 本机位置检查。UNC、设备路径、远程映射及任何父级重解析位置均拒绝；无法读取时返回明确原因和空位置列表，不继续查询该来源。组件目录与暂存目录同样先检查后使用。

## 格式与读取边界

以下说明用于定位实现。覆盖范围取决于格式、内容结构和实际读取状态。部分读取时，未检查的内容仍可能符合条件。

| 内容 | 主要入口与限制 |
| --- | --- |
| Office、OpenDocument、PDF | `src/runtime/DocumentWorker.java` 调度读取。公式不重新计算，宏不执行。工作表、批注和备注仅在能够确认归属时返回位置。 |
| 邮件与附件 | EML、MSG、MBOX 和 PST 的正文与附件分开处理。`MboxAttachmentReader` 和 `PstAttachmentReader` 按成员标识提取附件。 |
| 压缩包 | `src/archives/` 处理归档成员。提取前核对成员身份并限制展开量。GZIP、BZIP2 和 XZ 按单流处理，不自动递归展开内部 TAR。 |
| 图片与音视频 | `ImageMetadataExtractor`、`AudioTagExtractor` 和 `MediaTagExtractor` 等读取元数据，不做图像文字识别或语音转写。 |

DOCX 正文和表格内逐段、PPTX 文本形状和表格内逐段、XLSX 逐单元格/公式/已保存值、PDF 逐页提供独立文字范围。匹配可跨读取缓冲区，也保留同段软换行；单个词不能借助预览分隔符跨越这些范围。多个独立词仍按整份已读内容组合条件。PDF 同页没有可靠的语义段落边界，当前范围为页；DOCX 嵌套表格按层级和单元格位置读取，嵌套过深时标记部分读取。

宿主暂存文档时持有原文件的只读共享句柄，持续到内容会话释放，涵盖解析、匹配和扫描后元数据复核；普通写入和删除在此期间会被系统拒绝。成功提取的布局标识为 `document:segments-v1`。旧布局结果再次预览时即使原文件摘要相同，也清除旧位置并提示重新检查，不将读取方式变化误报为文件变化。

## 预览与定位

预览最多65536个字符，带偏移与是否还有内容。为验证当前文件与扫描证据一致，预览会顺序读取整个文件计算原字节SHA256；大文件可取消，不能把有界返回大小误解为只读65536个字符。文件变化后不返回旧命中偏移。

文件内继续查找复用文字读取会话和字面匹配器，顺序读至结束取得完整摘要，仅保留当前、首处及末处位置，不保存全文件命中列表。独立查找与后续上下文读取使用临时摘要和读取方式绑定，不修改原扫描事实。部分读取没有命中时，仍不能确认未读取部分。

`src/runtime/VisualPreviewWorker.java` 是独立的单页视觉预览入口，使用现有 PDFBox 3.0.8 和 ImageIO，原文字工作入口及协议不变。PDF 页面与 PNG/JPEG 图片在同样的隔离和只读来源限制下生成 PNG；加密或禁止提取的 PDF 不生成图像。视觉预览单独排队，不占用文档扫描队列，不产生 OCR 或图上命中坐标，也不把页面图像持久化。输入最多128MiB、源图最多一亿像素；输出最多一百万像素、长边1200、PNG 512KiB，外层消息限1MiB。ImageIO 禁用磁盘缓存；尺寸检查、缩小采样和有界编码失败均只影响此次预览。
