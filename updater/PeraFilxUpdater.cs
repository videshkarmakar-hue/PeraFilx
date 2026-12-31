// PeraFilx Update Agent
// Checks GitHub Releases for a newer PeraFlix version and installs the .exe asset directly.
// If a release has no .exe asset, it shows an in-window message and never opens GitHub.
//
// Modes:
//   PeraFilxUpdater.exe                 -> Update window (user opened the Update slot)
//   PeraFilxUpdater.exe --launch        -> Auto check on app start: update if needed, then start app
//   PeraFilxUpdater.exe --check         -> Headless check (console output, exit codes)
//   PeraFilxUpdater.exe --download-only -> Headless download of the update .exe (for tests)
// Options:
//   --current <version>   Override installed version (for tests)
//   --api <base-url>      Override GitHub API base (for tests)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PeraFilxUpdater
{
    public class ReleaseInfo
    {
        public string Tag;
        public string Name;
        public string Body;
        public string PublishedAt;
        public string AssetName;
        public string AssetUrl;
        public long AssetSize;
    }

    public static class Program
    {
        public const string Repo = "videshkarmakar-hue/PeraFilx";
        public const string DefaultApi = "https://api.github.com";
        public const string AppExe = "shuffler.exe";
        public const int ExitUpToDate = 0;
        public const int ExitUpdateAvailable = 10;
        public const int ExitUpdateNoAsset = 11;
        public const int ExitError = 2;

        public static string ApiBase = DefaultApi;
        public static bool LaunchMode = false;
        public static bool NoInstall = false;
        public static string JsonFile = null;

        [DllImport("kernel32.dll")]
        static extern IntPtr GetConsoleWindow();

        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [STAThread]
        public static int Main(string[] args)
        {
            bool checkMode = false;
            bool downloadOnly = false;
            string currentOverride = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--launch") LaunchMode = true;
                else if (a == "--no-install") NoInstall = true;
                else if (a == "--check") checkMode = true;
                else if (a == "--download-only") downloadOnly = true;
                else if (a == "--current" && i + 1 < args.Length) currentOverride = args[++i];
                else if (a == "--api" && i + 1 < args.Length) ApiBase = args[++i].TrimEnd('/');
                else if (a == "--json" && i + 1 < args.Length) JsonFile = args[++i];
            }

            if (!checkMode && !downloadOnly)
            {
                IntPtr h = GetConsoleWindow();
                if (h != IntPtr.Zero) ShowWindow(h, 0);
            }

            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
            }
            catch { }
            ServicePointManager.DefaultConnectionLimit = 8;

            string current = currentOverride != null ? currentOverride : ReadInstalledVersion();

            ReleaseInfo rel = null;
            string error = null;
            try { rel = FetchLatestRelease(); }
            catch (Exception ex) { error = ex.Message; }

            if (checkMode)
            {
                if (rel == null)
                {
                    Console.WriteLine("RESULT=ERROR");
                    Console.WriteLine("MESSAGE=" + error);
                    return ExitError;
                }
                Console.WriteLine("CURRENT=" + current);
                Console.WriteLine("TAG=" + rel.Tag);
                Console.WriteLine("NAME=" + rel.Name);
                Console.WriteLine("ASSET=" + (rel.AssetName ?? ""));
                Console.WriteLine("URL=" + (rel.AssetUrl ?? ""));
                Console.WriteLine("SIZE=" + rel.AssetSize);
                if (CompareVersions(StripV(rel.Tag), current) <= 0)
                {
                    Console.WriteLine("RESULT=UPTODATE");
                    return ExitUpToDate;
                }
                if (rel.AssetUrl == null)
                {
                    Console.WriteLine("RESULT=UPDATE_AVAILABLE_NO_ASSET");
                    return ExitUpdateNoAsset;
                }
                Console.WriteLine("RESULT=UPDATE_AVAILABLE");
                return ExitUpdateAvailable;
            }

            if (downloadOnly)
            {
                if (rel == null) { Console.WriteLine("RESULT=ERROR"); Console.WriteLine("MESSAGE=" + error); return ExitError; }
                if (CompareVersions(StripV(rel.Tag), current) <= 0) { Console.WriteLine("RESULT=UPTODATE"); return ExitUpToDate; }
                if (rel.AssetUrl == null) { Console.WriteLine("RESULT=UPDATE_AVAILABLE_NO_ASSET"); return ExitUpdateNoAsset; }
                string path = null;
                try
                {
                    path = DownloadAsset(rel, delegate(int pct) { });
                }
                catch (Exception ex)
                {
                    Console.WriteLine("RESULT=DOWNLOAD_ERROR");
                    Console.WriteLine("MESSAGE=" + ex.Message);
                    return ExitError;
                }
                Console.WriteLine("RESULT=DOWNLOADED");
                Console.WriteLine("FILE=" + path);
                return 0;
            }

            if (LaunchMode)
            {
                // Auto update on app start. Never skip an available update.
                if (rel != null && CompareVersions(StripV(rel.Tag), current) > 0)
                {
                    if (rel.AssetUrl == null)
                    {
                        MessageBox.Show("Direct download is not available for this release.",
                            "PeraFlix Update", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        StartApp();
                        return ExitUpToDate;
                    }
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new UpdateForm(current, rel, true));
                    return ExitUpToDate;
                }
                StartApp();
                return ExitUpToDate;
            }

            // Direct mode: the user opened the Update slot.
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (rel == null)
            {
                MessageBox.Show("Could not check for updates. Check your internet connection and try again.",
                    "PeraFlix Update", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return ExitError;
            }
            if (CompareVersions(StripV(rel.Tag), current) <= 0)
            {
                MessageBox.Show("You have the latest version (v" + current + ").",
                    "PeraFlix Update", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return ExitUpToDate;
            }
            if (rel.AssetUrl == null)
            {
                // No GitHub redirect. In-software message only.
                MessageBox.Show("Direct download is not available for this release.",
                    "PeraFlix Update", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return ExitUpdateNoAsset;
            }
            Application.Run(new UpdateForm(current, rel, false));
            return 0;
        }

        public static string AppDir
        {
            get { return AppDomain.CurrentDomain.BaseDirectory; }
        }

        public static string ReadInstalledVersion()
        {
            try
            {
                string path = Path.Combine(AppDir, "version.txt");
                if (File.Exists(path))
                {
                    string v = File.ReadAllText(path).Trim();
                    if (v.Length > 0) return StripV(v);
                }
            }
            catch { }
            return "0.0.0";
        }

        public static void StartApp()
        {
            try
            {
                string exe = Path.Combine(AppDir, AppExe);
                if (File.Exists(exe)) Process.Start(exe);
            }
            catch { }
        }

        public static string StripV(string v)
        {
            if (v == null) return "0.0.0";
            v = v.Trim();
            if (v.StartsWith("v") || v.StartsWith("V")) v = v.Substring(1);
            return v;
        }

        static int[] VersionParts(string v)
        {
            string s = StripV(v);
            List<int> parts = new List<int>();
            StringBuilder num = new StringBuilder();
            foreach (char c in s)
            {
                if (c >= '0' && c <= '9') num.Append(c);
                else if (num.Length > 0) { parts.Add(int.Parse(num.ToString())); num.Length = 0; }
            }
            if (num.Length > 0) parts.Add(int.Parse(num.ToString()));
            return parts.ToArray();
        }

        public static int CompareVersions(string a, string b)
        {
            int[] pa = VersionParts(a);
            int[] pb = VersionParts(b);
            int len = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < len; i++)
            {
                int x = i < pa.Length ? pa[i] : 0;
                int y = i < pb.Length ? pb[i] : 0;
                if (x > y) return 1;
                if (x < y) return -1;
            }
            return 0;
        }

        static object Get(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v;
            return null;
        }

        public static ReleaseInfo FetchLatestRelease()
        {
            string json;
            if (JsonFile != null)
            {
                json = File.ReadAllText(JsonFile, Encoding.UTF8);
            }
            else
            {
                string url = ApiBase + "/repos/" + Repo + "/releases/latest";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = "PeraFilxUpdater/1.0";
                req.Accept = "application/vnd.github+json";
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                req.AllowAutoRedirect = true;

                using (WebResponse resp = req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    json = sr.ReadToEnd();
                }
            }

            JavaScriptSerializer ser = new JavaScriptSerializer();
            Dictionary<string, object> d = ser.DeserializeObject(json) as Dictionary<string, object>;
            if (d == null) throw new Exception("Bad release data");

            ReleaseInfo rel = new ReleaseInfo();
            rel.Tag = Convert.ToString(Get(d, "tag_name") ?? "");
            rel.Name = Convert.ToString(Get(d, "name") ?? "");
            rel.Body = Convert.ToString(Get(d, "body") ?? "");
            rel.PublishedAt = Convert.ToString(Get(d, "published_at") ?? "");

            object[] assets = Get(d, "assets") as object[];
            if (assets != null)
            {
                Dictionary<string, object> best = null;
                Dictionary<string, object> firstExe = null;
                foreach (object o in assets)
                {
                    Dictionary<string, object> a = o as Dictionary<string, object>;
                    if (a == null) continue;
                    string name = Convert.ToString(Get(a, "name") ?? "");
                    string lower = name.ToLowerInvariant();
                    if (!lower.EndsWith(".exe")) continue;
                    if (firstExe == null) firstExe = a;
                    if (best == null && (lower.Contains("setup") || lower.Contains("installer"))) best = a;
                }
                Dictionary<string, object> pick = best ?? firstExe;
                if (pick != null)
                {
                    rel.AssetName = Convert.ToString(Get(pick, "name") ?? "");
                    rel.AssetUrl = Convert.ToString(Get(pick, "browser_download_url") ?? "");
                    object sz = Get(pick, "size");
                    if (sz != null)
                    {
                        try { rel.AssetSize = Convert.ToInt64(sz); } catch { rel.AssetSize = 0; }
                    }
                }
            }
            return rel;
        }

        public static string DownloadAsset(ReleaseInfo rel, Action<int> onProgress)
        {
            string dest = Path.Combine(Path.GetTempPath(), rel.AssetName);
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(rel.AssetUrl);
            req.UserAgent = "PeraFilxUpdater/1.0";
            req.Timeout = 30000;
            req.ReadWriteTimeout = 30000;
            req.AllowAutoRedirect = true;

            using (WebResponse resp = req.GetResponse())
            {
                long total = resp.ContentLength > 0 ? resp.ContentLength : rel.AssetSize;
                using (Stream s = resp.GetResponseStream())
                using (FileStream fs = new FileStream(dest, FileMode.Create, FileAccess.Write))
                {
                    byte[] buf = new byte[65536];
                    int n;
                    long read = 0;
                    int lastPct = -1;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        fs.Write(buf, 0, n);
                        read += n;
                        if (total > 0)
                        {
                            int pct = (int)((read * 100) / total);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                try { onProgress(pct); } catch { }
                            }
                        }
                    }
                }
            }
            return dest;
        }
    }

    public class UpdateForm : Form
    {
        readonly string currentVersion;
        readonly ReleaseInfo rel;
        readonly bool autoStart;
        readonly Label lblTitle;
        readonly Label lblVersion;
        readonly Label lblStatus;
        readonly TextBox txtNotes;
        readonly Panel track;
        readonly Panel fill;
        readonly Label lblPct;
        readonly Button btn;
        bool busy = false;
        bool done = false;
        bool closable = false;

        public UpdateForm(string currentVersion, ReleaseInfo rel, bool autoStart)
        {
            this.currentVersion = currentVersion;
            this.rel = rel;
            this.autoStart = autoStart;

            Text = "PeraFlix Update";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            ControlBox = false;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            BackColor = Color.FromArgb(27, 27, 27);
            ForeColor = Color.White;
            ClientSize = new Size(520, 330);
            Font = new Font("Segoe UI", 9.5f);

            lblTitle = new Label();
            lblTitle.Text = "PeraFlix Update";
            lblTitle.Font = new Font("Segoe UI", 16f, FontStyle.Bold);
            lblTitle.ForeColor = Color.White;
            lblTitle.AutoSize = true;
            lblTitle.Location = new Point(24, 20);

            lblVersion = new Label();
            lblVersion.Text = "v" + currentVersion + "  \u2192  " + Program.StripV(rel.Tag);
            lblVersion.ForeColor = Color.FromArgb(215, 38, 61);
            lblVersion.AutoSize = true;
            lblVersion.Location = new Point(26, 56);

            txtNotes = new TextBox();
            txtNotes.Multiline = true;
            txtNotes.ReadOnly = true;
            txtNotes.ScrollBars = ScrollBars.Vertical;
            txtNotes.BorderStyle = BorderStyle.FixedSingle;
            txtNotes.BackColor = Color.FromArgb(38, 38, 38);
            txtNotes.ForeColor = Color.FromArgb(220, 220, 220);
            txtNotes.Location = new Point(26, 86);
            txtNotes.Size = new Size(468, 120);
            txtNotes.Text = FormatNotes(rel.Body);

            lblStatus = new Label();
            lblStatus.Text = "A new version is available.";
            lblStatus.ForeColor = Color.FromArgb(200, 200, 200);
            lblStatus.AutoSize = false;
            lblStatus.Location = new Point(26, 218);
            lblStatus.Size = new Size(468, 22);

            track = new Panel();
            track.BackColor = Color.FromArgb(60, 60, 60);
            track.Location = new Point(26, 244);
            track.Size = new Size(400, 6);
            track.Visible = false;

            fill = new Panel();
            fill.BackColor = Color.FromArgb(215, 38, 61);
            fill.Location = new Point(0, 0);
            fill.Size = new Size(0, 6);
            track.Controls.Add(fill);

            lblPct = new Label();
            lblPct.Text = "";
            lblPct.ForeColor = Color.FromArgb(200, 200, 200);
            lblPct.AutoSize = true;
            lblPct.Location = new Point(434, 237);
            lblPct.Visible = false;

            btn = new Button();
            btn.Text = autoStart ? "Updating\u2026" : "Update Now";
            btn.FlatStyle = FlatStyle.Flat;
            btn.FlatAppearance.BorderSize = 0;
            btn.BackColor = Color.FromArgb(215, 38, 61);
            btn.ForeColor = Color.White;
            btn.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            btn.Size = new Size(150, 38);
            btn.Location = new Point(344, 272);
            btn.Cursor = Cursors.Hand;
            btn.Click += OnButtonClick;
            if (autoStart) btn.Enabled = false;

            Controls.Add(lblTitle);
            Controls.Add(lblVersion);
            Controls.Add(txtNotes);
            Controls.Add(lblStatus);
            Controls.Add(track);
            Controls.Add(lblPct);
            Controls.Add(btn);

            Shown += delegate
            {
                if (autoStart) StartUpdate();
            };
        }

        static string FormatNotes(string body)
        {
            if (string.IsNullOrEmpty(body)) return "Bug fixes and improvements.";
            string[] lines = body.Replace("\r\n", "\n").Split('\n');
            StringBuilder sb = new StringBuilder();
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("- ") || line.StartsWith("* ")) line = "\u2022 " + line.Substring(2).Trim();
                if (sb.Length > 0) sb.Append("\r\n");
                sb.Append(line);
            }
            return sb.ToString();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!closable) { e.Cancel = true; return; }
            base.OnFormClosing(e);
        }

        void OnButtonClick(object sender, EventArgs e)
        {
            if (done) { closable = true; Close(); return; }
            StartUpdate();
        }

        void SetStatus(string text)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string>(SetStatus), text); return; }
            lblStatus.Text = text;
        }

        void ShowProgress(int pct)
        {
            if (InvokeRequired) { BeginInvoke(new Action<int>(ShowProgress), pct); return; }
            track.Visible = true;
            lblPct.Visible = true;
            int w = (int)(track.Width * Math.Max(0, Math.Min(100, pct)) / 100.0);
            fill.Width = w;
            lblPct.Text = pct + "%";
            lblPct.Left = 26 + track.Width + 8;
        }

        void StartUpdate()
        {
            if (busy) return;
            busy = true;
            btn.Enabled = false;
            btn.Text = "Downloading\u2026";
            SetStatus("Downloading PeraFlix " + Program.StripV(rel.Tag) + "\u2026");
            ShowProgress(0);

            Thread t = new Thread(delegate()
            {
                string installerPath = null;
                try
                {
                    installerPath = Program.DownloadAsset(rel, ShowProgress);
                }
                catch (Exception ex)
                {
                    Fail("Update failed. Check your connection and try again.\r\n" + ex.Message);
                    return;
                }

                if (Program.NoInstall)
                {
                    Finish("Downloaded: " + installerPath, "Close");
                    return;
                }

                BeginInvoke(new Action(delegate
                {
                    ShowProgress(100);
                    SetStatus("Installing PeraFlix " + Program.StripV(rel.Tag) + "\u2026");
                    btn.Text = "Installing\u2026";
                }));

                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(installerPath,
                        "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS");
                    psi.UseShellExecute = false;
                    using (Process p = Process.Start(psi))
                    {
                        p.WaitForExit();
                        if (p.ExitCode != 0) throw new Exception("Installer exit code " + p.ExitCode);
                    }
                }
                catch (Exception ex)
                {
                    Fail("Install failed.\r\n" + ex.Message);
                    return;
                }

                Finish("Update installed. PeraFlix " + Program.StripV(rel.Tag) + " is ready.", "Close");
                try { File.Delete(installerPath); } catch { }
                if (Program.LaunchMode) Program.StartApp();
            });
            t.IsBackground = true;
            t.Start();
        }

        void Finish(string status, string buttonText)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string, string>(Finish), status, buttonText); return; }
            done = true;
            busy = false;
            closable = true;
            SetStatus(status);
            btn.Enabled = true;
            btn.Text = buttonText;
            if (Program.LaunchMode && !Program.NoInstall)
            {
                // App-start auto update: close the window and continue to the app.
                System.Windows.Forms.Timer tm = new System.Windows.Forms.Timer();
                tm.Interval = 700;
                tm.Tick += delegate { tm.Stop(); closable = true; Close(); };
                tm.Start();
            }
        }

        void Fail(string message)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string>(Fail), message); return; }
            busy = false;
            closable = true;
            SetStatus("Update failed.");
            MessageBox.Show(this, message, "PeraFlix Update", MessageBoxButtons.OK, MessageBoxIcon.Error);
            btn.Enabled = true;
            btn.Text = "Retry";
        }
    }
}
