// Key assignment and timing planner.
using System;
using System.Collections.Generic;

namespace AdofaiAutoPlayer
{
    public class Note
    {
        public int Floor;
        public double Time;
        public double HoldSeconds;
        public int RequiredKeys = 1;
        // Musical position follows elapsed beats, including skipped floors.
        public double Beat = Double.NaN;
        public double BeatSeconds;
        // Absolute endpoints preserve engine hold transitions even when presses
        // are humanized. ExactTime is used for a hold that starts at a release.
        public bool ExactTime;
        public double? ReleaseAt;
        // Song-time limit supplied by the reader from the actual judgement
        // window. Infinity keeps the portable planner usable without a game.
        public double JitterLimitSeconds = Double.PositiveInfinity;
    }

    public class PlannerOptions
    {
        public string LeftKeys = "D,F";
        public string RightKeys = "J,K";
        public string Mode = "Adaptive";
        public bool Humanize = true;
        public double JitterMs = 3;
        public double HoldMinMs = 24;
        public double HoldMaxMs = 45;
        public double ChordSpreadMs = 1;
        public double RollThresholdNps = 8;
        public int Seed = 0;
    }

    public class KeyStroke
    {
        public int Floor;
        public int VirtualKey;
        public double Down;
        public double Up;
    }

    public static class Planner
    {
        // Ordinary taps may be shortened when a key is needed again. True holds
        // are never shortened. These bounds prevent up/down events from merging.
        public const double ReleaseGapSeconds = 0.0002;
        public const double MinimumTapSeconds = 0.0002;

        private sealed class Occupancy
        {
            public KeyStroke Stroke;
            public bool IsHold;
            public bool ExactRelease;
        }

        public static int[] ParseKeys(string keys)
        {
            if (String.IsNullOrWhiteSpace(keys)) return new int[0];
            string[] parts = keys.Split(new char[] { ',', ' ', '\t', '\r', '\n', '，' }, StringSplitOptions.RemoveEmptyEntries);
            List<int> result = new List<int>();
            HashSet<int> seen = new HashSet<int>();
            foreach (string raw in parts)
            {
                string name = raw.Trim().ToUpperInvariant();
                int code = ParseKey(name);
                if (code < 0) throw new ArgumentException("不支持的按键：" + raw + "。逗号键请写 COMMA；F8/F9/F10、截图键 F12、Esc 和系统修饰键不可用于演奏。");
                if (!seen.Add(code)) throw new ArgumentException("按键重复：" + raw);
                result.Add(code);
            }
            return result.ToArray();
        }

        private static int ParseKey(string name)
        {
            if (name.Length == 1)
            {
                char c = name[0];
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) return c;
            }
            int number;
            if (name.Length > 1 && name[0] == 'F' && Int32.TryParse(name.Substring(1), out number) && number >= 1 && number <= 12)
                return number >= 8 && number <= 10 || number == 12 ? -1 : 111 + number;
            if (name.StartsWith("NUMPAD", StringComparison.Ordinal) && Int32.TryParse(name.Substring(6), out number) && number >= 0 && number <= 9)
                return 96 + number;
            switch (name)
            {
                case "SPACE": case "SPACEBAR": case "空格": return 32;
                case ";": case "SEMICOLON": return 186;
                case "=": case "+": case "EQUAL": case "EQUALS": case "PLUS": return 187;
                case "COMMA": return 188;
                case "-": case "MINUS": return 189;
                case ".": case "PERIOD": case "DOT": return 190;
                case "/": case "SLASH": return 191;
                case "`": case "BACKQUOTE": case "GRAVE": return 192;
                case "[": case "LEFTBRACKET": case "LBRACKET": return 219;
                case "\\": case "BACKSLASH": return 220;
                case "]": case "RIGHTBRACKET": case "RBRACKET": return 221;
                case "'": case "QUOTE": case "APOSTROPHE": return 222;
                case "DECIMAL": return 110;
                case "MULTIPLY": return 106;
                case "ADD": return 107;
                case "SUBTRACT": return 109;
                case "DIVIDE": return 111;
                default: return -1;
            }
        }

