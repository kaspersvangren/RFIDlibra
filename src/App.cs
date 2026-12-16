using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace RFIDlibra
{
    public static class AppInfo
    {
        public const string Version = "1.2.2";

        public static string DataDir
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RFIDlibra");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string TokenFile { get { return Path.Combine(DataDir, "nøgle.txt"); } }

        public static string Load(string name)
        {
            try { string f = Path.Combine(DataDir, name); return File.Exists(f) ? File.ReadAllText(f).Trim() : ""; } catch { return ""; }
        }

        public static void Save(string name, string value)
        {
            try { File.WriteAllText(Path.Combine(DataDir, name), value); } catch { }
        }
    }

    /// <summary>
    /// Programmet: ikon ved uret, skrankevinduet, Cicero-serveren og læserens arbejdstråd.
    /// Værktøj, indstillinger og fejlfinding åbnes hver i sit Edge-vindue.
    /// </summary>
    public sealed class App : ApplicationContext, IToolBackend
    {
        public readonly Log Log = Log.Shared;
        public Worker Worker { get; private set; }

        private readonly string token;
        private readonly CiceroServer server;
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly ToolStripMenuItem autostartItem;
        private readonly Timer timer = new Timer { Interval = 1000 };
        private Feusb usb;
        private string usbError;
        private volatile bool staffConnect;
        private DateTime lastServiceCheck = DateTime.MinValue;
        private volatile string mode = "IDLE";
        private string iconKey;
        private volatile string library;
        private readonly Control invoker = new Control();   // til at køre ting på brugerfladens tråd (COM, menuer)
        private readonly Widget widget;
        public UpdateCheck Updates { get; private set; }
        public GateWatch Gates { get; private set; }
        private readonly Timer blinkTimer = new Timer { Interval = 300 };
        private readonly Dictionary<string, Icon> icons = new Dictionary<string, Icon>();
        private bool blinkOn;
        private AlarmWindow alarms;
        private volatile string sip2Status = "";

        public App(bool background)
        {
            byte[] b = new byte[16];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            token = BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
            AppInfo.Save("nøgle.txt", token);
            library = AppInfo.Load("library.txt");
            if (library.Length == 0) library = AllUsers.MachineLibrary;   // sat til hele pc'en ved "Installer for alle brugere"
            invoker.CreateControl();
            Updates = new UpdateCheck(Log, invoker);
            Gates = new GateWatch(Log);

            Log.Write("RFIDlibra " + AppInfo.Version + " startet" + (background ? " i baggrunden" : "") + ". Windows " + Environment.OSVersion.Version);
            if (Log.FilePath != null) Log.Write("Loggen gemmes også her: " + Log.FilePath);
            Log.Write(StartInfo.Describe());
            SystemEvents.SessionEnding += OnSessionEnding;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;

            server = new CiceroServer(Log, new Hub(this));
            server.Ui = new UiServer(this, token);
            server.Start();

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("Vis skrankevinduet", null, (s, e) => ShowWidget());
            AddPages(menu);
            menu.Items.Add(new ToolStripSeparator());
            autostartItem = new ToolStripMenuItem("Start med Windows") { Checked = Launcher.AutostartEnabled };
            autostartItem.Click += (s, e) => MessageBox.Show(SetAutostart(!Launcher.AutostartEnabled), "RFIDlibra");
            menu.Items.Add(autostartItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Afslut", null, (s, e) => Quit());
            menu.Items[0].Font = new Font(menu.Items[0].Font, FontStyle.Bold);
            UpdateAutostartItem();
            tray.ContextMenuStrip = menu;
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowWidget(); };

            ContextMenuStrip wmenu = new ContextMenuStrip();
            AddPages(wmenu);
            wmenu.Items.Add(new ToolStripSeparator());
            wmenu.Items.Add("Skjul vinduet", null, (s, e) => { widget.HideWidget(); Log.Write("Skrankevinduet er skjult - vis det igen fra ikonet ved uret."); });
            wmenu.Items.Add("Afslut RFIDlibra", null, (s, e) => Quit());
            widget = new Widget(this, wmenu);
            tray.Text = "RFIDlibra";
            UpdateTray();
            tray.Visible = true;

            CheckServices();
            StartReader();
            if (Gates.Settings.Enabled) { Log.Write("Gatealarmer er slået til."); Gates.Start(); }

            timer.Tick += (s, e) => { UpdateTray(); Updates.Tick(); if ((DateTime.Now - lastServiceCheck).TotalSeconds > 10) CheckServices(); };
            timer.Start();
            blinkTimer.Tick += (s, e) => BlinkTray();
            blinkTimer.Start();

            if (!Widget.StartHidden) widget.ShowWidget();
            else Log.Write("Skrankevinduet er skjult - vis det fra ikonet ved uret.");
        }

        private void AddPages(ContextMenuStrip m)
        {
            int at = m.Items.Count;
            m.Items.Add("Værktøj til tags", null, (s, e) => OpenTool());
            m.Items.Add("Indstillinger", null, (s, e) => Open("indstillinger"));
            m.Items.Add("Fejlfinding", null, (s, e) => Open("fejlfinding"));
            ToolStripMenuItem al = new ToolStripMenuItem("Gatealarmer", null, (s, e) => OpenAlarms(0));
            m.Opening += (s, e) => al.Visible = Gates.Settings.Enabled;
            m.Items.Insert(at + 1, al);
        }

        /// <summary>Åbner listen over gatealarmer, filtreret til en gate (0 = alle).</summary>
        public void OpenAlarms(int gate)
        {
            if (invoker.InvokeRequired) { invoker.BeginInvoke((Action)(() => OpenAlarms(gate))); return; }
            if (alarms == null || alarms.IsDisposed) alarms = new AlarmWindow(Gates, gate);
            else alarms.ShowGate(gate);
            if (!alarms.Visible) alarms.Show();
            if (alarms.WindowState == FormWindowState.Minimized) alarms.WindowState = FormWindowState.Normal;
            alarms.Activate();
        }

        public void Open(string page)
        {
            Launcher.OpenUi(token, page, Log);
        }

        private ToolWindow tool;

        /// <summary>Åbner værktøjsvinduet (eller henter det frem, hvis det allerede er åbent).</summary>
        public void OpenTool()
        {
            if (invoker.InvokeRequired) { invoker.BeginInvoke((Action)OpenTool); return; }
            if (tool == null || tool.IsDisposed) tool = new ToolWindow(this);
            if (!tool.Visible) tool.Show();
            if (tool.WindowState == FormWindowState.Minimized) tool.WindowState = FormWindowState.Normal;
            tool.Activate();
        }

        // ---------- Værktøjet ----------

        public string Library { get { return library ?? ""; } }

        private Worker.ToolResult OnReader(Func<Worker, Worker.ToolResult> f)
        {
            Worker w = Worker;
            if (w == null || !w.Running) return Worker.ToolResult.Bad("Læseren er ikke forbundet");
            try { return f(w) ?? Worker.ToolResult.Bad("Intet svar fra læseren"); }
            catch (Exception e) { return Worker.ToolResult.Bad(e.Message); }
        }

        public Worker.ToolResult ToolAlarm(string mac, bool on) { return OnReader(w => w.ToolAlarm(mac, on)); }
        public Worker.ToolResult ToolReset(string mac) { return OnReader(w => w.ToolReset(mac)); }
        public Worker.ToolResult ToolProgram(string mac, string barcode, int seq, int num, string lib, bool confirmed)
        {
            return OnReader(w => w.ToolProgram(mac, barcode, seq, num, lib, confirmed));
        }

        /// <summary>Viser skrankevinduet (kan kaldes fra alle tråde, fx når programmet startes igen).</summary>
        public void ShowWidget()
        {
            if (invoker.InvokeRequired) { invoker.BeginInvoke((Action)ShowWidget); return; }
            widget.ShowWidget();
        }

        // ---------- Skrankevinduet ----------

        public WidgetState GetWidgetState()
        {
            Worker w = Worker;
            bool readerOk = w != null && w.Running && w.ReaderOk;
            return new WidgetState
            {
                ReaderOk = readerOk,
                ReaderText = usbError ?? (w == null ? "Starter ..." : w.ReaderText),
                Listening = server.ClientCount > 0,
                BindError = server.BindError,
                StaffConnect = staffConnect,
                Tags = readerOk ? w.Views : new TagView[0],
                Gates = Gates.Settings.Enabled ? Gates.View() : null,
            };
        }

        /// <summary>Alarm til/fra på alle bøger på læseren (knapperne i skrankevinduet). Returnerer null, når det lykkedes.</summary>
        public string AlarmAll(bool on)
        {
            Worker w = Worker;
            if (w == null || !w.Running) return "Læseren er ikke forbundet";
            Log.Write("Skrankevinduet: alarm " + (on ? "TIL" : "FRA") + " på alle bøger");
            CiceroServer.Result r;
            try { r = w.Alarm(on); }
            catch (Exception e) { return e.Message; }
            if (r.Code == 200) return null;
            if (r.Code == 400) return "Der ligger ingen bøger på læseren";
            return "Alarmen blev ikke ændret på alle bøger - prøv igen";
        }

        // ---------- Læseren ----------

        private void StartReader()
        {
            if (usb == null)
            {
                try
                {
                    Feusb.EnsureBundled(Log);
                    string saved = AppInfo.Load("feusb.txt");
                    List<Feusb.Candidate> found = Feusb.FindCandidates(saved);
                    Feusb.Candidate chosen = found.FirstOrDefault(c => c.Usable && saved.Length > 0 && string.Equals(c.Path, saved, StringComparison.OrdinalIgnoreCase))
                        ?? found.FirstOrDefault(c => c.Usable);
                    if (chosen == null)
                    {
                        usbError = "FEIG's feusb.dll blev ikke fundet. Læg feusb.dll (64-bit) fra FEIG's driverpakke ved siden af RFIDlibra.exe.";
                        Log.Write("FEJL: " + usbError);
                        return;
                    }
                    usb = Feusb.Load(chosen.Path);
                    Log.Write("Bruger " + usb.Path + " (version " + usb.DllVersion() + ")");
                }
                catch (Exception e)
                {
                    usbError = "feusb.dll kunne ikke bruges: " + e.Message;
                    Log.Write("FEJL: " + usbError);
                    return;
                }
            }
            Worker w = new Worker(usb, Log) { Server = server, LibraryForNewChips = library, Mode = mode };
            Worker = w;
            w.Start();
        }

        public void Reconnect()
        {
            Worker w = Worker;
            if (w != null) w.Stop();
            Log.Write("Forbinder til læseren igen.");
            StartReader();
        }

        public void SelfTest()
        {
            Worker w = Worker;
            if (w != null) w.RequestSelfTest();
        }

        public void SetLogRaw(bool on)
        {
            Worker w = Worker;
            if (w != null) w.LogRaw = on;
        }

        public void SetLibrary(string lib)
        {
            lib = lib.Trim();
            library = lib;
            AppInfo.Save("library.txt", lib);
            Worker w = Worker;
            if (w != null) w.LibraryForNewChips = lib;
        }

        public string SetAutostart(bool on)
        {
            if (invoker.InvokeRequired) return (string)invoker.Invoke((Func<string>)(() => SetAutostart(on)));
            string msg;
            try { msg = on ? Launcher.EnableAutostart() : Launcher.DisableAutostart(); }
            catch (Exception e) { msg = "Det lykkedes ikke: " + e.Message; }
            Log.Write(msg);
            autostartItem.Checked = Launcher.AutostartEnabled;
            return msg;
        }

        /// <summary>Installer/fjern for alle brugere på pc'en. Beder om administrative rettigheder og venter på svar.</summary>
        public string SetAllUsers(bool on)
        {
            Log.Write(on ? "Installerer for alle brugere - Windows beder om administrator." : "Fjerner for alle brugere - Windows beder om administrator.");
            bool ok;
            string msg = AllUsers.RunElevated(on, library, out ok);
            if (ok && on && Launcher.AutostartEnabled)
            {
                SetAutostart(false);   // brugerens egen genvej er overflødig nu
                msg += " Din egen \"Start med Windows\" er slået fra, da den ikke længere er nødvendig.";
            }
            Log.Write(msg);
            UpdateAutostartItem();
            return msg;
        }

        private void UpdateAutostartItem()
        {
            if (invoker.InvokeRequired) { invoker.BeginInvoke((Action)UpdateAutostartItem); return; }
            bool all = AllUsers.Installed;
            autostartItem.Enabled = !all;
            autostartItem.Text = all ? "Start med Windows (installeret for alle brugere)" : "Start med Windows";
            autostartItem.Checked = all || Launcher.AutostartEnabled;
        }

        private void CheckServices()
        {
            lastServiceCheck = DateTime.Now;
            try
            {
                bool running = false;
                foreach (ServiceController sc in ServiceController.GetServices())
                {
                    string n = (sc.DisplayName + " " + sc.ServiceName).ToLowerInvariant();
                    if ((n.Contains("staffconnect") || n.Contains("arbiter")) && sc.Status == ServiceControllerStatus.Running) running = true;
                }
                if (running && !staffConnect) Log.Write("ADVARSEL: staffConnect link kører på denne pc og kan tage læseren fra RFIDlibra.");
                staffConnect = running;
            }
            catch { }
        }

        // ---------- Tilstand til brugerfladen ----------

        public string StateJson()
        {
            Worker w = Worker;
            bool readerOk = w != null && w.Running && w.ReaderOk;
            string readerText = usbError ?? (w == null ? "Starter ..." : w.ReaderText);
            StringBuilder sb = new StringBuilder("{");
            sb.Append("\"version\":").Append(Json.Str(AppInfo.Version));
            sb.Append(",\"reader\":{\"ok\":").Append(readerOk ? "true" : "false");
            sb.Append(",\"text\":").Append(Json.Str(readerText));
            sb.Append(",\"name\":").Append(Json.Str(w != null ? w.ReaderName : ""));
            sb.Append(",\"stats\":").Append(Json.Str(w != null ? w.StatsText : ""));
            sb.Append(",\"feusb\":").Append(Json.Str(usb != null ? usb.Path : ""));
            sb.Append("},\"cicero\":{\"listening\":").Append(server.ClientCount > 0 ? "true" : "false");
            sb.Append(",\"error\":").Append(Json.Str(server.BindError));
            sb.Append("},\"staffConnect\":").Append(staffConnect ? "true" : "false");
            sb.Append(",\"tags\":").Append(w != null && readerOk ? w.TagsJson : "[]");
            sb.Append(",\"settings\":{\"library\":").Append(Json.Str(library));
            sb.Append(",\"autostart\":").Append(Launcher.AutostartEnabled ? "true" : "false");
            sb.Append(",\"allUsers\":").Append(AllUsers.Installed ? "true" : "false");
            sb.Append(",\"allUsersDir\":").Append(Json.Str(AllUsers.Dir));
            sb.Append(",\"updateCheck\":").Append(Updates.Enabled ? "true" : "false");
            sb.Append(",\"updateStatus\":").Append(Json.Str(Updates.Status));
            sb.Append(",\"repo\":").Append(Json.Str(UpdateCheck.RepoUrl));
            sb.Append(",\"logRaw\":").Append(w != null && w.LogRaw ? "true" : "false");
            sb.Append("},\"gate\":").Append(GateJson());
            sb.Append("}");
            return sb.ToString();
        }

        // ---------- Gatealarmer ----------

        private string GateJson()
        {
            GateSettings g = Gates.Settings;
            GateSettings d = new GateSettings();
            GateWatch.Defaults(d, library);
            StringBuilder sb = new StringBuilder("{");
            sb.Append("\"enabled\":").Append(g.Enabled ? "true" : "false");
            sb.Append(",\"server\":").Append(Json.Str(g.Server));
            sb.Append(",\"sip2url\":").Append(Json.Str(g.Sip2Url.Length > 0 ? g.Sip2Url : d.Sip2Url));
            sb.Append(",\"sip2user\":").Append(Json.Str(g.Sip2User));
            sb.Append(",\"hasPassword\":").Append(g.Sip2Password.Length > 0 ? "true" : "false");
            sb.Append(",\"institution\":").Append(Json.Str(g.Institution.Length > 0 ? g.Institution : d.Institution));
            sb.Append(",\"source\":").Append(Json.Str(g.Source));
            sb.Append(",\"connected\":").Append(Gates.Connected ? "true" : "false");
            sb.Append(",\"status\":").Append(Json.Str(Gates.Status));
            sb.Append(",\"sip2Status\":").Append(Json.Str(sip2Status));
            sb.Append(",\"alarms\":").Append(Gates.AlarmCount);
            sb.Append(",\"gates\":[");
            List<int> list = Gates.Gates();
            foreach (int n in g.Names.Keys) if (!list.Contains(n)) list.Add(n);
            list.Sort();
            for (int i = 0; i < list.Count; i++)
            {
                string name;
                if (i > 0) sb.Append(',');
                sb.Append("{\"no\":").Append(list[i]).Append(",\"name\":").Append(Json.Str(g.Names.TryGetValue(list[i], out name) ? name : "")).Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        /// <summary>Gemmer indstillingerne fra siden. Adgangskoden ændres kun, hvis der er skrevet en ny.</summary>
        public string SetGate(Dictionary<string, string> q)
        {
            GateSettings old = Gates.Settings;
            GateSettings n = new GateSettings
            {
                Enabled = Get(q, "enabled", old.Enabled ? "1" : "0") == "1",
                Server = Get(q, "server", old.Server).Trim(),
                Sip2Url = Get(q, "sip2url", old.Sip2Url).Trim(),
                Sip2User = Get(q, "sip2user", old.Sip2User).Trim(),
                Institution = Get(q, "institution", old.Institution).Trim(),
                Sip2Password = old.Sip2Password,
                Names = new Dictionary<int, string>(old.Names),
            };
            string pw = Get(q, "password", "");
            if (pw.Length > 0) n.Sip2Password = pw;
            if (Get(q, "clearPassword", "") == "1") n.Sip2Password = "";
            foreach (KeyValuePair<string, string> kv in q)
            {
                int no;
                if (kv.Key.StartsWith("name") && int.TryParse(kv.Key.Substring(4), out no) && no > 0 && no < 100) n.Names[no] = kv.Value.Trim();
            }
            GateWatch.Defaults(n, library);
            try { n.SaveForUser(); }
            catch (Exception e) { return "Kunne ikke gemme: " + e.Message; }
            bool wasOn = old.Enabled;
            Gates.Apply(n);
            if (n.Enabled && !wasOn) Log.Write("Gatealarmer er slået til (" + n.Server + ").");
            if (n.Enabled && n.Server.Length == 0) return "Gemt – skriv gatetrackerens adresse";
            if (n.Enabled && !n.Sip2Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "Gemt – SIP2-adressen skal begynde med https://";
            return "Gemt";
        }

        private static string Get(Dictionary<string, string> q, string k, string def)
        {
            string v;
            return q.TryGetValue(k, out v) ? v : def;
        }

        /// <summary>Logger ind i Cicero med SIP2 og spørger efter status. Kører på en baggrundstråd fra siden.</summary>
        public string TestSip2()
        {
            bool ok;
            string msg = Gates.Sip2.Test(out ok);
            sip2Status = (ok ? "✓ " : "✗ ") + msg + " (" + DateTime.Now.ToString("HH:mm") + ")";
            Log.Write("SIP2-test: " + msg);
            return msg;
        }

        public string SaveGateForAll()
        {
            Log.Write("Gemmer gatealarmer for alle brugere - Windows beder om administrator.");
            bool ok;
            string msg = AllUsers.SaveGateForAll(GateSettings.UserFile, out ok);
            Log.Write(msg);
            return msg;
        }

        // ---------- Ikonet ved uret ----------

        private void UpdateTray()
        {
            Worker w = Worker;
            bool readerOk = w != null && w.Running && w.ReaderOk;
            bool listening = server.ClientCount > 0;
            string key;
            Color c;
            string text;
            if (server.BindError != null || !readerOk)
            {
                key = "red"; c = Color.FromArgb(220, 53, 69);
                text = server.BindError ?? usbError ?? (w != null ? w.ReaderText : "Ingen læser");
            }
            else if (!listening)
            {
                key = "amber"; c = Color.FromArgb(232, 160, 32);
                text = "Læseren er klar - Cicero lytter ikke";
            }
            else
            {
                key = "green"; c = Color.FromArgb(40, 167, 92);
                text = "Læseren er klar - Cicero lytter";
            }
            statusKey = key; statusColor = c;
            GateView gv = TrayBlinkView();
            if (gv != null)
            {
                LampView l = gv.Lamps.FirstOrDefault(x => x.State == LampState.Red) ?? gv.Lamps.First(x => x.State == LampState.Yellow);
                text = "Gatealarm – " + l.Name;
            }
            string tip = "RFIDlibra: " + text;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            if (gv == null) SetTrayIcon(key, c);
        }

        private string statusKey = ""; private Color statusColor;

        /// <summary>Gatealarmer, der skal blinke i ikonet ved uret - kun når skrankevinduet er skjult.</summary>
        private GateView TrayBlinkView()
        {
            if (!Gates.Settings.Enabled || widget == null || widget.Visible) return null;
            GateView v = Gates.View();
            return v.Blinking ? v : null;
        }

        private void BlinkTray()
        {
            GateView v = TrayBlinkView();
            if (v == null) { if (iconKey != null && iconKey.StartsWith("alarm")) { SetTrayIcon(statusKey, statusColor); UpdateTray(); } return; }
            blinkOn = !blinkOn;
            if (blinkOn) SetTrayIcon(v.AnyRed ? "alarm-red" : "alarm-yellow", v.AnyRed ? Color.FromArgb(0xff, 0x4d, 0x5e) : Color.FromArgb(0xf7, 0xb7, 0x2b));
            else SetTrayIcon(statusKey, statusColor);
        }

        private void SetTrayIcon(string key, Color c)
        {
            if (key == iconKey) return;
            iconKey = key;
            Icon ic;
            if (!icons.TryGetValue(key, out ic)) { ic = MakeIcon(c); icons[key] = ic; }
            tray.Icon = ic;
        }

        /// <summary>Tegner ikonet: farvet cirkel (status) med to hvide "radiobølger".</summary>
        private static Icon MakeIcon(Color c)
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, 30, 30);
                    using (Pen p = new Pen(Color.White, 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        g.DrawArc(p, 7, 7, 18, 18, -50, 100);
                        g.DrawArc(p, 2, 2, 28, 28, -50, 100);
                    }
                    using (SolidBrush w = new SolidBrush(Color.White)) g.FillEllipse(w, 9, 13, 6, 6);
                }
                IntPtr h = bmp.GetHicon();
                return Icon.FromHandle(h);
            }
        }

        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            Log.Write(e.Reason == SessionEndReasons.Logoff ? "Windows logger af - RFIDlibra lukkes." : "Windows lukker ned eller genstarter - RFIDlibra lukkes.");
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend) Log.Write("Pc'en går i dvale.");
            else if (e.Mode == PowerModes.Resume) Log.Write("Pc'en er vågnet af dvale.");
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock) Log.Write("Skærmen blev låst.");
            else if (e.Reason == SessionSwitchReason.SessionUnlock) Log.Write("Skærmen blev låst op.");
        }

        private void Quit()
        {
            SystemEvents.SessionEnding -= OnSessionEnding;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            timer.Stop();
            blinkTimer.Stop();
            Log.Write("Afslutter.");
            Gates.Stop();
            if (alarms != null && !alarms.IsDisposed) alarms.Close();
            int closed = Launcher.CloseAll();
            if (closed > 0) Log.Write("Lukkede " + closed + " vindue(r) med Indstillinger/Fejlfinding.");
            Worker w = Worker;
            if (w != null) w.Stop();
            server.Stop();
            tray.Visible = false;
            tray.Dispose();
            if (tool != null && !tool.IsDisposed) tool.Close();
            widget.Close();
            ExitThread();
        }

        // ---------- Cicero ----------

        /// <summary>Sender Ciceros forespørgsler videre til den aktuelle arbejdstråd.</summary>
        private sealed class Hub : CiceroServer.IHub
        {
            private readonly App app;
            public Hub(App app) { this.app = app; }

            private Worker Current
            {
                get { Worker w = app.Worker; if (w == null || !w.Running) throw new InvalidOperationException("Reader not connected"); return w; }
            }

            public string StatusJson() { return Current.StatusJson(); }
            public string InventoryJson() { Worker w = app.Worker; return w != null && w.Running ? w.InventoryJson() : "{}"; }
            public CiceroServer.Result Alarm(bool on) { return Current.Alarm(on); }
            public CiceroServer.Result Write(string barcode) { return Current.Write(barcode); }
            public CiceroServer.Result WriteTagBarcode(string tagId, string barcode) { return Current.WriteTagBarcode(tagId, barcode); }
            public void OnClientConnected() { Worker w = app.Worker; if (w != null && w.Running) w.OnClientConnected(); }
            public string Mode { get { return app.mode; } set { app.mode = value; Worker w = app.Worker; if (w != null) w.Mode = value; } }
        }
    }
}
