# 插件协议 v1

宿主读取 plugin.json 生成菜单和表单，点击后启动独立进程。插件不是 Explorer DLL。独立进程不等于权限沙箱：第三方仍具有当前用户权限，permissions 是能力展示和宿主结果处理声明。

## 清单

包是含 plugin.json、入口程序及依赖的文件夹。entry 为包内相对路径；拒绝路径逃逸、符号链接和联接。可直接导入目录，也可导入 ZIP 包（单包上限 200 MB / 2048 文件，拒绝符号链接与重解析点）。社区市场支持 GitHub 仓库（owner/repo 简写或 https 地址）与本地仓库目录：客户端读取 registry.json 展示目录，再从 dist/index.json 取包，安装前逐包核验 SHA-256，校验不符即拒绝安装。

- id、commands[].id：唯一小写标识；core. 为保留前缀。
- apiVersion：当前 1，不兼容版本不加载。
- runtime：第三方为 process；builtin 也在独立 worker 执行。
- selection：files / folders / any、min/max、extensions。匹配整个选区，不悄悄跳过不适用文件。
- parameters：text / number / select / toggle / folder，表单自动生成；值通过 JSON 传入，不拼接命令行。参数 key 支持 camelCase。
- requiresPreview：先发 preview，返回 plan 与 rows；用户确认后原样带 plan 发 execute。
- cancellable：false 仅用于极短的提交临界区，不能包裹长任务。
- schemas/plugin.schema.json：字段名称区分大小写，未知字段和类型错误会报告。

## 通信

UTF-8 JSON Lines。stdin 第一行是 Invocation：protocolVersion、requestId、commandId、phase（preview / execute / undo）、paths（完整绝对路径数组）、parameters（字符串字典）、可选 plan。Unicode、空格与特殊字符不经过 shell 展开。

stdout 每行 WorkerEvent：type 为 progress / preview / result / error。progress 使用 current/total/message；preview 返回 plan 和 rows；result 可以返回 outputs、rows、clipboardText、undoId；error 用 message 并退出非零。只出现一个终止事件（preview/result/error），然后退出；诊断写 stderr。

rows 字段为 source、target、status、detail，都是文本。clipboardText 只在声明 clipboard.write 时由宿主处理。限制：2 MB/行、100000 事件。所有选区一次传递，不按文件启动多个插件。

## 取消

stdin 保持打开，取消发送单行 CANCEL。插件应停止、清理自身临时文件、退出。5 秒后仍未退出的可取消插件会被连同子进程结束。已完成输出不自动删除。内置重命名仅在提交前检查取消。

## 示例

examples/SelectionInfo 是可编译示例。构建后的 artifacts/example-plugin 可在“插件 → 导入插件目录”直接安装。新增符合协议的插件无需修改/重新编译宿主。

语言不限于 C#：任何实现 UTF-8 JSON Lines 的可执行程序都能接入。首版不直接加载脚本解释器和第三方 UI；这些是后续兼容层，不是当前已实现的能力。
