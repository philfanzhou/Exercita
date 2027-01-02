'use strict';

// 校验 CI 各分片的测试报告是否完整、真实且相互一致。
// 预期测试集合来自测试框架的独立发现结果（--list-tests）与清单中的必需测试，
// 不根据被测报告反推，避免报告缺失、重复、跳过或旧产物被当作成功。

const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');

function parseArgs(argv) {
  const args = { manifest: null, reportsDir: null, expectedCommit: null, expectedRunId: null };
  for (let i = 0; i < argv.length; i++) {
    const key = argv[i];
    const value = argv[i + 1];
    if (key === '--manifest') { args.manifest = value; i++; }
    else if (key === '--reports-dir') { args.reportsDir = value; i++; }
    else if (key === '--expected-commit') { args.expectedCommit = value; i++; }
    else if (key === '--expected-run-id') { args.expectedRunId = value; i++; }
    else throw new Error(`未知参数: ${key}`);
  }
  if (!args.manifest || !args.reportsDir || !args.expectedCommit) {
    throw new Error('用法: node tests/ci/verify-test-reports.cjs --manifest <file> --reports-dir <dir> --expected-commit <sha> [--expected-run-id <id>]');
  }
  return args;
}

function sha256(data) {
  return crypto.createHash('sha256').update(data).digest('hex');
}

function isSha256(value) {
  return typeof value === 'string' && /^[0-9a-f]{64}$/i.test(value);
}

function isSafeName(value) {
  return typeof value === 'string' && value.length > 0 && path.basename(value) === value && value !== '.' && value !== '..';
}

function decodeXml(value) {
  return value.replace(/&(#x[0-9a-fA-F]+|#\d+|quot|apos|lt|gt|amp);/g, (match, entity) => {
    if (entity === 'quot') return '"';
    if (entity === 'apos') return "'";
    if (entity === 'lt') return '<';
    if (entity === 'gt') return '>';
    if (entity === 'amp') return '&';
    if (entity.startsWith('#x')) return String.fromCodePoint(parseInt(entity.slice(2), 16));
    return String.fromCodePoint(parseInt(entity.slice(1), 10));
  });
}

function attributes(tag) {
  const result = {};
  const re = /([A-Za-z_][\w:.-]*)\s*=\s*"([^"]*)"/g;
  let match;
  while ((match = re.exec(tag))) result[match[1]] = decodeXml(match[2]);
  return result;
}

function parseTrx(text) {
  if (typeof text !== 'string' || text.trim().length === 0) return { error: '报告为空文件' };
  const trimmed = text.trim();
  if (!trimmed.startsWith('<?xml') && !trimmed.startsWith('<TestRun')) return { error: '不是 TRX XML 报告' };
  if (!/<TestRun\b/.test(trimmed) || !/<\/TestRun>\s*$/.test(trimmed)) return { error: 'TRX 报告被截断或缺少结束标记' };
  if (!/<Results\b/.test(trimmed) || !(/<\/Results>/.test(trimmed) || /<Results\b[^>]*\/>/.test(trimmed))) {
    return { error: 'TRX 报告缺少完整的 Results 节点' };
  }
  const countersTag = trimmed.match(/<Counters\b[^>]*\/?>/);
  if (!countersTag) return { error: 'TRX 报告缺少 Counters 计数器' };
  const counters = attributes(countersTag[0]);
  const numeric = ['total', 'executed', 'passed', 'failed', 'error', 'timeout', 'aborted', 'inconclusive'];
  for (const key of numeric) {
    if (!/^\d+$/.test(counters[key] ?? '')) return { error: `TRX 计数器字段 ${key} 无效` };
    counters[key] = Number(counters[key]);
  }
  const rows = [];
  const re = /<UnitTestResult\b([^>]*?)\/?>/g;
  let match;
  while ((match = re.exec(trimmed))) {
    const attr = attributes(match[1]);
    if (!attr.testName || !attr.testId || !attr.outcome) return { error: 'UnitTestResult 缺少 testName、testId 或 outcome' };
    rows.push({ name: attr.testName, id: attr.testId, outcome: attr.outcome });
  }
  const passed = rows.filter(row => row.outcome === 'Passed').length;
  const skipped = rows.filter(row => row.outcome === 'NotExecuted').length;
  const failed = rows.length - passed - skipped;
  if (counters.total !== rows.length || counters.passed !== passed || counters.executed !== passed + failed ||
      counters.failed + counters.error + counters.timeout + counters.aborted + counters.inconclusive !== failed) {
    return { error: 'TRX 计数器与结果明细不一致（报告可能损坏或被篡改）' };
  }
  return { rows, counters };
}

