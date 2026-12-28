'use strict';

/**
 * run.js — run the Phase 1 UI performance scenarios in order.
 *
 *   node tools/ui-perf/run.js                 # all scenarios
 *   node tools/ui-perf/run.js --only login    # one or more (comma separated)
 *
 * Each scenario is executed as its own process so a threshold breach in one
 * scenario does not stop the others and each one writes/merges its own entry
 * into the shared perf.json.
 */

const path = require('path');
const { spawnSync } = require('child_process');

const SCENARIOS = ['login', 'coa', 'je', 'paybills', 'hotkeys'];

function parseArgs(argv) {
  const args = { only: null };
  for (let i = 0; i < argv.length; i++) {
    if (argv[i] === '--only' && argv[i + 1]) {
      args.only = argv[++i].split(',').map((s) => s.trim()).filter(Boolean);
    }
  }
  return args;
}

const { only } = parseArgs(process.argv.slice(2));
const selected = only && only.length > 0 ? only : SCENARIOS;
for (const name of selected) {
  if (!SCENARIOS.includes(name)) {
    console.error(`[ui-perf] unknown scenario "${name}" (known: ${SCENARIOS.join(', ')})`);
    process.exit(2);
  }
}

const summary = [];
for (const name of selected) {
  console.log(`\n===== scenario: ${name} =====`);
  const result = spawnSync(process.execPath, [path.join(__dirname, `${name}.js`)], {
    stdio: 'inherit',
    env: process.env,
  });
  const code = result.status === null ? 2 : result.status;
  summary.push({ scenario: name, exitCode: code, outcome: code === 0 ? 'PASS' : code === 1 ? 'FAIL (threshold)' : 'ERROR (env / crash)' });
}

console.log('\n===== ui-perf summary =====');
for (const row of summary) {
  console.log(`  ${row.outcome.padEnd(18)} ${row.scenario} (exit ${row.exitCode})`);
}

// Exit 1 when any scenario breached its budget; 2 when any errored (missing
// credentials, missing playwright, selector crash...).
const worst = summary.reduce((acc, r) => (r.exitCode === 2 ? 2 : r.exitCode === 1 && acc !== 2 ? 1 : acc), 0);
process.exit(worst);