        public static List<KeyStroke> Build(IList<Note> notes, PlannerOptions options)
        {
            if (notes == null) throw new ArgumentNullException("notes");
            if (options == null) throw new ArgumentNullException("options");
            ValidateOptions(options);
            int[] left = ParseKeys(options.LeftKeys);
            int[] right = ParseKeys(options.RightKeys);
            if (left.Length == 0) throw new ArgumentException("请至少指定一个左手按键。");
            string mode = options.Mode == null ? "" : options.Mode.ToUpperInvariant();
            if (mode != "ADAPTIVE" && mode != "CYCLE" && mode != "SINGLE" && mode != "ALTERNATE")
                throw new ArgumentException("手法模式必须是 Adaptive、Alternate、Cycle 或 Single。");
            HashSet<int> unique = new HashSet<int>(left);
            foreach (int key in right)
                if (!unique.Add(key)) throw new ArgumentException("左右手不能使用同一个按键。");
            if ((mode == "ADAPTIVE" || mode == "ALTERNATE") && right.Length == 0)
                throw new ArgumentException("双手模式需要至少一个右手按键。");
            int[] all = new int[mode == "SINGLE" ? 1 : left.Length + right.Length];
            if (mode == "SINGLE") all[0] = left[0];
            else { Array.Copy(left, 0, all, 0, left.Length); Array.Copy(right, 0, all, left.Length, right.Length); }
            ValidateNotes(notes, all.Length);
            List<KeyStroke> result = new List<KeyStroke>(notes.Count);
            if (notes.Count == 0) return result;

            Random random = options.Seed == 0 ? new Random(Guid.NewGuid().GetHashCode()) : new Random(options.Seed);
            RhythmFingering fingering = mode == "ADAPTIVE" ? new RhythmFingering(notes, left, right, options.RollThresholdNps) : null;
            Dictionary<int, Occupancy> occupied = new Dictionary<int, Occupancy>();
            int leftIndex = 0, rightIndex = 0, cycleIndex = 0, preferredHand = 0;
            double correlated = 0;
            int groupStart = 0;
            while (groupStart < notes.Count)
            {
                int groupEnd = groupStart + 1;
                double sourceTime = notes[groupStart].Time;
                int groupKeyCount = notes[groupStart].RequiredKeys;
                while (groupEnd < notes.Count && notes[groupEnd].Time == sourceTime)
                {
                    groupKeyCount += notes[groupEnd].RequiredKeys;
                    groupEnd++;
                }
                if (groupKeyCount > all.Length)
                    throw new ArgumentException("第 " + notes[groupStart].Floor + " 块附近的同时按键数超过已配置键数。");

                double before = groupStart == 0 ? Double.PositiveInfinity : sourceTime - notes[groupStart - 1].Time;
                double after = groupEnd == notes.Count ? Double.PositiveInfinity : notes[groupEnd].Time - sourceTime;
                double spacing = Math.Min(before, after);
                double bound = Math.Min(options.JitterMs / 1000.0, spacing * 0.20);
                for (int n = groupStart; n < groupEnd; n++) bound = Math.Min(bound, notes[n].JitterLimitSeconds);
                double spread = options.Humanize ? Math.Min(options.ChordSpreadMs / 1000.0, spacing * 0.10) * (0.3 + 0.7 * random.NextDouble()) : 0;
                spread = Math.Min(spread, bound * .15);
                bound -= spread;
                double shift = 0;
                if (options.Humanize)
                {
                    // Correlation adds short phrases of early/late timing; this
                    // value is bounded afresh per note, never added to the clock.
                    correlated = 0.65 * correlated + 0.35 * Gaussian(random);
                    shift = Math.Max(-bound, Math.Min(bound, correlated * bound));
                }
                double groupTime = sourceTime + shift;
                bool exactGroup = false;
                double latestGroupDown = Double.PositiveInfinity;
                for (int n = groupStart; n < groupEnd; n++)
                {
                    exactGroup |= notes[n].ExactTime;
                    if (notes[n].ReleaseAt.HasValue)
                        latestGroupDown = Math.Min(latestGroupDown, notes[n].ReleaseAt.Value - MinimumTapSeconds);
                }
                if (exactGroup) { groupTime = sourceTime; spread = 0; }
                else if (groupTime + spread > latestGroupDown)
                {
                    spread = Math.Max(0, Math.Min(spread, latestGroupDown - sourceTime));
                    groupTime = Math.Min(groupTime, latestGroupDown - spread);
                }
                HashSet<int> usedInGroup = new HashSet<int>();
                double comfortableTap = Math.Max(MinimumTapSeconds, options.HoldMinMs / 1000.0 * .6);
                List<int> gestureOrder = fingering == null ? null : fingering.Order(groupStart, delegate(int key)
                {
                    return Available(key, occupied, groupTime, comfortableTap);
                });
                int groupOrdinal = 0;
                for (int i = groupStart; i < groupEnd; i++)
                {
                    Note note = notes[i];
                    for (int chord = 0; chord < note.RequiredKeys; chord++, groupOrdinal++)
                    {
                        double chordDelay = groupKeyCount <= 1 ? 0 : spread * groupOrdinal / (groupKeyCount - 1);
                        double down = groupTime + chordDelay;
                        int requestedHand = note.RequiredKeys > 1 ? (preferredHand + chord) % 2 : preferredHand;
                        List<int> order = gestureOrder ?? KeyOrder(mode, all, left, right, cycleIndex, leftIndex, rightIndex, requestedHand);
                        int selected = -1;
                        // Preserve a gesture when an ordinary tap needs a small
                        // release adjustment; a held note still owns its key.
                        if (gestureOrder != null)
                            foreach (int key in order)
                                if (!usedInGroup.Contains(key) && Available(key, occupied, down, comfortableTap)) { selected = key; break; }
                        if (selected < 0) selected = SelectKey(order, occupied, usedInGroup, down, false);
                        if (selected < 0) selected = SelectKey(order, occupied, usedInGroup, down, true);
                        if (selected < 0)
                            throw new ArgumentException("第 " + note.Floor + " 块没有可用按键（长按占用或密度过高）。请增加按键或改用双手模式。");
                        Occupancy prior;
                        if (occupied.TryGetValue(selected, out prior) && !prior.IsHold && prior.Stroke.Up + ReleaseGapSeconds > down)
                            prior.Stroke.Up = down - ReleaseGapSeconds;

                        double duration = options.Humanize
                            ? (options.HoldMinMs + random.NextDouble() * (options.HoldMaxMs - options.HoldMinMs)) / 1000.0
                            : (options.HoldMinMs + options.HoldMaxMs) / 2000.0;
                        bool isHold = note.HoldSeconds > 0 || note.ReleaseAt.HasValue;
                        if (isHold) duration = note.HoldSeconds + ReleaseGapSeconds;
                        double up = note.ReleaseAt.HasValue ? note.ReleaseAt.Value : down + duration;
                        KeyStroke stroke = new KeyStroke { Floor = note.Floor, VirtualKey = selected, Down = down, Up = up };
                        result.Add(stroke);
                        occupied[selected] = new Occupancy { Stroke = stroke, IsHold = isHold, ExactRelease = note.ReleaseAt.HasValue };
                        usedInGroup.Add(selected);
                        int sideIndex = Array.IndexOf(left, selected);
                        if (sideIndex >= 0) leftIndex = (sideIndex + 1) % left.Length;
                        else { sideIndex = Array.IndexOf(right, selected); rightIndex = (sideIndex + 1) % right.Length; }
                        cycleIndex = (Array.IndexOf(all, selected) + 1) % all.Length;
                    }
                    if (mode == "ALTERNATE") preferredHand = 1 - preferredHand;
                }
                groupStart = groupEnd;
            }
            return result;
        }

