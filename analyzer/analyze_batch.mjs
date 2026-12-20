// analyze_batch.mjs — ManiaMapAnalyser (LeoBlack) Mixed pipeline batch runner
// Usage: node analyze_batch.mjs <manifest.txt>   (one .osu path per line, UTF-8)
// Output (tab separated, UTF-8):
//   P\t<done>\t<total>                       progress
//   R\t<idx>\t<md5>\t<star>\t<pct>\t<b64actual>\t<b64category>\t<b64mode>\t<b64estDiff>\t<b64keyTypes>\t<b64dominantKey>
//   E\t<b64path>\t<b64message>
//   D\t<done>\t<total>                       finished
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import crypto from "node:crypto";
import { fileURLToPath, pathToFileURL } from "node:url";
import { isMainThread, parentPort, Worker } from "node:worker_threads";

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const b64 = (s) => Buffer.from(String(s ?? ""), "utf8").toString("base64");

const EST_OPTIONS = {
  speedRate: 1,
  odFlag: null,
  cvtFlag: null,
  withGraph: false,
  forceSunnyReferenceHo: true,
  forceSunnyWindow: true,
  enableAnalyzeLN: false,
  enableAlwaysShowLNDifficulty: false,
  display6kLevel: true,
  extendedEstimationRange: false,
  withPattern: true,
  withEtterna: true,
  withInterlude: true,
  etternaVersion: "0.72.3",
  companellaEtternaVersion: "0.74.0",
};

