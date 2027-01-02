'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { spawnSync } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

const validator = path.join(__dirname, 'verify-test-reports.cjs');
const recorder = path.join(__dirname, 'record-test-run.cjs');
const COMMIT = 'e10835c37bf45b8636621c0752f25364614e2ca7';
const OTHER_COMMIT = '1111111111111111111111111111111111111111';
const RUN_ID = '53276904492';
const CORE_TEST = 'Exercita.Service.Tests.PhotoReviewTests.ValidateEveryPhotoAndRollbackBeforePublishingAsync';
const BASIC = 'Exercita.Service.Tests.HomeworkVisibilityTests.Basic';
const VISIBILITY = 'Exercita.Service.Tests.HomeworkVisibilityTests.Visibility';

function escapeXml(value) {
  return String(value).replace(/&/g, '&amp;').replace(/"/g, '&quot;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
}

function trx(rows, options = {}) {
  const passed = rows.filter(row => row.outcome === 'Passed').length;
  const skipped = rows.filter(row => row.outcome === 'NotExecuted').length;
  const failed = rows.length - passed - skipped;
  const counters = {
    total: rows.length,
    executed: passed + failed,
    passed,
    failed,
    error: 0,
    timeout: 0,
    aborted: 0,
    inconclusive: 0,
    ...options.counters,
  };
  const results = rows.map((row, index) =>
    `<UnitTestResult executionId="00000000-0000-0000-0000-${String(index).padStart(12, '0')}" ` +
    `testId="11111111-1111-1111-1111-${String(index).padStart(12, '0')}" ` +
    `testName="${escapeXml(row.name)}" outcome="${row.outcome}" />`).join('\n    ');
  const attributes = Object.entries(counters).map(([key, value]) => `${key}="${value}"`).join(' ');
  return `<?xml version="1.0" encoding="utf-8"?>\n<TestRun id="00000000-0000-0000-0000-000000000000" name="ci" runUser="ci">\n  <Times creation="2027-01-02T10:00:00.0000000Z" start="2027-01-02T10:00:00.0000000Z" finish="2027-01-02T10:00:05.0000000Z" />\n  <Results>\n    ${results}\n  </Results>\n  <ResultSummary outcome="Completed">\n    <Counters ${attributes} />\n  </ResultSummary>\n</TestRun>\n`;
}

function manifest(overrides = {}) {
  return {
    schemaVersion: 1,
    shards: {
      unit: { projects: ['Exercita.Service.Tests'], minimumExecuted: 2 },
      'core-integration': { projects: ['Exercita.Service.Tests'], minimumExecuted: 1 },
    },
    reports: [
      { shard: 'unit', file: 'unit-service.trx', project: 'Exercita.Service.Tests' },
      { shard: 'core-integration', file: 'core-service.trx', project: 'Exercita.Service.Tests' },
    ],
    discoveries: [
      { shard: 'unit', file: 'discovery-service.txt', project: 'Exercita.Service.Tests' },
    ],
    requiredTests: { 'core-integration': [CORE_TEST] },
    allowedSkips: [],
    ...overrides,
  };
}

function record(dir, shard, extra, env = {}) {
  const result = spawnSync(process.execPath, [recorder, '--shard', shard, '--dir', dir, ...extra], {
    env: { ...process.env, GITHUB_SHA: COMMIT, GITHUB_RUN_ID: RUN_ID, GITHUB_RUN_ATTEMPT: '1', ...env },
    encoding: 'utf8',
  });
  assert.equal(result.status, 0, result.stderr);
}

function buildFixture(t, options = {}) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'exercita-ci-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const reportsDir = path.join(root, 'reports');
  const unitDir = path.join(reportsDir, 'unit');
  const coreDir = path.join(reportsDir, 'core-integration');
  fs.mkdirSync(unitDir, { recursive: true });
  if (!options.omitCoreShard) fs.mkdirSync(coreDir, { recursive: true });
  const assembly = path.join(root, 'Exercita.Service.Tests.dll');
  fs.writeFileSync(assembly, 'fake test assembly');
  const unitRows = options.unitRows ?? [
    { name: BASIC, outcome: 'Passed' },
    { name: VISIBILITY, outcome: 'Passed' },
  ];
  const coreRows = options.coreRows ?? [{ name: CORE_TEST, outcome: 'Passed' }];
  const discovered = options.discovery ?? [...new Set([...unitRows.map(row => row.name), ...coreRows.map(row => row.name)])];
  const unitTrx = options.unitTrx ?? trx(unitRows, { counters: options.unitCounters });
  const coreTrx = options.coreTrx ?? trx(coreRows, { counters: options.coreCounters });
  fs.writeFileSync(path.join(unitDir, 'unit-service.trx'), unitTrx);
  fs.writeFileSync(path.join(unitDir, 'discovery-service.txt'),
    'The following Tests are available:\n' + discovered.map(name => `    ${name}`).join('\n') + '\n');
  if (!options.omitCoreShard) fs.writeFileSync(path.join(coreDir, 'core-service.trx'), coreTrx);
  const manifestPath = path.join(root, 'expected-tests.json');
  fs.writeFileSync(manifestPath, JSON.stringify(options.manifest ?? manifest(), null, 2));
  record(unitDir, 'unit', ['--report', 'unit-service.trx', '--discovery', 'discovery-service.txt', '--assembly', assembly],
    { GITHUB_SHA: options.unitCommit ?? COMMIT, GITHUB_RUN_ID: options.unitRunId ?? RUN_ID });
  if (!options.omitCoreShard) {
    record(coreDir, 'core-integration', ['--report', 'core-service.trx', '--assembly', assembly],
      { GITHUB_SHA: options.coreCommit ?? COMMIT, GITHUB_RUN_ID: options.coreRunId ?? RUN_ID });
  }
  if (options.mutate) options.mutate({ root, reportsDir, unitDir, coreDir });
  return { root, reportsDir, manifestPath, unitDir, coreDir };
}

