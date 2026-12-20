using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AdofaiAutoPlayer
{
    public sealed class PlayerStatus
    {
        public bool Connected, Ready, Enabled, Running;
        public int Floor, TotalFloors, Presses;
        public string Song = "等待游戏", Detail = "打开《冰与火之舞》后将自动识别。", CurrentKeys = "—";
        public double Pitch = 1;
        public string TelemetryPath = "";
    }

    public sealed class Playback : IDisposable
    {
        private sealed class ScheduledEvent
        {
            public double Time;
            public int Key, Floor;
            public bool Down, Hold;
        }
        private sealed class TelemetryRecord
        {
            public string Kind, Run, Message, Song, Outcome, Judgement;
            public long Target, Before, After;
            public long Session;
            public int Floor, TotalFloors, Key, Dropped, GameState;
            public bool Down;
            public double Pitch;
        }
        private readonly object stateLock = new object();
        private readonly object keyLock = new object();
        private readonly object clockLock = new object();
        private readonly object telemetryLock = new object();
        private readonly AutoResetEvent changed = new AutoResetEvent(false);
        private readonly AutoResetEvent telemetryWake = new AutoResetEvent(false);
        private readonly ConcurrentQueue<TelemetryRecord> telemetry = new ConcurrentQueue<TelemetryRecord>();
        private readonly Dictionary<int, bool> downKeys = new Dictionary<int, bool>();
        private readonly Queue<string> logs = new Queue<string>();
        private readonly Thread readerThread, playbackThread, telemetryThread;
        private long qpcZero, wallZero;
        private long generation;
        private int telemetryPending, telemetryDropped;
        private volatile bool telemetryClosing;
        private string activeRun;
        private long activeRunSession, recentRunSession = Int64.MinValue, observedOutcomeSession = Int64.MinValue;
        private string recentRun, observedOutcome = "";
        private LiveSnapshot activeLastSnapshot;
        private readonly string telemetryDirectory = Path.Combine(Program.DataDirectory, "logs");
        private volatile bool disposed, enabled;
        private LiveSnapshot latest;
        private long latestQpc;
        private PlannerOptions options = new PlannerOptions();
        private int settingsRevision;
        private readonly PlayerStatus status = new PlayerStatus();
        private string previousDetail = "";
        private string releaseError = "";

        public Playback()
        {
            ReanchorClock();
            readerThread = new Thread(ReadLoop) { IsBackground = true, Name = "ADOFAI chart reader" };
            playbackThread = new Thread(PlayLoop) { IsBackground = true, Name = "ADOFAI input scheduler", Priority = ThreadPriority.AboveNormal };
            telemetryThread = new Thread(TelemetryLoop) { IsBackground = true, Name = "ADOFAI telemetry writer" };
            telemetryThread.Start(); readerThread.Start(); playbackThread.Start();
        }

        public bool Enabled { get { return enabled; } }

        public static PlannerOptions CopyOptions(PlannerOptions source)
        {
            return new PlannerOptions { LeftKeys = source.LeftKeys, RightKeys = source.RightKeys,
                Mode = source.Mode, Humanize = source.Humanize, JitterMs = source.JitterMs,
                HoldMinMs = source.HoldMinMs, HoldMaxMs = source.HoldMaxMs,
                ChordSpreadMs = source.ChordSpreadMs, RollThresholdNps = source.RollThresholdNps, Seed = source.Seed };
        }

        public void Configure(PlannerOptions value)
        {
            if (value == null) throw new ArgumentNullException("value");
            Planner.Build(new List<Note>(), value);
            lock (stateLock) { options = CopyOptions(value); settingsRevision++; generation++; }
            changed.Set();
        }

        public void SetEnabled(bool value)
        {
            lock (stateLock) { enabled = value; generation++; status.Enabled = value; if (!value) status.Running = false; }
            if (!value) ReleaseAll();
            if (!value) FinishRun("用户停止");
            Log(value ? "已启用：进入关卡后自动演奏。F10 随时停止。" : "已停止，全部演奏按键已释放。");
            changed.Set();
        }

        public PlayerStatus GetStatus()
        {
            lock (stateLock) return new PlayerStatus { Connected = status.Connected, Ready = status.Ready,
                Enabled = enabled, Running = status.Running, Floor = status.Floor, TotalFloors = status.TotalFloors,
                Song = status.Song, Detail = status.Detail, CurrentKeys = status.CurrentKeys,
                Pitch = status.Pitch, Presses = status.Presses, TelemetryPath = status.TelemetryPath };
        }

        public string[] DrainLogs()
        {
            lock (stateLock) { string[] result = logs.ToArray(); logs.Clear(); return result; }
        }

        public void Log(string text)
        {
            lock (stateLock)
            {
                logs.Enqueue(DateTime.Now.ToString("HH:mm:ss") + "  " + text);
                while (logs.Count > 100) logs.Dequeue();
            }
            EnqueueTelemetry(new TelemetryRecord { Kind = "log", Before = DateTime.Now.Ticks, Message = text });
        }

        private long NowTicks()
        {
            return WallTicksAt(Stopwatch.GetTimestamp());
        }

        private long WallTicksAt(long qpc)
        {
            lock (clockLock) return wallZero + (long)((qpc - qpcZero) * (10000000.0 / Stopwatch.Frequency));
        }

        private void ReanchorClock()
        {
            long before = Stopwatch.GetTimestamp();
            long wall = DateTime.Now.Ticks;
            long after = Stopwatch.GetTimestamp();
            lock (clockLock) { wallZero = wall; qpcZero = before + (after - before) / 2; }
        }

        private static double AgeMilliseconds(long sampledQpc)
        {
            return (Stopwatch.GetTimestamp() - sampledQpc) * (1000.0 / Stopwatch.Frequency);
        }

        private void MonitorClock(bool running)
        {
            double deltaMs = (DateTime.Now.Ticks - NowTicks()) / 10000.0;
            if (running && Math.Abs(deltaMs) > 5)
            {
                StopWithError("系统时钟变动 " + deltaMs.ToString("0.0", CultureInfo.InvariantCulture) + " 毫秒，已停止并重新同步；重开关卡即可。");
                ReanchorClock();
            }
            else if (!running) ReanchorClock();
        }

        private void ReadLoop()
        {
            try
            {
                using (GameReader reader = new GameReader())
                {
                    while (!disposed)
                    {
                        LiveSnapshot snapshot;
                        try { snapshot = reader.Read(); }
                        catch (Exception ex) { snapshot = new LiveSnapshot { Reason = "识别暂不可用：" + ex.Message }; }
                        if (snapshot == null) snapshot = new LiveSnapshot { Reason = "未收到游戏状态。" };
                        lock (stateLock)
                        {
                            if (snapshot.Ready && latest != null && latest.Ready && snapshot.Session != latest.Session) generation++;
                            if (IsTerminal(snapshot.Outcome) && (latest == null || latest.Session != snapshot.Session || latest.Outcome != snapshot.Outcome)) generation++;
                            latest = snapshot; latestQpc = Stopwatch.GetTimestamp();
                            status.Connected = snapshot.Connected; status.Ready = snapshot.Ready;
                            status.Floor = snapshot.Floor; status.TotalFloors = snapshot.TotalFloors;
                            status.Song = String.IsNullOrWhiteSpace(snapshot.Song) ? (snapshot.Connected ? "等待进入关卡" : "等待游戏") : snapshot.Song;
                            status.Pitch = snapshot.Pitch;
                        }
                        lock (telemetryLock)
                            if (activeRun != null && activeRunSession == snapshot.Session) activeLastSnapshot = snapshot;
                        ObserveOutcome(snapshot);
                        if (!snapshot.Connected) FinishRun("游戏连接中断，未观测到结算结果", snapshot);
                        Thread.Sleep(2);
                    }
                }
            }
            catch (Exception ex) { StopWithError("游戏识别线程停止：" + ex.Message); }
        }

        private void Describe(string text, bool running)
        {
            lock (stateLock) { status.Detail = text; status.Running = running; }
            if (text != previousDetail)
            {
                previousDetail = text;
                if (!running) Log(text);
            }
        }

        private void StopWithError(string message)
        {
            lock (stateLock) { enabled = false; generation++; status.Enabled = false; status.Running = false; }
            ReleaseAll(); FinishRun(message); Describe(message, false);
        }

        private void PlayLoop()
        {
            List<ScheduledEvent> plan = null;
            long session = Int64.MinValue;
            long planGeneration = -1;
            int revision = -1, position = 0;
            double plannedPitch = 1;
            bool wasEnabled = false, wasPlaying = false;
            bool outputMarked = false;
            long clockChecked = Stopwatch.GetTimestamp();
            bool precisionRequested = Native.timeBeginPeriod(1) == 0;
            try
            {
                while (!disposed)
                {
                    if (AgeMilliseconds(clockChecked) >= 1000)
                    {
                        MonitorClock(wasPlaying && enabled);
                        clockChecked = Stopwatch.GetTimestamp();
                    }
                    LiveSnapshot snapshot; long sampledQpc, currentGeneration; int configRevision; PlannerOptions configured;
                    lock (stateLock) { snapshot = latest; sampledQpc = latestQpc; currentGeneration = generation; configRevision = settingsRevision; configured = options; }
                    if (snapshot != null && snapshot.Connected && IsTerminal(snapshot.Outcome))
                    {
                        ReleaseAll(); wasPlaying = false;
                        Describe(OutcomeText(snapshot), false);
                        changed.WaitOne(10); continue;
                    }
                    if (!enabled)
                    {
                        ReleaseAll();
                        if (wasEnabled) { FinishRun("演奏已停止"); plan = null; position = 0; }
                        wasEnabled = false; wasPlaying = false;
                        if (snapshot != null && !snapshot.Connected) Describe(snapshot.Reason ?? "等待游戏启动。", false);
                        else if (previousDetail == "" || previousDetail.StartsWith("演奏中") || previousDetail.StartsWith("已完成")) Describe("已就绪，按 F8 启用自动演奏。", false);
                        changed.WaitOne(20); continue;
                    }
                    if (!wasEnabled) { plan = null; position = 0; wasEnabled = true; }
                    if (snapshot == null || !snapshot.Connected || !snapshot.Ready || snapshot.Notes == null)
                    {
                        if (wasPlaying && HasHoldKey()) { StopWithError("长按期间游戏状态不可用，已停止；请重开关卡。"); continue; }
                        ReleaseAll(); wasPlaying = false;
                        Describe(snapshot == null ? "正在连接游戏…" : (snapshot.Reason ?? "等待加载谱面…"), false);
                        changed.WaitOne(10); continue;
                    }
                    // dsh-adofai-cadence: 30 ms was too tight on a busy Windows desktop;
                    // transient frame/GC stalls would abort an otherwise perfect run.
                    if (AgeMilliseconds(sampledQpc) > 250)
                    {
                        if (wasPlaying) StopWithError("游戏状态超过 250 毫秒未更新，已停止以避免误按。请重开关卡后启用。");
                        else Describe("正在读取当前谱面…", false);
                        changed.WaitOne(5); continue;
                    }
                    if (snapshot.Pitch <= 0 || Double.IsNaN(snapshot.Pitch) || Double.IsInfinity(snapshot.Pitch) || snapshot.SongZeroTicks <= 0)
                    {
                        Describe("等待游戏时间轴就绪…", false); changed.WaitOne(5); continue;
                    }
                    if (plan == null || planGeneration != currentGeneration || session != snapshot.Session || revision != configRevision || Math.Abs(plannedPitch - snapshot.Pitch) > 0.000001)
                    {
                        ReleaseAll(); FinishRun("关卡、配置或演奏会话改变"); wasPlaying = false;
                        try
                        {
                            plan = CompilePlan(snapshot, configured); position = 0; outputMarked = false;
                            session = snapshot.Session; revision = configRevision; plannedPitch = snapshot.Pitch; planGeneration = currentGeneration;
                            lock (stateLock) status.Presses = 0;
                            Log("手法就绪：" + snapshot.Notes.Count + " 个音符，" + (plan.Count / 2) + " 次按压。");
                        }
                        catch (Exception ex) { StopWithError("无法生成手法：" + ex.Message); continue; }
                        // Planning may take several frames. Always use a new
                        // snapshot before the first event; never send from this one.
                        continue;
                    }
                    if (!snapshot.Playing || snapshot.Paused)
                    {
                        bool holding = HasHoldKey(); ReleaseAll();
                        if (wasPlaying && holding) { StopWithError("长按期间暂停，已停止并释放按键；请重开关卡后启用。无需调整参数。"); continue; }
                        wasPlaying = false;
                        Describe(snapshot.Paused ? "游戏已暂停；普通音符会随游戏恢复。" : "已识别谱面，等待开始。", false);
                        changed.WaitOne(3); continue;
                    }
                    if (!Native.IsGameForeground(snapshot.GameWindow))
                    {
                        bool holding = HasHoldKey(); ReleaseAll();
                        if (wasPlaying && holding) { StopWithError("长按期间切出游戏，已停止；请重开关卡后启用。"); continue; }
                        wasPlaying = false;
                        Describe("请将游戏切到前台；软件可最小化运行。", false);
                        changed.WaitOne(5); continue;
                    }
                    if (position >= plan.Count)
                    {
                        ReleaseAll();
                        if (!outputMarked) { MarkPlanComplete(snapshot); outputMarked = true; }
                        wasPlaying = false; Describe("按键计划已发完，正在等待游戏结算…", false);
                        changed.WaitOne(5); continue;
                    }
                    if (!wasPlaying) BeginRun(snapshot);
                    wasPlaying = true;
                    ScheduledEvent next = plan[position];
                    long target = ToTicks(snapshot, next.Time);
                    long remaining = target - NowTicks();
                    if (remaining < -1000000 && next.Down)
                    {
                        StopWithError("错过演奏起点超过 100 毫秒，已停止以避免补按。请重开关卡后按 F8。"); continue;
                    }
                    Describe("演奏中 · F10 紧急停止", true);
                    if (remaining > 20000) { changed.WaitOne(1); continue; }
                    if (remaining > 2500) { Thread.Yield(); continue; }
                    if (remaining > 0) { Thread.SpinWait(24); continue; }
                    if (enabled && !disposed && Native.IsGameForeground(snapshot.GameWindow))
                    {
                        try
                        {
                            int count = SendDueBatch(plan, position, session, planGeneration, plannedPitch);
                            position += count;
                            if (count == 0) Thread.Yield();
                        }
                        catch (Exception ex) { StopWithError("输入已停止：" + ex.Message); plan = null; }
                    }
                }
            }
            catch (Exception ex) { StopWithError("演奏线程已停止，请重新打开软件：" + ex.Message); }
            finally { ReleaseAll(); FinishRun("演奏线程结束"); if (precisionRequested) Native.timeEndPeriod(1); }
        }

        private static long ToTicks(LiveSnapshot snapshot, double time)
        {
            return snapshot.SongZeroTicks + (long)Math.Round(time / snapshot.Pitch * 10000000.0);
        }

        private static List<ScheduledEvent> CompilePlan(LiveSnapshot snapshot, PlannerOptions source)
        {
            if (snapshot.AllowedKeys != null && snapshot.AllowedKeys.Count > 0)
            {
                HashSet<int> configuredKeys = new HashSet<int>(Planner.ParseKeys(source.LeftKeys));
                configuredKeys.UnionWith(Planner.ParseKeys(source.RightKeys));
                foreach (int key in configuredKeys)
                    if (!snapshot.AllowedKeys.Contains(key))
                        throw new InvalidOperationException("游戏按键限制器阻止 " + KeyName(key) + "。请在游戏中允许该键，或更换软件中的按键配置。");
            }
            PlannerOptions scaled = CopyOptions(source);
            scaled.JitterMs = Math.Min(100, source.JitterMs * snapshot.Pitch);
            scaled.HoldMinMs = Math.Min(1000, Math.Max(.2, source.HoldMinMs * snapshot.Pitch));
            scaled.HoldMaxMs = Math.Min(1000, Math.Max(scaled.HoldMinMs, source.HoldMaxMs * snapshot.Pitch));
            scaled.ChordSpreadMs = Math.Min(30, source.ChordSpreadMs * snapshot.Pitch);
            scaled.RollThresholdNps = Math.Min(1000, Math.Max(1, source.RollThresholdNps / snapshot.Pitch));
            List<Note> fixedNotes = new List<Note>(snapshot.Notes.Count);
            foreach (Note note in snapshot.Notes)
            {
                double endpoint;
                bool hasEnd = snapshot.HoldEnds != null && snapshot.HoldEnds.TryGetValue(note.Floor, out endpoint);
                fixedNotes.Add(new Note { Floor = note.Floor, Time = note.Time, HoldSeconds = note.HoldSeconds,
                    Beat = note.Beat, BeatSeconds = note.BeatSeconds,
                    JitterLimitSeconds = note.JitterLimitSeconds,
                    RequiredKeys = note.RequiredKeys, ExactTime = note.ExactTime || (snapshot.ExactDownFloors != null && snapshot.ExactDownFloors.Contains(note.Floor)),
                    ReleaseAt = hasEnd ? (double?)snapshot.HoldEnds[note.Floor] : note.ReleaseAt });
            }
            List<KeyStroke> strokes = Planner.Build(fixedNotes, scaled);
            List<ScheduledEvent> result = new List<ScheduledEvent>(strokes.Count * 2);
            Dictionary<int, KeyStroke> previous = new Dictionary<int, KeyStroke>();
            HashSet<int> holds = new HashSet<int>();
            foreach (Note note in fixedNotes) if (note.HoldSeconds > 0 || note.ReleaseAt.HasValue) holds.Add(note.Floor);
            foreach (KeyStroke stroke in strokes)
            {
                if (stroke.Up <= stroke.Down) throw new InvalidOperationException("第 " + stroke.Floor + " 块长按端点无效。");
                KeyStroke prior;
                if (previous.TryGetValue(stroke.VirtualKey, out prior) && prior.Up > stroke.Down)
                    throw new InvalidOperationException("第 " + stroke.Floor + " 块出现同键长按冲突。");
                previous[stroke.VirtualKey] = stroke;
                bool hold = holds.Contains(stroke.Floor);
                result.Add(new ScheduledEvent { Time = stroke.Down, Down = true, Key = stroke.VirtualKey, Floor = stroke.Floor, Hold = hold });
                result.Add(new ScheduledEvent { Time = stroke.Up, Down = false, Key = stroke.VirtualKey, Floor = stroke.Floor, Hold = hold });
            }
            result.Sort(delegate(ScheduledEvent a, ScheduledEvent b)
            {
                int compare = a.Time.CompareTo(b.Time);
                if (compare != 0) return compare;
                if (a.Down != b.Down) return a.Down ? 1 : -1;
                compare = a.Floor.CompareTo(b.Floor);
                return compare != 0 ? compare : a.Key.CompareTo(b.Key);
            });
            return result;
        }

        private bool HasHoldKey()
        {
            lock (keyLock) { foreach (bool hold in downKeys.Values) if (hold) return true; return false; }
        }

        private static bool Eligible(LiveSnapshot snapshot, long sampledQpc, long session, long actualGeneration, long expectedGeneration, double pitch, bool armed, bool shuttingDown)
        {
            return armed && !shuttingDown && snapshot != null && snapshot.Connected && snapshot.Ready && snapshot.Playing && !snapshot.Paused
                && !IsTerminal(snapshot.Outcome)
                && snapshot.Session == session && actualGeneration == expectedGeneration
                && Math.Abs(snapshot.Pitch - pitch) <= 0.000001 && AgeMilliseconds(sampledQpc) <= 250;
        }

        private static List<ScheduledEvent> DueBatch(List<ScheduledEvent> plan, int position, LiveSnapshot snapshot, ICollection<int> ownKeys, out int consumed)
        {
            long target = ToTicks(snapshot, plan[position].Time);
            List<ScheduledEvent> batch = new List<ScheduledEvent>();
            HashSet<int> projected = new HashSet<int>(ownKeys);
            consumed = 0;
            while (position + consumed < plan.Count && ToTicks(snapshot, plan[position + consumed].Time) == target)
            {
                ScheduledEvent item = plan[position + consumed++];
                if (item.Down)
                {
                    if (!projected.Add(item.Key)) throw new InvalidOperationException("按键状态发生重叠，已保护性停止。");
                    batch.Add(item);
                }
                else if (projected.Remove(item.Key)) batch.Add(item);
            }
            return batch;
        }

        private int SendDueBatch(List<ScheduledEvent> plan, int position, long session, long expectedGeneration, double pitch)
        {
            lock (keyLock)
            {
                LiveSnapshot snapshot; long sampledQpc, observedGeneration;
                lock (stateLock) { snapshot = latest; sampledQpc = latestQpc; observedGeneration = generation; }
                if (!Eligible(snapshot, sampledQpc, session, observedGeneration, expectedGeneration, pitch, enabled, disposed)) return 0;
                long target = ToTicks(snapshot, plan[position].Time);
                if (target > NowTicks()) return 0;
                int consumed;
                List<ScheduledEvent> batch = DueBatch(plan, position, snapshot, downKeys.Keys, out consumed);
                if (batch.Count == 0) return consumed;
                // Refresh after building the batch, under the same lock used
                // by emergency release. A newly paused/restarted game wins.
                lock (stateLock) { snapshot = latest; sampledQpc = latestQpc; observedGeneration = generation; }
                if (!Eligible(snapshot, sampledQpc, session, observedGeneration, expectedGeneration, pitch, enabled, disposed)) return 0;
                target = ToTicks(snapshot, plan[position].Time);
                long before = NowTicks();
                if (target > before) return 0;
                foreach (ScheduledEvent item in batch)
                    if (item.Down && before - target > 1000000) throw new InvalidOperationException("事件过期超过 100 毫秒，已停止补按。");
                if (!Native.IsGameForeground(snapshot.GameWindow) || !enabled || disposed || Interlocked.Read(ref generation) != expectedGeneration) return 0;
                int error; long sendQpc, returnedQpc;
                int sent = Native.SendBatch(batch, out error, out sendQpc, out returnedQpc, delegate
                {
                    // INPUT construction can itself be preempted. This guard
                    // runs after it, directly before the sole SendInput call.
                    LiveSnapshot newest; long newestQpc, newestGeneration;
                    lock (stateLock) { newest = latest; newestQpc = latestQpc; newestGeneration = generation; }
                    if (!Eligible(newest, newestQpc, session, newestGeneration, expectedGeneration, pitch, enabled, disposed)) return false;
                    target = ToTicks(newest, plan[position].Time);
                    long now = NowTicks();
                    if (target > now) return false;
                    foreach (ScheduledEvent item in batch)
                        if (item.Down && now - target > 1000000) throw new InvalidOperationException("事件过期超过 100 毫秒，已停止补按。");
                    return Native.IsGameForeground(newest.GameWindow) && enabled && !disposed && Interlocked.Read(ref generation) == expectedGeneration;
                });
                if (sent < 0) return 0;
                before = WallTicksAt(sendQpc);
                long after = WallTicksAt(returnedQpc);
                int downCount = 0;
                for (int i = 0; i < sent; i++)
                {
                    ScheduledEvent item = batch[i];
                    if (item.Down) { downKeys[item.Key] = item.Hold; downCount++; }
                    else downKeys.Remove(item.Key);
                    RecordEvent(item, target, before, after);
                }
                string display = "";
                foreach (int key in downKeys.Keys) display += (display.Length == 0 ? "" : "  ") + KeyName(key);
                lock (stateLock) { status.Presses += downCount; status.CurrentKeys = display.Length == 0 ? "—" : display; }
                if (sent != batch.Count) throw new InvalidOperationException("Windows 仅接受 " + sent + "/" + batch.Count + " 个输入（错误 " + error + "）。请让游戏与软件使用相同权限运行。");
                return consumed;
            }
        }

        private void ReleaseAll()
        {
            lock (keyLock)
            {
                foreach (int key in new List<int>(downKeys.Keys))
                {
                    try { Native.Key(key, false); downKeys.Remove(key); }
                    catch (Exception ex)
                    {
                        if (releaseError != ex.Message) { releaseError = ex.Message; Log("正在重试释放按键：" + ex.Message); }
                    }
                }
                if (downKeys.Count == 0) releaseError = "";
                lock (stateLock) status.CurrentKeys = downKeys.Count == 0 ? "—" : "正在释放…";
            }
        }

        private void EnqueueTelemetry(TelemetryRecord item)
        {
            // Bound diagnostic memory if a drive becomes slow. Event loss is
            // explicit in the activity log; it cannot stall the input thread.
            if (Interlocked.Increment(ref telemetryPending) > 250000 && item.Kind == "event")
            {
                Interlocked.Decrement(ref telemetryPending);
                if (Interlocked.Increment(ref telemetryDropped) == 1)
                    EnqueueTelemetry(new TelemetryRecord { Kind = "log", Before = DateTime.Now.Ticks, Message = "诊断写入积压，已丢弃部分事件记录；演奏不受影响，记录不完整。" });
                return;
            }
            telemetry.Enqueue(item);
            if (item.Kind != "event") telemetryWake.Set();
        }

        private void BeginRun(LiveSnapshot snapshot)
        {
            string run;
            lock (telemetryLock)
            {
                if (activeRun != null) return;
                run = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                activeRun = run;
                activeRunSession = snapshot.Session;
                activeLastSnapshot = snapshot;
                recentRun = run; recentRunSession = snapshot.Session;
                Interlocked.Exchange(ref telemetryDropped, 0);
                EnqueueTelemetry(new TelemetryRecord { Kind = "start", Run = run, Song = snapshot.Song,
                    Before = DateTime.Now.Ticks, Floor = snapshot.Floor, TotalFloors = snapshot.TotalFloors, Pitch = snapshot.Pitch, Session = snapshot.Session });
            }
            string path = Path.Combine(telemetryDirectory, run + ".csv");
            lock (stateLock) status.TelemetryPath = path;
            Log("演奏记录：" + path);
        }

        private void RecordEvent(ScheduledEvent item, long target, long before, long after)
        {
            lock (telemetryLock)
            {
                if (activeRun == null) return;
                EnqueueTelemetry(new TelemetryRecord { Kind = "event", Run = activeRun, Target = target, Before = before, After = after,
                    Floor = item.Floor, Key = item.Key, Down = item.Down });
            }
        }

        private static bool IsTerminal(string outcome)
        {
            return String.Equals(outcome, "Won", StringComparison.Ordinal) || String.Equals(outcome, "Failed", StringComparison.Ordinal);
        }

        private static string OutcomeText(LiveSnapshot snapshot)
        {
            return (snapshot.Outcome == "Won" ? "游戏实际结算：通关" : "游戏实际结算：失败")
                + " · " + snapshot.Floor + " / " + snapshot.TotalFloors
                + (String.IsNullOrWhiteSpace(snapshot.JudgementSummary) ? "" : " · " + snapshot.JudgementSummary);
        }

        private void ObserveOutcome(LiveSnapshot snapshot)
        {
            if (!IsTerminal(snapshot.Outcome)) return;
            bool finish;
            lock (telemetryLock)
            {
                if (observedOutcomeSession == snapshot.Session && observedOutcome == snapshot.Outcome) return;
                observedOutcomeSession = snapshot.Session; observedOutcome = snapshot.Outcome;
                finish = activeRun != null && activeRunSession == snapshot.Session;
                string run = finish ? activeRun : recentRunSession == snapshot.Session ? recentRun : null;
                if (run == null) return;
                if (run != null)
                    EnqueueTelemetry(new TelemetryRecord { Kind = "outcome", Run = run, Before = DateTime.Now.Ticks,
                        Floor = snapshot.Floor, TotalFloors = snapshot.TotalFloors, Outcome = snapshot.Outcome,
                        GameState = snapshot.GameState, Judgement = snapshot.JudgementSummary, Session = snapshot.Session });
            }
            if (finish) { ReleaseAll(); FinishRun("已观测到游戏实际结算", snapshot); }
            if (!enabled) Log(OutcomeText(snapshot));
        }

        private void MarkPlanComplete(LiveSnapshot snapshot)
        {
            lock (telemetryLock)
            {
                if (activeRun == null || activeRunSession != snapshot.Session) return;
                EnqueueTelemetry(new TelemetryRecord { Kind = "marker", Run = activeRun, Before = DateTime.Now.Ticks,
                    Floor = snapshot.Floor, TotalFloors = snapshot.TotalFloors, Message = "plan_output_done; awaiting actual game result" });
            }
        }

        private void FinishRun(string reason, LiveSnapshot observedSnapshot = null)
        {
            LiveSnapshot snapshot;
            lock (stateLock) snapshot = observedSnapshot ?? latest;
            lock (telemetryLock)
            {
                if (activeRun == null) return;
                bool sameSession = snapshot != null && snapshot.Session == activeRunSession;
                if (!sameSession && activeLastSnapshot != null && activeLastSnapshot.Session == activeRunSession)
                {
                    snapshot = activeLastSnapshot; sameSession = true;
                }
                EnqueueTelemetry(new TelemetryRecord { Kind = "end", Run = activeRun, Before = DateTime.Now.Ticks,
                    Floor = snapshot == null ? 0 : snapshot.Floor, TotalFloors = snapshot == null ? 0 : snapshot.TotalFloors,
                    Message = reason, Dropped = Interlocked.CompareExchange(ref telemetryDropped, 0, 0),
                    Outcome = sameSession && IsTerminal(snapshot.Outcome) ? snapshot.Outcome : "Unknown",
                    GameState = snapshot == null ? -1 : snapshot.GameState, Judgement = sameSession ? snapshot.JudgementSummary : "", Session = activeRunSession });
                activeRun = null;
            }
        }

        private sealed class RunWriter : IDisposable
        {
            public StreamWriter Writer;
            public int Downs, Events;
            public double Sum, Minimum = Double.PositiveInfinity, Maximum = Double.NegativeInfinity;
            public void Dispose() { if (Writer != null) Writer.Dispose(); }
        }

        private static string Csv(string text)
        {
            return "\"" + (text ?? "").Replace("\"", "\"\"") + "\"";
        }

        private void TelemetryLoop()
        {
            Dictionary<string, RunWriter> runs = new Dictionary<string, RunWriter>();
            try
            {
                Directory.CreateDirectory(telemetryDirectory);
                using (StreamWriter activity = new StreamWriter(Path.Combine(telemetryDirectory, "activity.log"), true, Encoding.UTF8))
                {
                    while (!telemetryClosing || !telemetry.IsEmpty)
                    {
                        TelemetryRecord item;
                        int drained = 0;
                        while (drained++ < 4096 && telemetry.TryDequeue(out item))
                        {
                            Interlocked.Decrement(ref telemetryPending);
                            if (item.Kind == "log")
                            {
                                activity.WriteLine(new DateTime(item.Before).ToString("O", CultureInfo.InvariantCulture) + " " + item.Message);
                                continue;
                            }
                            RunWriter run;
                            if (item.Kind == "start")
                            {
                                run = new RunWriter { Writer = new StreamWriter(Path.Combine(telemetryDirectory, item.Run + ".csv"), false, Encoding.UTF8) };
                                runs[item.Run] = run;
                                run.Writer.WriteLine("# song=" + Csv(item.Song) + ",pitch=" + item.Pitch.ToString("R", CultureInfo.InvariantCulture) + ",session=" + item.Session + ",start_floor=" + item.Floor + ",total_floors=" + item.TotalFloors);
                                run.Writer.WriteLine("# timing is SendInput request time; this does not measure the game's judgement or physical keyboard arrival");
                                run.Writer.WriteLine("floor,key,action,planned_local_ticks,send_begin_local_ticks,send_end_local_ticks,request_lateness_ms,send_call_ms");
                                continue;
                            }
                            if (item.Run == null) continue;
                            if (item.Kind == "outcome")
                            {
                                string actual = "actual_outcome=" + item.Outcome + ",game_state=" + item.GameState + ",session=" + item.Session + ",actual_end_floor=" + item.Floor + ",total_floors=" + item.TotalFloors + ",judgements=" + Csv(item.Judgement);
                                if (runs.TryGetValue(item.Run, out run)) run.Writer.WriteLine("# " + actual);
                                else File.AppendAllText(Path.Combine(telemetryDirectory, item.Run + ".csv"), "# " + actual + Environment.NewLine, Encoding.UTF8);
                                activity.WriteLine(new DateTime(item.Before).ToString("O", CultureInfo.InvariantCulture) + " RESULT " + item.Run + " " + actual);
                                continue;
                            }
                            if (!runs.TryGetValue(item.Run, out run)) continue;
                            if (item.Kind == "event")
                            {
                                double lag = (item.Before - item.Target) / 10000.0;
                                run.Events++;
                                if (item.Down) { run.Downs++; run.Sum += lag; run.Minimum = Math.Min(run.Minimum, lag); run.Maximum = Math.Max(run.Maximum, lag); }
                                run.Writer.WriteLine(item.Floor + "," + item.Key + "," + (item.Down ? "down" : "up") + "," + item.Target + "," + item.Before + "," + item.After + "," + lag.ToString("F4", CultureInfo.InvariantCulture) + "," + ((item.After - item.Before) / 10000.0).ToString("F4", CultureInfo.InvariantCulture));
                            }
                            else if (item.Kind == "marker")
                            {
                                run.Writer.WriteLine("# marker=" + Csv(item.Message) + ",floor=" + item.Floor + ",total_floors=" + item.TotalFloors);
                            }
                            else if (item.Kind == "end")
                            {
                                string summary = "reason=" + Csv(item.Message) + ",outcome=" + item.Outcome + ",game_state=" + item.GameState + ",end_floor=" + item.Floor + ",total_floors=" + item.TotalFloors + ",judgements=" + Csv(item.Judgement) + ",logged_down_count=" + run.Downs + ",logged_event_count=" + run.Events + ",dropped_event_records=" + item.Dropped;
                                if (run.Downs > 0) summary += ",down_request_lateness_min_ms=" + run.Minimum.ToString("F4", CultureInfo.InvariantCulture) + ",avg_ms=" + (run.Sum / run.Downs).ToString("F4", CultureInfo.InvariantCulture) + ",max_ms=" + run.Maximum.ToString("F4", CultureInfo.InvariantCulture);
                                run.Writer.WriteLine("# " + summary);
                                activity.WriteLine(new DateTime(item.Before).ToString("O", CultureInfo.InvariantCulture) + " RUN " + item.Run + " " + summary);
                                run.Dispose(); runs.Remove(item.Run);
                            }
                        }
                        activity.Flush();
                        foreach (RunWriter run in runs.Values) run.Writer.Flush();
                        if (!telemetryClosing && telemetry.IsEmpty) telemetryWake.WaitOne(200);
                    }
                }
            }
            catch (Exception ex)
            {
                lock (stateLock) logs.Enqueue("诊断日志写入失败：" + ex.Message);
            }
            finally { foreach (RunWriter run in runs.Values) run.Dispose(); }
        }

        public static string KeyName(int code)
        {
            if (code >= 65 && code <= 90 || code >= 48 && code <= 57) return ((char)code).ToString();
            if (code == 32) return "SPACE";
            if (code >= 112 && code <= 123) return "F" + (code - 111);
            switch (code) { case 186: return ";"; case 187: return "="; case 188: return ","; case 189: return "-"; case 190: return "."; case 191: return "/"; case 192: return "`"; case 219: return "["; case 220: return "\\"; case 221: return "]"; case 222: return "'"; }
            return "VK " + code;
        }

        public static string RunSelfTest()
        {
            LiveSnapshot sample = new LiveSnapshot { Pitch = 2, SongZeroTicks = 100000000,
                Notes = new List<Note> { new Note { Floor = 1, Time = 1, HoldSeconds = .5 }, new Note { Floor = 3, Time = 2, RequiredKeys = 2 } },
                HoldEnds = new Dictionary<int, double> { { 1, 1.5 } }, ExactDownFloors = new HashSet<int> { 1 } };
            List<ScheduledEvent> result = CompilePlan(sample, new PlannerOptions { Humanize = true, Seed = 19 });
            if (result.Count != 6 || result[0].Time != 1 || result[1].Time != 1.5 || result[1].Down)
                throw new Exception("Exact hold/timeline test failed.");
            if (ToTicks(sample, 2) != 110000000) throw new Exception("Pitch/ticks mapping test failed.");
            for (int i = 1; i < result.Count; i++) if (result[i].Time < result[i - 1].Time) throw new Exception("Event order test failed.");
            return "PASS: exact hold endpoints, exact chained down, chord count, pitch/tick conversion and sorted scheduler events.";
        }

        public void Dispose()
        {
            if (disposed) return;
            lock (stateLock) { disposed = true; enabled = false; generation++; }
            ReleaseAll(); changed.Set();
            playbackThread.Join(1500); readerThread.Join(1500);
            FinishRun("软件退出"); telemetryClosing = true; telemetryWake.Set(); telemetryThread.Join(2500);
        }

        private static class Native
        {
            [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint Type; public INPUTUNION Union; }
            [StructLayout(LayoutKind.Explicit)] private struct INPUTUNION
            {
                [FieldOffset(0)] public KEYBDINPUT Keyboard;
                [FieldOffset(0)] public MOUSEINPUT Mouse;
            }
            [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort Vk, Scan; public uint Flags, Time; public UIntPtr Extra; }
            [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
            [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
            [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint kind);
            [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
            [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
            [DllImport("winmm.dll")] internal static extern uint timeBeginPeriod(uint period);
            [DllImport("winmm.dll")] internal static extern uint timeEndPeriod(uint period);

            internal static bool IsGameForeground(IntPtr game)
            {
                if (game == IntPtr.Zero) return false;
                IntPtr foreground = GetForegroundWindow();
                if (foreground == IntPtr.Zero) return false;
                uint a, b; GetWindowThreadProcessId(game, out a); GetWindowThreadProcessId(foreground, out b);
                return a != 0 && a == b;
            }

            internal static void Key(int key, bool down)
            {
                int error; long started, finished;
                if (SendBatch(new List<ScheduledEvent> { new ScheduledEvent { Key = key, Down = down } }, out error, out started, out finished) != 1)
                    throw new InvalidOperationException("Windows 未接受输入（错误 " + error + "）。请让游戏和软件使用相同权限运行。");
            }

            private static INPUT MakeInput(int key, bool down)
            {
                uint scan = MapVirtualKey((uint)key, 0);
                if (scan == 0) throw new InvalidOperationException("当前键盘布局无法映射 " + KeyName(key));
                uint flags = 8U | (down ? 0U : 2U);
                if (key == 111) flags |= 1; // numpad divide uses E0 scan code
                return new INPUT { Type = 1, Union = new INPUTUNION { Keyboard = new KEYBDINPUT { Scan = (ushort)scan, Flags = flags } } };
            }

            internal static int SendBatch(List<ScheduledEvent> events, out int error, out long startedQpc, out long finishedQpc, Func<bool> guard = null)
            {
                INPUT[] inputs = new INPUT[events.Count];
                for (int i = 0; i < events.Count; i++) inputs[i] = MakeInput(events[i].Key, events[i].Down);
                int inputSize = Marshal.SizeOf(typeof(INPUT));
                if (guard != null && !guard())
                {
                    startedQpc = finishedQpc = Stopwatch.GetTimestamp(); error = 0; return -1;
                }
                startedQpc = Stopwatch.GetTimestamp();
                int sent = (int)SendInput((uint)inputs.Length, inputs, inputSize);
                finishedQpc = Stopwatch.GetTimestamp();
                error = sent == inputs.Length ? 0 : Marshal.GetLastWin32Error();
                return sent;
            }
        }
    }
}
