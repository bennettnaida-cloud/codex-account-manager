// Tests reviewed native composer modules without user credentials or paid requests.
// Usage: node tools/Test-ModernFastBridge.cjs <directory of extracted renderer chunks>
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const crypto = require('node:crypto');
const assert = require('node:assert/strict');
const root = path.resolve(__dirname, '..');
const fixtures = path.resolve(process.argv[2]);
const contracts = JSON.parse(fs.readFileSync(path.join(root,
  'src/CodexAccountManager/NativeFastContracts/26.1120.json'), 'utf8'));
const hash = s => crypto.createHash('sha256').update(s).digest('hex').toUpperCase();
const factories = s => vm.runInNewContext(s.replace(/export const /g, 'var ')
  + '\n;__webpack_modules__;', {}, { timeout: 3000 });
const exportValues = (target, getters, values) => {
  Object.defineProperties(target, Object.fromEntries(Object.entries(getters).map(
    ([key, get]) => [key, { get, enumerable: true }])));
  Object.assign(target, values);
};
const helpers = {};
const helperRequire = Object.assign(() => { throw Error('Unexpected helper dependency'); }, { d: exportValues });
factories(fs.readFileSync(path.join(fixtures, '976185.d6427dfaa7.js'), 'utf8'))
  .eWgO({}, helpers, helperRequire);
for (const c of contracts) {
  let source = fs.readFileSync(path.join(fixtures, c.url.split('/').pop()), 'utf8');
  assert.equal(hash(source), c.sourceSha256);
  for (const patch of c.patches) {
    assert.equal(source.split(patch.original).length - 1, 1);
    source = source.replace(patch.original, patch.patched);
  }
  assert.equal(hash(source), c.patchedSha256);
  const patched = factories(source); // Parse the full real ESM chunk, not just snippets.
  let auth, requirement, pending;
  const deps = {
    QosV: { c: n => Array(n).fill(Symbol('empty')) },
    Q840: { Ul: () => 'local', _U: () => ({ data: requirement, isPending: pending }) },
    eWgO: helpers, tl5a: { Dc: {} }, h6fL: { tn: () => auth }, B81s: { b9: {} }
  };
  const req = Object.assign(id => { assert.ok(id in deps); return deps[id]; }, { d: exportValues });
  const exports = {};
  patched.ipV4({}, exports, req);
  auth = { authMethod: 'apikey', isLoading: false }; requirement = undefined; pending = true;
  let access = exports.U({ hostId: 'local' });
  assert.equal(access.isLoading, false, 'API must not wait for a ChatGPT entitlement query');
  assert.equal(access.serviceTierAccess.fast, true);
  assert.equal(access.serviceTierAccess.ultrafast, false, 'Do not invent Ultrafast access');
  auth.isLoading = true;
  assert.equal(exports.U({}).serviceTierAccess, null);
  for (const mode of ['chatgpt', 'personalAccessToken', 'amazonBedrock', 'unknown']) {
    auth = { authMethod: mode, isLoading: false }; pending = false;
    requirement = { requirements: { featureRequirements: { fast_mode: false, ultrafast_mode: false } } };
    const result = exports.U({});
    assert.equal(result.serviceTierAccess?.fast ?? false, false, 'Keep non-API eligibility checks');
  }
  const fallbackText = c.patches[1].patched.split(')((0,')[0] + ')';
  const fallback = vm.runInNewContext(fallbackText);
  const model = { model: 'custom-model', serviceTiers: [] };
  const enriched = fallback(model, 'apikey');
  assert.equal(model.serviceTiers.length, 0, 'Do not mutate shared model metadata');
  assert.equal(fallback(model, 'chatgpt'), model);
  assert.equal(fallback(null, 'apikey'), null);
  assert.equal(enriched.serviceTiers[0].id, 'priority');
  assert.equal(fallback(enriched, 'apikey').serviceTiers.length, 1);
  assert.equal(helpers.DS(enriched, 'priority'), 'priority', 'Selected native Fast row stays selected');
  assert.equal(helpers.E_(enriched, 'priority', { fast: true, ultrafast: false }), 'priority',
    'Native request builder preserves Fast tier');
  assert.equal(helpers.E_(enriched, 'default', { fast: true, ultrafast: false }), null);
}
console.log(`PASS: ${contracts.length} real renderer chunks; API-only menu, eligibility isolation, model fallback, selection and request tier.`);
