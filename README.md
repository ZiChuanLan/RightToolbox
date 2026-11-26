# RightToolbox · 开源右键文件工具箱

MIT · Windows x64 · .NET 10 · 本地优先 / 无账号

资源管理器右键 → 工具箱 → 按类型显示工具。菜单和参数由插件清单生成，业务在独立进程运行，插件不进入 Explorer。

## 已有功能

- 复制完整路径/文件名/Markdown/file URI。
- 批量改名：模板、序号、查找/正则替换、预览、冲突检测、常规失败回滚和撤销。
- 图片 JPEG/PNG/BMP/TIFF 转换与 JPEG 压缩/缩放，原件保留。
- SHA-256 校验、文件占用查询；不强关句柄/结束进程。
- 可替换 FFmpeg 视频压缩、LibreOffice 文档转 PDF 适配器：引擎需另行安装。
- LocalSend v2 HTTPS 发送端：手动 IP、设备/证书预览、接收确认、校验与取消。
- 通用插件导入（目录/ZIP）/启停/卸载、动态参数表单、串行队列、按需托盘、完整多选。
- 社区插件市场：可填 GitHub 仓库或本地仓库目录，自动比对版本、按 SHA-256 校验安装与更新；默认指向开源插件仓库。

它不是 Office 编辑器，也不以“市场没有竞品”为前提。重点是可扩展的一站式文件动作入口。
## 和已有的东西差在哪

同类确实存在，别把它们当成不存在：

- **File Converter**（GPL-3.0）：右键一键转换/压缩预设，功能最接近“转换”这一块，但没有开放插件协议，菜单是单层固定项。
- **ShellAnything**（MIT）：配置驱动的多级菜单 + 原生插件 DLL，菜单框架比本项目成熟，但不带文件业务（转换、校验、占用、传输都没有）。
- **PowerToys**：文件占用（File Locksmith）、正则批量改名（PowerRename）、图片缩放（Image Resizer）三个单项已经免费且官方。
- **FileMenu Tools**（闭源）：30+ 固定工具，扩展方式是“调用外部程序”，没有 SDK。

差异点只有一个：**统一入口 + 开放清单协议**。任何语言写个读 JSON Lines 的 exe 就能进菜单、拿完整多选、自动生成参数表单，不需要改宿主也不需要重编译。单个功能（尤其占用查询和批量改名）不如上面的成熟，这一点不掩饰。

## 运行

双击 Run.cmd，或：

~~~powershell
.\scripts\build.ps1
.\scripts\run.ps1
~~~

产物为 artifacts/app/RightToolbox.exe。复制整个 artifacts/app 运行，目标机需 .NET 10 Desktop Runtime。开发需 .NET 10 SDK、CMake、MinGW-w64 或 MSVC x64；无需 NuGet 第三方包。

在“设置 → 安装 / 更新右键菜单”启用。只操作本项目 HKCU 键，可随时移除。Win11 首版在“显示更多选项”；启动应用不会自行安装菜单、修改系统菜单或添加开机自启。

## 验证

~~~powershell
.\scripts\build.ps1
.\scripts\test.ps1
~~~

零 NuGet 依赖的断言 runner，输出 JUnit XML 和日志到 artifacts/reports。覆盖完整选区/Unicode、清单边界、改名/回滚、图片、原生 COM→IPC 与 LocalSend HTTPS 模拟接收端。真机互传与真实 FFmpeg/LibreOffice 编码需另行联调；协议模拟测试不等于真机验证。

## 扩展

看 docs/PLUGIN_PROTOCOL.md、schemas/plugin.schema.json、examples/SelectionInfo；开源插件仓库见 https://github.com/ZiChuanLan/righttoolbox-plugins（app 默认市场源，内含 4 语言 SDK、模板与打包脚本）。构建出的 artifacts/example-plugin 可直接导入；新增符合协议的插件无需重新编译宿主。语言不限制为 C#，入口只需实现 UTF-8 JSON Lines。

项目分为 src/Core、src/App、src/Worker、native/ShellBridge；plugins 是内置清单，examples/schemas/docs/tests/scripts 提供 SDK、协议和验证。具体实际目录名称以 src 下的 RightToolbox.* 项目为准。

数据默认 %LOCALAPPDATA%/RightToolbox；RIGHTTOOLBOX_DATA 可指定独立测试/便携开发目录。未启用账号、遥测、自动更新、系统服务或提权任务。

## 许可证和边界

原创代码 MIT，外部引擎不捆绑、不自动下载，各自许可证见 THIRD_PARTY.md。进程隔离不是权限沙箱，第三方插件仍有用户权限。Win11 新菜单、自动发现/接收端、市场商店作者签名和其他平台见 docs/ARCHITECTURE.md。

本次为本地源码和可运行版本；创建 GitHub 仓库、自动 commit/push、签名发布都需维护者明确执行。
