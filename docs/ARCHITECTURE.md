# 架构与边界

## 链路

经典菜单 → C++ IExplorerCommand → 单个 UTF-8 请求文件（整个 IShellItemArray）→ WPF 单实例/当前用户命名管道 → manifest 路由 → 独立插件进程 → JSON Lines 进度/结果。

Core 为平台无关协议、清单、参数、调度和重命名逻辑。App 为 WPF UI、插件管理、队列、托盘、HKCU 注册。Worker 封装 WIC、Restart Manager、Media Foundation（默认视频/音频编码器，系统自带）与 LocalSend；FFmpeg 降级为可选增强（GIF / WebM / CRF）；Office→PDF 用内置 MiniPdf，ZIP/TAR.GZ 用 BCL——默认路径全都不起外部进程。ShellBridge 只传选区：描述符在对象创建时读取；菜单构建不扫描文件内容或联网。

不是“所有 DLL 都在 Explorer 内”。此经典 InprocServer32 版本是进程内路径；Win11 包化 IExplorerCommand 可使用 COM surrogate。共同要求是菜单 UI 路径短，业务在进程外。C++ catch 不是访问违规隔离保证。

## 平台

第一版使用 HKCU 静态级联 + ExplorerCommandHandler。Win11 位于“显示更多选项”，不修改系统默认菜单，不注册全机服务或免 UAC 计划任务。

Win11 新菜单后续用原生 IExplorerCommand + package identity（MSIX/sparse package）。开发注册与正式分发签名不同，不把购买 OV 证书当绝对开发前置。正式发布需实测目标 Windows。

Core/protocol 可复用；WPF、菜单、WIC、Restart Manager 目前仅 Windows x64，没有声称已实现 Linux/macOS 桌面集成。

## 文件保护

转换使用独立输出名、不覆盖、保留原件。重命名同目录两阶段移动，先写 prepared 日志；常规失败回滚，完成后可撤销。撤销检查大小、创建与修改时间。

断电/强杀发生在重命名临界区时，文件可能停在日志记录的临时名称：尚无跨文件系统事务或自动崩溃恢复。保留 undo 日志与临时文件并人工恢复，不要删除。

Restart Manager 只查询，不是完整句柄扫描器；错误明确显示“未查全”，不宣称空列表证明没有占用。

原生请求仅在自身 requests 文件夹读取：GUID 文件名、2 MB、10 分钟有效期，读取后移除请求。命名管道仅当前用户。

## LocalSend

手动 IP HTTPS 发送：register → 设备/证书预览 → 固定 SHA-256 → prepare-upload（文件 SHA-256）→ 逐文件 token upload → 失败/取消后 cancel。UseProxy=false 保证不走环境代理。首次预览为 TOFU，用户需核对身份，并非第三方 CA 认证。暂不自动扫网、不提供接收端/浏览器分享。

## 竞品与纠正

File Converter（GPL-3.0）已有右键转换/压缩，是重要同类，不能声称没有竞品。ShellAnything（MIT）已有配置/插件式菜单框架。PowerToys 的占用查询/改名/图片缩放值得参考。差异点是统一开放协议与可替换文件动作，不是重新实现编辑器。

来源：
- https://github.com/Tichau/FileConverter
- https://github.com/end2endzone/ShellAnything
- https://learn.microsoft.com/windows/powertoys/
- https://learn.microsoft.com/windows/win32/shell/context-menu-handlers
- https://learn.microsoft.com/windows/apps/desktop/modernize/integrate-packaged-app-with-file-explorer
- https://github.com/localsend/protocol

后续阶段：Win11 原生新菜单包、自动发现/接收端、市场商店签名审核（当前市场只做 SHA-256 完整性校验，不做作者签名）、OCR/AI、其他 OS。当前不以这些能力已完成作为宣传。
