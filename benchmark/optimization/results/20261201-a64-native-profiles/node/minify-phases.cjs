const entryMs = process.uptime() * 1000;
const assert = require('assert');
const fs = require('fs');
const resolve = require('enhanced-resolve').create.sync({
  extensions: ['.js', '.json'],
  mainFields: ['browser', 'module', 'main'],
});

async function main() {
  const entry = resolve(process.cwd(), 'fast-deep-equal');
  const input = fs.readFileSync(entry, 'utf8');
  const terser = require('terser');
  const rounds = Number(process.env.MINIFY_ROUNDS || 1);
  assert(Number.isSafeInteger(rounds) && rounds >= 1);
  const readyMs = process.uptime() * 1000;
  let firstMs;
  let eighthMs;
  let code;
  for (let i = 0; i < rounds; i++) {
    ({code} = await terser.minify(input, {compress: true, mangle: true}));
    assert(code && code.length < input.length);
    if (i === 0) firstMs = process.uptime() * 1000;
    if (i === 7) eighthMs = process.uptime() * 1000;
  }
  const endMs = process.uptime() * 1000;
  console.log('minification validated');
  const digest = require('crypto').createHash('sha256').update(code).digest('hex');
  console.error(JSON.stringify({rounds, entryMs, readyMs, firstMs, eighthMs, endMs, digest}));
}

main().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
