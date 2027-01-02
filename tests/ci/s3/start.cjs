'use strict';

// 启动仅供 CI 使用的隔离 S3 兼容存储，并预建 practice 桶。
// s3rver 的默认测试凭据为 S3RVER / S3RVER，与 RepracticeFlowTests 保持一致。

const fs = require('node:fs');
const S3rver = require('s3rver');

const directory = process.argv[2];
if (!directory) {
  console.error('用法: node tests/ci/s3/start.cjs <数据目录>');
  process.exit(2);
}
const address = process.env.S3RVER_ADDRESS || '127.0.0.1';
const port = Number(process.env.S3RVER_PORT || 9000);
if (!Number.isInteger(port) || port < 1 || port > 65535) {
  console.error('S3RVER_PORT 无效');
  process.exit(2);
}
fs.mkdirSync(directory, { recursive: true });

const server = new S3rver({
  address,
  port,
  directory,
  silent: false,
  configureBuckets: [{ name: 'practice' }],
});

server.run().then(() => {
  console.log(`S3 test storage listening on http://${address}:${port} with bucket practice.`);
}).catch((error) => {
  console.error(error);
  process.exit(1);
});
