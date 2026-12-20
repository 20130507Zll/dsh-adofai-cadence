import test from 'node:test'
import assert from 'node:assert/strict'
import { mkdtempSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'

test('host plugin registers the four live tools without touching a game', async () => {
  process.env.DSH_HOME = mkdtempSync(join(tmpdir(), 'dsh-adofai-cadence-test-'))
  const mod = await import('../index.js?host-test')
  assert.equal(mod.name, 'adofai-cadence')
  assert.deepEqual(mod.inject, ['tools'])
  const got = new Map()
  let cleanup = null
  const ctx = {
    tools: { register(t) { got.set(t.name, t) } },
    effect(fn) { cleanup = fn() },
  }
  mod.apply(ctx)
  assert.deepEqual([...got.keys()].sort(), ['adofai_live_arm', 'adofai_live_status', 'adofai_live_stop', 'adofai_live_tail'])
  for (const t of got.values()) {
    assert.equal(typeof t.execute, 'function')
    assert.equal(t.parameters.type, 'object')
    assert.equal(typeof t.description, 'string')
  }
  assert.deepEqual(Object.keys(got.get('adofai_live_arm').parameters.properties), ['autoEnable'])
  assert.equal(typeof cleanup, 'function')
  cleanup()
})
