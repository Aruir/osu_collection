# 第三方组件与许可

本仓库不提交第三方二进制/分析器源码，但发布的 `osu_filter_sync-win-x64.zip` 和运行时会用到下列组件。
请在使用/再分发时保留各自的版权与许可声明。

## LeoBlack ManiaMapAnalyser

- 项目：https://github.com/LeoBlackMT/osumania_map_analyser
- 许可：MIT License
- 版权：Copyright (c) 2026 Leo_Black

```
MIT License

Copyright (c) 2026 Leo_Black

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

`analyzer/js/` 内还包含（经 LeoBlack ManiaMapAnalyser 集成）：

- Sunny rework / Star-Rating-Rebirth（https://github.com/sunnyxxy/Star-Rating-Rebirth）
- Etterna / MinaCalc（https://github.com/etternagame/etterna，MIT；WASM 与加载器）
- Interlude（https://github.com/YAVSRG/YAVSRG）
- Companella（https://github.com/Leinadix/companella）
- XDC1（https://github.com/TheBagelOfMan/xdc1，MIT）
- simfile-parser（https://github.com/noahm/simfile-parser，MIT，声明见 `js/parser/vendor/simfile-parser/NOTICE.md`）
- onnxruntime（https://github.com/microsoft/onnxruntime，MIT，含 `node_modules/onnxruntime-common`）

这些组件的许可与版权归各自作者所有。本项目未修改 `analyzer/js/` 的任何源码；源码仓库不包含它们，发布包按原样附带。

## Lib.Harmony

- 项目：https://github.com/pardeike/Harmony
- 许可：MIT License
- 版权：Copyright (c) 2017 Andreas Pardeike
- 用途：`hook/osu_coll_hook.dll` 通过 Harmony 对 osu! stable 进行运行时补丁（仅用于本软件的游戏内实时筛选 / 当前选中谱面 / 游玩状态检测功能）。

发布包内的 `0Harmony.dll` 为该 MIT 许可下的二进制；请保留其许可声明。

## 外部运行依赖

- **osu! stable**：https://osu.ppy.sh/ （本软件仅读取其目录与进程，不包含其代码）
- **Node.js**：分析功能需要（MIT 等许可）。Release 包内附带便携版 `node\node.exe`（许可文本见 `node\LICENSE.txt`），源码仓库不含该二进制。
- **tosu**：https://github.com/tosuapp/tosu （游戏内搜索面板以 tosu 插件形式运行；未分发也未修改 tosu）
- **ffmpeg**：倍速功能需要（按其构建可选 LGPL/GPL 许可；本项目仅通过命令行调用，未分发二进制）。
