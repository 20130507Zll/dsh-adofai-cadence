using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using System.Web.Script.Serialization;

namespace AdofaiAutoPlayer
{
    public sealed class LiveSnapshot
    {
        public bool Connected, Ready, Playing, Paused;
        public int Floor, TotalFloors;
        public int GameState;
        public string Outcome = "", JudgementSummary = "";
        public string Song = "等待游戏", Reason = "";
        public double Pitch = 1;
        public long SongZeroTicks, Session;
        public List<Note> Notes = new List<Note>();
        public IntPtr GameWindow;
        public Dictionary<int,double> HoldEnds = new Dictionary<int,double>();
        public HashSet<int> ExactDownFloors = new HashSet<int>();
        public HashSet<int> AllowedKeys;
    }

    // Reads Mono metadata and the active level from the game process.
    public sealed class GameReader : IDisposable
    {
        private const string MonoHash = "d5f7dd6aa2f367a220a6c61a6e85afade4db7730139779bcd869bcdf69fa1d79";
        private Process game;
        private RemoteMemory mem;
        private long mono, image, domain;
        private int domainId;
        private readonly Dictionary<string, RemoteClass> classes = new Dictionary<string, RemoteClass>();
        private RemoteClass controllerType, conductorType, makerType, floorType, inputType, calibrationType, gcsType;
        private long sequence, previousList, previousController;
        private int previousFloor = -1, previousState = -1, previousCount;
        private DateTime nextAttach;
        private List<Note> notes;
        private Dictionary<int,double> holdEnds;
        private HashSet<int> exactDown;
        private double pitch = 1;
        private string chartReason = "";
        private int multiTapMode;
        private string gameDirectory, chartTitle = "当前关卡";
        private bool asynchronousPreference = true;
        private long nextJudgementRead;
        private int judgementState = -1;
        private string judgementSummary = "";
        private HashSet<int> allowedKeys;