        private static bool Available(int key, Dictionary<int, Occupancy> occupied, double down, double tapLength)
        {
            Occupancy item;
            if (!occupied.TryGetValue(key, out item)) return true;
            if (item.Stroke.Up + ReleaseGapSeconds <= down) return true;
            if (item.IsHold) return item.ExactRelease && item.Stroke.Up <= down;
            return down - item.Stroke.Down >= tapLength + ReleaseGapSeconds;
        }

        private static List<int> KeyOrder(string mode, int[] all, int[] left, int[] right, int cycle, int li, int ri, int hand)
        {
            List<int> order = new List<int>(all.Length);
            if (mode == "SINGLE" || mode == "CYCLE")
            {
                for (int k = 0; k < all.Length; k++) order.Add(all[(cycle + k) % all.Length]);
                return order;
            }
            int[] first = hand == 0 ? left : right, second = hand == 0 ? right : left;
            int fi = hand == 0 ? li : ri, si = hand == 0 ? ri : li;
            for (int k = 0; k < first.Length; k++) order.Add(first[(fi + k) % first.Length]);
            for (int k = 0; k < second.Length; k++) order.Add(second[(si + k) % second.Length]);
            return order;
        }

        private static int SelectKey(List<int> order, Dictionary<int, Occupancy> occupied, HashSet<int> used, double down, bool shortenTap)
        {
            foreach (int key in order)
            {
                if (used.Contains(key)) continue;
                Occupancy item;
                if (!occupied.TryGetValue(key, out item)) return key;
                if (item.Stroke.Up + ReleaseGapSeconds <= down) return key;
                // At a chained hold boundary, one ordered up/down batch is
                // valid at the exact same timestamp; do not invent a gap.
                if (item.IsHold && item.ExactRelease && item.Stroke.Up <= down) return key;
                if (shortenTap && !item.IsHold && item.Stroke.Down + MinimumTapSeconds + ReleaseGapSeconds <= down) return key;
            }
            return -1;
        }

