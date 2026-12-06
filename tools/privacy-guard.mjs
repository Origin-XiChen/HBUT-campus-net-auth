#!/usr/bin/env node
// 隐私守卫：确保被 git 跟踪的文本不含真实身份 / 设备信息。
//
// 只扫描 tracked 文件；config.json / cred.bin / state.json / 日志等本地运行时文件
// 由 .gitignore 拦住，不进入这里。失败信息只报文件、行号和类别，不回显原值，
// 避免 CI 日志二次泄露。
//
// 用法：node tools/privacy-guard.mjs
// 退出码 0 = 通过；1 = 发现问题；2 = 无法读取 git 索引。

import { spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

export const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "..");

// 只允许这些合成值；新增合法占位值时要同步这里
const MAC_ALLOW = new Set([
  "aabbccddee01",
  "aabbccddee02",
  "aabbccddeeff",
  "001122334455",
  "000000000000",
]);
const EMAIL_ALLOW_EXACT = new Set(["git@github.com"]);
const EMAIL_ALLOW_DOMAINS = [
  "test",
  "example.com",
  "example.org",
  "example.net",
  "users.noreply.github.com",
];
const TEN_DIGIT_ALLOW = new Set(["1234567890", "1577836800"]); // 示例账号 / 固定时间戳

const FORBIDDEN_NAMES = new Set([
  "config.json",
  "cred.bin",
  "state.json",
  "campusnet.log",
  "daemon.pid",
  "HANDOVER.md",
  "_build_local.bat",
  "_smoke_result.txt",
  "_audit_report.txt",
  "_ui_trace.log",
  "_final_check.py",
  "_restore_deploy.py",
]);
const FORBIDDEN_PREFIXES = [
  "probe/capture_",
  ".workbuddy/",
  "dist/",
  "build/",
  "build_assets/",
  ".webview2-cache/",
];
const FORBIDDEN_SUFFIXES = [".exe", ".bin", ".log", ".pid", ".pyc", ".spec"];

// 注意：不扫描 IPv4。校园门户 `portal_host` 与 `nasip` 属基础设施地址，允许公开
// （见 AGENTS.md §3.8 例外）；个人设备/主机地址由人工在 diff 里把关。
const RE_MAC = /\b(?:[0-9A-Fa-f]{2}[-:]){5}[0-9A-Fa-f]{2}\b/g;
const RE_EMAIL = /[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/g;
const RE_WIN_USER = /[A-Za-z]:[\\/]+Users[\\/]+[^\s"'<>]+/gi;
const RE_UNIX_HOME = /\/home\/[A-Za-z0-9._-]*[A-Za-z0-9][A-Za-z0-9._-]*/g;
const RE_PRIVATE_KEY = /BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY/g;
const RE_TOKEN = /(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})/g;
const RE_TEN_DIGITS = /\b\d{10}\b/g;
const RE_PHONE = /\b1[3-9]\d{9}\b/g;

function lineOf(text, pos) {
  let line = 1;
  for (let i = 0; i < pos; i++) if (text.charCodeAt(i) === 10) line++;
  return line;
}

/** 返回 [{category, line}]；值本身一律不返回，防止二次泄露。 */
export function scanText(text) {
  const found = [];
  const collect = (re, category, accept) => {
    re.lastIndex = 0;
    let m;
    while ((m = re.exec(text)) !== null) {
      if (accept && !accept(m[0])) continue;
      found.push({ category, line: lineOf(text, m.index) });
    }
  };

  collect(RE_MAC, "MAC", (v) => {
    const digits = v.replace(/[^0-9A-Fa-f]/g, "").toLowerCase();
    return !MAC_ALLOW.has(digits);
  });
  collect(RE_EMAIL, "email", (v) => {
    const value = v.toLowerCase();
    const domain = value.slice(value.lastIndexOf("@") + 1);
    if (EMAIL_ALLOW_EXACT.has(value)) return false;
    return !EMAIL_ALLOW_DOMAINS.some((d) => domain === d || domain.endsWith("." + d));
  });
  collect(RE_WIN_USER, "windows-user-path");
  collect(RE_UNIX_HOME, "unix-home-path");
  collect(RE_PRIVATE_KEY, "private-key");
  collect(RE_TOKEN, "token");
  collect(RE_TEN_DIGITS, "10-digit", (v) => !TEN_DIGIT_ALLOW.has(v));
  collect(RE_PHONE, "phone");

  return found;
}

function trackedFiles() {
  const r = spawnSync("git", ["-C", ROOT, "ls-files", "-z"], { encoding: "buffer" });
  if (r.status !== 0) {
    console.error("无法读取 git 索引（git ls-files 失败）");
    process.exit(2);
  }
  return r.stdout.toString("utf8").split("\0").filter(Boolean);
}

function readText(path) {
  let data;
  try {
    data = readFileSync(path);
  } catch {
    return null;
  }
  if (data.subarray(0, 8192).includes(0)) return null; // 二进制
  return data.toString("utf8");
}

function checkForbiddenPaths(files) {
  const bad = [];
  for (const name of files) {
    const base = name.split("/").pop();
    if (
      FORBIDDEN_NAMES.has(base) ||
      FORBIDDEN_PREFIXES.some((p) => name.startsWith(p)) ||
      FORBIDDEN_SUFFIXES.some((s) => name.endsWith(s))
    ) {
      bad.push(name);
    }
  }
  return bad;
}

export function scanRepo() {
  const files = trackedFiles();
  const violations = [];
  for (const name of files) {
    const text = readText(join(ROOT, name));
    if (text === null) continue;
    for (const hit of scanText(text)) {
      violations.push(`${name}:${hit.line} [${hit.category}]`);
    }
  }
  return { files, forbiddenPaths: checkForbiddenPaths(files), violations };
}

function main() {
  const { files, forbiddenPaths, violations } = scanRepo();

  if (forbiddenPaths.length > 0) {
    console.error("禁止提交的本地敏感/构建文件:\n  " + forbiddenPaths.join("\n  "));
    process.exit(1);
  }

  if (violations.length > 0) {
    const shown = violations.slice(0, 20);
    const extra = violations.length > 20 ? `\n... 另有 ${violations.length - 20} 处` : "";
    console.error("发现疑似个人信息（值已隐藏，请本地复核）:\n" + shown.join("\n") + extra);
    process.exit(1);
  }

  console.log(`隐私守卫通过：扫描 ${files.length} 个 tracked 文件，未发现真实身份/设备信息。`);
  process.exit(0);
}

if (process.argv[1] && resolve(process.argv[1]) === resolve(fileURLToPath(import.meta.url))) {
  main();
}
