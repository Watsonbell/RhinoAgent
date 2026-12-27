# RhinoAgent - Rhino 8 + Grasshopper 离线 MCP 智能建模插件

面向 **Rhino 8**（Windows 10 / Windows 11，.NET 8）的自包含本地 AI Agent 插件，偏重**工业造型**与**结构/几何分析**，同时支持直接操控 Rhino 建模与 Grasshopper 参数化设计。

> 当前版本：**v1.0.0**（首个正式版）。可在 GitHub Releases 下载 `rhino-agent-1.0.0-rh8_30-win.yak` 离线安装，或按下方步骤从源码构建。

## 核心特点

- **安装及使用完全离线**：所有依赖库与前端静态资源全部本地打包，不请求外网 CDN、无遥测；仅向你配置的 LLM API 地址发起请求（支持公网 API 与内网部署的 Ollama / vLLM / OneAPI）。
- **真 MCP 架构（Model Context Protocol）**：基于官方 C# SDK `ModelContextProtocol.Core`，插件内部通过进程内双向管道（`StreamServerTransport` ↔ `StreamClientTransport`）运行完整 MCP Server/Client；默认不监听任何端口。可在 `设置 → 模型与运行 → 高级运行设置` 手动开启**本机回环接口**（仅 `127.0.0.1`，MCP over HTTP / Streamable HTTP），让 Cursor、Claude Code 等其他本地 Agent 直接调用插件内的 Rhino 与 Grasshopper 工具；默认关闭，不对外网开放。
- **工业造型 + 结构几何分析工具集**：NURBS 曲线/曲面、放样/扫掠/旋转/布尔/圆角、体积/面积/质心/惯性矩、高斯/平均曲率采样、拔模角检测、干涉/间隙分析、视口截图视觉自检，全部受 Rhino Undo 事务保护。
- **Grasshopper 离线参数化防幻觉引擎**：本地实时扫描 `ComponentServer` 索引所有可用电池（含原生及本机已装插件），支持批量建图连线、滑块调参、生成 Rhino 8 Python 3 / C# 脚本节点、诊断画布报错与一键 Bake。
- **Win10 / Win11 双兼容界面**：主界面采用 `Eto.Forms.WebView` 加载 100% 本地内嵌前端；若检测到离线 Win10 未安装 WebView2 运行时，自动降级为纯原生 `Eto.Forms` 界面，绝不弹窗联网下载。

## 快速构建与安装

```powershell
# 编译与测试
dotnet test

# 构建并输出自包含离线插件包（含 .yak）
powershell -ExecutionPolicy Bypass -File .\scripts\package-offline.ps1 -Version 1.0.0

# 覆盖更新（推荐日常开发使用，见下方「覆盖更新」）
powershell -ExecutionPolicy Bypass -File .\scripts\package-offline.ps1 -Version 1.0.0 -Install
```

首次安装：在 Rhino 8 中输入 `PlugInManager` 加载 `dist\RhinoAgent\RhinoAgent.rhp`，然后执行命令 `RhinoAgent` 打开面板即可使用。

## 覆盖更新（立即生效）

