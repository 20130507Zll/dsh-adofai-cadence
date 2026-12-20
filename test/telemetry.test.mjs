import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync, statSync, existsSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { dirname, join } from 'node:path'
import { settlements, summarizeLog, resultSummary, parseCsvSummary } from '../lib/telemetry.js'

const ROOT = join(dirname(fileURLToPath(import.meta.url)), '..')

const SAMPLE = [
  '2026-12-19T12:15:34.6737207 已启用：进入关卡后自动演奏。F10 随时停止。',
  '2026-12-19T12:15:34.7469359 手法就绪：259 个音符，259 次按压。',
  '2026-12-19T12:16:03.9537880 演奏记录：C:\\tmp\\run.csv',
  '2026-12-19T12:16:03.9552874 RUN 20261219-121603-953-baafa7d2 reason="错过演奏起点超过 100 毫秒，已停止以避免补按。请重开关卡后按 F8。",outcome=Unknown',
  '2026-12-19T12:16:11.5574122 游戏实际结算：失败 · 85 / 259 · deaths=4; TooEarly=0; VeryEarly=0; EarlyPerfect=0; PerfectMinus=9; XPerfect=61; PerfectPlus=10; LatePerfect=4; VeryLate=1; TooLate=1; FailMiss=0',
  '2026-12-19T12:16:25.1568175 游戏实际结算：失败 · 94 / 259 · deaths=5; TooEarly=1; XPerfect=71; PerfectPlus=9; TooLate=1',
  '2026-12-19T12:16:50.8655855 游戏实际结算：失败 · 159 / 259 · deaths=6; TooEarly=2; EarlyPerfect=7; PerfectMinus=13; XPerfect=92; PerfectPlus=26; LatePerfect=18; VeryLate=3; TooLate=1',
].join('\n')

test('parses real-shaped Chinese settlement lines and their judgement counts', () => {
  const all = settlements(SAMPLE)
  assert.equal(all.length, 3)
  assert.deepEqual(all.map((s) => [s.result, s.floor, s.total, s.deaths]), [
    ['失败', 85, 259, 4], ['失败', 94, 259, 5], ['失败', 159, 259, 6],
  ])
  assert.equal(all[2].stats.XPerfect, 92)
  assert.equal(all[2].stats.PerfectPlus, 26)
  assert.equal(all[2].stats.TooEarly, 2)
  assert.equal(all[2].at, '2026-12-19T12:16:50.8655855')
})

test('summarizeLog returns best, latest, history, last run and start issue', () => {
  const s = summarizeLog(SAMPLE)
  assert.equal(s.best.floor, 159)
  assert.equal(s.best.deaths, 6)
  assert.equal(s.latest.floor, 159)
  assert.equal(s.history.length, 3)
  assert.equal(s.lastRun.runId, '20261219-121603-953-baafa7d2')
  assert.match(s.lastRun.reason, /错过演奏起点/)
  assert.match(s.lastStartIssue, /错过演奏起点/)
  assert.equal(resultSummary(s.best), '失败 · 159 / 259 · deaths=6')
})

test('a clear line is recognized as 通关 and wins best even below an earlier farm', () => {
  const t = SAMPLE + '\n2026-12-20T08:00:00.0000000 游戏实际结算：通关 · 259 / 259 · deaths=7; XPerfect=200'
  const s = summarizeLog(t)
  assert.equal(s.latest.result, '通关')
  assert.equal(s.best.result, '通关')
  assert.equal(s.best.floor, 259)
  assert.equal(resultSummary(null), '还没有结算记录')
})

test('empty/partial/garbled input never throws', () => {
  for (const x of ['', null, undefined, 'garbage', '\r\n\r\n', '游戏实际结算：']) {
    const s = summarizeLog(x)
    assert.ok(Array.isArray(s.history))
    assert.equal(s.best, null)
  }
  assert.equal(settlements('abc').length, 0)
})

test('CSV telemetry summary reports request lateness percentiles', () => {
  const csv = [
    '# song="B-X",pitch=1,session=162,start_floor=0,total_floors=259',
    'floor,key,action,planned_local_ticks,send_begin_local_ticks,send_end_local_ticks,request_lateness_ms,send_call_ms',
    '1,D,down,1,2,3,0.1,0.4',
    '2,F,down,4,5,6,0.5,0.8',
    '3,J,down,7,8,9,2.4,1.1',
  ].join('\n')
  const p = parseCsvSummary(csv)
  assert.equal(p.dataRows, 3)
  assert.equal(p.medianRequestLatenessMs, 0.5)
  assert.equal(p.maxRequestLatenessMs, 2.4)
})

test('bundled engine artifacts and precision profile are present', () => {
  const dll = join(ROOT, 'engine', 'AdofaiLiveLibrary.dll')
  const src = join(ROOT, 'engine', 'upstream-src')
  assert.ok(existsSync(dll) && statSync(dll).size > 50000)
  const settings = readFileSync(join(src, 'AppSettings.cs'), 'utf8')
  assert.match(settings, /ExactTiming = true/)
  assert.match(settings, /HoldMinMs = 10, HoldMaxMs = 18/)
  assert.match(settings, /A,S,D,F/)
  const window = readFileSync(join(src, 'MainWindow.cs'), 'utf8')
  assert.match(window, /ADOFAI_LIVE_AUTO_ENABLE/)
  const host = readFileSync(join(ROOT, 'engine', 'run-live.ps1'), 'utf8')
  assert.match(host, /ADOFAI_AUTO_DATA/)
  assert.match(host, /AdofaiLiveLibrary\.dll/)
  assert.ok(existsSync(join(src, 'LICENSE')))
})
