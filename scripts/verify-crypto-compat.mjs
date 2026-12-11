import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createCipheriv } from 'node:crypto';
import { mkdirSync, readFileSync, statSync } from 'node:fs';
import os from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';

const root = fileURLToPath(new URL('../', import.meta.url));
const refPath = process.argv[2] ?? process.env.HENU_REFERENCE_CRYPTO;
const temp = process.env.TEMP || process.env.TMP || os.tmpdir();
const dotnetHome = process.env.DOTNET_CLI_HOME || join(temp, 'henu-seat-turbo', 'dotnet-home');
const env = {
  ...process.env,
  DOTNET_CLI_HOME: dotnetHome,
  NUGET_PACKAGES: process.env.NUGET_PACKAGES || join(dotnetHome, 'nuget-packages'),
  TEMP: temp,
  TMP: process.env.TMP || temp,
  DOTNET_CLI_TELEMETRY_OPTOUT: '1',
  DOTNET_NOLOGO: '1',
};
for (const directory of new Set([env.DOTNET_CLI_HOME, env.NUGET_PACKAGES, env.TEMP, env.TMP])) {
  mkdirSync(directory, { recursive: true });
}

const build = spawnSync('dotnet', ['build', 'src/HenuSeatTurbo', '--nologo', '-v', 'q'], {
  cwd: root,
  env,
  encoding: 'utf8',
  windowsHide: true,
  timeout: 120_000,
});
if (build.error || build.status !== 0) {
  throw new Error(build.error?.message ?? (build.stderr.trim() || build.stdout.trim() || '加密检查编译失败。'));
}

function runCSharp(input) {
  const result = spawnSync('dotnet', ['src/HenuSeatTurbo/bin/Debug/net8.0/HenuSeatTurbo.dll', '--crypto-check'], {
    cwd: root,
    env,
    input: JSON.stringify(input),
    encoding: 'utf8',
    windowsHide: true,
    timeout: 60_000,
  });
  if (result.error || result.status !== 0) {
    throw new Error(result.error?.message ?? (result.stderr.trim() || result.stdout.trim() || '加密检查运行失败。'));
  }
  return result.stdout.trim();
}

const payload = {
  seat_id: '座位-09',
  segment: '',
  day: '2026-10-20',
  start_time: '08:00',
  end_time: '23:00',
};
const jsonPlaintext = JSON.stringify(payload);
const v4Dates = ['2026-10-19T15:59:59.999Z', '2026-10-19T16:00:00.000Z'];
for (const now of v4Dates) {
  const beijing = new Date(new Date(now).getTime() + 8 * 60 * 60 * 1000);
  const date = beijing.toISOString().slice(0, 10).replaceAll('-', '');
  const key = date + [...date].reverse().join('');
  const cipher = createCipheriv('aes-128-cbc', Buffer.from(key), Buffer.from('ZZWBKJ_ZHIHUAWEI'));
  const expected = Buffer.concat([cipher.update(jsonPlaintext, 'utf8'), cipher.final()]).toString('base64');
  assert.equal(runCSharp({ mode: 'v4', jsonPlaintext, now }), expected, 'V4 加密结果不一致');
}
console.log('V4：北京时间跨天前后 2 组加密结果逐字符一致（100%）。');

if (!refPath) {
  console.log('CAS：跳过外部实现对照。可传入 cache-encrypt.js 的路径，或设置 HENU_REFERENCE_CRYPTO。');
} else if (!statSync(refPath, { throwIfNoEntry: false })?.isFile()) {
  console.log(`CAS：找不到可用的外部参考文件，已跳过对照（${refPath}）。`);
} else {
  const source = readFileSync(refPath, 'utf8');
  const context = vm.createContext(Object.create(null), { codeGeneration: { strings: false, wasm: false } });
  vm.runInContext(source, context, { filename: refPath, timeout: 1_000 });
  const alphabet = context.$aes_chars;
  const casCases = [
    { password: '测试Pass!', salt: ' 0123456789abcdef ', fixedPrefix64: 'A'.repeat(64), fixedIv16: '2'.repeat(16) },
    { password: 'demo-🔐-P@ss', salt: 'FEDCBA9876543210',
      fixedPrefix64: alphabet.repeat(2).slice(0, 64), fixedIv16: alphabet.slice(-16) },
  ];
  for (const part of casCases) {
    context.testInput = part;
    const expected = vm.runInContext(
      'randomString = n => n === 64 ? testInput.fixedPrefix64 : testInput.fixedIv16;' +
      'encryptPassword(testInput.password, testInput.salt);', context, { timeout: 1_000 });
    assert.equal(runCSharp({ mode: 'cas', ...part }), expected, 'CAS 加密结果不一致');
  }
  console.log('CAS：对照原版 cache-encrypt.js，2 组加密结果逐字符一致（100%）。');
}
