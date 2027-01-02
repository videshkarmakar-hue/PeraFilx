using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// PeraFlix HdHub Setup
// HdHub now requires completing a captcha (7-day link) or Discord login on its
// website before it hands out a personal Manifest URL that contains an
// auth_token. The old app hardcoded a config without a token, so HdHub only
// returned "Reinstall Required" placeholders and the app showed no sources.
//
// This helper opens the HdHub website in the default browser, watches the
// clipboard (or accepts a pasted Manifest URL), verifies it against HdHub,
// and saves the verified config token to
//   %LOCALAPPDATA%\PeraFlix\hdhub-config.txt
// which the patched HdHubClient reads on every stream request.
//
// Headless helpers for testing:
//   PeraFilxHdHubSetup.exe --import <manifest-or-stremio-url> [--skip-verify]
//   PeraFilxHdHubSetup.exe --status
//   PeraFilxHdHubSetup.exe --clear
class PeraFilxHdHubSetup
{
    const string SiteUrl = "https://hdhub.thevolecitor.qzz.io/";
    const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    static string LocalDataDir
    {
        get
        {
            string b = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(b)) b = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(b, "PeraFlix");
        }
    }
    static string TokenFile { get { return Path.Combine(LocalDataDir, "hdhub-config.txt"); } }
    static string ManifestFile { get { return Path.Combine(LocalDataDir, "hdhub-manifest.txt"); } }

    static bool TryParseManifest(string text, out string token, out string manifestUrl, out string reason)
    {
        token = null;
        manifestUrl = null;
        reason = null;
        if (string.IsNullOrEmpty(text)) { reason = "No link was provided."; return false; }
        text = text.Trim();

        Match m = Regex.Match(text, @"(?:stremio|https?)://[^\s""'<>]+/([A-Za-z0-9_\-]+)/manifest\.json", RegexOptions.IgnoreCase);
        string b64;
        if (m.Success)
        {
            b64 = m.Groups[1].Value;
        }
        else if (Regex.IsMatch(text, @"^[A-Za-z0-9_\-]+$") && text.Length >= 24)
        {
            b64 = text;
        }
        else
        {
            reason = "That doesn't look like an HdHub Manifest URL. Copy the Manifest URL from the HdHub page.";
            return false;
        }

        string padded = b64.Replace('-', '+').Replace('_', '/');
        while (padded.Length % 4 != 0) padded += "=";
        byte[] data;
        try { data = Convert.FromBase64String(padded); }
        catch { reason = "The link's config data is not valid. Copy the Manifest URL again."; return false; }

        string json;
        try { json = Encoding.UTF8.GetString(data); }
        catch { reason = "The link's config data could not be read."; return false; }

        try
        {
            var obj = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            if (obj == null) { reason = "The link's config data is empty."; return false; }
            object auth;
            if (!obj.TryGetValue("auth_token", out auth) || auth == null || string.IsNullOrEmpty(auth.ToString()))
            {
                reason = "This link has no verification token yet. On the HdHub page, complete the captcha or Login with Discord first, then copy the Manifest URL.";
                return false;
            }
        }
        catch
        {
            reason = "The link's config data could not be parsed. Copy the Manifest URL again.";
            return false;
        }

        token = b64;
        manifestUrl = SiteUrl + b64 + "/manifest.json";
        return true;
    }

    static bool VerifyWithHdHub(string token)
    {
        try
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            string url = SiteUrl + token + "/stream/movie/tt0133093.json";
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = UserAgent;
            req.Timeout = 15000;
            req.ReadWriteTimeout = 15000;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return HasPlayableStream(sr.ReadToEnd());
            }
        }
        catch { return false; }
    }

    // HdHub answers a missing/expired token with placeholder entries only
    // ("Reinstall Required" / "Auth Expired") that have no playable url.
    // Accept the link only when the response carries at least one real stream.
    static bool HasPlayableStream(string body)
    {
        if (string.IsNullOrEmpty(body)) return false;
        if (body.IndexOf("Reinstall Required", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        if (body.IndexOf("Auth Expired", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        try
        {
            var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(body);
            object streamsObj;
            if (root == null || !root.TryGetValue("streams", out streamsObj)) return false;
            var streams = streamsObj as System.Collections.ArrayList;
            if (streams == null) return false;
            foreach (object s in streams)
            {
                var d = s as Dictionary<string, object>;
                if (d == null) continue;
                object u;
                if (d.TryGetValue("url", out u) && u != null)
                {
                    string us = u.ToString();
                    if (us.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || us.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        catch { }
        return false;
    }

    static void SaveConfig(string token, string manifestUrl)
    {
        Directory.CreateDirectory(LocalDataDir);
        File.WriteAllText(TokenFile, token, new UTF8Encoding(false));
        try { File.WriteAllText(ManifestFile, manifestUrl, new UTF8Encoding(false)); } catch { }
    }

    static int ReadSaved(out string manifest, out int tokenLen)
    {
        manifest = null;
        tokenLen = 0;
        try
        {
            if (File.Exists(TokenFile))
            {
                string t = File.ReadAllText(TokenFile).Trim();
                tokenLen = t.Length;
                if (File.Exists(ManifestFile)) manifest = File.ReadAllText(ManifestFile).Trim();
                return t.Length > 0 ? 0 : 2;
            }
        }
        catch { }
        return 1;
    }

    static void ClearConfig()
    {
        try { if (File.Exists(TokenFile)) File.Delete(TokenFile); } catch { }
        try { if (File.Exists(ManifestFile)) File.Delete(ManifestFile); } catch { }
    }

    static bool RunHeadless(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--import" && i + 1 < args.Length)
            {
                bool skipVerify = Array.IndexOf(args, "--skip-verify") >= 0;
                string token, manifestUrl, reason;
                if (!TryParseManifest(args[i + 1], out token, out manifestUrl, out reason))
                {
                    Console.Error.WriteLine("INVALID: " + reason);
                    return true;
                }
                if (!skipVerify && !VerifyWithHdHub(token))
                {
                    Console.Error.WriteLine("INVALID: HdHub rejected this token (expired or not verified). Complete the captcha or Discord login again.");
                    return true;
                }
                SaveConfig(token, manifestUrl);
                Console.WriteLine("CONNECTED token_len=" + token.Length + " verified=" + (!skipVerify));
                return true;
            }
            if (args[i] == "--status")
            {
                string manifest; int len;
                int rc = ReadSaved(out manifest, out len);
                if (rc == 0) Console.WriteLine("CONFIGURED token_len=" + len + " manifest=" + manifest);
                else Console.WriteLine("NOT_CONFIGURED");
                return true;
            }
            if (args[i] == "--clear")
            {
                ClearConfig();
                Console.WriteLine("CLEARED");
                return true;
            }
        }
        return false;
    }

    [STAThread]
    static int Main(string[] args)
    {
        // Headless test hooks (print result and exit with 0; parse errors via stderr).
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--import" || args[i] == "--status" || args[i] == "--clear")
            {
                RunHeadless(args);
                return 0;
            }
        }

        bool noBrowser = Array.IndexOf(args, "--no-browser") >= 0;
        bool stay = Array.IndexOf(args, "--stay") >= 0;

        bool created;
        using (var mutex = new Mutex(true, @"Local\PeraFilxHdHubSetup", out created))
        {
            if (!created) return 0;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var form = new SetupForm(noBrowser, stay);
            Application.Run(form);
            GC.KeepAlive(mutex);
        }
        return 0;
    }

    sealed class SetupForm : Form
    {
        readonly bool _noBrowser;
        readonly bool _stay;
        readonly Color _bg = Color.FromArgb(0x1B, 0x1B, 0x1B);
        readonly Color _card = Color.FromArgb(0x26, 0x26, 0x26);
        readonly Color _accent = Color.FromArgb(0xD7, 0x26, 0x3D);
        readonly Color _muted = Color.FromArgb(0xA8, 0xA8, 0xA8);

        Button _openBtn;
        Button _clipBtn;
        Button _pasteBtn;
        Button _closeBtn;
        TextBox _urlBox;
        Label _status;
        System.Windows.Forms.Timer _timer;
        bool _connected;
        bool _busy;
        string _lastTried = "";
        bool _autoOpened;

        public SetupForm(bool noBrowser, bool stay)
        {
            _noBrowser = noBrowser;
            _stay = stay;
            BuildUi();
        }

        void BuildUi()
        {
            Text = "PeraFlix \u2014 Connect HdHub";
            ClientSize = new Size(660, 470);
            MinimumSize = new Size(660, 470);
            MaximumSize = new Size(660, 470);
            BackColor = _bg;
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 9.5f);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = true;
            ShowInTaskbar = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var title = new Label();
            title.Text = "PeraFlix  \u00B7  Connect HdHub";
            title.Font = new Font("Segoe UI", 16f, FontStyle.Bold);
            title.ForeColor = Color.White;
            title.AutoSize = true;
            title.Location = new Point(26, 20);
            Controls.Add(title);

            var accentBar = new Panel();
            accentBar.BackColor = _accent;
            accentBar.Location = new Point(26, 58);
            accentBar.Size = new Size(64, 4);
            Controls.Add(accentBar);

            var intro = new Label();
            intro.Text = "HdHub now needs a quick one-time verification before PeraFlix can load movie and series streams.";
            intro.ForeColor = _muted;
            intro.Location = new Point(26, 74);
            intro.Size = new Size(608, 22);
            Controls.Add(intro);

            var card = new Panel();
            card.BackColor = _card;
            card.Location = new Point(26, 104);
            card.Size = new Size(608, 196);
            Controls.Add(card);

            var steps = new Label();
            steps.BackColor = _card;
            steps.ForeColor = Color.FromArgb(0xE6, 0xE6, 0xE6);
            steps.Font = new Font("Segoe UI", 10f);
            steps.Text =
                "1.  Click \"Open HdHub Website\" (opens in your browser).\r\n" +
                "2.  On the HdHub page, complete the captcha (7-day link)\r\n" +
                "     or click \"Login with Discord\" (no limit).\r\n" +
                "3.  Click \"Copy\" next to the Manifest URL box.\r\n" +
                "4.  Come back here \u2014 PeraFlix connects automatically.\r\n\r\n" +
                "You can also paste the Manifest URL below and click Connect.";
            steps.Location = new Point(18, 16);
            steps.Size = new Size(574, 164);
            card.Controls.Add(steps);

            _openBtn = MakeButton("Open HdHub Website", _accent, Color.White, 26, 314, 220, 40);
            _openBtn.Click += delegate { OpenSite(); };
            Controls.Add(_openBtn);

            _clipBtn = MakeButton("Connect from Clipboard", Color.FromArgb(0x33, 0x33, 0x33), Color.White, 258, 314, 220, 40);
            _clipBtn.Click += delegate { TryClipboard(true); };
            Controls.Add(_clipBtn);

            _closeBtn = MakeButton("Close", Color.FromArgb(0x33, 0x33, 0x33), Color.White, 490, 314, 144, 40);
            _closeBtn.Click += delegate { Close(); };
            Controls.Add(_closeBtn);

            var pasteLabel = new Label();
            pasteLabel.Text = "Or paste the Manifest URL here:";
            pasteLabel.ForeColor = _muted;
            pasteLabel.Location = new Point(26, 366);
            pasteLabel.Size = new Size(320, 18);
            Controls.Add(pasteLabel);

            _urlBox = new TextBox();
            _urlBox.BackColor = Color.FromArgb(0x26, 0x26, 0x26);
            _urlBox.ForeColor = Color.White;
            _urlBox.BorderStyle = BorderStyle.FixedSingle;
            _urlBox.Font = new Font("Consolas", 9.5f);
            _urlBox.Location = new Point(26, 388);
            _urlBox.Size = new Size(462, 28);
            _urlBox.TextChanged += delegate { _lastTried = ""; };
            Controls.Add(_urlBox);

            _pasteBtn = MakeButton("Connect", Color.FromArgb(0x33, 0x33, 0x33), Color.White, 496, 386, 138, 32);
            _pasteBtn.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            _pasteBtn.Click += delegate { ConnectUrl(_urlBox.Text); };
            Controls.Add(_pasteBtn);

            _status = new Label();
            _status.ForeColor = _muted;
            _status.Location = new Point(26, 426);
            _status.Size = new Size(608, 32);
            _status.Font = new Font("Segoe UI", 9f);
            Controls.Add(_status);

            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 700;
            _timer.Tick += delegate { if (!_connected && !_busy) TryClipboard(false); };
        }

        Button MakeButton(string text, Color back, Color fore, int x, int y, int w, int h)
        {
            var b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = back;
            b.ForeColor = fore;
            b.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.Cursor = Cursors.Hand;
            return b;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
            _timer.Start();
            if (!_noBrowser && !_autoOpened)
            {
                _autoOpened = true;
                // If the clipboard already has a valid Manifest URL, try that first.
                if (!TryClipboard(false)) OpenSite();
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try { _timer.Stop(); _timer.Dispose(); } catch { }
            base.OnFormClosed(e);
        }

        void OpenSite()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(SiteUrl);
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
                SetStatus("Website opened in your browser. Complete verification there, then click Copy on the Manifest URL.", _muted);
            }
            catch
            {
                SetStatus("Could not open the browser. Open " + SiteUrl + " manually, verify, copy the Manifest URL and paste it below.", Color.FromArgb(0xF0, 0xB4, 0x29));
            }
        }

        bool TryClipboard(bool manual)
        {
            string text = null;
            try
            {
                if (Clipboard.ContainsText()) text = Clipboard.GetText();
            }
            catch { }
            if (string.IsNullOrEmpty(text)) { if (manual) SetStatus("Clipboard is empty. Copy the Manifest URL from the HdHub page first.", Color.FromArgb(0xF0, 0xB4, 0x29)); return false; }
            text = text.Trim();
            if (text == _lastTried) { if (manual) SetStatus("The clipboard still has the same link. Click Copy on the HdHub page after verification.", _muted); return false; }
            if (!Regex.IsMatch(text, @"(?:stremio|https?)://[^\s""'<>]+/manifest\.json", RegexOptions.IgnoreCase) && !(Regex.IsMatch(text, @"^[A-Za-z0-9_\-]+$") && text.Length >= 24))
            {
                if (manual) SetStatus("Clipboard doesn't contain an HdHub Manifest URL yet.", _muted);
                return false;
            }
            _lastTried = text;
            ConnectUrl(text);
            return true;
        }

        void ConnectUrl(string text)
        {
            if (_busy || _connected) return;
            string token, manifestUrl, reason;
            if (!TryParseManifest(text, out token, out manifestUrl, out reason))
            {
                SetStatus(reason, Color.FromArgb(0xF0, 0xB4, 0x29));
                return;
            }
            _busy = true;
            SetStatus("Verifying with HdHub\u2026", _muted);
            Application.DoEvents();
            bool ok = VerifyWithHdHub(token);
            _busy = false;
            if (!ok)
            {
                SetStatus("HdHub did not accept this link (it may have expired). Complete the captcha or Discord login again, then copy the new Manifest URL.", Color.FromArgb(0xF0, 0xB4, 0x29));
                return;
            }
            try
            {
                SaveConfig(token, manifestUrl);
            }
            catch (Exception ex)
            {
                SetStatus("Could not save the HdHub connection: " + ex.Message, Color.FromArgb(0xF0, 0xB4, 0x29));
                return;
            }
            _connected = true;
            _openBtn.Enabled = false;
            _clipBtn.Enabled = false;
            _urlBox.Enabled = false;
            _pasteBtn.Enabled = false;
            _urlBox.Text = "";
            SetStatus("Connected! Go back to PeraFlix and reopen the movie or series \u2014 streams will load now.", Color.FromArgb(0x3D, 0xD5, 0x6A));
            if (!_stay)
            {
                var closeTimer = new System.Windows.Forms.Timer();
                closeTimer.Interval = 2600;
                closeTimer.Tick += delegate
                {
                    try { closeTimer.Stop(); closeTimer.Dispose(); } catch { }
                    Close();
                };
                closeTimer.Start();
            }
        }

        void SetStatus(string text, Color color)
        {
            _status.Text = text;
            _status.ForeColor = color;
        }
    }
}
