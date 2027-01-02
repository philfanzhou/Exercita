'use strict';

// 在分片测试结束后记录运行来源和报告校验和。
// 门禁任务用 meta.json 拒绝旧提交、旧工作流运行或被篡改的报告。

const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');

function fail(message) {
  console.error(`记录测试运行失败：${message}`);
  process.exit(1);
}

function parseArgs(argv) {
  const args = { shard: null, dir: null, reports: [], discoveries: [], assemblies: [] };
  for (let i = 0; i < argv.length; i++) {
    const key = argv[i];
    const value = argv[i + 1];
    if (key === '--shard') { args.shard = value; i++; }
    else if (key === '--dir') { args.dir = value; i++; }
    else if (key === '--report') { args.reports.push(value); i++; }
    else if (key === '--discovery') { args.discoveries.push(value); i++; }
    else if (key === '--assembly') { args.assemblies.push(value); i++; }
    else fail(`未知参数: ${key}`);
  }
  if (!args.shard || !args.dir) fail('必须提供 --shard 与 --dir');
  return args;
}

function sha256(data) {
  return crypto.createHash('sha256').update(data).digest('hex');
}

function recordFile(directory, name, label) {
  if (path.basename(name) !== name || name === '.' || name === '..') fail(`${label} 文件名无效: ${name}`);
  const file = path.join(directory, name);
  let data;
  try { data = fs.readFileSync(file); }
  catch (error) { fail(`无法读取${label} ${name}: ${error.message}`); }
  return { name, sha256: sha256(data), bytes: data.length };
}

function main() {
  const args = parseArgs(process.argv.slice(2));
  const commit = process.env.GITHUB_SHA || '';
  const runId = process.env.GITHUB_RUN_ID || '';
  const runAttempt = process.env.GITHUB_RUN_ATTEMPT || '';
  if (!commit) fail('缺少 GITHUB_SHA');
  if (!runId) fail('缺少 GITHUB_RUN_ID');
  fs.mkdirSync(args.dir, { recursive: true });
  const files = [];
  for (const report of args.reports) files.push(recordFile(args.dir, report, '测试报告'));
  for (const discovery of args.discoveries) files.push(recordFile(args.dir, discovery, '测试发现文件'));
  if (files.length === 0) fail('至少提供一个 --report 或 --discovery');
  const assemblies = [];
  for (const assemblyPath of args.assemblies) {
    const name = path.basename(assemblyPath, '.dll');
    let data;
    try { data = fs.readFileSync(assemblyPath); }
    catch (error) { fail(`无法读取测试程序集 ${assemblyPath}: ${error.message}`); }
    assemblies.push({ name, path: assemblyPath.replace(/\\/g, '/'), sha256: sha256(data) });
  }
  if (assemblies.length === 0) fail('至少提供一个 --assembly');
  const meta = {
    schemaVersion: 1,
    shard: args.shard,
    commit,
    runId,
    runAttempt,
    generatedAt: new Date().toISOString(),
    files,
    assemblies,
  };
  fs.writeFileSync(path.join(args.dir, 'meta.json'), JSON.stringify(meta, null, 2) + '\n');
  console.log(`已记录分片 ${args.shard} 的测试运行元数据：${files.length} 个文件，${assemblies.length} 个测试程序集，提交 ${commit}，运行 ${runId}。`);
}

main();
