using System;
using System.Collections.Generic;

namespace AdofaiAutoPlayer
{
    // Plans gestures before timing variation is applied. Repeated rhythm keeps
    // its fingering; only occupied keys change the final choice.
    internal sealed class RhythmFingering
    {
        private sealed class Group
        {
            public int Start, Count, Preferred, ChordHand;
            public double Time, Beat, Pulse;
            public bool Hold;
        }
        private sealed class Pair
        {
            public int A, B, Hand;
            public double Distance;
        }

        private readonly int[] left, right, all;
        private readonly Dictionary<int, Group> byStart = new Dictionary<int, Group>();
        private readonly List<Pair> pairs = new List<Pair>();

        public RhythmFingering(IList<Note> notes, int[] leftKeys, int[] rightKeys, double rollNps)
        {
            left = leftKeys; right = rightKeys;
            all = new int[left.Length + right.Length];
            Array.Copy(left, all, left.Length); Array.Copy(right, 0, all, left.Length, right.Length);
            AddPairs(left, 0); AddPairs(right, 1);
            foreach (int a in left) foreach (int b in right)
                pairs.Add(new Pair { A = a, B = b, Hand = -1, Distance = 12 });

            List<Group> groups = new List<Group>();
            for (int i = 0; i < notes.Count;)
            {
                Group group = new Group { Start = i, Time = notes[i].Time, Beat = notes[i].Beat, Pulse = notes[i].BeatSeconds };
                do
                {
                    group.Count += notes[i].RequiredKeys;
                    group.Hold |= notes[i].HoldSeconds > 0 || notes[i].ReleaseAt.HasValue;
                    i++;
                } while (i < notes.Count && notes[i].Time == group.Time);
                groups.Add(group); byStart.Add(group.Start, group);
            }
            if (groups.Count == 0) return;

            double pulse = InferPulse(groups, 0, rollNps), beat = 0;
            for (int i = 0; i < groups.Count; i++)
            {
                Group g = groups[i];
                if (i > 0 && g.Time - groups[i - 1].Time > Math.Max(pulse * 2, 4 / rollNps))
                    pulse = InferPulse(groups, i, rollNps);
                if (g.Pulse > 0) pulse = g.Pulse;
                if (Double.IsNaN(g.Beat))
                    g.Beat = i == 0 ? 0 : beat + (g.Time - groups[i - 1].Time) / pulse;
                beat = g.Beat; g.Pulse = pulse;
            }

            // A four-beat window describes local subdivisions, not a claim
            // about the song's meter. Rests start a new gesture immediately.
            int chordHand = 0;
            for (int start = 0; start < groups.Count;)
            {
                if (start > 0 && Rest(groups, start, rollNps)) chordHand = 0;
                double origin = Math.Floor(groups[start].Beat / 4 + .00001) * 4;
                int end = start + 1;
                while (end < groups.Count && groups[end].Beat < origin + 4 - .00001 && !Rest(groups, end, rollNps)) end++;
                bool subdivided = false, sparse = true, relaxed = true;
                int offbeats = 0, mostOffbeats = 0;
                long previousBeat = Int64.MinValue;
                for (int i = start; i < end; i++)
                {
                    double fraction = Fraction(groups[i].Beat);
                    long wholeBeat = (long)Math.Floor(groups[i].Beat + .00001);
                    if (wholeBeat != previousBeat) { offbeats = 0; previousBeat = wholeBeat; }
                    if (fraction > .08 && fraction < .92) offbeats++;
                    mostOffbeats = Math.Max(mostOffbeats, offbeats);
                    subdivided |= fraction > .08 && fraction < .92;
                    if (i + 1 < groups.Count && !Rest(groups, i + 1, rollNps))
                    {
                        sparse &= groups[i + 1].Time - groups[i].Time >= 5 / rollNps;
                        relaxed &= groups[i + 1].Time - groups[i].Time >= 2 / rollNps;
                    }
                    if (i > 0 && !Rest(groups, i, rollNps))
                    {
                        sparse &= groups[i].Time - groups[i - 1].Time >= 5 / rollNps;
                        relaxed &= groups[i].Time - groups[i - 1].Time >= 2 / rollNps;
                    }
                }
                for (int i = start; i < end; i++)
                {
                    Group g = groups[i];
                    double fraction = Fraction(g.Beat);
                    if (g.Count > 1) { g.ChordHand = chordHand; chordHand = 1 - chordHand; }
                    if (g.Hold) g.Preferred = left.Length > 1 ? left[1] : right.Length > 1 ? right[1] : left[0];
                    else if (sparse) g.Preferred = left[0];
                    else if (!subdivided) g.Preferred = ((long)Math.Round(g.Beat) & 1) == 0 ? left[0] : right[0];
                    else if (fraction < .08 || fraction > .92) g.Preferred = left[0];
                    else if (relaxed || mostOffbeats <= 1) g.Preferred = right[0];
                    else if (Math.Abs(fraction - .25) < .08) g.Preferred = left[Math.Min(1, left.Length - 1)];
                    else if (Math.Abs(fraction - .75) < .08) g.Preferred = right[Math.Min(1, right.Length - 1)];
                    else if (fraction > .58) g.Preferred = left[Math.Min(1, left.Length - 1)];
                    else g.Preferred = right[0];
                }
                start = end;
            }

            // Some charts change BPM on every tile while keeping the audible
            // pulse steady. In that case elapsed intervals take precedence
            // over the chart's shifting beat fractions.
            for (int start = 0; start + 1 < groups.Count;)
            {
                int end = start + 1;
                double gap = groups[end].Time - groups[start].Time;
                bool triplets = true;
                if (groups[start].Count == 1 && !groups[start].Hold)
                    while (end < groups.Count && groups[end].Count == 1 && !groups[end].Hold &&
                        Math.Abs(groups[end].Time - groups[end - 1].Time - gap) <= gap * .045)
                    {
                        triplets &= Math.Abs(groups[end].Beat - groups[end - 1].Beat - 1.0 / 3) < .025;
                        end++;
                    }
                if (end - start >= 4 && !(triplets && gap < 2 / rollNps))
                {
                    bool firstRight = groups[start].Preferred == right[0];
                    for (int i = start; i < end; i++)
                        groups[i].Preferred = gap >= 5 / rollNps ? left[0]
                            : ((i - start) % 2 == 0) != firstRight ? left[0] : right[0];
                }
                start = Math.Max(start + 1, end - 1);
            }

            // Enter a roll on a sustained run, retaining it across a slightly
            // wider interval. An isolated double/triple stays on two fingers.
            for (int start = 0; start < groups.Count;)
            {
                int end = start + 1, fast = 0;
                if (groups[start].Count == 1 && !groups[start].Hold)
                    while (end < groups.Count && groups[end].Count == 1 && !groups[end].Hold &&
                        groups[end].Time - groups[end - 1].Time <= 1.35 / rollNps)
                    {
                        if (groups[end].Time - groups[end - 1].Time < 1 / rollNps) fast++;
                        end++;
                    }
                if (fast >= 2 && end - start >= 4)
                    for (int i = start; i < end; i++) groups[i].Preferred = all[(i - start) % all.Length];
                else if (fast > 0)
                    for (int i = start; i < end; i++) groups[i].Preferred = (i - start) % 2 == 0 ? left[0] : right[0];
                start = end;
            }
        }

