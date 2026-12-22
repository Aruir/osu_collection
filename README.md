# osu_filter_sync — osu!mania 实时筛谱 / 倍速 / 转化 → 收藏夹

![osu_filter_sync 图标](app_icon_preview.png)

> 仓库名沿用 **osu_collection**（本软件此前叫 osu_collection，现由 `osu_filter_sync` 完全取代）。

一个 Windows 桌面小工具（C# WinForms，中文界面，深色主题），专注 **osu!mania**：

- 扫描 osu! 的 `Songs` 目录；计算每个难度的 **LN 占比**（(长条+滑条)/总物件数，四舍五入到 1%）、长条/滑条/物件数、BPM/长度等；
- 接入 LeoBlack ManiaMapAnalyser（Mixed 算法）：显示 **Sunny 星数**、**主键型**、**常规难度 / LN 难度**；
- 分析结果按谱面 MD5 缓存（与标题语言无关，中文/日文标题同样可分析）；底部统计行显示当前列表的「已分析 X / 未分析 Y」；
- 多条件叠加筛选：名称/字段搜索、LN 占比区间、Sunny 星数区间、**键数（1K–10K 单选）**、主键型（多选 OR）、常规难度区间/搜索、LN 难度区间/搜索、仅看已分析；
- **键数联动**：选中键数后常规/LN 难度下拉只列出该键数的难度（无前缀）；未选时列出全部难度并带 `(4k)`/`(7k)` 前缀、按难度由易到难排序；选带前缀难度会只显示其对应键数的谱面（不改键数下拉），之后选择不对应的键数会弹框提醒且不生效；主界面与简化界面均有 **「清空条件」** 一键重置按钮；难度下拉列表中被截断的项悬停可看完整名称；
- 搜索框支持 osu! 风格字段检索：`artist creator title difficulty ar cs od hp keys stars bpm length mode`（`= != > < >= <=`、空格 AND、逗号 OR、引号）；
- **游戏内实时筛选**：通过 hook 注入 osu! stable，选歌列表只显示命中的谱面，改条件后约 1 秒自动刷新（退出/取消勾选即恢复，不修改 osu! 目录文件）；
- **当前选中谱面**实时显示 + **转化当前谱面** / **倍速当前谱面**（在「转化当前谱面」旁，简化模式同样显示）；
- **转化谱面…**（顶行）与 **倍速谱面…**（紧随「转化谱面…」右侧）：对列表中已勾选的谱面批量转化 / 批量倍速；新谱面自动加入列表并分析（立即生效，不需要等完成弹窗点确定），游戏内按 F5 刷新即可看到；
- **转化谱面…**：长条→note（` ln_deleted`）/ note→长条（`noodle_…`；分度、自定义间隔、最低长度、休息段、OD/HP 覆盖）；note → 长条对话框的 timing 表支持**按 BPM 段分别设置分度或自定义毫秒**（如 `_seg1=1-8`、`_seg3=gap40ms`），默认沿用下方全局设置；
- **倍速当前谱面 / 倍速谱面…**：Rate 0.50–2.00（步长 0.01），可直接填目标 BPM 自动换算倍速；ffmpeg 生成变速音频，timing/hitobject 缩放；后缀形如 ` 1.25x (188bpm)`，可带 `HPx ODx`；可选 **随倍速升降调（类似 osu! Nightcore）**：加速升调/降速降调，后缀加 ` NC`/` DC`、音频名加 `_nc`/`_dc`，不勾选则保持原音高；
- **曲包打包…**（顶行）：把已勾选的谱面打成一个新曲包文件夹（`Songs\<曲包名>`）：复制并重命名音频与 .osu、统一 Title/Artist/Creator/Tags、难度名可逐个修改，另生成 `delete.mp3`（最长歌曲+5 秒）与 `delete.osu`（末尾一个 note）；
- **合成段位…**（顶行）：把已勾选（≥2 个，可调整顺序）的谱面按顺序拼成一个段位（`Songs\<曲名>`，新音频 + 新 .osu）；相邻两首之间可设休息段（默认 5 秒/自定义休息音频），自动补 SV 绿线并平移 timing/物件；**统一 BPM 为可选项（默认不勾选，保持各谱面原速）；勾选后可设目标 BPM 与多段处理方式：严格统一/每段分别变速（默认）、等比缩放/按第一段 BPM、只改标注/后续段写统一 BPM；默认 SV=该段最高 BPM÷该段 BPM**；**渐入 / 渐出：各自设置时长（秒）与起始/结束音量 %（0=静音、100=不衰减），先分别作用于每个谱面音频（不含休息音频）再拼接**；列表中文字被截断时鼠标悬停可看完整名称；
- **收藏夹**：勾选/全选/清空已选后一键写入 osu! 收藏夹（`collection.db`，备份+校验，需退出 osu!）；「同步到游戏收藏夹」与「自动同步」位于收藏夹名输入框右侧；支持自动同步；
- **界面缩放**：10%–200%，≤50% 进入紧凑布局；**简化** 一键小窗、**置顶**、**游玩时隐藏**；
- 深色主题（参考 osu! 风格配色），自绘按钮/复选框/列表/进度条与统一深色标题栏。