function verify(fixture, expected = {}) {
  const args = [validator, '--manifest', fixture.manifestPath, '--reports-dir', fixture.reportsDir,
    '--expected-commit', expected.commit ?? COMMIT];
  if (expected.runId !== null) args.push('--expected-run-id', expected.runId ?? RUN_ID);
  return spawnSync(process.execPath, args, { encoding: 'utf8' });
}

function expectPass(result) {
  assert.equal(result.status, 0, `期望通过但失败：\n${result.stderr || result.stdout}`);
  assert.match(result.stdout, /测试报告完整性校验通过/);
}

function expectFail(result, pattern) {
  assert.notEqual(result.status, 0, `期望拒绝但通过了：\n${result.stdout}`);
  assert.match(result.stderr, /测试报告完整性校验失败/);
  if (pattern) assert.match(result.stderr, pattern);
}

test('完整且正确的报告通过', t => {
  const fixture = buildFixture(t);
  const result = verify(fixture);
  expectPass(result);
  assert.match(result.stdout, /发现测试方法 3 个，执行结果 3 条/);
});

test('空报告被拒绝', t => {
  const fixture = buildFixture(t, {
    unitRows: [],
    discovery: [BASIC, VISIBILITY, CORE_TEST],
  });
  expectFail(verify(fixture), /为空报告/);
});

test('无测试执行被拒绝', t => {
  const fixture = buildFixture(t, {
    unitRows: [{ name: BASIC, outcome: 'NotExecuted' }, { name: VISIBILITY, outcome: 'NotExecuted' }],
    coreRows: [{ name: CORE_TEST, outcome: 'NotExecuted' }],
  });
  const result = verify(fixture);
  expectFail(result, /没有任何测试实际执行/);
  assert.match(result.stderr, /意外跳过/);
});