function baseName(name) {
  const index = name.indexOf('(');
  return index === -1 ? name : name.slice(0, index);
}

// --list-tests 对含委托参数的 Theory 只列出方法名，因此测试发现与执行结果按方法名比对。
// 单个方法的具体用例仍由 TRX 中的完整 testName 逐一校验，参数化用例不会被误判为重复。
function parseDiscovery(text) {
  const methods = [];
  for (const raw of String(text).split(/\r?\n/)) {
    const line = raw.trim();
    if (!line || line.endsWith(':')) continue;
    if (!/^[A-Za-z_][A-Za-z0-9_.+`-]*\.[A-Za-z0-9_]+/.test(line)) continue;
    methods.push(baseName(line));
  }
  return methods;
}

function validateManifest(manifest) {
  const errors = [];
  if (!manifest || typeof manifest !== 'object' || Array.isArray(manifest)) return ['测试清单格式无效'];
  if (manifest.schemaVersion !== 1) errors.push('测试清单 schemaVersion 必须为 1');
  const shards = manifest.shards;
  if (!shards || typeof shards !== 'object' || Array.isArray(shards) || Object.keys(shards).length === 0) {
    errors.push('测试清单缺少分片定义');
  } else {
    for (const [name, shard] of Object.entries(shards)) {
      if (!shard || !Array.isArray(shard.projects) || shard.projects.length === 0 || shard.projects.some(p => typeof p !== 'string' || !p)) {
        errors.push(`分片 ${name} 的 projects 无效`);
      }
      if (!Number.isInteger(shard.minimumExecuted) || shard.minimumExecuted < 1) {
        errors.push(`分片 ${name} 的 minimumExecuted 必须为正整数`);
      }
    }
  }
  const validShard = name => shards && Object.hasOwn(shards, name);
  const validProject = (shard, project) => validShard(shard) && shards[shard].projects?.includes(project);
  const seenFiles = new Set();
  const checkFile = (entry, label) => {
    if (!entry || typeof entry !== 'object') return errors.push(`${label} 条目格式无效`);
    if (!validShard(entry.shard)) return errors.push(`${label} 引用了未知分片 ${entry.shard}`);
    if (!validProject(entry.shard, entry.project)) return errors.push(`${label} 的项目 ${entry.project} 不属于分片 ${entry.shard}`);
    if (!isSafeName(entry.file)) return errors.push(`${label} 的文件名 ${entry.file} 无效`);
    if (seenFiles.has(entry.file)) errors.push(`测试清单文件名重复: ${entry.file}`);
    seenFiles.add(entry.file);
  };
  if (!Array.isArray(manifest.reports) || manifest.reports.length === 0) errors.push('测试清单缺少 reports');
  else manifest.reports.forEach(entry => checkFile(entry, 'reports'));
  if (!Array.isArray(manifest.discoveries) || manifest.discoveries.length === 0) errors.push('测试清单缺少 discoveries');
  else manifest.discoveries.forEach(entry => checkFile(entry, 'discoveries'));
  if (shards && typeof shards === 'object') {
    for (const [name, shard] of Object.entries(shards)) {
      for (const project of Array.isArray(shard?.projects) ? shard.projects : []) {
        if (!(manifest.reports ?? []).some(entry => entry?.shard === name && entry?.project === project)) {
          errors.push(`分片 ${name} 缺少项目 ${project} 的测试报告定义`);
        }
      }
    }
  }
  if (manifest.requiredTests !== undefined) {
    if (typeof manifest.requiredTests !== 'object' || Array.isArray(manifest.requiredTests)) errors.push('requiredTests 格式无效');
    else for (const [shard, tests] of Object.entries(manifest.requiredTests)) {
      if (!validShard(shard)) errors.push(`requiredTests 引用了未知分片 ${shard}`);
      if (!Array.isArray(tests) || tests.length === 0 || tests.some(t => typeof t !== 'string' || !t)) errors.push(`requiredTests.${shard} 必须为非空测试名称数组`);
    }
  }
  if (manifest.allowedSkips !== undefined &&
      (!Array.isArray(manifest.allowedSkips) || manifest.allowedSkips.some(t => typeof t !== 'string' || !t))) {
    errors.push('allowedSkips 必须为测试名称数组');
  }
  return errors;
}

function readFileText(file) {
  try { return { text: fs.readFileSync(file, 'utf8') }; }
  catch (error) { return { error: error.message }; }
}

function validate(args) {
  const errors = [];
  let manifest;
  try { manifest = JSON.parse(fs.readFileSync(args.manifest, 'utf8')); }
  catch (error) { return [`无法读取测试清单 ${args.manifest}: ${error.message}`]; }
  const manifestErrors = validateManifest(manifest);
  if (manifestErrors.length > 0) return manifestErrors;

  const shardNames = Object.keys(manifest.shards);
  const requiredTests = manifest.requiredTests ?? {};
  const allowedSkips = new Set(manifest.allowedSkips ?? []);
  const expectedCommit = String(args.expectedCommit).toLowerCase();
  const results = new Map();
  const executedMethods = new Set();
  const discovered = new Map();
  const allowedSkipsUsed = new Set();
  const reportsByShard = {};
  for (const shard of shardNames) reportsByShard[shard] = [];

  for (const shard of shardNames) {
    const directory = path.join(args.reportsDir, shard);
    const metaPath = path.join(directory, 'meta.json');
    const expectedReports = manifest.reports.filter(entry => entry.shard === shard);
    const expectedDiscoveries = manifest.discoveries.filter(entry => entry.shard === shard);
    let meta;
    try { meta = JSON.parse(fs.readFileSync(metaPath, 'utf8')); }
    catch (error) {
      errors.push(`分片 ${shard} 缺少可读取的运行元数据 meta.json（${error.code === 'ENOENT' ? '文件不存在' : error.message}）`);
      continue;
    }
    if (meta.schemaVersion !== 1) errors.push(`分片 ${shard} 的 meta.json schemaVersion 无效`);
    if (meta.shard !== shard) errors.push(`分片 ${shard} 的 meta.json 记录了错误的分片 ${meta.shard}`);
    if (typeof meta.commit !== 'string' || meta.commit.toLowerCase() !== expectedCommit) {
      errors.push(`分片 ${shard} 的提交版本不匹配：期望 ${expectedCommit}，实际 ${meta.commit}（拒绝旧版本或旧构建产物）`);
    }
    if (!meta.runId) errors.push(`分片 ${shard} 的 meta.json 缺少 runId`);
    else if (args.expectedRunId && String(meta.runId) !== String(args.expectedRunId)) {
      errors.push(`分片 ${shard} 属于其他工作流运行：期望 runId ${args.expectedRunId}，实际 ${meta.runId}（拒绝旧报告）`);
    }
    if (typeof meta.generatedAt !== 'string' || Number.isNaN(Date.parse(meta.generatedAt))) {
      errors.push(`分片 ${shard} 的 meta.json generatedAt 无效`);
    }
    const recordedFiles = new Map();
    if (!Array.isArray(meta.files)) errors.push(`分片 ${shard} 的 meta.json 缺少 files`);
    else for (const entry of meta.files) {
      if (!entry || !isSafeName(entry.name) || !isSha256(entry.sha256) || !Number.isInteger(entry.bytes)) {
        errors.push(`分片 ${shard} 的 meta.json 含无效文件记录`);
        continue;
      }
      recordedFiles.set(entry.name, entry);
    }
    const expectedAssemblies = shardNames.includes(shard) ? [...manifest.shards[shard].projects] : [];
    const actualAssemblies = new Map();
    if (!Array.isArray(meta.assemblies)) errors.push(`分片 ${shard} 的 meta.json 缺少 assemblies`);
    else for (const assembly of meta.assemblies) {
      if (!assembly || typeof assembly.name !== 'string' || !isSha256(assembly.sha256)) {
        errors.push(`分片 ${shard} 的 meta.json 含无效程序集记录`);
        continue;
      }
      if (actualAssemblies.has(assembly.name)) errors.push(`分片 ${shard} 的程序集重复: ${assembly.name}`);
      actualAssemblies.set(assembly.name, assembly);
    }
    for (const project of expectedAssemblies) {
      if (!actualAssemblies.has(project)) errors.push(`分片 ${shard} 缺少测试程序集记录: ${project}`);
    }
    for (const name of actualAssemblies.keys()) {
      if (!expectedAssemblies.includes(name)) errors.push(`分片 ${shard} 含未声明的测试程序集: ${name}`);
    }
    for (const expected of [...expectedReports, ...expectedDiscoveries]) {
      const recorded = recordedFiles.get(expected.file);
      const file = path.join(directory, expected.file);
      if (!recorded) {
        errors.push(`分片 ${shard} 的运行元数据缺少文件记录: ${expected.file}`);
        continue;
      }
      let data;
      try { data = fs.readFileSync(file); }
      catch (error) {
        errors.push(`分片 ${shard} 缺少报告文件 ${expected.file}（${error.code === 'ENOENT' ? '文件不存在' : error.message}）`);
        continue;
      }
      if (data.length !== recorded.bytes || sha256(data).toLowerCase() !== recorded.sha256.toLowerCase()) {
        errors.push(`分片 ${shard} 的文件 ${expected.file} 已损坏或与运行记录不一致（校验和不匹配）`);
        continue;
      }
      const text = data.toString('utf8');
      if (manifest.reports.some(entry => entry.shard === shard && entry.file === expected.file)) {
        const parsed = parseTrx(text);
        if (parsed.error) {
          errors.push(`报告 ${shard}/${expected.file} 已损坏：${parsed.error}`);
          continue;
        }
        if (parsed.rows.length === 0) {
          errors.push(`报告 ${shard}/${expected.file} 为空报告（没有任何测试结果）`);
          continue;
        }
        const reportRecord = { file: expected.file, rows: parsed.rows, passed: 0 };
        for (const row of parsed.rows) {
          if (!row.name.startsWith(`${expected.project}.`)) {
            errors.push(`报告 ${shard}/${expected.file} 含不属于项目 ${expected.project} 的测试: ${row.name}`);
            continue;
          }
          if (results.has(row.name)) {
            errors.push(`测试结果重复: ${row.name}（出现在 ${results.get(row.name).shard}/${results.get(row.name).file} 与 ${shard}/${expected.file}）`);
            continue;
          }
          results.set(row.name, { shard, file: expected.file, outcome: row.outcome });
          executedMethods.add(baseName(row.name));
          if (row.outcome === 'Passed') {
            reportRecord.passed++;
          } else if (row.outcome === 'NotExecuted') {
            if (!allowedSkips.has(row.name)) errors.push(`意外跳过测试: ${row.name}（${shard}/${expected.file}）`);
            else allowedSkipsUsed.add(row.name);
          } else {
            errors.push(`测试失败: ${row.name}（结果 ${row.outcome}，${shard}/${expected.file}）`);
          }
        }
        reportsByShard[shard].push(reportRecord);
      } else {
        const methods = parseDiscovery(text);
        if (methods.length === 0) {
          errors.push(`测试发现文件 ${shard}/${expected.file} 为空或无法解析`);
          continue;
        }
        const localSeen = new Set();
        for (const name of methods) {
          if (!name.startsWith(`${expected.project}.`)) {
            errors.push(`测试发现文件 ${shard}/${expected.file} 含不属于项目 ${expected.project} 的测试: ${name}`);
            continue;
          }
          if (localSeen.has(name)) continue;
          localSeen.add(name);
          if (discovered.has(name)) errors.push(`测试方法被发现多次: ${name}`);
          else discovered.set(name, { shard, project: expected.project });
        }
      }
    }
  }

  for (const [method, location] of discovered) {
    if (!executedMethods.has(method)) errors.push(`缺少测试结果: ${method}（发现于 ${location.shard}/${location.project}）`);
  }
  for (const [name, result] of results) {
    if (!discovered.has(baseName(name))) errors.push(`存在未在测试发现列表中的结果（旧报告或清单不一致）: ${name}（${result.shard}/${result.file}）`);
  }
  for (const [shard, tests] of Object.entries(requiredTests)) {
    for (const name of tests) {
      if (!discovered.has(name)) errors.push(`必需测试未被发现: ${name}`);
      const result = results.get(name);
      if (!result) errors.push(`必需测试未执行: ${name}（分片 ${shard}）`);
      else if (result.shard !== shard) errors.push(`必需测试在错误的分片执行: ${name}（期望 ${shard}，实际 ${result.shard}）`);
      else if (result.outcome !== 'Passed') errors.push(`必需测试未通过: ${name}（结果 ${result.outcome}）`);
    }
  }
  let totalPassed = 0;
  let totalRows = 0;
  for (const shard of shardNames) {
    let passed = 0;
    let skipped = 0;
    let rows = 0;
    for (const report of reportsByShard[shard]) {
      rows += report.rows.length;
      passed += report.passed;
      skipped += report.rows.filter(row => row.outcome === 'NotExecuted').length;
    }
    totalPassed += passed;
    totalRows += rows;
    if (rows === 0 && reportsByShard[shard].length === 0) errors.push(`分片 ${shard} 没有可用的测试报告`);
    const minimum = manifest.shards[shard].minimumExecuted;
    if (passed < minimum) errors.push(`分片 ${shard} 实际通过 ${passed} 条，少于清单要求的 ${minimum} 条`);
  }
  if (totalRows === 0) errors.push('所有报告均为空，没有任何测试执行');
  else if (totalPassed === 0) errors.push('没有任何测试实际执行（全部被跳过或未执行）');

  return { errors, summary: { shardNames, reportsByShard, discovered, results, allowedSkipsUsed, totalPassed, totalRows } };
}

function main() {
  let args;
  try { args = parseArgs(process.argv.slice(2)); }
  catch (error) { console.error(`测试报告完整性校验失败：${error.message}`); process.exitCode = 1; return; }
  const outcome = validate(args);
  const errors = Array.isArray(outcome) ? outcome : outcome.errors;
  if (errors.length > 0) {
    console.error(`测试报告完整性校验失败（${errors.length} 项）：`);
    for (const error of errors) console.error(` - ${error}`);
    process.exitCode = 1;
    return;
  }
  const { shardNames, reportsByShard, discovered, results, allowedSkipsUsed, totalPassed, totalRows } = outcome.summary;
  console.log('测试报告完整性校验通过');
  for (const shard of shardNames) {
    const reports = reportsByShard[shard];
    const passed = reports.reduce((sum, report) => sum + report.passed, 0);
    const rows = reports.reduce((sum, report) => sum + report.rows.length, 0);
    const files = reports.map(report => report.file).join(', ');
    console.log(`  分片 ${shard}: 通过 ${passed}，跳过 ${rows - passed}，总计 ${rows}（${files}）`);
  }
  console.log(`  发现测试方法 ${discovered.size} 个，执行结果 ${results.size} 条，通过 ${totalPassed}，总计 ${totalRows}，允许跳过 ${allowedSkipsUsed.size} 条`);
}

if (require.main === module) main();
module.exports = { parseTrx, parseDiscovery, validateManifest };