## 下载与运行

- 到 [Releases](https://github.com/FuRoRan/osu_collection/releases/latest) 下载 `osu_filter_sync-win-x64.zip`，解压后运行 `osu_filter_sync.exe`（免安装）。
- 完整功能与操作步骤见 [README.txt](README.txt)（窗口版说明）以及下方的截图。
- 实时筛选 hook 适配本机 2026-12 版 osu! stable；**游戏更新后 hook 可能失效**（失效时仍可用收藏夹方式）。

### 截图

| 主界面（深色主题） | 转化谱面对话框 |
| --- | --- |
| ![主界面](docs/screenshots/main.png) | ![转化对话框](docs/screenshots/convert-dialog.png) |

| 简化模式 | 倍速谱面对话框 |
| --- | --- |
| ![简化模式](docs/screenshots/simple.png) | ![倍速对话框](docs/screenshots/speed-dialog.png) |

## 运行环境与依赖

- Windows，.NET Framework 4.5 以上（exe 自带，无需安装）。
- osu! stable（实时筛选/当前选中谱面按 2026-12 的混淆程序集适配；不支持 lazer）。
- 星数/键型/估算难度需要 **Node.js** 且同目录有 `analyzer\js\`（见下）与 `0Harmony.dll` 等 hook 文件（Release 包已附带便携 `node\node.exe`）。
- 倍速功能与段位合成需要 **ffmpeg**（PATH 或环境变量 `FFMPEG_PATH`）。

### 分析器依赖（`analyzer/js/`）

本仓库不含第三方分析器本体。获取方式：

1. 从 [LeoBlackMT/osumania_map_analyser](https://github.com/LeoBlackMT/osumania_map_analyser) 的 v3.0.0 发行包 `ManiaMapAnalyser-by-Leo_Black-v3.0.0-with-shell` 中复制 `js` 文件夹到 `analyzer\js\`；
2. 在 `analyzer` 目录执行 `npm install`（安装 `onnxruntime-common`）。

详见 [analyzer/README.md](analyzer/README.md)。缺少分析器时扫描、筛选、收藏夹、转化、倍速、同步仍可用，只是不能按星数/键型/难度筛选。

## 从源码构建

需要 Windows 自带的 .NET Framework 4.x C# 编译器（Win10/11 默认路径
`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`，无需安装 Visual Studio 或 .NET SDK）以及 PowerShell 5.1+：

```powershell
git clone https://github.com/FuRoRan/osu_collection.git
cd osu_collection
.\build.ps1            # 编译出 osu_filter_sync.exe
.\build.ps1 -Release   # 额外打包 dist\osu_filter_sync-win-x64.zip
```

> 注意：`build.ps1` 需保存为 **UTF-8 with BOM**（PowerShell 5.1 对无 BOM 的 UTF-8 中文字符串解析会出错）。

### hook（游戏内实时筛选）构建

`hook\inject.exe`（注入器，x86）与 `hook\osu_coll_hook.dll`（Harmony 补丁 DLL，net452/x86）的源码都在仓库中：

```powershell
# 1) 构建 hook DLL（需要 .NET SDK 与 Lib.Harmony 2.3.1.1 / .NET Framework 4.5.2 目标包）
dotnet build hook\oscoll_hook\osu_coll_hook.csproj -c Release
copy hook\oscoll_hook\bin\Release\net452\osu_coll_hook.dll hook\osu_coll_hook.dll
# 2) 构建注入器
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /platform:x86 /optimize+ /out:hook\inject.exe hook\inject.cs
# 3) 把 Lib.Harmony 包里的 0Harmony.dll 放到 hook\ 目录（NuGet 包 Lib.Harmony 2.3.1.1）
```

hook 细节见 [hook/README.md](hook/README.md)。用 `build.ps1 -Release` 打包时，`hook\` 里的 `inject.exe`、`osu_coll_hook.dll`、`0Harmony.dll` 会一并放进发布包。

## 仓库结构

```
Program.cs / Convert.cs / Speed.cs / Theme.cs   C# WinForms 源码（单文件编译）
build.ps1                                       csc 编译 + -Release 打包
app.ico / app.manifest / *.exe.config           图标、DPI 清单、长路径配置
analyzer/analyze_batch.mjs                       Node 分析桥接（需另放 js/ 与 npm install）
hook/oscoll_hook/                                Harmony 补丁源码
hook/inject.cs                                   注入器源码
README.txt / README.md                          说明
LICENSE / THIRD_PARTY_LICENSES.md               许可
```

## 许可

- 本项目以 MIT License 发布，见 [LICENSE](LICENSE)。
- 第三方组件（LeoBlack ManiaMapAnalyser、Lib.Harmony、Node.js、ffmpeg 等）的许可与声明见 [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md)。
