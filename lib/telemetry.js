// Telemetry parsing for dsh-adofai-cadence (Cadence).
// Pure functions so the exact same parser can be unit-tested without Windows.

const SETTLE_RE = /游戏实际结算[：:]\s*(通关|失败|完成|成功)?\s*[· ]?\s*(\d+)\s*\/\s*(\d+)\s*[·;]?\s*(?:deaths=(\d+))?/
const RESULT_RE = /actual_outcome=([^,]+),game_state=(\d+),session=(\d+),actual_end_floor=(\d+),total_floors=(\d+)/
const RUN_RE = /RUN\s+(\S+)\s+reason="([^"]*)"/

/** Parse every settlement line in an activity.log text. */
export function settlements(text) {
  const out = []
  for (const line of String(text || '').split(/\r?\n/)) {
    if (!line.includes('游戏实际结算')) continue
    const m = line.match(/^(\d{4}-\d\d-\d\dT[\d:.]+)\s+(.*)$/)
    const at = m ? m[1] : null
    const rest = m ? m[2] : line
    const body = rest.replace(/^游戏实际结算[：:]\s*/, '')
    const heading = body.split(' · ')[0] || ''
    const nums = body.match(/(\d+)\s*\/\s*(\d+)/)
    const deaths = body.match(/deaths=(\d+)/)
    const won = /通关|完成|成功/.test(heading.replace(/失败/g, '')) || /actual_outcome=PurePerfect|actual_outcome=Perfect|actual_outcome=Cleared/i.test(body)
    const stats = {}
    for (const pair of body.split(';')) {
      const kv = pair.trim().match(/^([A-Za-z][A-Za-z0-9_]*)=(\d+|True|False)$/)
      if (kv && kv[1] !== 'deaths') stats[kv[1]] = kv[2] === 'True' ? true : kv[2] === 'False' ? false : Number(kv[2])
    }
    out.push({
      at,
      result: won ? '通关' : '失败',
      floor: nums ? Number(nums[1]) : null,
      total: nums ? Number(nums[2]) : null,
      deaths: deaths ? Number(deaths[1]) : null,
      stats,
      raw: rest,
    })
  }
  return out
}

/** Compact status from a whole activity.log. Safe on partial/garbled logs. */
export function summarizeLog(text) {
  const lines = String(text || '').split(/\r?\n/).filter(Boolean)
  const all = settlements(text)
  const history = all.slice(-10).map(({ at, result, floor, total, deaths }) => ({ at, result, floor, total, deaths }))
  let best = null
  for (const s of all) {
    if (s.floor == null) continue
    if (!best || s.result === '通关' || (best.result !== '通关' && s.floor > best.floor)) best = s
  }
  const events = lines
    .filter((l) => !l.includes('游戏实际结算') && !l.includes('RESULT ') && !l.includes('RUN '))
    .slice(-8)
    .map((l) => l.length > 260 ? l.slice(0, 260) + '…' : l)
  const runs = []
  for (const l of lines) {
    if (!l.includes('RUN ')) continue
    const m = l.match(RUN_RE)
    if (m) runs.push({ runId: m[1], at: l.slice(0, 28).trim(), reason: m[2] })
  }
  const lastRun = runs.length ? runs[runs.length - 1] : null
  const lastStartIssue = (events.find((e) => e.includes('错过演奏起点')))
    || (lastRun && /错过演奏起点/.test(lastRun.reason) ? lastRun.reason : null)
  return {
    totalLines: lines.length,
    latest: all.length ? all[all.length - 1] : null,
    best: best ? { at: best.at, result: best.result, floor: best.floor, total: best.total, deaths: best.deaths } : null,
    history,
    lastRun,
    lastStartIssue,
    events,
  }
}

export function resultSummary(s) {
  if (!s) return '还没有结算记录'
  return `${s.result || '?'} · ${s.floor ?? '?'} / ${s.total ?? '?'} · deaths=${s.deaths ?? '?'}`
}

export function parseCsvSummary(text) {
  const lines = String(text || '').split(/\r?\n/)
  const headers = []
  let data = 0
  let lateness = []
  for (const l of lines) {
    if (l.startsWith('#')) { headers.push(l); continue }
    if (!l.trim() || l.startsWith('floor,')) continue
    const cells = l.split(',')
    data++
    const v = Number(cells[6])
    if (Number.isFinite(v)) lateness.push(v)
  }
  lateness.sort((a, b) => a - b)
  const max = lateness.length ? lateness[lateness.length - 1] : null
  const p50 = lateness.length ? lateness[Math.floor(lateness.length * 0.5)] : null
  return { dataRows: data, maxRequestLatenessMs: max, medianRequestLatenessMs: p50, headers: headers.slice(0, 8) }
}
