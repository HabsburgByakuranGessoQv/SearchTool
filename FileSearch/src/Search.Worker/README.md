# Shell 辅助进程

该程序有三个入口。`shell` 在用户会话中执行系统操作，`ifilter` 与 `reparse-read` 由各自的受限进程启动器管理。Shell 通过标准输入读取一条有长度上限的请求，标准输出返回一条结构化响应。

Shell 支持打开、定位、属性、关联应用、外部编辑器和系统菜单。入口核对协议、操作、请求标识及本机绝对路径，在 STA 线程初始化 COM 后调用 Windows Shell。

在存在性查询和 Shell 调用之前，Worker 通过 `Search.LocalFiles` 的 `LocalSourcePathPolicy` 检查本机设备映射，再逐级检查根目录和父级。遇到重解析位置立即停止。客户端先做路径语法检查。Worker 只依赖该本机文件模块和 `Search.Contracts`。

合并宿主的便携版从安装目录 `core/reader/ifilter-worker/Search.Worker.exe` 启动 Shell。普通发布使用 `worker/Search.Worker.exe`。隔离读取仍从经过校验的缓存副本启动。ShellClient 在明确退出或会话结束时释放，窗口收起到托盘时保留。

客户端全部启动和等待工作放在后台任务；最多四个本应用 helper，默认20秒仅用于等待操作启动回执。超时、取消、退出只终止精确持有的 helper 进程，不使用进程树终止或把外部应用挂入 Kill-on-close Job。因此用户 Word、Explorer 等外部程序不会随 helper 回收。

属性操作需要区别启动和阅读：如果原生调用尚未返回，但本 helper 已显示可见属性窗口，观察器先发送成功回执。调用返回或系统接手也发送回执，使用输出锁确保完整且仅发送一次。回执之后取消启动截止，不以20秒终止正在阅读的属性窗口。

原生线程用 `SEE_MASK_NOASYNC` 完成必要的异步启动部分，并以 `SHSetInstanceExplorer` 的自由线程 IUnknown 引用及消息泵维持 Shell 后台线程和自有窗口的生命周期。Shell 释放引用、窗口关闭后退出。父进程标准输入关闭时只结束本 helper；主程序明确退出也回收自己的 helper。

第三方 Shell 扩展仍按用户权限运行，本角色不是文档读取沙箱。官方指出某些扩展依赖宿主身份，可能存在兼容问题；错误或长期持有引用的扩展最多占用有限 helper，明确退出会回收。本阶段没有宣称所有扩展都已验证。

官方依据：

* [ShellExecuteExW](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shellexecuteexw)：STA和COM初始化。
* [SHELLEXECUTEINFOW](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/ns-shellapi-shellexecuteinfow)：NOASYNC、固定verb和独立文件参数。
* [SHOpenFolderAndSelectItems](https://learn.microsoft.com/en-us/windows/win32/api/shlobj_core/nf-shlobj_core-shopenfolderandselectitems)：用PIDL定位实际文件。
* [SHSetInstanceExplorer](https://learn.microsoft.com/en-us/windows/win32/api/shlobj_core/nf-shlobj_core-shsetinstanceexplorer) / [SHGetInstanceExplorer](https://learn.microsoft.com/en-us/windows/win32/api/shlobj_core/nf-shlobj_core-shgetinstanceexplorer)：进程引用的生命周期和兼容边界。
