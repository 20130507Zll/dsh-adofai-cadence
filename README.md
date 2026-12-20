<p align="center">
  <img src="icon.svg" width="96" alt="Cadence icon">
</p>

<h1 align="center">Cadence · dsh-adofai-cadence</h1>

> 两颗星球沿着轨道走，每一步都要踩在拍子上。  
> **Cadence** 是给 DeepSeek Harness 的《冰与火之舞》（A Dance of Fire and Ice）实时自动演奏引擎：它读取**正在运行的游戏**里的当前谱面与歌曲时钟，用**真实键盘输入**把谱打回来。

> 2026-12-20 实机：工坊曲 **R（Plum）** 从第 0 层完整通关 **729 / 729**，0 死亡、0 检查点，726 个音符全部命中，**X 完美 638**，X 分数 1355（MAX-97）。

## 为什么叫 Cadence

**Cadence** 是音乐里的“终止式 / 韵律”，也是节奏与落点的意思。ADOFAI 的两个星球沿轨道前进，每一步都必须精准落在拍点上——Cadence 做的就是跟着游戏的节奏与时钟走完每一拍，把整首谱稳稳打回来。

## 它能做什么

- **读官方内置关卡**：从运行中游戏的内存里实时读当前谱面（如隐藏关 B-X），不再受“只有工坊 `.adofai` 文件可解析”的限制。
- **实时对轴**：不是按预先算死的绝对时间盲按，而是跟游戏实际的歌曲起始时钟与当前 floor。
- **真实键盘输入**：普通 Windows `SendInput`，只读游戏内存，不改游戏文件，不改存档。
- **Precision 精度配置**：8 键、零随机时差、10–18ms 短按、自适应/交替指法。
- **DSH 工具**：武装、查状态、看日志、紧急停止。
- **可搭配屏幕投屏**：`screen_look` / `screen_watch` 能实时看到判定、连击、失败与通关画面（需要用户自己的屏幕插件，不是本仓库依赖）。
- **完整遥测**：`activity.log` + 逐次演奏 CSV（按键请求延迟、判定统计）。

## 它和 `dsh-adofai-player` 是什么关系

| | `dsh-adofai-player`（旧，另一个插件） | `dsh-adofai-cadence`（本仓库） |
|---|---|---|
| 读什么 | 工坊/自定义 `.adofai` 文件 | 运行中的游戏内存里的谱面、时钟、判定 |
| 官方内置关（B-X） | 不支持 | 支持读取与自动演奏 |
| 发键 | 离线时间轴 → SendInput | 实时游戏时钟 → SendInput |
| 适合 | 工坊谱面的离线分析、排练 | 官方关与任意正在游玩的关卡 |

旧插件没有被替换，两个插件的工具名不同（`adofai_*` vs 本仓库的 `adofai_live_*`）。

## 安装

### 环境

- Windows 10/11 x64，PowerShell 5.1（`powershell.exe`）
- DeepSeek Harness `desktop` profile（0.3.0-rc.4 或更新）
- 《A Dance of Fire and Ice》Windows 版。上游 Auto Player v1.1.0 针对 **build 26397875** 适配；其他版本可能因内存布局变化而失效。
- 游戏需保持**前台**；切窗口/最小化会停止发键
- 仅建议在**单人、自己游玩/研究**时使用；不要用于排行榜或联机

### 作为 DSH 插件

1. 从本仓库 Releases 下载 `dsh-adofai-cadence-1.0.0.tgz`（或自行 `pnpm pack`）。
2. 在 DSH 的插件管理/插件市场界面安装这个 `.tgz`，启用 `dsh-adofai-cadence`。
   - 本地调试也可以把本目录 link 进 `desktop` profile。
3. 确认 `adofai_live_arm` / `adofai_live_status` 等工具可用。

### 手动启动控制窗口（不经 DSH）

在普通 PowerShell 窗口运行：

```powershell
# 默认：打开 AutoPlayer 控制窗口，自动启用并等待游戏
powershell -NoProfile -ExecutionPolicy Bypass -File .\start-live.ps1

# 手动模式：只打开窗口，按 F8 启用
powershell -NoProfile -ExecutionPolicy Bypass -File .\start-live.ps1 -Manual
```

也可以创建桌面快捷方式，目标：

```text
powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "C:\path\to\dsh-adofai-cadence\start-live.ps1"
```

快捷方式默认自动待命；窗口标题为“ADOFAI AUTO PLAYER”，**F8** 开关，**F10** 紧急停止。关闭窗口即退出引擎。

## 使用流程

1. 打开游戏，进入目标关卡，停在可开始状态。
2. 对 DSH 里的 AI 说“用 Cadence 打 R / 打 B-X”，或调用工具：
   - `adofai_live_arm`：启动引擎并自动待命（`autoEnable` 默认 `true`）
   - `adofai_live_status`：看引擎、游戏、最近/最好成绩
   - `adofai_live_tail`：看事件日志或最近 CSV
   - `adofai_live_stop`：停止并松键
3. 在游戏里开始关卡（按任意键 / 点击开始）。
4. 用 `adofai_live_status` 或屏幕插件观察。结束：`adofai_live_stop` 或 **F10**。

> **如果开始时机错过**：日志出现“错过演奏起点超过 100 毫秒”说明引擎同步前游戏已经开始了。重置到可开始画面；`adofai_live_stop` → `adofai_live_arm` 再开始。  
> **在关卡编辑器里试玩**也可以：点编辑器左下角播放键，等倒计时；引擎在运行中会按实时时钟接手。

## Precision 配置

源码默认值（`engine/upstream-src/AppSettings.cs`）：

