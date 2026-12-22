# hook — osu! stable 实时筛选 / 当前选中 / 游玩状态补丁

> 仅用于 osu!mania 谱面筛选相关功能；适配 2026-12 版 osu! stable 程序集。**游戏更新后混淆方法名会变化，hook 可能失效**（此时请用收藏夹方式）。

本目录源码：

- `oscoll_hook/Hook.cs`、`oscoll_hook/Cursor.cs`、`oscoll_hook/osu_coll_hook.csproj`：Harmony 补丁 DLL（.NET Framework 4.5.2，x86）源码，包引用 `Lib.Harmony 2.3.1.1`。
- `inject.cs`：x86 注入器（`ExecuteInDefaultAppDomain` 调用托管初始化入口）。

运行需要与 `osu_filter_sync.exe` 同目录的 `hook\` 包含三个文件：`inject.exe`、`osu_coll_hook.dll`、`0Harmony.dll`（Release 包已附带；仓库不提交二进制）。

## Hook 做了什么

注入 osu! 进程后：

1. **实时筛选**：拦截 `SongSelection` 的搜索匹配方法，只保留 `game_filter.txt` 中列出的谱面（`enabled=1`、`md5=` 行、末行 `#end` 作为完整写入标记；`enabled=0` 则全部显示）。
2. **搜索词注入**：在选歌界面的搜索框里注入 `osu_filter_sync <用户搜索词>` 哨兵前缀，使原版列表刷新机制触发。
3. **当前选中谱面**：hook `SongSelection` 选中事件，把当前选中谱面 MD5 写入 `selected.txt`（供软件显示 /「转化当前谱面」/「倍速当前谱面」）。
4. **游玩状态**：读取 `OsuModes` 当前模式，把 `playing=1/0` 写入 `game_state.txt`（供「游玩时隐藏」）。
5. **游戏光标**：识别 osu! 自己的光标坐标，写入共享内存 `Local\osu_filter_sync_cursor`，供游戏内搜索面板对齐鼠标（开了 Raw Input 或改了灵敏度时，它和 Windows 光标不在同一位置）。不写死混淆名，按引用次数和移动规律识别，过程见 `hook_log.txt` 里 `cursor:` 开头的行。只读。
6. 其它：`refreshMethod` 刷新拦截、`LoadFilter` 容错（文件正被写入时忽略，稍后重试）等。

日志与状态文件（`hook_log.txt`、`game_state.txt`、`selected.txt`）位于 `osu_filter_sync.exe` 同目录（注入参数传入的 `game_filter.txt` 所在目录）。

## 构建

```powershell
# 需 .NET SDK（net452 目标；本机使用 10.0.405 SDK + .NET Framework 4.5.2 参考程序集）与 NuGet 还原 Lib.Harmony 2.3.1.1
dotnet build oscoll_hook\osu_coll_hook.csproj -c Release
copy oscoll_hook\bin\Release\net452\osu_coll_hook.dll ..\osu_coll_hook.dll
# 0Harmony.dll 取自上一步 NuGet 还原目录（或 NuGet 包 lib/net452/0Harmony.dll）
```

注入器（x86）：

```powershell
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /platform:x86 /optimize+ /out:inject.exe inject.cs
```

然后把 `inject.exe`、`osu_coll_hook.dll`、`0Harmony.dll` 放到 `hook\` 目录即可（`build.ps1 -Release` 会打包它们）。

## 调用方式

软件以如下方式调用注入器（`GameHook.Inject`）：

```
inject.exe <osu!.exe 的进程 PID> "<完整路径>\hook\osu_coll_hook.dll" OsuCollHook Initialize "<完整路径>\game_filter.txt" <pid>
```

**注意**：若注入与 osu! 更新不兼容的版本导致 osu! 异常，请重启 osu! 并删除软件目录的 `hook_log.txt` 反馈日志内容。

## 已知限制

- 仅支持 osu! stable 2026-12 版（不支持 lazer）。
- 独占全屏（Fullscreen）下 Windows 的置顶窗口无法覆盖 osu!，请用 Borderless 或窗口模式。
- 修改筛选条件时软件已改为异步写 `game_filter.txt`；如仍遇到软件无响应请查看软件目录 `error.log` 与 `hook_log.txt`。
