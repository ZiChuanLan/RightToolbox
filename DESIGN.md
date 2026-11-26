---
name: RightToolbox
description: Mineral Daylight & Graphite Studio — crisp Windows desktop utility design system
colors:
  primary: "#2563EB"
  primary-hover: "#1D4ED8"
  primary-soft: "#DBEAFE"
  canvas-bg: "#F3F5F8"
  rail-bg: "#EAECEF"
  card-bg: "#FFFFFF"
  surface-subtle: "#F7F8FA"
  border-hairline: "#E2E6EE"
  border-control: "#CFD6E2"
  text-primary: "#0F172A"
  text-secondary: "#475569"
  text-muted: "#5B6678"
  success: "#059669"
  warning: "#D97706"
  danger: "#DC2626"
  dark-canvas-bg: "#111318"
  dark-rail-bg: "#161920"
  dark-card-bg: "#1B1F27"
  dark-text-primary: "#F1F5F9"
typography:
  display:
    fontFamily: "Microsoft YaHei UI, Segoe UI"
    fontSize: "18px"
    fontWeight: 600
    lineHeight: 1.3
  body:
    fontFamily: "Microsoft YaHei UI, Segoe UI"
    fontSize: "13px"
    fontWeight: 400
    lineHeight: 1.45
  mono:
    fontFamily: "Cascadia Mono, Consolas, Microsoft YaHei UI"
    fontSize: "11.5px"
    fontWeight: 400
rounded:
  sm: "5px"
  md: "7px"
  lg: "10px"
spacing:
  sm: "8px"
  md: "12px"
  lg: "16px"
components:
  button-primary:
    backgroundColor: "{colors.primary}"
    textColor: "#FFFFFF"
    rounded: "{rounded.md}"
    height: "32px"
    padding: "0 16px"
  button-secondary:
    backgroundColor: "{colors.card-bg}"
    textColor: "{colors.text-primary}"
    rounded: "{rounded.md}"
    height: "32px"
    padding: "0 12px"
---

# RightToolbox · 视觉系统

<!-- impeccable:design-schema 1 -->

## Overview
RightToolbox 采用 **Mineral Daylight Studio（矿石日光工作台）** 作为默认桌面界面语言，并提供即时切换的 **Graphite Studio（石墨深色工作台）**。视觉重心服务于 Windows 文件处理效率：高可读性、明确的可点击边界、语义化分类图标徽标与零干扰的三卡式工作流。

## Colors
- **The Surface Hierarchy Rule.** 左侧导航栏采用冷灰薄雾底（`#EAECEF` / 深色 `#161920`），主工作区底板为矿石浅灰（`#F3F5F8` / 深色 `#111318`），工作卡片与工具栏使用纯白或高阶石墨抬升层（`#FFFFFF` / `#1B1F27`），靠 `1px` 细线分隔，无需厚重阴影。
- **Accent Discipline.** 钴蓝色（`#2563EB`）仅用于主执行按钮、当前激活导航/工具选中态及复选框；分组图标徽标使用低饱和柔和底色（文件蓝、图片紫、视频玫红、文档琥珀、传输翠绿、扩展青绿），保证快速扫视识别。
- **Dual Polarity.** 用户可通过左下角或设置页的「浅色 / 深色」分段开关无缝切换；所有按钮、输入框、下拉框和表格均通过 `DynamicResource` 保持 ≥4.5:1 正文对比度。

## Typography
- **UI 正文 (`Microsoft YaHei UI, Segoe UI`)**：页面标题 `18px SemiBold`，工具标题 `16px SemiBold`，卡片标题 `13.5–14px SemiBold`，正文 `13px`，说明与字段标签 `12–12.5px`。拒绝在工具界面中使用超大营销标语或装饰性编号。
- **等宽数据 (`Cascadia Mono, Consolas`)**：仅用于文件路径、SHA-256 哈希、时间戳、版本标签与数量计数（如 `9 / 9`）。

## Layout
- 窗口基线 `1140×780`，最小响应式尺寸 `880×640`（验证 `900×680` 无裁切）。
- 顶栏 `40px`（品牌标记 + 选区上下文摘要 + Windows 标题栏按钮），底栏 `30px`（状态指示点 + 本地进度条）。
- 主区域分为：`184px` 图标导航栏 + `262px` 可搜索工具列表栏 + 三张纵向卡片（待处理文件 / 工具配置与执行 / 处理结果与预览）。

## Elevation & Depth
- 使用背景色阶差与 `1px` 描边建立层次；仅在浮动下拉菜单（`ComboBox` Popup）使用柔和投影。
- Windows 11 下通过 DWM `DWMWA_WINDOW_CORNER_PREFERENCE` 启用原生圆角与窗口阴影。

## Shapes
- 工作卡片圆角 `10px`，列表选中项与分段开关容器 `8px`，按钮/输入框/下拉框 `7px`，状态徽标与分类标签 `4–5px`，状态指示点与空态圆形徽标使用完整圆角。

## Components
- **按钮分级**：`Primary`（实心钴蓝主操作）、默认 `Secondary`（带 `1px` 边框与底色的明确可点击按钮）、`DangerSecondary`（危险操作悬停转浅红边框）、`IconGhost`（仅用于行末删除与搜索清除图标）。
- **图标体系**：全部使用统一 `1.5px` 圆头圆角描边的原生矢量 `Path`，禁用 emoji 或混杂位图。
- **表头与空态**：所有 `DataGrid` 保留原生列头呈现，空态提示严格位于列头之下并给出明确的下一步操作引导。

## Do's and Don'ts
- **Do**：用清晰边框区分按钮与纯文本；在 `ComboBox` 模板内显式透传 `TextElement.Foreground`；为每个工具与选区提供即点即用的交互反馈。
- **Don't**：不堆砌装饰性编号（`01/02/03`）、不放斜纹警示带或准星角标、不在工具页顶部放 34px 宣传口号、不用无边框透明按钮伪装次级操作。