```text
LeftKeys   = A,S,D,F
RightKeys  = J,K,L,SEMICOLON
Mode       = Adaptive       (8 键自适应)
ExactTiming= true
JitterMs   = 0
HoldMinMs  = 10
HoldMaxMs  = 18
ChordSpreadMs = 0
```

**重要**：运行数据保存在 `%USERPROFILE%\.dsh\adofai-cadence\settings.xml`，**存在时会覆盖源码默认值**。窗口里勾选/保存后以该文件为准。推荐 R/B-X 使用 Precision 值；想恢复拟人手感可改用：

```xml
<ExactTiming>false</ExactTiming>
<JitterMs>2</JitterMs>
<HoldMinMs>40</HoldMinMs>
<HoldMaxMs>75</HoldMaxMs>
<ChordSpreadMs>0.5</ChordSpreadMs>
```

最新一次修改设置后，若引擎已在运行，按 **F8 关 → F8 开** 重新读取并启用；或 `adofai_live_stop` → `adofai_live_arm`。

## 实机记录

### R (Plum) — 完整通关

| 项目 | 结果 |
|---|---|
| outcome | **Won** |
| floor | **729 / 729**（`checkpoint=False, startFloor=0`） |
| 死亡 | **0** |
| X 完美 | **638** |
| EarlyPerfect / PerfectMinus / PerfectPlus / LatePerfect | 2 / 44 / 35 / 7 |
| TooEarly / VeryEarly / VeryLate / TooLate | 0 / 0 / 0 / 0 |
| FailMiss / FailOverload | 0 / 0 |
| 音符 | 726（全部命中；另有 3 次 Midspin 处理统计） |
| 按键请求延迟 | avg ≈ 0.079 ms，max ≈ 2.86 ms（SendInput 请求延迟，不是游戏判定误差） |

- 完整遥测：[`docs/run-2026-12-20-r-clear.log`](docs/run-2026-12-20-r-clear.log)
- 通关画面：[`docs/r-729-clear-victory.jpg`](docs/r-729-clear-victory.jpg)

**过程中的关键修复**

1. 最初 R 打到 42 层，全部 XPerfect，却被引擎 30ms 状态新鲜度 watchdog 中止；调到 250ms 后，从检查点 490 通关（0 死亡），随后自动开始整曲并完整通关。
2. `settings.xml` 里残留旧配置（Alternate、Jitter=2、Hold 40–75、Exact=false），只到 570/729；改成 Precision 后取得整曲全连。
3. `adofai_play` 离线助手连不上这次运行的进程，因此 R 实机验证走的是 `dsh-adofai-cadence` 的实时引擎；这推动了新插件独立成项目。

### B-X — 官方隐藏关

更早的版本（上游默认拟人配置）在 B-X 能达到 **159 / 259**（61.5%），`XPerfect 92`。目前没有清关记录，不把它算作已通关。Cadence 的实时读取能力让 B-X 成为可玩目标，Precision 版本还需要继续试/调参。

## 架构

```text
dsh-adofai-cadence/
├─ index.js                     DSH 工具 + 引擎生命周期 + 遥测汇总
├─ lib/telemetry.js             结算/最好成绩/事件/CSV 延迟解析
├─ start-live.ps1               一键启动控制窗口（-Manual 手动 F8）
├─ engine/
│  ├─ AdofaiLiveLibrary.dll     编译出的 Precision 引擎（.NET Framework x64）
│  ├─ run-live.ps1              在 PowerShell 进程内加载 DLL 的宿主脚本
│  └─ upstream-src/             修改后的 C# 源码 + 上游 MIT LICENSE
├─ docs/                        实现细节与实机证据
├─ test/                        node:test（telemetry + host 注册 + 资源检查）
├─ cordis.patch.yml
└─ package.json
```

- DSH host 里 `adofai_live_arm` 通过 WMI `Win32_Process.Create` 启动独立 PowerShell 宿主（普通 `spawn` 会随工具调用结束被 Job Object 清理）。
- 宿主内的引擎从游戏进程读取当前音符/歌曲时钟，按精度调度发真实按键并写活动日志与逐音符 CSV。
- 状态目录 `%USERPROFILE%\.dsh\adofai-cadence\`：`settings.xml`、`logs\activity.log`、`logs\*.csv`。
- B-X 相关的排障与架构细节见 [`docs/DETAIL.md`](docs/DETAIL.md)。

## 测试

```powershell
$node = "$env:USERPROFILE\.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\node\bin\node.exe"
& $node --test --test-isolation=none test/telemetry.test.mjs test/host.test.mjs
```

7 项测试覆盖真实形状的 `activity.log` 解析、通关行识别、CSV 延迟统计、DSH 宿主注册、资源和 Precision 配置检查。引擎 DLL 可在装有 .NET Framework 4.x 的 Windows 上重新编译，命令见 `docs/DETAIL.md`。

## 免责声明 / 使用边界

- 非官方项目，与 7th Beat Games 无关。游戏更新后内存读取可能失效。
- 只做**本机单人自娱/研究**；请遵守游戏与平台规则，不要用于排行榜、联机或任何不公平竞争。
- 按键是真实 Windows 键盘输入，不是游戏内置 autoplay；如果启动器窗口抢了焦点，切回游戏或关闭窗口后重新 `adofai_live_arm`。
- 本插件基于 MIT 许可的上游 **JunkoLegend/Adofai-Auto-Player v1.1.0** 源码修改；修改点与许可全文见 [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md) 与 [`engine/upstream-src/LICENSE`](engine/upstream-src/LICENSE)。

## 许可

MIT。欢迎 issue / PR / fork；请保留上游版权与许可声明。