test('缺少一条测试结果被拒绝', t => {
  const fixture = buildFixture(t, {
    discovery: [BASIC, VISIBILITY, 'Exercita.Service.Tests.MissingTests.NotExecuted', CORE_TEST],
  });
  expectFail(verify(fixture), /缺少测试结果: Exercita\.Service\.Tests\.MissingTests\.NotExecuted/);
});

test('重复的测试结果被拒绝', t => {
  const fixture = buildFixture(t, {
    unitRows: [
      { name: BASIC, outcome: 'Passed' },
      { name: BASIC, outcome: 'Passed' },
      { name: VISIBILITY, outcome: 'Passed' },
    ],
    discovery: [BASIC, VISIBILITY, CORE_TEST],
  });
  expectFail(verify(fixture), /测试结果重复: .*Basic/);
});

test('跨分片重复的测试结果被拒绝', t => {
  const fixture = buildFixture(t, {
    unitRows: [{ name: BASIC, outcome: 'Passed' }, { name: VISIBILITY, outcome: 'Passed' }, { name: CORE_TEST, outcome: 'Passed' }],
    coreRows: [{ name: CORE_TEST, outcome: 'Passed' }],
  });
  expectFail(verify(fixture), /测试结果重复: .*ValidateEveryPhoto/);
});

test('总数相同但对象不同的报告被拒绝', t => {
  const fixture = buildFixture(t, {
    unitRows: [{ name: BASIC, outcome: 'Passed' }, { name: 'Exercita.Service.Tests.OtherTests.Unexpected', outcome: 'Passed' }],
    discovery: [BASIC, VISIBILITY, CORE_TEST],
  });
  const result = verify(fixture);
  expectFail(result, /缺少测试结果: .*Visibility/);
  assert.match(result.stderr, /未在测试发现列表中的结果.*Unexpected/);
});

test('缺少分片被拒绝', t => {
  const fixture = buildFixture(t, { omitCoreShard: true });
  expectFail(verify(fixture), /分片 core-integration/);
});

test('报告损坏被拒绝（XML 不完整与校验和不匹配）', async t => {
  await t.test('XML 截断', t2 => {
    const fixture = buildFixture(t2, { unitTrx: '<?xml version="1.0"?><TestRun id="x"><Results>' });
    expectFail(verify(fixture), /已损坏/);
  });
  await t.test('记录后被篡改', t2 => {
    const fixture = buildFixture(t2, {
      mutate: ({ unitDir }) => {
        const file = path.join(unitDir, 'unit-service.trx');
        fs.writeFileSync(file, fs.readFileSync(file, 'utf8').slice(0, -60));
      },
    });
    expectFail(verify(fixture), /已损坏或与运行记录不一致/);
  });
  await t.test('计数器与明细不一致', t2 => {
    const fixture = buildFixture(t2, { unitCounters: { total: 99 } });
    expectFail(verify(fixture), /计数器与结果明细不一致/);
  });
});

test('失败测试被拒绝', t => {
  const fixture = buildFixture(t, {
    coreRows: [{ name: CORE_TEST, outcome: 'Failed' }],
  });
  const result = verify(fixture);
  expectFail(result, /测试失败: .*ValidateEveryPhoto/);
  assert.match(result.stderr, /必需测试未通过/);
});

test('意外的跳过（含被跳过的核心专项测试）被拒绝', t => {
  const fixture = buildFixture(t, {
    coreRows: [{ name: CORE_TEST, outcome: 'NotExecuted' }],
  });
  const result = verify(fixture);
  expectFail(result, /意外跳过测试: .*ValidateEveryPhoto/);
  assert.match(result.stderr, /必需测试未通过/);
});