if (!isMainThread) {
  const imp = (rel) => import(pathToFileURL(path.join(__dirname, rel)).href);
  const { runAnalysisPipeline } = await imp("js/pipeline/runAnalysisPipeline.js");
  const { classifyCompanellaDifficulty } = await imp("js/estimator/companellaEstimator.js");
  const { applyCompanellaToMixedResult } = await imp("js/estimator/mixedEstimator.js");

  async function analyzeOne(p) {
    const buf = fs.readFileSync(p);
    const md5 = crypto.createHash("md5").update(buf).digest("hex");
    const rawText = buf.toString("utf8").replace(/^\uFEFF/, "");
    const r = await runAnalysisPipeline({ rawText, estimatorAlgorithm: "Mixed", options: { ...EST_OPTIONS } });
    const rw = r.rework || {};
    let estDiff = String(rw.estDiff ?? "");
    let numeric = rw.numericDifficulty ?? null;
    let numericHint = rw.numericDifficultyHint ?? null;
    let actual = String(r.actualEstimatorAlgorithm || "");
    const pendingCtx = rw.mixedCompanellaPlan || null;

    // 复刻 analysis.js：forceSunnyWindow 时用 SunnyWindow 的 LN 段替换 / 注入 Mixed 上下文
    const sw = r.sunnyWindow;
    if (sw && typeof sw.estDiff === "string") {
      const parts = sw.estDiff.split("||").map((s) => s.trim()).filter((s) => s.length > 0);
      const lnPart = parts[1];
      const allow = rw.unsupported !== true
        && actual !== "Proj7k"
        && (actual !== "XDC1" || Number(rw.lnRatio) >= 0.15 || EST_OPTIONS.enableAlwaysShowLNDifficulty === true);
      if (lnPart && allow) {
        const rc = estDiff.split("||").map((s) => s.trim()).filter((s) => s.length > 0)[0] || "";
        estDiff = rc + " || " + lnPart;
        if (pendingCtx) {
          pendingCtx.lnDifficulty = lnPart;
          pendingCtx.lnRatio = 4e65;
        }
      }
    }

    // 4K：Companella 后处理（analysis.js 1278-1345）
    if (Number(rw.columnCount) === 4 && pendingCtx != null) {
      let msdValues = null;
      if (r.companellaEttResult && r.companellaEttResult.values) msdValues = r.companellaEttResult.values;
      else if (r.ettResult && r.ettResult.values) msdValues = r.ettResult.values;
      if (msdValues) {
        try {
          const comp = await classifyCompanellaDifficulty({
            msdValues,
            interludeStar: r.interludeStar,
            sunnyStar: Number(rw.star),
          });
          const after = applyCompanellaToMixedResult({
            estDiff,
            numericDifficulty: numeric,
            numericDifficultyHint: numericHint,
            mixedCompanellaPlan: pendingCtx,
          }, comp);
          if (after && typeof after.estDiff === "string") {
            estDiff = after.estDiff;
            numeric = after.numericDifficulty;
            numericHint = after.numericDifficultyHint;
            if (after.companellaCapsule) actual = after.companellaCapsule;
          }
        } catch (e) {
          // Companella 失败 -> 回退 pipeline 的 Mixed 基线
        }
      }
    }

    const pat = r.patternReport || {};
    const lnRatio = Number(r.parsedSummary && r.parsedSummary.lnRatio) || 0;
    const pct = Math.round(lnRatio * 100);
    const star = Number(rw.star);
    // 全部键型（主分类 + 集群 Pattern + 各集群的 SpecificTypes 名称）——用于多选“同时包含”筛选
    const keySet = new Set();
    const addKey = (name) => {
      if (name == null) return;
      const s = String(name).trim();
      if (!s) return;
      keySet.add(s);
      const stripped = s.replace(/\s+(Tech|Hybrid)$/i, "").trim();
      if (stripped && stripped !== s) keySet.add(stripped);
    };
    const cat = String(pat.Category || "");
    addKey(cat);
    if (cat) for (const tok of cat.split("/")) addKey(tok);
    for (const c of (pat.Clusters || [])) {
      addKey(c && c.Pattern);
      for (const st of (c && c.SpecificTypes) || []) {
        if (Array.isArray(st) && Number(st[1]) > 0) addKey(st[0]);
      }
    }
    const keyTypes = [...keySet].sort((a, b) => a.localeCompare(b));
    // 主键型：复刻原版 debugUseAmount 的口径——按 Pattern 合并集群（时长 Amount 相加，
    // SpecificTypes 按 Amount 加权归一化），取时长占比最高的集群；若其占比最高的子键型
    // 超过 5% 则用该子键型，否则用该集群的核心 Pattern 名。键型筛选/显示只用这一个键型。
    const merged = (() => {
      const map = new Map();
      for (const c of (pat.Clusters || [])) {
        if (!c || !c.Pattern) continue;
        const key = c.Pattern;
        let m = map.get(key);
        if (!m) { m = { Pattern: key, Amount: 0, SpecificTypes: new Map() }; map.set(key, m); }
        const amt = Number(c.Amount) || 0;
        m.Amount += amt;
        for (const st of (c.SpecificTypes || [])) {
          if (!Array.isArray(st) || st.length < 2) continue;
          const name = String(st[0] ?? "").trim();
          const ratio = Number(st[1]) || 0;
          if (!name || !(ratio > 0)) continue;
          m.SpecificTypes.set(name, (m.SpecificTypes.get(name) || 0) + ratio * amt);
        }
      }
      return [...map.values()].map((item) => {
        const total = item.Amount > 0 ? item.Amount : 1;
        const specs = [...item.SpecificTypes.entries()]
          .map(([name, weighted]) => [name, weighted / total])
          .sort((a, b) => b[1] - a[1]);
        return { Pattern: item.Pattern, Amount: item.Amount, SpecificTypes: specs };
      }).sort((a, b) => b.Amount - a.Amount);
    })();
    const dominantKey = (() => {
      if (!merged.length) return "";
      const top = merged[0];
      const topSpec = top.SpecificTypes[0];
      if (topSpec && Number(topSpec[1]) > 0.05) return String(topSpec[0]);
      return String(top.Pattern);
    })();
    return {
      md5,
      star: Number.isFinite(star) ? star : 0,
      pct,
      actual,
      category: String(pat.Category || ""),
      modeTag: String(pat.ModeTag || ""),
      estDiff,
      keyTypes,
      dominantKey,
    };
  }

  parentPort.on("message", async (msg) => {
    if (!msg || msg.path == null) {
      process.exit(0);
      return;
    }
    try {
      const res = await analyzeOne(msg.path);
      parentPort.postMessage({ type: "result", idx: msg.idx, path: msg.path, ...res });
    } catch (err) {
      parentPort.postMessage({
        type: "error",
        idx: msg.idx,
        path: msg.path,
        message: String(err && err.message ? err.message : err),
      });
    }
  });
  parentPort.postMessage({ type: "ready" });
} else {
  const manifestPath = process.argv[2];
  if (!manifestPath) {
    process.stderr.write("usage: node analyze_batch.mjs <manifest>\n");
    process.exit(2);
  }
  const files = fs.readFileSync(manifestPath, "utf8")
    .split(/\r?\n/)
    .map((s) => s.trim())
    .filter((s) => s.length > 0);
  const total = files.length;
  const out = (line) => { process.stdout.write(line + "\n"); };
  if (total === 0) {
    out("D\t0\t0");
    process.exit(0);
  }
  const cpus = typeof os.availableParallelism === "function" ? os.availableParallelism() : os.cpus().length;
  const nWorkers = Math.max(1, Math.min(8, Math.min(total, cpus)));
  let cursor = 0;
  let done = 0;
  let exited = 0;
  let lastProg = 0;
  const emitProgress = (force) => {
    const now = Date.now();
    if (force || now - lastProg >= 200) {
      lastProg = now;
      out("P\t" + done + "\t" + total);
    }
  };
  const dispatch = (w) => {
    if (cursor < files.length) {
      const i = cursor++;
      w.postMessage({ path: files[i], idx: i });
    } else {
      w.postMessage({ path: null, idx: -1 });
    }
  };
  for (let wi = 0; wi < nWorkers; wi++) {
    const w = new Worker(__filename);
    let started = false;
    w.on("message", (msg) => {
      if (!msg) return;
      if (msg.type === "ready") {
        if (!started) {
          started = true;
          dispatch(w);
        }
        return;
      }
      if (msg.type === "result") {
        out("R\t" + msg.idx + "\t" + msg.md5 + "\t" + Number(msg.star).toFixed(8) + "\t" + msg.pct + "\t"
          + b64(msg.actual) + "\t" + b64(msg.category) + "\t" + b64(msg.modeTag) + "\t" + b64(msg.estDiff)
          + "\t" + b64((msg.keyTypes || []).join("|")) + "\t" + b64(msg.dominantKey));
      } else if (msg.type === "error") {
        out("E\t" + b64(msg.path) + "\t" + b64(msg.message || "unknown error"));
      }
      done++;
      emitProgress(false);
      dispatch(w);
    });
    w.on("error", (err) => {
      out("E\t" + b64("worker") + "\t" + b64(String(err && err.message ? err.message : err)));
    });
    w.on("exit", () => {
      exited++;
      if (exited >= nWorkers) {
        emitProgress(true);
        out("D\t" + done + "\t" + total);
      }
    });
  }
}
