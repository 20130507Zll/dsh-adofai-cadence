namespace AdofaiAutoPlayer
{
    public sealed class AppSettings
    {
        public string LeftKeys = "A,S,D,F", RightKeys = "J,K,L,SEMICOLON", Mode = "Adaptive";
        public bool Humanize = true;
        public bool ExactTiming = true;
        public double JitterMs = 0;
        public double HoldMinMs = 10, HoldMaxMs = 18, ChordSpreadMs = 0;
        public int SchemaVersion;
        public PlannerOptions ToPlanner()
        {
            return new PlannerOptions { LeftKeys = LeftKeys, RightKeys = RightKeys, Mode = Mode,
                Humanize = Humanize, JitterMs = ExactTiming ? 0 : JitterMs, HoldMinMs = HoldMinMs, HoldMaxMs = HoldMaxMs,
                ChordSpreadMs = ExactTiming ? 0 : ChordSpreadMs, RollThresholdNps = 8, Seed = 0 };
        }
    }
}