test('允许跳过但专项测试未执行仍被拒绝', t => {
  const allowed = 'Exercita.Service.Tests.PlatformTests.Optional';
  const fixture = buildFixture(t, {
    manifest: manifest({ allowedSkips: [allowed, CORE_TEST] }),
    unitRows: [
      { name: BASIC, outcome: 'Passed' },
      { name: VISIBILITY, outcome: 'Passed' },
      { name: allowed, outcome: 'NotExecuted' },
    ],
    coreRows: [{ name: 'Exercita.Service.Tests.PlaceholderTests.Only', outcome: 'Passed' }],
    discovery: [BASIC, VISIBILITY, allowed, CORE_TEST, 'Exercita.Service.Tests.PlaceholderTests.Only'],
  });
  const result = verify(fixture);
  expectFail(result, /必需测试未执行: .*ValidateEveryPhoto/);
  assert.match(result.stderr, /缺少测试结果: .*ValidateEveryPhoto/);
});

test('旧版本或旧构建产物冒充被拒绝', async t => {
  await t.test('旧提交', t2 => {
    const fixture = buildFixture(t2, { unitCommit: OTHER_COMMIT });
    expectFail(verify(fixture), /提交版本不匹配/);
  });
  await t.test('旧工作流运行', t2 => {
    const fixture = buildFixture(t2, { coreRunId: '999' });
    expectFail(verify(fixture), /其他工作流运行/);
  });
});

test('新增测试自动纳入，遗漏则被阻止', async t => {
  const added = 'Exercita.Service.Tests.NewFeatureTests.AddedLater';
  await t.test('纳入报告后自动通过', t2 => {
    const fixture = buildFixture(t2, {
      unitRows: [
        { name: BASIC, outcome: 'Passed' },
        { name: VISIBILITY, outcome: 'Passed' },
        { name: added, outcome: 'Passed' },
      ],
      discovery: [BASIC, VISIBILITY, added, CORE_TEST],
    });
    expectPass(verify(fixture));
  });
  await t.test('未出现在任何分片报告则拒绝', t2 => {
    const fixture = buildFixture(t2, { discovery: [BASIC, VISIBILITY, added, CORE_TEST] });
    expectFail(verify(fixture), /缺少测试结果: .*AddedLater/);
  });
});

test('参数化测试的不同用例不被误判为重复', t => {
  const first = 'Exercita.Service.Tests.HomeworkListRangeTests.Range_Preserves(from: "2026-03-08T00:00:00-05:00", hours: 23)';
  const second = 'Exercita.Service.Tests.HomeworkListRangeTests.Range_Preserves(from: "2025-11-02T00:00:00-04:00", hours: 25)';
  const fixture = buildFixture(t, {
    unitRows: [
      { name: first, outcome: 'Passed' },
      { name: second, outcome: 'Passed' },
    ],
    discovery: [first, second, CORE_TEST],
  });
  const result = verify(fixture);
  expectPass(result);
  assert.match(result.stdout, /发现测试方法 2 个，执行结果 3 条/);
});

test('仅列出方法名的 Theory 多行参数用例正常通过', t => {
  const method = 'Exercita.Service.Tests.PeriodicCheckInEndpointsTests.DailySubmit_ValidBoundaryTimezone_Accepted';
  const fixture = buildFixture(t, {
    unitRows: [
      { name: `${method}(scenario: "staging")`, outcome: 'Passed' },
      { name: `${method}(scenario: "nested")`, outcome: 'Passed' },
    ],
    discovery: [method, CORE_TEST],
  });
  const result = verify(fixture);
  expectPass(result);
  assert.match(result.stdout, /发现测试方法 2 个，执行结果 3 条/);
});

test('必需专项测试在错误分片执行被拒绝', t => {
  const fixture = buildFixture(t, {
    unitRows: [
      { name: BASIC, outcome: 'Passed' },
      { name: VISIBILITY, outcome: 'Passed' },
      { name: CORE_TEST, outcome: 'Passed' },
    ],
    coreRows: [{ name: 'Exercita.Service.Tests.PlaceholderTests.Only', outcome: 'Passed' }],
    discovery: [BASIC, VISIBILITY, CORE_TEST, 'Exercita.Service.Tests.PlaceholderTests.Only'],
  });
  expectFail(verify(fixture), /必需测试在错误的分片执行/);
});
