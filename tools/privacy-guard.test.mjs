#!/usr/bin/env node
// 隐私守卫自身的测试：正则失效时必须红，而不是静默放行。
// 运行：node --test tools/privacy-guard.test.mjs

import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { join } from "node:path";

import { ROOT, scanText, scanRepo } from "./privacy-guard.mjs";

const categories = (text) => scanText(text).map((h) => h.category);

// 下面的样本都用拼接构造：文件本身不能被守卫误伤。

test("未登记的 MAC 会被记录", () => {
  const fake = ["11", "22", "33", "44", "55", "66"].join("-");
  assert.ok(categories(fake).includes("MAC"));
});

test("文档里的合成 MAC 通过", () => {
  assert.deepEqual(scanText("aa-bb-cc-dd-ee-01"), []);
});

test("Windows 用户目录会被记录", () => {
  const fake = "C:" + "\\Users\\" + "alice";
  assert.ok(categories(fake).includes("windows-user-path"));
});

test("Unix 家目录会被记录", () => {
  const fake = "/home/" + "alice";
  assert.ok(categories(fake).includes("unix-home-path"));
});

test("正则文档本身不误伤", () => {
  assert.deepEqual(scanText("/home/[^/ ]+"), []);
  assert.deepEqual(scanText("/home/..."), []);
});

test("GitHub token 会被记录", () => {
  const fake = "gh" + "p_" + "a".repeat(36);
  assert.ok(categories(fake).includes("token"));
});

test("未登记的 10 位数字会被记录", () => {
  const fake = String(1234567890 + 1);
  assert.ok(categories(fake).includes("10-digit"));
});

test("真实邮箱会被记录", () => {
  const fake = "alice@" + "corp" + "." + "com";
  assert.ok(categories(fake).includes("email"));
});

test("手机号会被记录", () => {
  const fake = "1" + "3" + "9" + "00000000";
  assert.ok(categories(fake).includes("phone"));
});

test("私钥头会被记录", () => {
  const fake = "BEGIN " + "RSA PRIVATE KEY";
  assert.ok(categories(fake).includes("private-key"));
});

test(".gitignore 仍然拦着敏感运行时文件", () => {
  const content = readFileSync(join(ROOT, ".gitignore"), "utf8");
  for (const entry of [
    "cred.bin", "config.json", "state.json", "*.log", "*.tmp",
    "*.lock", "dist/", "HANDOVER.md", "_build_local.bat", "probe/capture_*",
  ]) {
    assert.ok(content.includes(entry), `缺少忽略项: ${entry}`);
  }
});

test("config.example.json 用合成账号", () => {
  const data = JSON.parse(readFileSync(join(ROOT, "config.example.json"), "utf8"));
  assert.equal(data.username, "1234567890");
});

test("仓库当前状态是干净的", () => {
  const { files, forbiddenPaths, violations } = scanRepo();
  assert.deepEqual(forbiddenPaths, [], "禁止提交的文件: " + forbiddenPaths.join(", "));
  assert.deepEqual(violations.slice(0, 20), [], "疑似个人信息: " + violations.slice(0, 20).join("\n"));
  assert.ok(files.length > 20, "tracked 文件数异常偏少，检查 git 索引");
});
