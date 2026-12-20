using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Xml.Serialization;

namespace AdofaiAutoPlayer
{
    internal static class Program
    {
        internal static readonly string DataDirectory = !String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ADOFAI_AUTO_DATA")) ? Environment.GetEnvironmentVariable("ADOFAI_AUTO_DATA") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AdofaiAutoPlayer");
        internal static readonly string SettingsFile = Path.Combine(DataDirectory, "settings.xml");
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                if (args.Length > 0 && args[0] == "--self-test")
                {
                    string result = Playback.RunSelfTest();
                    AppSettings exact = new AppSettings { ExactTiming = true, JitterMs = 72, Humanize = true, HoldMinMs = 65, HoldMaxMs = 125, ChordSpreadMs = 2.5 };
                    using (MemoryStream settingsStream = new MemoryStream())
                    {
                        XmlSerializer serializer = new XmlSerializer(typeof(AppSettings));
                        serializer.Serialize(settingsStream, exact); settingsStream.Position = 0;
                        exact = (AppSettings)serializer.Deserialize(settingsStream);
                    }
                    PlannerOptions exactPlan = exact.ToPlanner();
                    if (!exact.ExactTiming || exactPlan.JitterMs != 0 || exactPlan.ChordSpreadMs != 0 || !exactPlan.Humanize || exactPlan.HoldMinMs != 65 || exactPlan.HoldMaxMs != 125)
                        throw new Exception("Exact timing settings/persistence test failed.");
                    exact.ExactTiming = false;
                    if (exact.ToPlanner().JitterMs != 72 || exact.ToPlanner().ChordSpreadMs != 2.5) throw new Exception("Natural timing settings restore test failed.");
                    result += " PASS: exact timing toggle persists, preserves press duration and restores natural timing.";
                    Console.WriteLine(result);
                    File.WriteAllText(Path.Combine(DataDirectory, "self-test.txt"), result, Encoding.UTF8);
                    return 0;
                }
                if (args.Length > 0 && args[0] == "--probe")
                {
                    string path = args.Length > 1 ? Path.GetFullPath(args[1]) : Path.Combine(DataDirectory, "probe.txt");
                    StringBuilder report = new StringBuilder();
                    using (GameReader reader = new GameReader())
                        for (int i = 0; i < 10; i++)
                        {
                            LiveSnapshot sample = reader.Read();
                            string line = DateTime.Now.ToString("O") + " connected=" + sample.Connected + " ready=" + sample.Ready + " playing=" + sample.Playing + " paused=" + sample.Paused + " floor=" + sample.Floor + "/" + sample.TotalFloors + " pitch=" + sample.Pitch + " notes=" + (sample.Notes == null ? 0 : sample.Notes.Count) + " zero=" + sample.SongZeroTicks + " session=" + sample.Session + " song=" + sample.Song + " reason=" + sample.Reason;
                            Console.WriteLine(line); report.AppendLine(line);
                            File.WriteAllText(path, report.ToString(), Encoding.UTF8);
                            Thread.Sleep(1000);
                        }
                    return 0;
                }
                bool created;
                using (Mutex single = new Mutex(true, "Local\\AdofaiAutoPlayer.Standalone", out created))
                {
                    if (!created) { MessageBox.Show("ADOFAI Auto Player 已在运行，可从任务栏或托盘打开。", "ADOFAI Auto Player"); return 0; }
                    try { SetProcessDPIAware(); } catch { }
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e) { ReportError(e.Exception); };
                    using (MainWindow window = new MainWindow()) Application.Run(window);
                }
                return 0;
            }
            catch (Exception ex) { ReportError(ex, args.Length == 0); return 1; }
        }

        internal static void ReportError(Exception ex, bool showDialog = true)
        {
            try { Directory.CreateDirectory(DataDirectory); File.AppendAllText(Path.Combine(DataDirectory, "error.log"), DateTime.Now.ToString("O") + Environment.NewLine + ex + Environment.NewLine, Encoding.UTF8); }
            catch { }
            if (showDialog) MessageBox.Show(ex.Message + "\n\n详细信息已写入：" + Path.Combine(DataDirectory, "error.log"), "ADOFAI Auto Player", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else Console.Error.WriteLine(ex);
        }

        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    }
}
