# Changelog

## 1.0.0 — 2026-12-20

首个公开发行版，命名 **Cadence**（`dsh-adofai-cadence`）。

- 从运行中的 ADOFAI 进程读取实时谱面/歌曲时钟，真实键盘输入演奏官方与工坊关卡
- Precision 默认：8 键，ExactTiming，Jitter 0，ChordSpread 0，Hold 10–18ms
- `adofai_live_arm` / `_status` / `_tail` / `_stop` 四个 DSH 工具
- WMI 独立进程宿主，避免 DSH 工具调用结束导致引擎被 Job Object 终止
- 250ms 状态新鲜度 watchdog（修复繁忙桌面上 30ms 误杀全 XPerfect 进度的问题）
- 桌面/命令行启动脚本 `start-live.ps1`（默认自动待命，`-Manual` 用 F8）
- 完整活动日志 + 逐音符 CSV 遥测 + 单元测试
- 实机记录：R (Plum) 729/729，0 死亡，0 检查点，XPerfect 638 / 726

## 0.1.x — 2026-12-19 至 2026-12-20（开发代号 dsh-adofai-live）

- 初始实时后端、WMI 启动修复、CSV 遥测、B-X 尝试（旧配置最好 159/259）
- 增加桌面快捷方式与 `start-live.ps1`
