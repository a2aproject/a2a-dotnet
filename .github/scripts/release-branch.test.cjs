const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { test } = require('node:test');

const workflow = readFileSync(join(__dirname, '..', 'workflows', 'release.yaml'), 'utf8');
const script = workflow.match(/      - name: Create release branch\r?\n[\s\S]*?          script: \|\r?\n((?: {12}[^\r\n]*\r?\n|\r?\n)+)/)[1];
const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
const createReleaseBranch = new AsyncFunction('github', 'context', 'core', script);
const context = {
  repo: { owner: 'a2aproject', repo: 'a2a-dotnet' },
  payload: { release: { tag_name: 'v1.2.3' } },
  sha: 'a'.repeat(40),
};
const core = { info() {} };
const apiError = status => Object.assign(new Error(`HTTP ${status}`), { status });

function run(getRef, createRef) {
  return createReleaseBranch({ rest: { git: { getRef, createRef } } }, context, core);
}

test('continues when another release creates the branch before createRef', async () => {
  let reads = 0;
  await run(async request => {
    assert.deepEqual(request, { ...context.repo, ref: 'heads/rel/v1.2' });
    if (++reads === 1) throw apiError(404);
    return { data: { ref: 'refs/heads/rel/v1.2', object: { sha: 'b'.repeat(40) } } };
  }, async request => {
    assert.deepEqual(request, {
      ...context.repo, ref: 'refs/heads/rel/v1.2', sha: context.sha,
    });
    throw apiError(422);
  });
  assert.equal(reads, 2);
});

for (const status of [404, 500]) {
  test(`fails when a 422 recheck returns ${status} instead of an existing branch`, async () => {
    let reads = 0;
    const failure = apiError(status);
    await assert.rejects(run(async () => {
      if (++reads === 1) throw apiError(404);
      throw failure;
    }, async () => { throw apiError(422); }), error => error === failure);
    assert.equal(reads, 2);
  });
}

test('propagates createRef failures other than 422 without rechecking', async () => {
  let reads = 0;
  const failure = apiError(403);
  await assert.rejects(run(async () => {
    reads++;
    throw apiError(404);
  }, async () => { throw failure; }), error => error === failure);
  assert.equal(reads, 1);
});

test('leaves an existing release branch unchanged', async () => {
  await run(async () => ({
    data: { ref: 'refs/heads/rel/v1.2', object: { sha: 'b'.repeat(40) } },
  }), async () => { assert.fail('must not create an existing branch'); });
});

test('creates a missing branch at the release commit', async () => {
  let created = false;
  await run(async () => { throw apiError(404); }, async request => {
    assert.deepEqual(request, {
      ...context.repo, ref: 'refs/heads/rel/v1.2', sha: context.sha,
    });
    created = true;
  });
  assert.equal(created, true);
});

test('propagates initial lookup failures other than 404', async () => {
  const failure = apiError(500);
  await assert.rejects(run(async () => { throw failure; }, async () => {
    assert.fail('must not create a branch after a lookup failure');
  }), error => error === failure);
});