> 背景：通过 `.yak` 安装时，Rhino ≤ 8.31 会把旧版本留在 `packages\8.0\rhino-agent\<version>\` 并在启动时优先加载旧版，导致「覆盖安装后界面仍是旧版，必须卸载→重启→再安装」，这是 McNeel 已确认的 Yak 更新缺陷（8.32 RC 才修复旧版本清理）。

因此改用**固定平铺目录 + 覆盖部署**：插件安装到 `%APPDATA%\McNeel\Rhinoceros\8.0\Plug-ins\RhinoAgent\`，每次只覆盖同一目录，不再产生多版本并存：

```powershell
# 1. 完全关闭 Rhino 8
# 2. 重新构建并覆盖部署（脚本会先检测 Rhino 进程，并清理旧 yak 包目录）
powershell -ExecutionPolicy Bypass -File .\scripts\package-offline.ps1 -Version 1.0.0 -Install
# 3. 重新打开 Rhino 8，新版本立即生效
```

- 首次从 `.yak` 切换到平铺目录时需做一次：`PlugInManager` → 卸载旧 `rhino-agent`（若仍在列表）→ 安装 `%APPDATA%\McNeel\Rhinoceros\8.0\Plug-ins\RhinoAgent\RhinoAgent.rhp`；之后每次 `-Install` 覆盖 + 重启 Rhino 即可。
- 只改了前端时甚至无需重启：插件优先读取磁盘上的 `ui\index.html`（内嵌副本仅作兜底），覆盖该文件后重新打开面板即生效；右侧面板标签名 `Rhino Agent` 后会显示当前版本号（如 `Rhino Agent v1.0.0`），悬停可查看版本与前端来源，便于确认是否已更新。
- `.yak` 仍会生成，供分发给他人或 `PackageManager` 离线安装；自定义插件建议使用 `-Install`。

## 界面特性（v1.0.0）

- **界面重设计**：整体采用 Precision Studio 版式（冷纸白 / 墨蓝 + 电弧蓝主色，浅/深两套语义令牌）；设置面板改为左侧导航 + 卡片分组；品牌 Logo 仅在开始页展示，顶栏、对话区与设置面板不再显示。
- **外观主题**：`设置 → 外观` 可选浅色（默认，灰白底黑字）或深色（深灰底白字），点击即保存到本地配置；滚动条颜色跟随主题与面板底色。
- **字体大小与语言**：`设置 → 外观` 提供字体大小三档（小/中/大，默认中）与界面语言（跟随 Rhino / 中文 / English；默认跟随 Rhino，非中英文环境回退英文）。
- **项目历史**：右键项目名可打开项目文件夹或删除项目历史（不删除磁盘文件）；若项目文件夹已被删除，点击新对话会自动跳转到新建项目窗口；每个项目最多保留一个空对话。
- **本地数据位置**：插件配置文件为 `%APPDATA%\RhinoAgent\config.json`（非项目资源）；所有项目资源统一保存在 `<项目文件夹>\RhinoAgent\` 内——对话历史 `sessions\`、项目记忆 `memory.md`、项目 Skills `skills\`，重新选择该项目文件夹时自动读取；Agent 为项目生成的其它文件也保存在该目录。旧版 `%APPDATA%\RhinoAgent\sessions` 中的历史仍会兼容读取，但不再写入新会话。
- **面板可调节**：顶部栏下边界、底部输入区上边界、项目历史右边界均可鼠标悬停后拖动调整尺寸（尺寸在本次 WebView 会话内自动记忆；拖动底部上边界只改变输入框高度，按钮栏与状态栏始终紧贴输入框）；窗口或面板尺寸变化时自动收起下拉框、参数提示与右键菜单，顶栏不换行，窄窗口自动折叠次要控件与侧栏。
- **顶栏执行模式**：整个模式外框均可点击展开自绘下拉（多智能体协同 / 设计→质检流水线 / 单智能体极速），选中项带勾选高亮，支持键盘上下/回车/Esc。
- **配置切换与状态灯**：点击输入框右下角的当前配置名（不是模型名）可弹出已连接通过的配置列表直接切换（切换即保存并测试连接），底部附「管理配置…」；配置名旁不再显示 Vision/文本 标签与绿色圆点，连接状态统一由顶栏状态灯表示（窄窗口仍保留状态圆点）。
- **项目历史悬停**：项目与对话行悬停有底色与强调色反馈，当前项悬停显示强调描边。

## 扩展能力（v1.0.0）

- **全局 / 项目 Skills**：`设置 → Skills 技能` 分为「全局 Skills」（保存在本机配置，**始终启用**并对所有项目生效；只能从文件导入，不支持手动填写或编辑，可逐个启用/停用、移除，点击保存配置生效）与「项目 Skills」（保存于 `<项目>\RhinoAgent\skills\`，仅该项目加载并注入 Agent 指令，可在界面新建/编辑/导入/删除，保存后立即生效）；项目历史中右键项目名 →「项目 Skill」可直接跳转到该项目的项目 Skills 管理。
- **项目记忆**：`<项目>\RhinoAgent\memory.md` 每轮自动注入；`/记住 <约定>` 追加、`/记忆` 查看，或在 `设置 → 项目与能力` 直接编辑。
- **自动上下文**：内置常开，每轮自动附带当前 Rhino 选区；支持视觉的模型还会附带 480×360 视口缩略图（字符上限内部固定 2400）。
- **离线 API 防幻觉**：新增 `rhino_search_api_docs`，索引本机 `RhinoCommon.xml`（约 1.8 万条 API）；写 Python/C# 脚本前先查真实签名，GH 电池仍走 `gh_search_components`。
- **受控执行**：「全部审批」开启后每个高影响工具调用前需手动批准；未开启时也仅允许操作项目文件夹内路径，越界路径/任意脚本与命令工具一律先弹项目边界审批。仅作用于 Rhino 8，不连接外部软件。
- **上下文预算**：内置常开，每轮结束在对话末尾显示耗时、Token 输入/输出及上下文占用（超 80% 变红；不显示费用），底部细进度条显示占用比例；超预算自动压缩早期对话（保留要点）。
- **质检定位与报告**：曲率/几何/干涉检查后自动生成「点击定位」按钮（选中问题对象并缩放视口）与「导出质检报告」按钮。
- **本机 Agent 接口**：`设置 → 模型与运行 → 高级运行设置` 中可开启 MCP over HTTP 本机接口（默认关闭，仅监听 `127.0.0.1`，默认端口 `19999`，端点 `http://127.0.0.1:19999/mcp/`），其他本地 Agent 以 Streamable HTTP 或 JSON-RPC POST 即可列出并调用本插件的 Rhino 工具。
- **斜杠命令与项目级 Skills**：`/帮助`、`/记住`、`/记忆`、`/质检`，以及 `<项目>\RhinoAgent\skills\*.md` 中随项目走的自定义技能别名。

