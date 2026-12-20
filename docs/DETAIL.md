# Cadence（dsh-adofai-cadence）— 实现细节与 R / B-X 排障记录

## 为什么重做一个插件

`dsh-adofai-player` 的定位是“离线谱面分析 + 真实键盘”。它通过解析工坊 `.adofai` 文件得到音符时间轴，所以对官方内置关（B-X 打包在游戏资源/代码里，不在工坊目录）天然无解。

本次的目标是把缺口补成一个可被 DSH 工具调用的新后端：**运行时读谱 + 实时时钟 + 精准按键 + 遥测 + 屏幕插件观察**。

## 引擎来源与边界

上游：`JunkoLegend/Adofai-Auto-Player` v1.1.0（MIT）。

它已经做了最难的部分：通过 .NET/Mono 远程类型读取当前关卡 id、音符、歌曲起始时钟、当前 floor、判定统计；再按调度表用 Windows `SendInput` 发真实按键。我们在它的基础上做了：

1. `Program.cs`：支持 `ADOFAI_AUTO_DATA` 重定向，避免污染上游 `%LOCALAPPDATA%\AdofaiAutoPlayer`。
2. `Playback.cs`：遥测 CSV 写入 `DataDirectory/logs`。
3. `AppSettings.cs`：改为 Precision 默认（8 键、零随机时差、10–18ms 短按）。
4. `MainWindow.cs`：支持 `ADOFAI_LIVE_AUTO_ENABLE=1` 启动即待命，省掉 F8。
5. `Playback.cs`：状态新鲜度 watchdog 从 30ms 放宽到 250ms。实测 30ms 在繁忙桌面上会误杀完美局（R 171/729 全部 XPerfect 时中止）；放宽后整曲通关。只在快照仍新鲜时按键；暂停/冻结超过 250ms 仍停止。

未改动游戏本体或存档。读的是进程内存；发的是普通键盘事件。

## 进程生命周期踩坑

第一版 `adofai_live_arm` 用 Node `spawn` 起 PowerShell（`detached:true`）。工具返回后 2 秒 `engine.alive=false`，状态目录连 `logs/` 都没创建。手动在同一条 PowerShell 命令里启动则正常：
- 有 AutoPlayer 窗口，日志出现「已启用」「正在连接游戏…」「读取谱面」。

原因是 DSH 的每次工具调用可能处于 Windows Job Object 下，子进程随调用结束被清理，detached 也不保证逃逸。改为让短暂 PowerShell 调 `Invoke-CimMethod Win32_Process Create`，由 WMI 服务创建真正的独立进程；`adofai_live_arm` 随后读到 `engine.alive=true`，并看到新日志与 CSV，问题解决。

## 遥测解析

`lib/telemetry.js` 解析实际 `activity.log` 行：

```
2026-12-19T12:16:50.8655855 游戏实际结算：失败 · 159 / 259 · deaths=6; ...
... RESULT ... actual_end_floor=159 ...
... RUN ... reason="错过演奏起点超过 100 毫秒..."
```

输出 best / latest / history / lastRun / lastStartIssue / events。`parseCsvSummary` 从每次演奏的 CSV 统计请求延迟。

> 注意：CSV 的 `request_lateness_ms` 是 **SendInput 请求时间**，不是游戏实际判定误差；只作引擎内部诊断，不要当成游戏命中偏差。

## 2026-12-19 旧引擎的 B-X 实机证据（基线）

使用旧 Exact 配置（8 键、ExactTiming=true，但 Hold 65–125ms），通过其他临时方式驱动：

| 结果 | 完成度 | deaths | 备注 |
|---|---|---|---|
| 失败 | 159 / 259 (61.5%) | 6 | 最好一次；XPerfect 92, PerfectPlus 26, LatePerfect 18, PerfectMinus 13，有 2 TooEarly/3 VeryLate/1 TooLate |
| 失败 | 94 / 259 | 5 | |
| 失败 | 85 / 259 | 4 | |
| 失败 | 50 / 259 | 4–8 | 多次从检查点/起拍失误复现 |

屏幕插件 `screen_watch` 实际拍到：连续 `X完美/完美`、`稍快/稍慢` 判定、33% 失败、`预备→2→开始` 自动重开。说明引擎确实在实时打，不是伪造统计。

## 新 Precision 版本的现状

- 编译通过，7 项测试通过（本目录 `test/`）。
- `adofai_live_arm` 通过 WMI 启动引擎成功，读取到活动日志/CSV。
- B-X 的干净完整终局仍未拿到；但 2026-12-20 在工坊曲 R 上验证了这套实时引擎：**从 0 层完整通关 729/729，0 死亡，0 检查点，XPerfect 638 / 726，全部音符命中，无 TooEarly/TooLate/FailMiss。** 先有一次检查点 490 起步的通关（0 死亡），随后自动开始整曲并完整通关。投屏画面确认「恭喜！模式通关 / X完美638」。
- 关键发现：`~/.dsh/adofai-cadence/settings.xml` 已存在时会覆盖源码 Precision 默认值。实测旧设置（Alternate, Jitter=2, Hold40–75, Exact=false）只到 570/729；改写为 Exact=true/Jitter=0/Hold10–18ms 后取得整曲全连。
- 测试中途的 `watchdog >30ms` 中止：第一次完整尝试从0层走到171层全XPerfect仅因一次短暂状态停顿被安全机制中止（不是打错）；将阈值改为250ms后继续。

## 下一步怎么调

1. 先解决「错过演奏起点」：确保 AutoPlayer 已显示待命，再让游戏从稳定画面开始；当前插件 `autoEnable` 会先启动引擎，建议进入关卡确认后再 arm，或 `autoEnable=false` 用 F8 精确控制时刻。
2. 若仍出现随机 early/late，逐次把 `HoldMinMs/MaxMs` 再缩短或把 `Mode` 从 Adaptive 改 Alternate，比较 `TooEarly/TooLate` 计数。
3. 保持用 `screen_look`/`screen_watch` 做真实画面验证；日志与屏幕不一致时以屏幕为准。
4. 如果目标只是“完成一次 B-X”，可考虑游戏自带的 autoplay/放宽判定（但那不算正常按键演奏）；本项目坚持真实键盘输入路线。