        private static double Gaussian(Random random)
        {
            return Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
        }

        private static bool Finite(double value) { return !Double.IsNaN(value) && !Double.IsInfinity(value); }

        private static void ValidateOptions(PlannerOptions o)
        {
            if (!Finite(o.JitterMs) || o.JitterMs < 0 || o.JitterMs > 100)
                throw new ArgumentException("随机时差必须在 0–100 毫秒之间。");
            if (!Finite(o.HoldMinMs) || !Finite(o.HoldMaxMs) || o.HoldMinMs < MinimumTapSeconds * 1000 || o.HoldMaxMs < o.HoldMinMs || o.HoldMaxMs > 1000)
                throw new ArgumentException("按压时长范围无效；最小值至少 0.2 毫秒，最大值不超过 1000 毫秒。");
            if (!Finite(o.ChordSpreadMs) || o.ChordSpreadMs < 0 || o.ChordSpreadMs > 30)
                throw new ArgumentException("和弦展开时间必须在 0–30 毫秒之间。");
            if (!Finite(o.RollThresholdNps) || o.RollThresholdNps < 1 || o.RollThresholdNps > 1000)
                throw new ArgumentException("轮指阈值必须在每秒 1–1000 次之间。");
        }

        private static void ValidateNotes(IList<Note> notes, int availableKeys)
        {
            double previous = Double.NegativeInfinity;
            for (int i = 0; i < notes.Count; i++)
            {
                Note note = notes[i];
                if (note == null || !Finite(note.Time) || Math.Abs(note.Time) > 1000000000 || !Finite(note.HoldSeconds) || note.HoldSeconds < 0 || note.HoldSeconds > 1000000000)
                    throw new ArgumentException("谱面包含无效时间或长按时长。");
                if (note.Time < previous) throw new ArgumentException("谱面时间没有按先后排序。");
                if (note.ReleaseAt.HasValue && (!Finite(note.ReleaseAt.Value) || note.ReleaseAt.Value - note.Time < MinimumTapSeconds - 1e-12))
                    throw new ArgumentException("第 " + note.Floor + " 块的长按端点无效或时长小于 0.2 毫秒。");
                if (note.RequiredKeys < 1 || note.RequiredKeys > availableKeys)
                    throw new ArgumentException("第 " + note.Floor + " 块的和弦键数超出配置（需要 " + note.RequiredKeys + " 键）。");
                if (Double.IsNaN(note.JitterLimitSeconds) || note.JitterLimitSeconds < 0)
                    throw new ArgumentException("第 " + note.Floor + " 块的随机时间窗无效。");
                if (Double.IsInfinity(note.Beat) || !Finite(note.BeatSeconds) || note.BeatSeconds < 0)
                    throw new ArgumentException("第 " + note.Floor + " 块的节拍数据无效。");
                previous = note.Time;
            }
        }
    }
}
