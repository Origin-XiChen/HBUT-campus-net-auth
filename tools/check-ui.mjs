#!/usr/bin/env node
// C# 前端（csharp/ui/index.html）静态校验：语法、标签配对、id 唯一性与引用完整性。
//
// 检查项：
//   1. 提取所有 <script> 块，交给 `node --check` 验语法；
//   2. HTML 标签配对（先剥注释与 script/style 内容，否则 `<!--` 会被当成标签名）；
//   3. id 唯一性；
//   4. JS 里 $('#x') / getElementById('x') / querySelector('#x') 引用的 id 是否真实存在。
//      这条最值钱：拼错 id 在浏览器里是静默失效，不报错、也不容易发现。
//
// 用法：node tools/check-ui.mjs [--file <html>]
// 退出码 0 = 全部通过。

import { spawnSync } from "node:child_process";
import { existsSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { readFileSync } from "node:fs";

const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const VOID = new Set([
  "area", "base", "br", "col", "embed", "hr", "img", "input", "link",
  "meta", "param", "source", "track", "wbr", "!doctype",
]);

function fail(msg) {
  console.error("FAIL " + msg);
  process.exit(1);
}

const argv = process.argv.slice(2);
const fileArg = argv.indexOf("--file");
const target = fileArg >= 0 && argv[fileArg + 1]
  ? resolve(argv[fileArg + 1])
  : join(ROOT, "csharp", "ui", "index.html");
if (!existsSync(target)) fail("找不到前端文件: " + target);

const html = readFileSync(target, "utf8");
const fails = [];

// ---- 1. 提取 script 块 ----
const scripts = [...html.matchAll(/<script[^>]*>([\s\S]*?)<\/script>/gi)].map((m) => m[1]);
if (scripts.length === 0) fail("未找到 <script> 块");
const js = scripts.join("\n;\n");
console.log(`提取 script 块 ${scripts.length} 个，共 ${js.length} 字符`);

// ---- 2. 标签配对 ----
function checkTags(src) {
  let scan = src.replace(/<!--[\s\S]*?-->/g, "");
  scan = scan.replace(/<script\b[\s\S]*?<\/script>/gi, "");
  scan = scan.replace(/<style\b[\s\S]*?<\/style>/gi, "");
  const stack = [];
  const bad = [];
  const re = /<(\/?)([a-zA-Z][\w-]*)([^>]*?)(\/?)>/g;
  let m;
  while ((m = re.exec(scan)) !== null) {
    const closing = m[1] === "/";
    const name = m[2].toLowerCase();
    const selfClose = m[4] === "/";
    if (VOID.has(name) || selfClose) continue;
    if (!closing) {
      stack.push({ name, pos: m.index });
    } else if (stack.length === 0) {
      bad.push(`多余的闭合 </${name}> @${m.index}`);
    } else if (stack[stack.length - 1].name !== name) {
      bad.push(`配对错误：期望 </${stack[stack.length - 1].name}>，实际 </${name}> @${m.index}`);
      stack.pop();
    } else {
      stack.pop();
    }
  }
  for (const item of stack) bad.push(`未闭合 <${item.name}> @${item.pos}`);
  return bad;
}

// ---- 3/4. id 唯一性与引用 ----
function checkIds(src, script) {
  const ids = [...src.matchAll(/\bid\s*=\s*"([^"]+)"/g)].map((m) => m[1]);
  const seen = new Set();
  const dupe = new Set();
  for (const id of ids) {
    if (seen.has(id)) dupe.add(id);
    seen.add(id);
  }
  const refs = new Set();
  for (const m of script.matchAll(/\$\(\s*['"]#([\w-]+)['"]\s*\)/g)) refs.add(m[1]);
  for (const m of script.matchAll(/getElementById\(\s*['"]([\w-]+)['"]\s*\)/g)) refs.add(m[1]);
  for (const m of script.matchAll(/querySelector(?:All)?\(\s*['"]#([\w-]+)['"]\s*\)/g)) refs.add(m[1]);
  const missing = [...refs].filter((id) => !seen.has(id)).sort();
  return { count: ids.length, dupe: [...dupe].sort(), missing };
}

const badTags = checkTags(html);
console.log("标签配对: " + (badTags.length === 0 ? "OK" : "FAIL"));
for (const b of badTags.slice(0, 12)) console.log("   " + b);
fails.push(...badTags);

const { count, dupe, missing } = checkIds(html, js);
console.log(`id 唯一性: 共 ${count} 个，重复 ${dupe.length ? dupe.join(", ") : "无"}`);
console.log(`JS 引用 id: 缺失 ${missing.length ? missing.join(", ") : "无"}`);
if (dupe.length) fails.push("重复 id: " + dupe.join(", "));
if (missing.length) fails.push("JS 引用了不存在的 id: " + missing.join(", "));

// ---- node --check ----
const dir = mkdtempSync(join(tmpdir(), "cna-ui-"));
const tmp = join(dir, "ui.js");
try {
  writeFileSync(tmp, js, "utf8");
  const r = spawnSync(process.execPath, ["--check", tmp], { encoding: "utf8" });
  const ok = r.status === 0;
  console.log("node --check: " + (ok ? "OK" : "FAIL"));
  if (!ok) {
    console.log("   " + (r.stderr || "").trim().slice(0, 800));
    fails.push("node --check 失败");
  }
} finally {
  rmSync(dir, { recursive: true, force: true });
}

console.log("\n结论: " + (fails.length === 0 ? "全部通过" : `发现 ${fails.length} 个问题`));
process.exit(fails.length === 0 ? 0 : 1);
