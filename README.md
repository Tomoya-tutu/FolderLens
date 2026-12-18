# FolderLens — AI 文件夹行内说明

> Non-intrusive translucent inline AI folder hints for Windows File Explorer (L0–L3 local & cloud AI).
>
> 专为中文 Windows 资源管理器打造的半透明行内注释插件——**只读解释、绝不挪动文件、开箱即用**。

---

## 核心特性

- **零入侵透明行内标签**：采用纯外挂透明穿透层 + Windows UI Automation，不注入 `explorer.exe`，绝不重命名或搬运任何原文件；支持一键开关**开机静默自启**（当前用户级，无需管理员权限）。
- **前景弹窗智能挖空**：悬停原生提示框（`tooltips_class32`）、右键菜单、置顶小窗弹出时精确裁剪让路，绝不穿模重影；超长文件夹名自动避让不撞列。
- **L0 ~ L3 四档分级制度（分档独立存档）**：随时上下切换档位，已生成的 L2/L3 AI 注释永久保存在独立槽位，降级不丢档、切回秒恢复。
- **目录变更指纹检测**：本地持久化存档，重启或反复打开目录 0 延迟秒出；仅当文件夹内真实新增/删改文件时自动增量重算。
- **防社死与云端脱敏**：自定义黑名单关键词/路径（可选完全隐藏或显示温和马甲，且强制禁止发往任何 AI）；L3 云端自动打码手机号、身份证号、邮箱与长数字串。
- **文件 / 文件夹名称翻译（只读显示，独立设置）**：文件与文件夹各自支持 **替代显示 / 同款后缀标签 / 关闭** 三种模式，给英文名称追加或原位显示中文译名并保留原扩展名；文件夹替代显示时不追加说明标签，同款后缀模式下译文与原说明标签依次显示；绝不改名或移动文件/目录，点击穿透且自动避让右键菜单、悬停提示与重命名输入框；翻译复用 L2 本地 / L3 云端 AI 并按名称缓存到本地。
- **可交互控制面板 + 全局快捷键**：实时调整透明度、字号、间距、柔和胶囊/极简纯文字样式，适配 Windows 浅色/深色主题。
- **常驻显示模式**：默认开启，资源管理器失去焦点后标签继续保留；被上层窗口遮挡的区域自动裁掉，所属资源管理器最小化/关闭时自动隐藏，可在面板或托盘菜单关闭。

---

## 智能分级制度

| 档位 | 名称 | 工作方式 | 隐私与网络 |
| :--- | :--- | :--- | :--- |
| **L0** | 极速元数据 | 仅看文件夹名、一级文件数与后缀分布 | 绝对零隐私接触 · 纯离线 |
| **L1** | 本地深度透视（默认） | 深入 2~3 层统计体积与活跃时间；自动识别 Steam `.acf` 游戏库、主程序 `.exe`、办公文件名主题及 README / Office 文档标题 | 纯本地离线 · 不联网 |
| **L2** | 本地 AI 大模型 | 对接本机 **KoboldCpp / Ollama / LM Studio / llama.cpp**（支持一键测速并自动拉取 `/v1/models`，自动优化思考链防截断） | 数据不出本机 · 断网可用 |
| **L3** | 云端 AI 大模型 | 对接 **DeepSeek / 硅基流动 / 通义千问 / OpenAI** 等 OpenAI 兼容 API | 上传目录摘要 · 带脱敏防火墙 |

---

## 默认全局快捷键

所有快捷键均可在控制面板首页点击输入框**直接按组合键录制修改**：

| 默认快捷键 | 功能 |
| :--- | :--- |
| `Ctrl + Alt + H` | 一键隐藏 / 显示所有标签（投屏、同事路过秒关） |
| `Ctrl + Alt + R` | 一键强制刷新 / 重连当前资源管理器并重绘 |
| `Ctrl + Alt + P` | 一键呼出 / 收起控制面板 |

---

## 环境要求与构建

- **运行环境**：Windows 10 / Windows 11（64 位），资源管理器需处于 **「详细信息」** 视图。
- **从源码构建**（需安装 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)）：

```powershell
# 编译 Release 版本
dotnet build FolderHintOverlay.csproj -c Release

# 一键打包免环境单文件版 & 轻量版（输出到 dist/）
powershell -ExecutionPolicy Bypass -File .\publish.ps1
```

> 配置与分档缓存仅保存在 `%AppData%\FolderHintOverlay\`，卸载时在右下角托盘退出后直接删除 exe 即可。

---

## 作者与致谢

<img align="right" src="./Assets/gemini-chan.png" width="160" alt="Gemini 4 by Antigravity" />

- **作者 / 维护**：Tomoya
- **GitHub 仓库**：[https://github.com/Tomoya-tutu/FolderLens](https://github.com/Tomoya-tutu/FolderLens)
- **联系 QQ**：`2219425196`
- **创建日期**：2026-12-13
- **当前版本**：`v1.0.0`（2026-12-13）
- **代码致谢**：✦ 代码来自伟大的 **Gemini 4 by Antigravity**
- **开源协议**：[MIT License](./LICENSE)

<br clear="right" />
