# analyzer — 分析器桥接

这个目录只包含本项目自己的桥接脚本 `analyze_batch.mjs`（以及 `package.json` / `package-lock.json`），
**不包含**分析器本体源码：

- `js/`（约 15 MB）：来自 [LeoBlackMT/osumania_map_analyser](https://github.com/LeoBlackMT/osumania_map_analyser)
  （MIT License，Copyright (c) 2026 Leo_Black）的 v3.0.0 发行包 `ManiaMapAnalyser-by-Leo_Black-v3.0.0-with-shell` 里的 `js` 文件夹。
- `node_modules/`：运行 `npm install` 生成，本脚本只额外依赖 `onnxruntime-common`。

## 让分析功能可用

1. 安装 Node.js（需要 PATH 中有 `node`；开发测试时用的是 v26，较新的 v20+ 应该都可以）。
2. 从 LeoBlack 的发行包取得 `js` 文件夹，复制到本目录，形成 `analyzer\js\`（里面能看到 `pipeline`、`estimator`、`patterns`、`rework`、`ett`、`interlude`、`parser` 等子目录）。
3. 在本目录执行：

   ```powershell
   npm install
   ```

   这会安装 `onnxruntime-common`（Companella 用到的依赖）。
4. 把整个 `analyzer` 文件夹放在 `osu_filter_sync.exe` 同目录即可。

缺少 `js` 或 `node_modules` 时，程序的扫描、LN 占比、筛选、收藏夹、转化、缓存同步/重建功能仍可正常使用，
只有「分析当前列表（Mixed）」会弹出缺少分析器的提示。

## 关于许可

上游分析器按 MIT 许可分发，请在使用/再分发时保留其版权与许可声明；其内部还包含 Sunny rework（Star-Rating-Rebirth）、
Etterna、Interlude、Companella 等组件的代码，请同时遵守各自上游项目的许可。

`analyze_batch.mjs` 的职责：接收一个清单文件（每行一个 .osu 路径），在多个 worker 线程里调用
LeoBlack 分析器的 `runAnalysisPipeline`（Mixed 算法 + Companella 后处理），解析结果后按行输出给 C#
主程序（包含 Sunny 星数、主键型、常规难度、LN 难度、完整键型标签等）。该文件随本项目 MIT 许可发布。
