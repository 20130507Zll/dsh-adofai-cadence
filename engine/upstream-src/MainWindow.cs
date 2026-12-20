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
    internal sealed class MainWindow : Form
    {
        private static readonly Color BackgroundColor = Color.FromArgb(16, 22, 31);
        private static readonly Color CardColor = Color.FromArgb(25, 34, 46);
        private static readonly Color TextColor = Color.FromArgb(235, 242, 249);
        private static readonly Color MutedColor = Color.FromArgb(158, 175, 194);
        private static readonly Color AccentColor = Color.FromArgb(95, 220, 200);
        private readonly Playback playback;
        private readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer();
        private readonly TextBox leftKeys = new TextBox(), rightKeys = new TextBox(), log = new TextBox();
        private readonly ComboBox mode = new ComboBox(), presets = new ComboBox();
        private readonly CheckBox humanize = new CheckBox();
        private readonly CheckBox exactTiming = new CheckBox();
        private readonly NumericUpDown jitter = new NumericUpDown();
        private readonly Label settingsHint = new Label();
        private double holdMinMs = 65, holdMaxMs = 125, chordSpreadMs = 2.5;
        private readonly Label connection = new Label(), song = new Label(), floor = new Label(), detail = new Label(), keys = new Label(), counter = new Label();
        private readonly ProgressBar progress = new ProgressBar();
        private readonly Button toggle = new Button(), stop = new Button();
        private readonly Panel settingsPanel = new Panel();
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly Icon applicationIcon;
        private bool stopHotkeyReady;
        private int logLines;
        private const int HotkeyToggle = 8108, HotkeyStop = 8110;

        public MainWindow()
        {
            Text = "ADOFAI Auto Player · 冰与火之舞自动演奏";
            applicationIcon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Icon = applicationIcon;
            Font = new Font("Microsoft YaHei UI", 9F);
            BackColor = BackgroundColor; ForeColor = TextColor;
            AutoScaleDimensions = new SizeF(96F,96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1040, 760); MinimumSize = new Size(1056, 799);
            StartPosition = FormStartPosition.CenterScreen;
            BuildLayout();
            LoadSettings();
            playback = new Playback();
            try { playback.Configure(ReadSettings().ToPlanner()); }
            catch (Exception ex) { AppendLog("配置未应用：" + ex.Message); }
            toggle.Click += delegate { TogglePlayback(); };
            stop.Click += delegate { playback.SetEnabled(false); };
            refresh.Interval = 100; refresh.Tick += delegate { RefreshStatus(); }; refresh.Start();
            if (Environment.GetEnvironmentVariable("ADOFAI_LIVE_AUTO_ENABLE") == "1")
            {
                // DSH live plugin host: arm without requiring a physical F8 press.
                try { playback.Configure(ReadSettings().ToPlanner()); playback.SetEnabled(true); AppendLog("已由 DSH live 自动启用（Precision 配置）。"); }
                catch (Exception ex) { AppendLog("自动启用失败：" + ex.Message); }
            }
            tray.Icon = Icon; tray.Text = "ADOFAI Auto Player · F8 开关 / F10 停止"; tray.Visible = true;
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("打开控制台", null, delegate { RestoreWindow(); });
            menu.Items.Add("启用 / 停止  F8", null, delegate { TogglePlayback(); });
            menu.Items.Add("紧急停止  F10", null, delegate { playback.SetEnabled(false); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { Close(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { RestoreWindow(); };
            Resize += delegate { if (WindowState == FormWindowState.Minimized) Hide(); };
            AppendLog("选择按键，按 F8 启用后开始关卡。");
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            bool toggleReady = RegisterHotKey(Handle, HotkeyToggle, 0x4000, 0x77);
            stopHotkeyReady = RegisterHotKey(Handle, HotkeyStop, 0x4000, 0x79);
            if (!toggleReady) AppendLog("F8 被其他软件占用；仍可通过启用按钮控制。");
            if (!stopHotkeyReady) AppendLog("F10 被其他软件占用，暂不能启用演奏；请解除占用后重新打开软件。");
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && playback != null)
            {
                if (m.WParam.ToInt32() == HotkeyToggle) TogglePlayback();
                if (m.WParam.ToInt32() == HotkeyStop) playback.SetEnabled(false);
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            refresh.Stop();
            if (playback != null) playback.Dispose();
            UnregisterHotKey(Handle, HotkeyToggle); UnregisterHotKey(Handle, HotkeyStop);
            tray.Visible = false; tray.Dispose();
            try { SaveSettings(ReadSettings()); } catch { }
            base.OnFormClosing(e);
        }

        private void RestoreWindow() { Show(); WindowState = FormWindowState.Normal; Activate(); }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && applicationIcon != null) applicationIcon.Dispose();
        }

        private static Label LabelFor(string text, float size, Color color)
        {
            return new Label { Text = text, ForeColor = color, Font = new Font("Microsoft YaHei UI", size), AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        }

        private static void StyleInput(Control input)
        {
            input.BackColor = Color.FromArgb(35, 47, 62); input.ForeColor = TextColor;
            input.Font = new Font("Microsoft YaHei UI", 10F); input.Dock = DockStyle.Fill; input.Margin = new Padding(0, 5, 0, 5);
            TextBox box = input as TextBox; if (box != null) box.BorderStyle = BorderStyle.FixedSingle;
            ComboBox combo = input as ComboBox; if (combo != null) { combo.FlatStyle = FlatStyle.Flat; combo.DropDownStyle = ComboBoxStyle.DropDownList; }
        }

        private static void StyleButton(Button button, string text, Color back, Color fore)
        {
            button.Text = text; button.BackColor = back; button.ForeColor = fore;
            button.FlatStyle = FlatStyle.Flat; button.FlatAppearance.BorderSize = 0;
            button.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
            button.Cursor = Cursors.Hand; button.Size = new Size(180, 42); button.Margin = new Padding(0, 0, 12, 0);
        }

        private void BuildLayout()
        {
            TableLayoutPanel root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(26, 18, 26, 18), ColumnCount = 1, RowCount = 5 };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 84));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 66));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 146));
            Controls.Add(root);
            TableLayoutPanel header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            header.RowStyles.Add(new RowStyle(SizeType.Absolute, 44)); header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            header.Controls.Add(LabelFor("ADOFAI AUTO PLAYER", 23, TextColor), 0, 0);
            header.Controls.Add(LabelFor("冰与火之舞自动演奏   /   自动识谱", 10, MutedColor), 0, 1);
            root.Controls.Add(header, 0, 0);
            connection.Dock = DockStyle.Fill; connection.Font = new Font(Font, FontStyle.Bold); connection.ForeColor = AccentColor; connection.TextAlign = ContentAlignment.MiddleLeft;
            root.Controls.Add(connection, 0, 1);

            TableLayoutPanel cards = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 6, 0, 14) };
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 49)); cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 51));
            root.Controls.Add(cards, 0, 2);
            settingsPanel.Dock = DockStyle.Fill; settingsPanel.BackColor = CardColor; settingsPanel.Padding = new Padding(20, 12, 20, 12); settingsPanel.Margin = new Padding(0, 0, 10, 0);
            cards.Controls.Add(settingsPanel, 0, 0);
            TableLayoutPanel form = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 8 };
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 94)); form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 7; i++) form.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            form.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); settingsPanel.Controls.Add(form);
            Label settingsTitle = LabelFor("演奏设置", 12, TextColor); form.Controls.Add(settingsTitle, 0, 0);
            Button feel = new Button(); StyleButton(feel, "按键手感…", Color.FromArgb(36,48,64), AccentColor);
            feel.Dock = DockStyle.Right; feel.Width = 126; feel.Margin = new Padding(0,0,0,4);
            feel.Click += delegate { EditFeel(); }; form.Controls.Add(feel, 1, 0);
            presets.Items.AddRange(new object[] { "四键  D F / J K", "八键  A S D F / J K L ;", "自定义" }); StyleInput(presets);
            presets.SelectedIndexChanged += delegate
            {
                if (presets.SelectedIndex == 0) { leftKeys.Text = "D,F"; rightKeys.Text = "J,K"; }
                if (presets.SelectedIndex == 1) { leftKeys.Text = "A,S,D,F"; rightKeys.Text = "J,K,L,SEMICOLON"; }
            };
            AddRow(form, 1, "按键预设", presets);
            StyleInput(leftKeys); StyleInput(rightKeys); AddRow(form, 2, "左手按键", leftKeys); AddRow(form, 3, "右手按键", rightKeys);
            StyleInput(mode); mode.Items.AddRange(new object[] { "节奏指法（推荐）", "始终交替双手", "按顺序循环", "单键演奏" }); AddRow(form, 4, "手法模式", mode);
            FlowLayoutPanel humanRow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
            humanize.Text = "启用"; humanize.ForeColor = TextColor; humanize.AutoSize = true; humanize.Margin = new Padding(0, 8, 12, 0);
            jitter.Minimum = 0; jitter.Maximum = 80; jitter.DecimalPlaces = 1; jitter.Increment = 1M; jitter.Size = new Size(68, 26); jitter.Margin = new Padding(0, 5, 6, 0); jitter.BackColor = Color.FromArgb(35, 47, 62); jitter.ForeColor = TextColor;
            Label unit = new Label { Text = "毫秒", AutoSize = true, ForeColor = MutedColor, Margin = new Padding(0, 9, 0, 0) };
            humanRow.Controls.Add(humanize); humanRow.Controls.Add(jitter); humanRow.Controls.Add(unit); AddRow(form, 5, "随机时差", humanRow);
            humanize.CheckedChanged += delegate { jitter.Enabled = humanize.Checked && !exactTiming.Checked; };
            exactTiming.Text = "精准模式（关闭时间波动）"; exactTiming.ForeColor = AccentColor; exactTiming.AutoSize = true; exactTiming.Dock = DockStyle.Fill;
            exactTiming.CheckedChanged += delegate { jitter.Enabled = humanize.Checked && !exactTiming.Checked; UpdateFeelHint(); };
            AddRow(form,6,"精准开关",exactTiming);
            settingsHint.Dock = DockStyle.Fill; settingsHint.Font = new Font("Microsoft YaHei UI",8.5F); settingsHint.ForeColor = MutedColor;
            settingsHint.TextAlign = ContentAlignment.TopLeft; settingsHint.Padding = new Padding(0, 8, 0, 0); form.Controls.Add(settingsHint, 0, 7); form.SetColumnSpan(settingsHint, 2);

            Panel monitor = new Panel { Dock = DockStyle.Fill, BackColor = CardColor, Padding = new Padding(22, 16, 22, 16), Margin = new Padding(10, 0, 0, 0) }; cards.Controls.Add(monitor, 1, 0);
            TableLayoutPanel live = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7 };
            live.RowStyles.Add(new RowStyle(SizeType.Absolute, 28)); live.RowStyles.Add(new RowStyle(SizeType.Absolute, 60)); live.RowStyles.Add(new RowStyle(SizeType.Absolute, 44)); live.RowStyles.Add(new RowStyle(SizeType.Absolute, 18)); live.RowStyles.Add(new RowStyle(SizeType.Absolute, 30)); live.RowStyles.Add(new RowStyle(SizeType.Absolute, 44)); live.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); monitor.Controls.Add(live);
            live.Controls.Add(LabelFor("当前关卡", 10, MutedColor), 0, 0);
            song.Dock = DockStyle.Fill; song.Font = new Font("Microsoft YaHei UI", 16, FontStyle.Bold); song.ForeColor = TextColor; song.Text = "等待游戏"; song.AutoEllipsis = true; live.Controls.Add(song, 0, 1);
            floor.Dock = DockStyle.Fill; floor.ForeColor = TextColor; floor.Font = new Font("Microsoft YaHei UI", 15); floor.Text = "0 / 0"; live.Controls.Add(floor, 0, 2);
            progress.Dock = DockStyle.Fill; progress.Maximum = 1000; progress.Margin = new Padding(0, 0, 0, 8); live.Controls.Add(progress, 0, 3);
            counter.Dock = DockStyle.Fill; counter.ForeColor = MutedColor; live.Controls.Add(counter, 0, 4);
            keys.Dock = DockStyle.Fill; keys.Font = new Font("Consolas", 18, FontStyle.Bold); keys.ForeColor = AccentColor; keys.Text = "—"; live.Controls.Add(keys, 0, 5);
            detail.Dock = DockStyle.Fill; detail.ForeColor = MutedColor; detail.Text = "打开游戏后自动识别当前关卡。"; live.Controls.Add(detail, 0, 6);

            FlowLayoutPanel actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Padding = new Padding(0, 7, 0, 0), Margin = Padding.Empty };
            StyleButton(toggle, "启用自动演奏   F8", AccentColor, BackgroundColor); StyleButton(stop, "紧急停止   F10", Color.FromArgb(82, 42, 51), Color.FromArgb(255, 190, 194));
            Button save = new Button(); StyleButton(save, "保存设置", Color.FromArgb(36, 48, 64), TextColor); save.Size = new Size(120, 42);
            save.Click += delegate { try { AppSettings value = ReadSettings(); Planner.Build(new System.Collections.Generic.List<Note>(), value.ToPlanner()); SaveSettings(value); AppendLog("设置已保存，下次启用时应用。"); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "请检查设置"); } };
            actions.Controls.Add(toggle); actions.Controls.Add(stop); actions.Controls.Add(save);
            Label shortcutHint = LabelFor("最小化后继续运行\n关卡开始前启用，切回游戏即可", 8.5F, MutedColor); shortcutHint.Dock = DockStyle.None; shortcutHint.Size = new Size(230, 44); shortcutHint.Margin = new Padding(10, 0, 0, 0); actions.Controls.Add(shortcutHint);
            root.Controls.Add(actions, 0, 3);
            log.Dock = DockStyle.Fill; log.Multiline = true; log.ReadOnly = true; log.ScrollBars = ScrollBars.Vertical; log.BackColor = Color.FromArgb(12, 18, 26); log.ForeColor = MutedColor; log.BorderStyle = BorderStyle.None; log.Font = new Font("Microsoft YaHei UI", 8.5F); log.Margin = new Padding(0, 8, 0, 0); root.Controls.Add(log, 0, 4);
        }

        private static void AddRow(TableLayoutPanel table, int row, string title, Control value)
        {
            table.Controls.Add(LabelFor(title, 9, MutedColor), 0, row); table.Controls.Add(value, 1, row);
        }

        private void UpdateFeelHint()
        {
            settingsHint.Text = (exactTiming.Checked ? "精准时序；" : "自然时序；") + "按压 " + holdMinMs.ToString("0") + "–" + holdMaxMs.ToString("0") + " ms。\n密集段自动缩短；逗号键写 COMMA。";
        }

        private void EditFeel()
        {
            using (Form dialog = new Form())
            {
                dialog.Text = "按键手感"; dialog.Font = Font; dialog.BackColor = BackgroundColor; dialog.ForeColor = TextColor;
                dialog.StartPosition = FormStartPosition.CenterParent; dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                dialog.MaximizeBox = dialog.MinimizeBox = false; dialog.ClientSize = new Size(530,420);
                TableLayoutPanel layout = new TableLayoutPanel { Dock=DockStyle.Fill, Padding=new Padding(24), ColumnCount=2, RowCount=7 };
                layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,140)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
                for(int i=0;i<5;i++) layout.RowStyles.Add(new RowStyle(SizeType.Absolute,46));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent,100)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute,46));
                dialog.Controls.Add(layout);
                ComboBox profile = new ComboBox(); StyleInput(profile); profile.Items.AddRange(new object[]{"轻微波动","自然 · 推荐","明显波动","自定义"});
                AddRow(layout,0,"手感预设",profile);
                NumericUpDown timing = FeelNumber(0,80,(double)jitter.Value), minimum=FeelNumber(10,500,holdMinMs), maximum=FeelNumber(10,500,holdMaxMs), spread=FeelNumber(0,15,chordSpreadMs);
                AddRow(layout,1,"最大随机时差 / ms",timing); AddRow(layout,2,"最短按压 / ms",minimum);
                AddRow(layout,3,"最长按压 / ms",maximum); AddRow(layout,4,"和弦展开 / ms",spread);
                Label help = LabelFor("时差越大，早晚判定越明显；密集段会自动收窄。\n精准开关开启时，时差设置会保留到关闭后使用。\n按压时长只影响普通音符。",9,MutedColor);
                help.TextAlign=ContentAlignment.TopLeft; help.Padding=new Padding(0,10,0,0); layout.Controls.Add(help,0,5);layout.SetColumnSpan(help,2);
                FlowLayoutPanel actions=new FlowLayoutPanel { Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,WrapContents=false };
                Button apply=new Button(),cancel=new Button();StyleButton(apply,"应用",AccentColor,BackgroundColor);StyleButton(cancel,"取消",CardColor,TextColor);
                apply.Width=cancel.Width=105; cancel.DialogResult=DialogResult.Cancel; actions.Controls.Add(apply);actions.Controls.Add(cancel);
                layout.Controls.Add(actions,0,6);layout.SetColumnSpan(actions,2);dialog.CancelButton=cancel;
                profile.SelectedIndex=3;
                profile.SelectedIndexChanged += delegate {
                    if(profile.SelectedIndex==0){timing.Value=2;minimum.Value=40;maximum.Value=75;spread.Value=.5M;}
                    if(profile.SelectedIndex==1){timing.Value=72;minimum.Value=65;maximum.Value=125;spread.Value=2.5M;}
                    if(profile.SelectedIndex==2){timing.Value=80;minimum.Value=80;maximum.Value=160;spread.Value=4;}
                };
                apply.Click += delegate {
                    if(minimum.Value>maximum.Value){MessageBox.Show(dialog,"最短按压不能大于最长按压。","请检查设置");return;}
                    holdMinMs=(double)minimum.Value;holdMaxMs=(double)maximum.Value;chordSpreadMs=(double)spread.Value;
                    jitter.Value=timing.Value; humanize.Checked=true; UpdateFeelHint(); dialog.DialogResult=DialogResult.OK;
                };
                if(dialog.ShowDialog(this)==DialogResult.OK) { SaveSettings(ReadSettings()); AppendLog("手感已保存；按压 "+holdMinMs+"–"+holdMaxMs+" ms，随机时差上限 "+jitter.Value+" ms。"); }
            }
        }
        private static NumericUpDown FeelNumber(double min,double max,double value)
        {
            return new NumericUpDown { Minimum=(decimal)min,Maximum=(decimal)max,Value=(decimal)Math.Max(min,Math.Min(max,value)),DecimalPlaces=1,Increment=1,Dock=DockStyle.Fill,Margin=new Padding(0,8,0,8),BackColor=Color.FromArgb(35,47,62),ForeColor=TextColor };
        }

        private void LoadSettings()
        {
            AppSettings value = new AppSettings();
            try
            {
                if (File.Exists(Program.SettingsFile))
                    using (FileStream stream = File.OpenRead(Program.SettingsFile)) value = (AppSettings)new XmlSerializer(typeof(AppSettings)).Deserialize(stream);
                if(value.SchemaVersion<2 && value.Humanize) value.JitterMs=Math.Max(72,value.JitterMs);
                Planner.Build(new System.Collections.Generic.List<Note>(), value.ToPlanner());
            }
            catch (Exception ex) { value = new AppSettings(); AppendLog("旧设置无效，已使用默认配置：" + ex.Message); }
            presets.SelectedIndex = 2; leftKeys.Text = value.LeftKeys; rightKeys.Text = value.RightKeys;
            string[] names = { "Adaptive", "Alternate", "Cycle", "Single" };
            mode.SelectedIndex = Math.Max(0, Array.IndexOf(names, value.Mode));
            humanize.Checked = value.Humanize; jitter.Value = Math.Max(0, Math.Min(80, (decimal)value.JitterMs));
            holdMinMs=value.HoldMinMs;holdMaxMs=value.HoldMaxMs;chordSpreadMs=value.ChordSpreadMs;UpdateFeelHint();
            exactTiming.Checked=value.ExactTiming;
        }

        private AppSettings ReadSettings()
        {
            string[] names = { "Adaptive", "Alternate", "Cycle", "Single" };
            return new AppSettings { SchemaVersion=2,LeftKeys = leftKeys.Text.Trim(), RightKeys = rightKeys.Text.Trim(), Mode = names[Math.Max(0, mode.SelectedIndex)], Humanize = humanize.Checked, ExactTiming=exactTiming.Checked,JitterMs = (double)jitter.Value,HoldMinMs=holdMinMs,HoldMaxMs=holdMaxMs,ChordSpreadMs=chordSpreadMs };
        }

        private static void SaveSettings(AppSettings value)
        {
            value.SchemaVersion=2;
            Directory.CreateDirectory(Program.DataDirectory);
            string temp = Program.SettingsFile + ".tmp";
            using (FileStream stream = File.Create(temp)) new XmlSerializer(typeof(AppSettings)).Serialize(stream, value);
            if (File.Exists(Program.SettingsFile)) File.Replace(temp, Program.SettingsFile, null);
            else File.Move(temp, Program.SettingsFile);
        }

        private void TogglePlayback()
        {
            if (playback.Enabled) { playback.SetEnabled(false); return; }
            if (!stopHotkeyReady) { MessageBox.Show(this, "无法注册全局紧急停止键 F10。请关闭占用该键的软件，再重新打开 ADOFAI Auto Player。", "热键冲突"); return; }
            try { AppSettings settings = ReadSettings(); playback.Configure(settings.ToPlanner()); SaveSettings(settings); playback.SetEnabled(true); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "请检查设置", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        private void RefreshStatus()
        {
            PlayerStatus current = playback.GetStatus();
            connection.Text = current.Running ? "●  正在演奏" : current.Enabled ? "●  已启用 · 等待游戏" : current.Connected ? "●  已连接游戏 · 待命" : "○  正在寻找冰与火之舞";
            connection.ForeColor = current.Connected ? AccentColor : MutedColor;
            song.Text = current.Song; floor.Text = Math.Max(0, current.Floor) + " / " + Math.Max(0, current.TotalFloors);
            progress.Value = current.TotalFloors <= 0 ? 0 : Math.Max(0, Math.Min(1000, (int)(1000.0 * current.Floor / current.TotalFloors)));
            counter.Text = "已发送 " + current.Presses + " 次按压    ·    " + current.Pitch.ToString("0.##") + "×";
            keys.Text = current.CurrentKeys; detail.Text = current.Detail;
            toggle.Text = current.Enabled ? "停止自动演奏   F8" : "启用自动演奏   F8";
            settingsPanel.Enabled = !current.Enabled;
            foreach (string item in playback.DrainLogs()) AppendLog(item);
        }

        private void AppendLog(string message)
        {
            if (logLines++ > 200) { log.Clear(); logLines = 0; }
            log.AppendText(message + Environment.NewLine);
        }

        [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr window, int id);
    }
}
