// dsh-adofai-cadence (Cadence) — live ADOFAI autoplay for DeepSeek Harness.
//
// The older dsh-adofai-player can only parse .adofai chart files, so it cannot
// read official/built-in levels such as B-X. This plugin is a separate live
// backend: a vendored, precision-tuned MIT fork of ADOFAI Auto Player reads the
// chart and song clock from the RUNNING game and sends ordinary Windows key
// input. This file manages that engine process and exposes its telemetry.
import { existsSync, mkdirSync, readFileSync, readdirSync, statSync, writeFileSync } from 'node:fs'
import { spawnSync } from 'node:child_process'
import { homedir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { summarizeLog, resultSummary, parseCsvSummary } from './lib/telemetry.js'

export const name = 'adofai-cadence'
export const inject = ['tools']

const HERE = dirname(fileURLToPath(import.meta.url))
const SCRIPT = join(HERE, 'engine', 'run-live.ps1')
const DLL = join(HERE, 'engine', 'AdofaiLiveLibrary.dll')
const STATE = join(process.env.DSH_HOME || join(homedir(), '.dsh'), 'adofai-cadence')
const LOG_DIR = join(STATE, 'logs')
const ACTIVITY = join(LOG_DIR, 'activity.log')
const META = join(STATE, 'engine.json')
const EMPTY = { best: null, latest: null, history: [], events: [], totalLines: 0, lastRun: null, lastStartIssue: null }

const sleep = (ms) => new Promise((r) => setTimeout(r, ms))

function readText(path) {
  try { return readFileSync(path, 'utf8') } catch { return '' }
}

function readMeta() {
  try { return JSON.parse(readText(META) || 'null') } catch { return null }
}

function alive(pid) {
  if (!pid || !Number.isInteger(Number(pid))) return false
  try { process.kill(Number(pid), 0); return true } catch { return false }
}

function engine() {
  const meta = readMeta()
  return { ...(meta || {}), alive: !!(meta && alive(meta.pid)) }
}

function gameRunning() {
  try {
    const r = spawnSync('tasklist', ['/FI', 'IMAGENAME eq A Dance of Fire and Ice.exe', '/FO', 'CSV', '/NH'], { encoding: 'utf8', windowsHide: true, timeout: 4000 })
    return /A Dance of Fire and Ice\.exe/i.test(r.stdout || '')
  } catch { return false }
}

function latestCsv() {
  try {
    return readdirSync(LOG_DIR).filter((f) => f.endsWith('.csv')).map((f) => ({ f, m: statSync(join(LOG_DIR, f)).mtimeMs })).sort((a, b) => b.m - a.m)[0]?.f || null
  } catch { return null }
}

function currentStatus() {
  const e = engine()
  const summary = summarizeLog(readText(ACTIVITY))
  const latest = latestCsv()
  return {
    ok: true,
    engine: { alive: e.alive, pid: e.pid || null, startedAt: e.startedAt || null, autoEnable: !!e.autoEnable },
    gameRunning: gameRunning(),
    dataDir: STATE,
    activityLog: ACTIVITY,
    latestCsv: latest ? join(LOG_DIR, latest) : null,
    lastRun: summary.lastRun,
    lastStartIssue: summary.lastStartIssue,
    latest: summary.latest ? resultSummary(summary.latest) : null,
    latestStats: summary.latest ? summary.latest.stats : null,
    best: summary.best ? resultSummary(summary.best) : null,
    history: summary.history,
    events: summary.events,
  }
}

function stopEngine() {
  const e = engine()
  let killed = false
  if (e.pid) {
    try {
      const r = spawnSync('taskkill', ['/PID', String(e.pid), '/T', '/F'], { encoding: 'utf8', windowsHide: true, timeout: 5000 })
      killed = r.status === 0
    } catch { /* ignore */ }
  }
  try { writeFileSync(META, JSON.stringify({ stoppedAt: new Date().toISOString() })) } catch { /* ignore */ }
  return { ok: true, stopped: killed, pid: e.pid || null, note: killed ? '已停止并松开按键。' : '没有存活的引擎进程。' }
}

const textOutput = {
  schema: { type: 'object', properties: {}, additionalProperties: true },
  render: (_args, value) => [{ type: 'text', text: typeof value === 'string' ? value : JSON.stringify(value, null, 2) }],
}

function makeTool(spec) {
  return {
    name: spec.name,
    description: spec.description,
    parameters: { type: 'object', properties: spec.properties || {}, ...(spec.required && spec.required.length ? { required: spec.required } : {}) },
    output: textOutput,
    async execute(args) {
      try {
        const value = await spec.execute(args && typeof args === 'object' ? args : {})
        return JSON.parse(JSON.stringify(value === undefined ? null : value))
      } catch (err) {
        return { ok: false, error: String(err && err.message ? err.message : err) }
      }
    },
  }
}

const S = (description) => ({ type: 'string', description })
const B = (description) => ({ type: 'boolean', description })
const I = (description) => ({ type: 'integer', description })

export function apply(ctx) {
  mkdirSync(STATE, { recursive: true })

  ctx.effect(() => () => {
    // Do not leave a live autoplay engine sending input after this plugin unloads.
    try { if (engine().alive) stopEngine() } catch { /* best effort */ }
  }, 'adofai-cadence: stop engine on unload')

  ctx.tools.register(makeTool({
    name: 'adofai_live_arm',
    description: '启动 Cadence 的实时自动演奏后端（dsh-adofai-cadence / Precision 引擎）。引擎会读取正在运行的游戏内存里的谱面和歌曲时钟，用真实键盘输入演奏；不会改游戏文件。默认 autoEnable=true，引擎启动后自动进入待命，不需要按 F8。启动后请在游戏里进入关卡并开始；配合 screen_look/screen_watch 可实时确认画面。',
    properties: { autoEnable: B('默认 true：自动启用/待命；false 则仅启动窗口，等人工按 F8。') },
    async execute(args) {
      if (!existsSync(SCRIPT) || !existsSync(DLL)) return { ok: false, error: `引擎文件缺失：${SCRIPT} 或 ${DLL}` }
      const e = engine()
      if (e.alive) return { ok: true, already: true, ...currentStatus(), hint: '引擎已在运行；可直接在游戏里开始关卡，或先 adofai_live_stop。' }
      const autoEnable = args.autoEnable !== false
      // Small startup marker so stale logs do not get mistaken for this launch.
      try { writeFileSync(join(STATE, 'last-start.json'), JSON.stringify({ at: new Date().toISOString(), autoEnable })) } catch { /* ignore */ }
      // A plain spawn() from a DSH tool call lives inside the tool's Windows Job
      // Object and is killed when the call returns. Ask WMI's process provider
      // to create the host instead, so it lives independently of this call.
      let launchedPid = null
      try {
        const q = (s) => `'${String(s).replace(/'/g, "''")}'`
        const inner = [
          `$env:ADOFAI_LIVE_AUTO_ENABLE=${q(autoEnable ? '1' : '0')};`,
          `$env:ADOFAI_AUTO_DATA=${q(STATE)};`,
          `& ${q(SCRIPT)} -DataDir ${q(STATE)}`,
        ].join(' ')
        const encoded = Buffer.from(inner, 'utf16le').toString('base64')
        const cmdline = `powershell.exe -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -EncodedCommand ${encoded}`
        const outer = [
          "$ErrorActionPreference='Stop';",
          `$r=Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{CommandLine=${q(cmdline)};CurrentDirectory=${q(HERE)}};`,
          'if($r.ReturnValue -ne 0){throw "Win32_Process.Create failed: $($r.ReturnValue)"};',
          'Write-Output $r.ProcessId',
        ].join(' ')
        const r = spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', outer], { encoding: 'utf8', windowsHide: true, timeout: 15000 })
        const m = String(r.stdout || '').match(/\d+/g)
        launchedPid = m ? Number(m[m.length - 1]) : null
        if (!launchedPid) {
          return { ok: false, error: 'WMI 未能创建引擎宿主进程。', wmiStdout: r.stdout, wmiStderr: r.stderr, wmiStatus: r.status }
        }
      } catch (err) {
        return { ok: false, error: `启动引擎宿主失败：${String(err && err.message ? err.message : err)}` }
      }
      writeFileSync(META, JSON.stringify({ pid: launchedPid, startedAt: new Date().toISOString(), autoEnable }))
      await sleep(2600)
      const st = currentStatus()
      const h = readText(join(STATE, 'host-error.log'))
      return { ...st, startedPid: launchedPid, hostError: h ? h.split(/\r?\n/).slice(-10).join('\n') : null, hint: st.engine.alive ? '引擎已启动并自动待命。进入关卡后按任意键开始；若日志没有连接游戏，切换游戏到前台并等待 1–2 秒。' : '引擎进程没有存活，请查看 hostError 或手动运行 engine/run-live.ps1。' }
    },
  }))

  ctx.tools.register(makeTool({
    name: 'adofai_live_status',
    description: '只读查看官方关卡实时自动演奏后端的状态：引擎是否存活、游戏是否在运行、最近一次结算/最好成绩、最近事件以及是否错过了起拍。',
    properties: {},
    async execute() { return currentStatus() },
  }))

  ctx.tools.register(makeTool({
    name: 'adofai_live_stop',
    description: '立即停止官方关卡实时自动演奏引擎并强制松开它按住的按键。没有引擎在跑时安全返回 stopped:false。',
    properties: {},
    async execute() { return stopEngine() },
  }))

  ctx.tools.register(makeTool({
    name: 'adofai_live_tail',
    description: '查看实时引擎的日志尾部：activity=文本事件/结算，csv=最近一次运行的逐音符按键请求延迟表摘要。默认最多 24 行。',
    properties: { kind: S('activity | csv，默认 activity'), lines: I('返回多少行，1–80，默认 24') },
    async execute(args) {
      const kind = args.kind === 'csv' ? 'csv' : 'activity'
      const n = Math.max(1, Math.min(80, Number.isInteger(args.lines) ? args.lines : 24))
      if (kind === 'csv') {
        const f = latestCsv()
        if (!f) return { ok: true, kind, exists: false, note: '还没有 CSV（尚未开始过一次可记录的演奏）。' }
        const text = readText(join(LOG_DIR, f))
        return { ok: true, kind, file: join(LOG_DIR, f), summary: parseCsvSummary(text), tail: text.split(/\r?\n/).filter(Boolean).slice(-n) }
      }
      const text = readText(ACTIVITY)
      return { ok: true, kind, file: ACTIVITY, exists: existsSync(ACTIVITY), tail: text.split(/\r?\n/).filter(Boolean).slice(-n) }
    },
  }))
}