        public LiveSnapshot Read()
        {
            LiveSnapshot s = new LiveSnapshot();
            try
            {
                if (game == null || game.HasExited)
                {
                    Dispose();
                    if (DateTime.UtcNow < nextAttach) return s;
                    nextAttach = DateTime.UtcNow.AddSeconds(1);
                    try { if (!Attach()) return s; }
                    catch { Dispose(); throw; }
                }
                s.Connected = true; s.GameWindow = game.MainWindowHandle;
                long controller = Instance(controllerType, "_instance");
                long conductor = Instance(conductorType, "_instance");
                long maker = Instance(makerType, "_instance");
                if (!ValidUnityObject(controller) || !ValidUnityObject(conductor) || !ValidUnityObject(maker))
                { s.Reason = "游戏正在切换场景"; return s; }
                byte[] cb = mem.Read(controller, controllerType.Size);
                byte[] db = mem.Read(conductor, conductorType.Size);
                int state = StateOf(controller);
                s.GameState = state;
                s.Outcome = state == 5 || state == 6 ? "Failed" : "";
                s.Session = sequence;
                s.JudgementSummary = ReadJudgement(controller, cb, state);
                int current = I(cb, controllerType["currentSeqID"]);
                bool paused = B(cb, controllerType["_paused"]);
                s.Paused = paused;
                s.Floor = current;
                s.Song = ManagedString(P(cb, controllerType["levelName"]));
                if (string.IsNullOrWhiteSpace(s.Song)) s.Song = "当前关卡";
                s.Song = System.Text.RegularExpressions.Regex.Replace(s.Song, "<[^>]+>", "");
                if (!B(cb, controllerType["gameworld"]))
                { s.Outcome = ""; s.Reason = "等待进入关卡"; previousState = state; return s; }
                long list = mem.Pointer(maker + makerType["listFloors"]);
                if (list == 0) { s.Reason = "等待谱面加载"; return s; }
                int count = mem.Int32(list + 24);
                if (count < 2 || count > 500000) { s.Reason = "等待有效谱面"; return s; }
                s.TotalFloors = count - 1;
                if (state == 7 && current >= count - 1) s.Outcome = "Won";
                bool newChart = list != previousList || controller != previousController || count != previousCount;
                bool restart = current < previousFloor || (state == 2 && previousState != 2);
                // State enum is validated against the installed managed image.
                if (newChart || restart || notes == null || chartReason == "等待游戏生成音符时间轴")
                {
                    sequence++;
                    RefreshPreferences();
                    long gameConstants = gcsType.StaticData();
                    ReadChart(list, count, Math.Max(0, current), F(db, conductorType["bpm"]),
                        mem.Int32(gameConstants + gcsType["hitMarginLimit"]),
                        BitConverter.ToSingle(mem.Read(gameConstants + gcsType["currentSpeedTrial"],4),0));
                    chartTitle = FindSongTitle(s.Song);
                    previousList = list; previousController = controller; previousCount = count;
                }
                previousFloor = current; previousState = state;
                s.Session = sequence; s.Notes = notes; s.HoldEnds = holdEnds; s.ExactDownFloors = exactDown;
                s.AllowedKeys = allowedKeys;
                s.Song = chartTitle;
                s.Pitch = pitch;
                if (chartReason.Length != 0) { s.Reason = chartReason; return s; }
                if (gcsType.ReadStaticByte("d_oldConductor") || gcsType.ReadStaticByte("d_webglConductor"))
                { s.Reason = "当前启用了旧版音乐时钟，暂不支持"; return s; }
                RemoteClass playerManager = Type("scrPlayerManager");
                if (B(cb, controllerType["independentPlayers"]) || mem.Int32(playerManager.StaticData()+playerManager["playerCount"]) > 1)
                { s.Reason = "当前为多人合作模式，暂不支持"; return s; }
                if (HasBlockingInputEvent(P(cb, controllerType["inputEventFfx"])))
                { s.Reason = "当前按键机关会吞掉演奏输入，暂不支持此机关段"; return s; }
                long inputStatic = inputType.StaticData();
                byte[] ib = mem.Read(inputStatic, 112);
                long frameTick = L(ib, inputType["currFrameTick"]);
                long offsetTick = L(ib, inputType["offsetTick"]);
                if (!B(ib,inputType["offsetTickUpdated"]) || frameTick < DateTime.Now.Ticks - 50000000L)
                {
                    s.Reason = paused ? "谱面已识别，等待游戏开始" : !asynchronousPreference ?
                        "请在游戏设置中启用「异步输入」；首次设置一次即可" : "等待游戏异步时钟启动，请保持游戏在前台";
                    return s;
                }
                long calBase = conductorType.StaticData() + conductorType["currentPreset"];
                int inputOffsetMs = mem.Int32(calBase + calibrationType["inputOffset"] - 16);
                if (Math.Abs(inputOffsetMs) > 2000) throw new InvalidDataException("音频校准数值异常");
                double dspSong = D(db,conductorType["dspTimeSong"]);
                double addOffset = D(db,conductorType["addoffset"]);
                double dspNow = D(db,conductorType["dspTime"]);
                double targetZero = dspSong + addOffset / pitch + inputOffsetMs / 1000.0;
                if (!Finite(targetZero) || !Finite(dspNow) || targetZero < -100000 || targetZero > 1e9)
                    throw new InvalidDataException("音乐时钟尚未就绪");
                s.SongZeroTicks = offsetTick + (long)Math.Round(targetZero * 10000000.0);
                s.Ready = true;
                s.Playing = state == 4 && !paused && !B(cb,controllerType["isCutscene"]);
                // A transition during a remote snapshot must not publish an
                // apparently playable frame from the previous state.
                if (StateOf(controller) != state) { s.Ready = s.Playing = false; s.Outcome = ""; s.Reason = "游戏状态正在切换"; return s; }
                s.Reason = s.Outcome == "Won" ? "游戏已判定通关" : s.Outcome == "Failed" ? "本局已结束，等待重开" :
                    paused ? "游戏已暂停" : s.Playing ? "已同步游戏时间轴" : "已识别谱面，等待游戏开始";
                return s;
            }
            catch (Exception ex)
            {
                s.Ready = s.Playing = false;
                s.Outcome = ""; // A partial scene snapshot is not a result.
                s.Reason = "读取状态：" + ex.Message;
                if (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) Dispose();
                return s;
            }
        }
        private bool Attach()
        {
            Process[] targets = Process.GetProcessesByName("A Dance of Fire and Ice");
            if (targets.Length == 0) return false;
            if (targets.Length != 1) throw new InvalidOperationException("发现多个游戏进程，请只保留一个");
            game = targets[0];
            gameDirectory = Path.GetDirectoryName(game.MainModule.FileName);
            ProcessModule module = null;
            foreach (ProcessModule candidate in game.Modules)
                if (candidate.ModuleName.Equals("mono-2.0-bdwgc.dll", StringComparison.OrdinalIgnoreCase)) module = candidate;
            if (module == null) { game.Dispose(); game = null; return false; }
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(module.FileName))
            {
                string hash = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                if (hash != MonoHash) throw new InvalidOperationException("游戏 Mono 版本尚未适配；已停止读取，需更新软件适配");
            }
            mem = new RemoteMemory(game.Id); mono = module.BaseAddress.ToInt64();
            domain = mem.Pointer(mono + 0x73ff80); domainId = mem.Int32(domain + 0x94);
            if (domainId < 0 || domainId > 32) throw new InvalidDataException("Mono 域编号不兼容");
            long node = mem.Pointer(mono + 0x73ff90);
            for (int i = 0; node != 0 && i < 4096; i++, node = mem.Pointer(node + 8))
            {
                long assembly = mem.Pointer(node);
                long candidate = mem.Pointer(assembly + 0x60);
                if (mem.CString(mem.Pointer(candidate + 0x30)) == "Assembly-CSharp") { image = candidate; break; }
            }
            if (image == 0) { Dispose(); return false; }
            LoadClasses();
            controllerType = Type("scrController"); conductorType = Type("scrConductor"); makerType = Type("scrLevelMaker");
            floorType = Type("scrFloor"); inputType = Type("AsyncInputManager"); calibrationType = Type("CalibrationPreset"); gcsType = Type("GCS");
            RefreshPreferences();
            return true;
        }
        private void RefreshPreferences()
        {
            multiTapMode = 0;
            asynchronousPreference = true;
            string path = Path.Combine(gameDirectory,"User","data.sav");
            try
            {
                Dictionary<string,object> values = new JavaScriptSerializer { MaxJsonLength = 16000000 }.Deserialize<Dictionary<string,object>>(File.ReadAllText(path));
                object value;
                if(values.TryGetValue("multitapTileBehavior",out value)) multiTapMode = Convert.ToInt32(value);
                if(values.TryGetValue("useAsynchronousInput",out value)) asynchronousPreference = Convert.ToBoolean(value);
            }
            catch(IOException) { }
            catch(ArgumentException) { }
            // The game caches preferences in PlayerPrefsJson. Read the live
            // values as the authority; its data.sav can lag the current session.
            RemoteClass prefsClass = Type("PlayerPrefsJson");
            long files = mem.Pointer(prefsClass.StaticData()+prefsClass["files"]);
            foreach(long entry in DictionaryEntries(files))
            {
                if(mem.Int32(entry+8)!=0) continue; // General preferences file.
                long prefs=mem.Pointer(entry+16);
                long dictionary=mem.Pointer(prefs+prefsClass["dict"]);
                foreach(long item in DictionaryEntries(dictionary))
                {
                    string name=ManagedString(mem.Pointer(item+8));
                    long value=mem.Pointer(item+16);
                    if(name=="multitapTileBehavior" && value!=0) multiTapMode=mem.Int32(value+16);
                    if(name=="useAsynchronousInput" && value!=0) asynchronousPreference=mem.Read(value+16,1)[0]!=0;
                }
                break;
            }
            allowedKeys = ReadAllowedKeys();
        }
        private HashSet<int> ReadAllowedKeys()
        {
            RemoteClass persistence = Type("Persistence"), keysType = Type("KeysSetting");
            long setting = Instance(persistence, "keyLimiterKeys");
            long cache = setting == 0 ? 0 : mem.Pointer(setting + keysType["_asyncKeysCache"]);
            HashSet<int> result = new HashSet<int>();
            if (cache != 0)
            {
                // HashSet<ushort> layout verified against this pinned Mono ABI.
                byte[] header = mem.Read(cache, 64);
                int count = I(header, 48), last = I(header, 52), version = I(header, 60);
                long slots = P(header, 24);
                if (count < 0 || count > 1024 || last < count || last > 4096)
                    throw new InvalidDataException("游戏按键限制器正在更新");
                if (last > 0)
                {
                    if (slots == 0 || mem.Int64(slots + 24) < last) throw new InvalidDataException("游戏按键限制器数据无效");
                    byte[] entries = mem.Read(slots + 32, last * 12);
                    for (int i = 0; i < last; i++) if (I(entries, i * 12) >= 0) result.Add(BitConverter.ToUInt16(entries, i * 12 + 8));
                }
                if (result.Count != count || mem.Int32(cache + 60) != version)
                    throw new InvalidDataException("游戏按键限制器正在更新");
                return result;
            }
            // Before the game's lazy cache is initialized, its non-synced
            // limiter setting lives in Unity PlayerPrefs, not data.sav.
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\7th Beat Games\A Dance of Fire and Ice"))
            {
                if (key == null) return result;
                foreach (string name in key.GetValueNames())
                {
                    if (name != "keyLimiterKeys_async" && !name.StartsWith("keyLimiterKeys_async_h", StringComparison.Ordinal)) continue;
                    object value = key.GetValue(name);
                    string json = value is byte[] ? Encoding.UTF8.GetString((byte[])value).TrimEnd('\0') : value as string;
                    if (json == null) throw new InvalidDataException("游戏按键限制器配置格式不兼容");
                    object[] numbers = new JavaScriptSerializer().Deserialize<object[]>(json);
                    if (numbers == null || numbers.Length > 1024) throw new InvalidDataException("游戏按键限制器列表无效");
                    foreach (object number in numbers) result.Add(Convert.ToUInt16(number));
                    break;
                }
            }
            return result;
        }
        private bool HasBlockingInputEvent(long events)
        {
            if (events == 0 || mem.Int64(events + 24) < 1) return false;
            long down = mem.Pointer(events + 32);
            if (down == 0 || mem.Int64(down + 24) < 4) return false;
            byte[] bindings = mem.Read(down + 32, 32);
            long any = P(bindings, 0);
            RemoteClass effect = Type("ffxSetInputEventPlus");
            // Any takes precedence, including a harmless Any binding which
            // shields more specific bindings. Up events cannot swallow downs.
            if (ValidUnityObject(any)) return mem.Read(any + effect["ignoreInput"], 1)[0] != 0;
            for (int i = 1; i <= 3; i++)
            {
                long binding = P(bindings, i * 8);
                if (ValidUnityObject(binding) && mem.Read(binding + effect["ignoreInput"], 1)[0] != 0) return true;
            }
            return false;
        }
        private IEnumerable<long> DictionaryEntries(long dictionary)
        {
            if(dictionary==0) yield break;
            int count=mem.Int32(dictionary+64);
            long entries=mem.Pointer(dictionary+24);
            if(count==0) yield break;
            if(count<0 || count>100000 || entries==0 || mem.Int64(entries+24)<count)
                throw new InvalidDataException("游戏设置字典正在变化");
            for(int i=0;i<count;i++)
            {
                long item=entries+32+i*24;
                if(mem.Int32(item)>=0) yield return item;
            }
        }
        private string FindSongTitle(string fallback)
        {
            try
            {
                RemoteClass scene = Type("scnGame");
                long instance = Instance(scene,"instance");
                if(instance!=0)
                {
                    long data=mem.Pointer(instance+scene["levelData"]);
                    if(data!=0)
                    {
                        RemoteClass ld=Type("ADOFAI.LevelData"), le=Type("ADOFAI.LevelEvent");
                        long levelSettings=mem.Pointer(data+ld["levelSettings"]);
                        long settingsData=mem.Pointer(levelSettings+le["data"]);
                        foreach(long entry in DictionaryEntries(settingsData))
                        {
                            if(ManagedString(mem.Pointer(entry+8))!="song") continue;
                            string title=ManagedString(mem.Pointer(entry+16));
                            title=System.Text.RegularExpressions.Regex.Replace(title,"<[^>]+>","");
                            if(!string.IsNullOrWhiteSpace(title)) return title;
                        }
                    }
                    string path=ManagedString(mem.Pointer(instance+scene["levelPath"]));
                    if(Directory.Exists(path)) path=Path.Combine(path,"main.adofai");
                    if(File.Exists(path))
                    {
                        string content=File.ReadAllText(path);
                        System.Text.RegularExpressions.Match match=System.Text.RegularExpressions.Regex.Match(content,"\\\"song\\\"\\s*:\\s*(\\\"(?:\\\\.|[^\\\"\\\\])*\\\")");
                        if(match.Success)
                        {
                            string title=new JavaScriptSerializer().Deserialize<string>(match.Groups[1].Value);
                            title=System.Text.RegularExpressions.Regex.Replace(title,"<[^>]+>","");
                            if(!string.IsNullOrWhiteSpace(title)) return title;
                        }
                        return Path.GetFileNameWithoutExtension(path);
                    }
                }
            }
            catch(Exception) { }
            return fallback=="scnGame" || fallback=="scnEditor" ? "编辑器当前谱面" : fallback;
        }
        private static int ReadPreference(string name, int fallback)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\7th Beat Games\A Dance of Fire and Ice"))
            {
                if (key != null) foreach (string entry in key.GetValueNames())
                    if (entry.StartsWith(name + "_h", StringComparison.OrdinalIgnoreCase) || entry.Equals(name,StringComparison.OrdinalIgnoreCase))
                    { object value=key.GetValue(entry); if (value is int) return (int)value; }
            }
            return fallback;
        }
        private void LoadClasses()
        {
            classes.Clear();
            long cache = image + 0x4d0; int size = mem.Int32(cache + 0x18); long buckets = mem.Pointer(cache + 0x20);
            if (size < 1 || size > 200000) throw new InvalidDataException("Mono 类型缓存不兼容");
            byte[] pointers = mem.Read(buckets, size * 8);
            HashSet<long> seen = new HashSet<long>();
            for (int i = 0; i < size; i++)
            {
                long klass = P(pointers,i*8);
                for (int chain = 0; klass != 0 && chain < 256; chain++)
                {
                    if (!seen.Add(klass)) break;
                    string name = mem.CString(mem.Pointer(klass + 0x48));
                    string ns = mem.CString(mem.Pointer(klass + 0x50));
                    string full = ns.Length == 0 ? name : ns + "." + name;
                    if (!classes.ContainsKey(full)) classes.Add(full,new RemoteClass(this,klass));
                    klass = mem.Pointer(klass + 0x108);
                }
            }
        }
        private RemoteClass Type(string name)
        {
            RemoteClass result;
            if (!classes.TryGetValue(name, out result)) throw new InvalidDataException("尚未找到游戏类型 " + name);
            result.Load(); return result;
        }
        private long Instance(RemoteClass type, string name) { return mem.Pointer(type.StaticData() + type[name]); }
        private int StateOf(long controller)
        {
            // Read the actual state machine. controller.currentState is only a
            // UI cache and some existing mods bypass the Update that refreshes it.
            long engine=mem.Pointer(controller+Type("MonsterLove.StateMachine.StateBehaviour")["_stateMachine"]);
            if(engine==0)return 0;
            long mapping=mem.Pointer(engine+Type("MonsterLove.StateMachine.StateEngine")["currentState"]);
            if(mapping==0)return 0;
            long boxed=mem.Pointer(mapping+Type("MonsterLove.StateMachine.StateMapping")["state"]);
            return boxed==0?0:mem.Int32(boxed+16);
        }
        private bool ValidUnityObject(long ptr) { return ptr != 0 && mem.Pointer(ptr + 16) != 0; }
        private string ReadJudgement(long controller, byte[] cb, int state)
        {
            long now = Stopwatch.GetTimestamp();
            if (state == judgementState && now < nextJudgementRead) return judgementSummary;
            judgementState = state; nextJudgementRead = now + Stopwatch.Frequency / 20;
            try
            {
                RemoteClass constants = Type("RDConstants"), mistakes = Type("scrMistakesManager"), trackerType = Type("scrMarginTracker");
                long data = Instance(constants, "internalData");
                bool automatic = data != 0 && mem.Read(data + constants["auto"], 1)[0] != 0;
                long trackers = mem.Pointer(mistakes.StaticData() + mistakes["marginTrackers"]);
                if (trackers == 0 || mem.Int64(trackers + 24) < 1) return judgementSummary = "判定记录尚未就绪";
                long tracker = mem.Pointer(trackers + 32);
                byte[] record = mem.Read(tracker, trackerType.Size);
                long margins = P(record, trackerType["hitMarginsCount"]);
                if (margins == 0 || mem.Int64(margins + 24) != 16) return judgementSummary = "判定数组尚未就绪";
                byte[] values = mem.Read(margins + 32, 64);
                string[] names = { "TooEarly", "VeryEarly", "EarlyPerfect", "PerfectMinus", "XPerfect", "PerfectPlus", "LatePerfect", "VeryLate", "TooLate", "Multipress", "FailMiss", "FailOverload", "Auto", "OverPress", "Midspin", "FailedFloor" };
                StringBuilder result = new StringBuilder();
                result.Append("deaths=").Append(I(record, trackerType["deaths"]));
                result.Append("; noFail=").Append(B(cb, controllerType["noFail"]));
                result.Append("; builtInAuto=").Append(automatic);
                result.Append("; benchmark=").Append(B(cb, controllerType["benchmarkMode"]));
                result.Append("; checkpoint=").Append(B(cb, controllerType["startedFromCheckpoint"]));
                result.Append("; startFloor=").Append(I(record, trackerType["startSeqID"]));
                for (int i = 0; i < 16; i++) result.Append("; ").Append(names[i]).Append('=').Append(I(values, i * 4));
                return judgementSummary = result.ToString();
            }
            catch (Exception ex) { return judgementSummary = "判定读取未完成：" + ex.Message; }
        }
        internal static double NaturalWindow(double bpm,double speed,double pitch,double margin,int limit,double speedTrial)
        {
            double effectiveBpm = bpm * speed;
            if (!Finite(effectiveBpm) || effectiveBpm <= 0 || !Finite(margin) || margin < 0 || !Finite(speedTrial) || speedTrial <= 0)
                return 0; // Unknown margins keep exact timing instead of guessing.
            double x = Math.Max(1.0/60, 12.5/(3*effectiveBpm));
            double edge = limit == 2 ? Math.Max(.025, Math.Max(.020/speedTrial, 30*margin/(3*effectiveBpm*pitch)))
                : Math.Max(.025, Math.Max(.030/speedTrial, 45*margin/(3*effectiveBpm*pitch)));
            // Reserve a quarter of the accepted window for input latency and
            // clock sampling. The core also limits jitter by local note density.
            return Math.Max(x,edge)*.75*pitch;
        }
        private void ReadChart(long list,int count,int start,double bpm,int marginLimit,double speedTrial)
        {
            notes = new List<Note>(); holdEnds = new Dictionary<int,double>(); exactDown = new HashSet<int>(); chartReason = "";
            long items = mem.Pointer(list + 16);
            long capacity = mem.Int64(items + 24);
            if (capacity < count || capacity > 1000000) throw new InvalidDataException("谱面列表正在变化");
            byte[] pointers = mem.Read(items + 32, count * 8);
            List<FloorData> floors = new List<FloorData>(count);
            pitch = 1;
            bool pitchFound = false;
            for (int i=0;i<count;i++)
            {
                long ptr = P(pointers,i*8);
                byte[] b = mem.Read(ptr,floorType.Size);
                FloorData f = new FloorData(); f.Id = I(b,floorType["seqID"]); f.Time = D(b,floorType["entryTime"]);
                f.Hold = I(b,floorType["holdLength"]); f.Keys = I(b,floorType["tapsNeeded"]);
                f.MidSpin = B(b,floorType["midSpin"]); f.Auto = B(b,floorType["shouldBeAutoPlayed"]);
                f.Free = B(b,floorType["freeroam"]) || B(b,floorType["freeroamGenerated"]);
                f.Landable = B(b,floorType["isLandable"]);
                f.Speed = F(b,floorType["speed"]); f.Margin = D(b,floorType["marginScale"]);
                if (f.Id != i || !Finite(f.Time) || Math.Abs(f.Time)>1e8) throw new InvalidDataException("谱面尚未加载完毕");
                // The engine's beat coordinate already includes holds,
                // midspins and planet changes. It leaves the last floor unset.
                f.Beat = i < count-1 ? D(b,floorType["entryBeat"])
                    : floors[i-1].Beat + (f.Time-floors[i-1].Time)*bpm*floors[i-1].Speed/60;
                double adjusted = D(b,floorType["entryTimePitchAdj"]);
                if (i>0 && f.Time>0.001 && adjusted>0.001)
                {
                    double candidate = f.Time/adjusted;
                    if (pitchFound && Math.Abs(candidate-pitch) > .00001)
                        throw new InvalidDataException("谱面变速数据正在更新");
                    pitch = candidate; pitchFound = true;
                }
                floors.Add(f);
            }
            if (!Finite(pitch) || pitch < 0.05 || pitch > 20) throw new InvalidDataException("谱面播放速度无效");
            HashSet<int> suppress = new HashSet<int>();
            for (int i=start+1;i<floors.Count;i++)
            {
                FloorData f = floors[i];
                if (f.Free) { chartReason = "此谱面含自由移动区域，当前版本暂不支持"; break; }
                if (f.MidSpin || f.Auto || !f.Landable || suppress.Contains(f.Id)) continue;
                int keys = multiTapMode == 1 ? 1 : Math.Max(1,f.Keys);
                double pulse = 60 / (bpm * floors[Math.Max(0,i-1)].Speed);
                Note n = new Note { Floor=f.Id, Time=f.Time, RequiredKeys=keys,
                    Beat=Finite(f.Beat) ? f.Beat : Double.NaN, BeatSeconds=Finite(pulse) && pulse > 0 ? pulse : 0 };
                n.JitterLimitSeconds = NaturalWindow(bpm, floors[Math.Max(0,i-1)].Speed, pitch, f.Margin, marginLimit, speedTrial);
                // A key can traverse a midspin and its successor in one game
                // update. The first target owns the finite judgement window;
                // retain exact timing at this special boundary.
                if (i > 0 && floors[i-1].MidSpin) n.JitterLimitSeconds = 0;
                if (f.Hold >= 0)
                {
                    int next=i+1;while(next<floors.Count && floors[next].MidSpin) next++;
                    if (next==floors.Count) { chartReason="最后的长按缺少结束地板";break; }
                    FloorData end=floors[next];
                    n.HoldSeconds=Math.Max(.0002*pitch,end.Time-f.Time);
                    holdEnds[f.Id]=end.Time;
                    if (end.Hold<0 && !end.Auto) suppress.Add(end.Id);
                    if (end.Hold>=0) { exactDown.Add(end.Id); exactDown.Add(f.Id); }
                }
                notes.Add(n);
            }
            if(notes.Count>1 && notes[notes.Count-1].Time<=notes[0].Time) chartReason="等待游戏生成音符时间轴";
        }
        private sealed class FloorData { public int Id, Hold, Keys; public double Time,Speed,Margin,Beat; public bool MidSpin,Auto,Free,Landable; }
        private string ManagedString(long address)
        {
            if(address==0) return "";
            int length=mem.Int32(address+16); if(length<0 || length>32768) return "";
            return Encoding.Unicode.GetString(mem.Read(address+20,length*2));
        }
        private sealed class RemoteClass
        {
            private readonly GameReader owner;
            public readonly long Address;
            public int Size;
            private Dictionary<string,int> fields;
            public RemoteClass(GameReader reader,long address) { owner=reader; Address=address; }
            public void Load()
            {
                if(fields!=null) return;
                fields=new Dictionary<string,int>();
                Size=owner.mem.Int32(Address+0x1c);
                if(Size<16 || Size>1024*1024) throw new InvalidDataException("类型大小不兼容");
                int count=owner.mem.Int32(Address+0x100);long start=owner.mem.Pointer(Address+0x98);
                if(count<0 || count>10000) throw new InvalidDataException("字段表不兼容");
                for(int i=0;i<count;i++)
                { long field=start+i*32;string name=owner.mem.CString(owner.mem.Pointer(field+8));fields[name]=owner.mem.Int32(field+24); }
            }
            public int this[string name]
            {
                get { Load();int offset;if(!fields.TryGetValue(name,out offset))throw new InvalidDataException("游戏字段缺失："+name);return offset; }
            }
            public long StaticData()
            {
                long runtime=owner.mem.Pointer(Address+0xd0);
                if(runtime==0) throw new InvalidDataException("游戏类型尚未初始化");
                long vtable=owner.mem.Pointer(runtime+8+owner.domainId*8);
                int vtableSize=owner.mem.Int32(Address+0x5c);
                if(vtable==0 || vtableSize<0 || vtableSize>65536)throw new InvalidDataException("类型静态区尚未就绪");
                return owner.mem.Pointer(vtable+0x48+vtableSize*8);
            }
            public bool ReadStaticByte(string name) { return owner.mem.Read(StaticData()+this[name],1)[0]!=0; }
        }
        internal sealed class RemoteMemory : IDisposable
        {
            private IntPtr handle;
            [DllImport("kernel32.dll",SetLastError=true)] private static extern IntPtr OpenProcess(uint access,bool inherit,int pid);
            [DllImport("kernel32.dll",SetLastError=true)] private static extern bool ReadProcessMemory(IntPtr process,IntPtr address,byte[] buffer,IntPtr size,out IntPtr read);
            [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
            public RemoteMemory(int pid) { handle=OpenProcess(0x1010,false,pid);if(handle==IntPtr.Zero)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),"无法只读连接游戏"); }
            public byte[] Read(long address,int size)
            {
                if(size==0)return new byte[0];
                if(address<65536 || address>0x7fffffffffffL || size<0 || size>16000000)throw new InvalidDataException("无效读取边界");
                byte[] b=new byte[size];IntPtr read;
                if(!ReadProcessMemory(handle,new IntPtr(address),b,new IntPtr(size),out read) || read.ToInt64()!=size)throw new InvalidDataException("场景数据正在更新");
                return b;
            }
            public long Pointer(long a) { return Int64(a); }
            public long Int64(long a) { return BitConverter.ToInt64(Read(a,8),0); }
            public int Int32(long a) { return BitConverter.ToInt32(Read(a,4),0); }
            public string CString(long a)
            {
                if(a==0)return "";
                int length=(int)Math.Min(256,4096-a%4096);byte[] b=Read(a,length);int z=Array.IndexOf(b,(byte)0);
                return Encoding.UTF8.GetString(b,0,z<0?b.Length:z);
            }
            public void Dispose() { if(handle!=IntPtr.Zero){CloseHandle(handle);handle=IntPtr.Zero;} }
        }
        private static bool B(byte[] b,int o) { return b[o]!=0; }
        private static int I(byte[] b,int o) { return BitConverter.ToInt32(b,o); }
        private static long L(byte[] b,int o) { return BitConverter.ToInt64(b,o); }
        private static long P(byte[] b,int o) { return L(b,o); }
        private static double D(byte[] b,int o) { return BitConverter.ToDouble(b,o); }
        private static double F(byte[] b,int o) { return BitConverter.ToSingle(b,o); }
        private static bool Finite(double v) { return !double.IsNaN(v) && !double.IsInfinity(v); }
        public void Dispose()
        {
            if(mem!=null)mem.Dispose();mem=null;
            if(game!=null)game.Dispose();game=null;
            classes.Clear();image=0;previousList=previousController=0;previousCount=0;previousFloor=previousState=-1;notes=null;
            judgementState=-1;nextJudgementRead=0;judgementSummary="";
        }
    }
}