        public List<int> Order(int start, Func<int, bool> available)
        {
            Group g = byStart[start];
            List<int> order = new List<int>(all.Length);
            if (g.Count > 1)
            {
                Pair pair = BestPair(g.ChordHand, order, available);
                if (pair != null) { Add(order, pair.A); Add(order, pair.B); }
                if (g.Count >= 4)
                {
                    Pair other = BestPair(pair != null && pair.Hand >= 0 ? 1 - pair.Hand : 1 - g.ChordHand, order, available);
                    if (other != null) { Add(order, other.A); Add(order, other.B); }
                }
                else if (g.Count == 3)
                    Add(order, pair != null && pair.Hand == 1 ? left[0] : right[0]);
            }
            else Add(order, g.Preferred);
            Add(order, left[0]); Add(order, right[0]);
            foreach (int key in all) Add(order, key);
            return order;
        }

        private Pair BestPair(int hand, List<int> used, Func<int, bool> available)
        {
            Pair best = null; double bestScore = Double.PositiveInfinity;
            foreach (Pair pair in pairs)
            {
                if (used.Contains(pair.A) || used.Contains(pair.B)) continue;
                double score = (available(pair.A) ? 0 : 1000) + (available(pair.B) ? 0 : 1000)
                    + pair.Distance * 10 + (pair.Hand == hand ? 0 : 1);
                if (score < bestScore) { best = pair; bestScore = score; }
            }
            return best;
        }

        private void AddPairs(int[] keys, int hand)
        {
            for (int a = 0; a < keys.Length; a++) for (int b = a + 1; b < keys.Length; b++)
                pairs.Add(new Pair { A = keys[a], B = keys[b], Hand = hand, Distance = Distance(keys[a], keys[b], b - a) });
        }
        private static double Distance(int a, int b, int fallback)
        {
            double ax, ay, bx, by;
            if (Position(a, out ax, out ay) && Position(b, out bx, out by))
                return Math.Abs(ax - bx) + 3 * Math.Abs(ay - by);
            return fallback + 2;
        }
        private static bool Position(int key, out double x, out double y)
        {
            string[] rows = { "1234567890", "QWERTYUIOP", "ASDFGHJKL", "ZXCVBNM" };
            for (int row = 0; row < rows.Length; row++)
            {
                int col = rows[row].IndexOf((char)key);
                if (col >= 0) { x = col + row * .25; y = row; return true; }
            }
            if (key >= 97 && key <= 105) { x = (key - 97) % 3; y = 6 - (key - 97) / 3; return true; }
            int[] punctuation = { 189, 187, 219, 221, 220, 186, 222, 188, 190, 191 };
            double[] px = { 10, 11, 10.25, 11.25, 12.25, 9.5, 10.5, 7.75, 8.75, 9.75 };
            double[] py = { 0, 0, 1, 1, 1, 2, 2, 3, 3, 3 };
            int index = Array.IndexOf(punctuation, key);
            x = index >= 0 ? px[index] : 0; y = index >= 0 ? py[index] : 0;
            return index >= 0;
        }
        private static void Add(List<int> order, int key) { if (!order.Contains(key)) order.Add(key); }
        private static double Fraction(double beat) { return beat - Math.Floor(beat + .00001); }
        private static bool Rest(List<Group> groups, int i, double rollNps)
        {
            return groups[i].Time - groups[i - 1].Time > Math.Max(groups[i - 1].Pulse * 1.75, 4 / rollNps);
        }
        private static double InferPulse(List<Group> groups, int start, double rollNps)
        {
            List<double> gaps = new List<double>();
            for (int i = start + 1; i < groups.Count && i <= start + 24; i++) gaps.Add(groups[i].Time - groups[i - 1].Time);
            if (gaps.Count == 0) return .5;
            gaps.Sort(); double pulse = gaps[(gaps.Count - 1) * 3 / 4];
            while (pulse < 2 / rollNps) pulse *= 2;
            return pulse;
        }
    }
}
