// PeraFilx Update Agent
// Checks GitHub Releases for a newer PeraFlix version and installs the .exe asset directly.
// If a release has no .exe asset, it shows an in-window message and never opens GitHub.
//
// Modes:
//   PeraFilxUpdater.exe                 -> Update window (user opened the Update slot)
//   PeraFilxUpdater.exe --launch        -> Auto check on app start: update if needed, then start app
//   PeraFilxUpdater.exe --gate          -> Startup gate called by the app: non-closable mandatory
//                                          update; exit 0 = proceed into app, 3 = updated (new app launched)
//   PeraFilxUpdater.exe --check         -> Headless check (console output, exit codes)
//   PeraFilxUpdater.exe --download-only -> Headless download of the update .exe (for tests)
// Options:
//   --current <version>   Override installed version (for tests)
//   --api <base-url>      Override GitHub API base (for tests)
//   --json <file>         Read release JSON from a local file (for tests)
//   --no-install          Download only, do not run installer (for tests)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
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
        public string Digest;       // "sha256:<hex>" from the GitHub release asset (may be empty)
        public bool FromStaleCache; // true when the network failed and only an old cached result was available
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
        public const int ExitGateUpdated = 3;

        public static string ApiBase = DefaultApi;
        public static bool LaunchMode = false;
        public static bool GateMode = false;
        public static bool CreditsMode = false;
        public static bool AboutMode = false;
        public static bool NoInstall = false;
        public static bool GateInstalled = false;
        public static bool GateRolledBack = false;
        public static bool AutoUpdates = true;
        public static bool EarlyAccess = false;
        public static string JsonFile = null;
        // True when PeraFlix (shuffler.exe) was running when this updater process started.
        // The update window is tied to that app's lifetime so closing the software never
        // leaves the updater window stranded on screen.
        public static bool AppWasRunning = false;
        // Set by the update window when it closes mid-download (app closed / user cancelled).
        public static volatile bool AbortUpdate = false;
        public static bool Offline = false;   // --offline (tests): skip network, use cache only
        public static string AppDirOverride = null;   // --appdir: real install folder when running from the agent copy
        public static int ShimPid = 0;                 // --parent: install-folder shim process waiting on this agent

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
                else if (a == "--gate") GateMode = true;
                else if (a == "--credits") CreditsMode = true;
                else if (a == "--about") AboutMode = true;
                else if (a == "--no-install") NoInstall = true;
                else if (a == "--check") checkMode = true;
                else if (a == "--download-only") downloadOnly = true;
                else if (a == "--current" && i + 1 < args.Length) currentOverride = args[++i];
                else if (a == "--api" && i + 1 < args.Length) ApiBase = args[++i].TrimEnd('/');
                else if (a == "--json" && i + 1 < args.Length) JsonFile = args[++i];
                else if (a == "--offline") Offline = true;
                else if (a == "--parent" && i + 1 < args.Length)
                {
                    int pp;
                    if (int.TryParse(args[++i], out pp)) ShimPid = pp;
                }
                else if (a == "--appdir" && i + 1 < args.Length)
                {
                    string d = args[++i].Trim();
                    if (d.Length > 0)
                    {
                        if (!d.EndsWith("\\")) d += "\\";
                        AppDirOverride = d;
                    }
                }
            }

            // The update agent must not run from inside the install folder: a silent
            // install replaces PeraFilxUpdater.exe, and a running copy inside the folder
            // both locks that file and makes Setup's Restart Manager try to close the
            // (non-closable while installing) update window, which aborts the install.
            // Relocate to %LOCALAPPDATA%\PeraFlix\update-state\agent and pass the real
            // install folder through --appdir.
            if (!CreditsMode && !AboutMode && !checkMode && !downloadOnly)
            {
                try { Log("Main start args=[" + string.Join(" ", args) + "] appdir=" + (AppDirOverride ?? "(default)")); } catch { }
                try
                {
                    AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs ue) { Log("UNHANDLED: " + ue.ExceptionObject); };
                    AppDomain.CurrentDomain.ProcessExit += delegate { Log("ProcessExit"); };
                }
                catch { }
            }
            if (!CreditsMode && !AboutMode && !checkMode && !downloadOnly && AppDirOverride == null)
            {
                try
                {
                    string self = Process.GetCurrentProcess().MainModule.FileName;
                    string selfDir = Path.GetDirectoryName(self);
                    if (!string.IsNullOrEmpty(selfDir) && File.Exists(Path.Combine(selfDir, AppExe)))
                    {
                        string installDir = selfDir;
                        string agentDir = Path.Combine(StateDir, "agent");
                        Directory.CreateDirectory(agentDir);
                        string agentExe = Path.Combine(agentDir, "PeraFilxUpdater.exe");
                        bool needCopy = true;
                        if (File.Exists(agentExe))
                        {
                            try { needCopy = !ComputeSha256(agentExe).Equals(ComputeSha256(self), StringComparison.OrdinalIgnoreCase); }
                            catch { needCopy = true; }
                        }
                        if (needCopy)
                        {
                            string tmp = agentExe + "." + Process.GetCurrentProcess().Id + ".tmp";
                            File.Copy(self, tmp, true);
                            try { File.Delete(agentExe); } catch { }
                            try { File.Move(tmp, agentExe); }
                            catch
                            {
                                agentExe = Path.Combine(agentDir, "PeraFilxUpdater-" + Process.GetCurrentProcess().Id + ".exe");
                                File.Copy(self, agentExe, true);
                            }
                        }
                        if (File.Exists(agentExe) && !string.Equals(Path.GetFullPath(agentExe), Path.GetFullPath(self), StringComparison.OrdinalIgnoreCase))
                        {
                            string childArgs = "--appdir \"" + installDir.TrimEnd('\\') + "\" --parent " + Process.GetCurrentProcess().Id;
                            foreach (string a in args) childArgs += " \"" + a.Replace("\"", "") + "\"";
                            ProcessStartInfo cpsi = new ProcessStartInfo(agentExe, childArgs);
                            cpsi.UseShellExecute = false;
                            cpsi.WorkingDirectory = installDir;
                            Log("relocating: self=" + self + " -> agent=" + agentExe);
                            using (Process child = Process.Start(cpsi))
                            {
                                if (child != null)
                                {
                                    Log("relocated child pid=" + child.Id + " waiting");
                                    child.WaitForExit();
                                    Log("relocated child exited code=" + child.ExitCode);
                                    return child.ExitCode;
                                }
                            }
                        }
                        else
                        {
                            Log("relocation skipped: agent=" + agentExe + " self=" + self);
                        }
                    }
                    else
                    {
                        Log("relocation not needed: selfDir=" + selfDir + " hasApp=" + (selfDir != null && File.Exists(Path.Combine(selfDir, AppExe))));
                    }
                }
                catch (Exception rex) { Log("relocation failed: " + rex.Message); /* fall back to running in place */ }
            }

            AppWasRunning = HasAppProcess();
            if (!checkMode && !downloadOnly)
            {
                Log("running: pid=" + Process.GetCurrentProcess().Id + " appDir=" + AppDir + " appWasRunning=" + AppWasRunning + " mode=" + (GateMode ? "gate" : LaunchMode ? "launch" : "direct"));
                IntPtr h = GetConsoleWindow();
                if (h != IntPtr.Zero) ShowWindow(h, 0);
            }

            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; }
            catch { }
            ServicePointManager.DefaultConnectionLimit = 8;
            LoadPrefs();
            if (!checkMode && !downloadOnly) CleanupOldDownloads(null);

            if (CreditsMode)
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new CreditsForm());
                return 0;
            }

            if (AboutMode)
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new AboutForm());
                return 0;
            }

            string current = currentOverride != null ? currentOverride : ReadInstalledVersion();

            ReleaseInfo rel = null;
            string error = null;
            bool autoPath = GateMode || LaunchMode;
            try { rel = FetchLatestRelease(autoPath); }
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
                Console.WriteLine("DIGEST=" + (rel.Digest ?? ""));
                if (CompareVersions(StripV(rel.Tag), current) <= 0)
                {
                    ClearAvailableState();
                    Console.WriteLine("RESULT=UPTODATE");
                    return ExitUpToDate;
                }
                if (IsBlocked(rel.Tag))
                {
                    ClearAvailableState();
                    Console.WriteLine("RESULT=ROLLED_BACK_BLOCKED");
                    return 12;
                }
                if (rel.AssetUrl == null)
                {
                    SetAvailableState(rel.Tag);
                    Console.WriteLine("RESULT=UPDATE_AVAILABLE_NO_ASSET");
                    return ExitUpdateNoAsset;
                }
                SetAvailableState(rel.Tag);
                Console.WriteLine("RESULT=UPDATE_AVAILABLE");
                return ExitUpdateAvailable;
            }

            if (downloadOnly)
            {
                if (rel == null) { Console.WriteLine("RESULT=ERROR"); Console.WriteLine("MESSAGE=" + error); return ExitError; }
                if (CompareVersions(StripV(rel.Tag), current) <= 0) { Console.WriteLine("RESULT=UPTODATE"); return ExitUpToDate; }
                if (IsBlocked(rel.Tag)) { Console.WriteLine("RESULT=ROLLED_BACK_BLOCKED"); return 12; }
                if (rel.AssetUrl == null) { Console.WriteLine("RESULT=UPDATE_AVAILABLE_NO_ASSET"); return ExitUpdateNoAsset; }
                string path = null;
                try { path = DownloadAsset(rel, delegate(int pct) { }); }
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

            if (GateMode)
            {
                // Startup gate: fail open on errors (offline etc.), mandatory when an .exe update exists.
                // Offline (rel == null / stale cache): keep any existing "Update Available"
                // indicator untouched and never block the app on a check we could not perform.
                if (rel == null || rel.FromStaleCache) return ExitUpToDate;
                if (CompareVersions(StripV(rel.Tag), current) <= 0) { ClearAvailableState(); return ExitUpToDate; }
                if (IsBlocked(rel.Tag)) { ClearAvailableState(); return ExitUpToDate; } // rolled back before - stay on stable version
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                if (rel.AssetUrl == null)
                {
                    // No GitHub redirect. In-software message only, then continue into the app.
                    SetAvailableState(rel.Tag);
                    Application.Run(new UpdateForm(current, rel, false, true));
                    return ExitUpToDate;
                }
                SetAvailableState(rel.Tag);
                Application.Run(new UpdateForm(current, rel, AutoUpdates, false));
                if (GateInstalled)
                {
                    ClearAvailableState();
                    // Rolled back: the waiting (restored) stable app continues starting.
                    if (GateRolledBack) return ExitUpToDate;
                    return ExitGateUpdated;
                }
                // User dismissed the mandatory window without installing -> keep the
                // "Update Available" state so the in-app indicator stays visible.
                SetAvailableState(rel.Tag);
                return ExitUpToDate;
            }

            if (LaunchMode)
            {
                if (rel != null && !rel.FromStaleCache && CompareVersions(StripV(rel.Tag), current) > 0 && !IsBlocked(rel.Tag))
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    SetAvailableState(rel.Tag);
                    if (rel.AssetUrl == null)
                    {
                        Application.Run(new UpdateForm(current, rel, false, true));
                    }
                    else
                    {
                        Application.Run(new UpdateForm(current, rel, true, false));
                    }
                    if (GateInstalled) ClearAvailableState();
                    if (!NoInstall && GateInstalled) { /* form already launched app */ }
                    else if (rel.AssetUrl == null) StartApp();
                    return ExitUpToDate;
                }
                // Only clear the indicator when we actually confirmed we are up to date
                // (or the release is blocked); an offline check must not hide it.
                if (rel != null && !rel.FromStaleCache) ClearAvailableState();
                StartApp();
                return ExitUpToDate;
            }

            // Direct mode: the user opened the Update slot in Settings.
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (rel == null)
            {
                Application.Run(new UpdateForm(current, null, false, false));
                return ExitError;
            }
            if (CompareVersions(StripV(rel.Tag), current) <= 0)
            {
                ClearAvailableState();
                Application.Run(new UpdateForm(current, rel, false, false));
                return ExitUpToDate;
            }
            SetAvailableState(rel.Tag);
            if (rel.AssetUrl == null)
            {
                Application.Run(new UpdateForm(current, rel, false, true));
                return ExitUpdateNoAsset;
            }
            Application.Run(new UpdateForm(current, rel, false, false));
            if (GateInstalled) ClearAvailableState();
            return 0;
        }

        public static void LoadPrefs()
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "update-preferences.txt");
                if (!File.Exists(path)) return;
                foreach (string line in File.ReadAllLines(path))
                {
                    string[] kv = line.Split('=');
                    if (kv.Length != 2) continue;
                    string key = kv[0].Trim(); string val = kv[1].Trim();
                    if (key == "autoUpdates") AutoUpdates = val == "true";
                    if (key == "earlyAccess") EarlyAccess = val == "true";
                }
            }
            catch { }
        }

        public static string AppDir
        {
            get { return AppDirOverride ?? AppDomain.CurrentDomain.BaseDirectory; }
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

        // Load an image without keeping the file locked: the updater window must not hold
        // any file inside the install folder, otherwise Setup cannot replace it.
        public static Image LoadImageUnlocked(string path)
        {
            try
            {
                byte[] data = File.ReadAllBytes(path);
                using (MemoryStream ms = new MemoryStream(data))
                using (Image tmp = Image.FromStream(ms))
                {
                    return new Bitmap(tmp);
                }
            }
            catch { return null; }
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
            return FetchLatestRelease(false);
        }

        // allowFreshCache: the startup gate / --launch reuse a check that is at most 5 minutes
        // old so every app start does not burn the unauthenticated GitHub API quota (60 req/h).
        // Manual checks (Update window / --check) always hit the network.
        public static ReleaseInfo FetchLatestRelease(bool allowFreshCache)
        {
            if (JsonFile != null)
            {
                string localJson = File.ReadAllText(JsonFile, Encoding.UTF8);
                return ParseReleaseJson(localJson);
            }

            if (Offline)
            {
                ReleaseInfo off = LoadCachedRelease(false, EarlyAccess);
                if (off != null) { off.FromStaleCache = true; return off; }
                throw new Exception("Offline (no cached release)");
            }

            if (allowFreshCache)
            {
                ReleaseInfo freshCache = LoadCachedRelease(true, EarlyAccess);
                if (freshCache != null) return freshCache;
            }

            string lastError = "Unknown error";
            try
            {
                string url = ApiBase + "/repos/" + Repo + (EarlyAccess ? "/releases" : "/releases/latest");
                string apiJson = HttpGetString(url, "application/vnd.github+json", 10000);
                ReleaseInfo rel = ParseReleaseJson(apiJson);
                if (string.IsNullOrEmpty(rel.Tag)) throw new Exception("Release data has no tag");
                SaveReleaseCache(apiJson, EarlyAccess);
                return rel;
            }
            catch (Exception ex) { lastError = ex.Message; }

            // API failed (offline, rate limited 403/429, timeout...) -> parse the public
            // release web pages, which are not subject to the GitHub API rate limit.
            try
            {
                ReleaseInfo rel = FetchReleaseFromWeb();
                ReleaseInfo old = LoadCachedRelease(false, EarlyAccess);
                if (old == null || !StripV(old.Tag).Equals(StripV(rel.Tag), StringComparison.OrdinalIgnoreCase))
                {
                    SaveReleaseCache(SerializeRelease(rel), EarlyAccess);
                }
                else
                {
                    // Keep the richer API payload (notes/date/digest), just refresh its age.
                    try { File.SetLastWriteTimeUtc(CacheFile(EarlyAccess), DateTime.UtcNow); } catch { }
                }
                return rel;
            }
            catch (Exception ex) { lastError = ex.Message; }

            // Last resort: the last successfully fetched release (any age, e.g. offline).
            ReleaseInfo stale = LoadCachedRelease(false, EarlyAccess);
            if (stale != null) { stale.FromStaleCache = true; return stale; }

            throw new Exception(lastError);
        }

        static string HttpGetString(string url, string accept, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "PeraFilxUpdater/2.0";
            if (!string.IsNullOrEmpty(accept)) req.Accept = accept;
            if (!string.IsNullOrEmpty(accept) && accept.IndexOf("github+json", StringComparison.OrdinalIgnoreCase) >= 0)
                req.Headers["X-GitHub-Api-Version"] = "2022-11-28";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.AllowAutoRedirect = true;
            using (WebResponse resp = req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        // ---- release cache (fallback when API is rate limited / offline) ----
        static string CacheFile(bool early)
        {
            return Path.Combine(StateDir, early ? "release-cache-all.json" : "release-cache-latest.json");
        }

        static void SaveReleaseCache(string json, bool early)
        {
            try { File.WriteAllText(CacheFile(early), json, Encoding.UTF8); } catch { }
        }

        static ReleaseInfo LoadCachedRelease(bool onlyFresh, bool early)
        {
            try
            {
                string f = CacheFile(early);
                if (!File.Exists(f)) return null;
                if (onlyFresh && (DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalMinutes > 5) return null;
                string json = File.ReadAllText(f, Encoding.UTF8);
                ReleaseInfo rel = ParseReleaseJson(json);
                if (rel == null || string.IsNullOrEmpty(rel.Tag)) return null;
                return rel;
            }
            catch { return null; }
        }

        static string SerializeRelease(ReleaseInfo rel)
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["tag_name"] = rel.Tag;
            d["name"] = rel.Name;
            d["body"] = rel.Body;
            d["published_at"] = rel.PublishedAt;
            if (!string.IsNullOrEmpty(rel.AssetUrl))
            {
                Dictionary<string, object> a = new Dictionary<string, object>();
                a["name"] = rel.AssetName;
                a["browser_download_url"] = rel.AssetUrl;
                a["size"] = rel.AssetSize;
                if (!string.IsNullOrEmpty(rel.Digest)) a["digest"] = rel.Digest;
                d["assets"] = new object[] { a };
            }
            else
            {
                d["assets"] = new object[0];
            }
            return ser.Serialize(d);
        }

        static string TagFromLocation(string location)
        {
            if (string.IsNullOrEmpty(location)) return null;
            int idx = location.IndexOf("/releases/tag/", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            string tag = location.Substring(idx + "/releases/tag/".Length);
            int q = tag.IndexOfAny(new char[] { '?', '#', '/' });
            if (q >= 0) tag = tag.Substring(0, q);
            tag = Uri.UnescapeDataString(tag).Trim();
            return tag.Length > 0 ? tag : null;
        }

        static string TagFromReleaseHtml(string html)
        {
            if (string.IsNullOrEmpty(html)) return null;
            Match m = Regex.Match(html, "/releases/tag/([^\"'\\s<>?#]+)");
            if (!m.Success) return null;
            return Uri.UnescapeDataString(m.Groups[1].Value).Trim();
        }

        static long ProbeContentLength(string url)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "HEAD";
                req.UserAgent = "PeraFilxUpdater/2.0";
                req.AllowAutoRedirect = true;
                req.Timeout = 8000;
                req.ReadWriteTimeout = 8000;
                using (WebResponse resp = req.GetResponse())
                {
                    if (resp.ContentLength > 0) return resp.ContentLength;
                }
            }
            catch { }
            return 0;
        }

        // Rate-limit-free fallback: follow releases/latest -> /releases/tag/<tag>,
        // then read the asset list from the expanded_assets fragment.
        static ReleaseInfo FetchReleaseFromWeb()
        {
            string tag = null;
            string latestUrl = "https://github.com/" + Repo + "/releases/latest";
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(latestUrl);
            req.UserAgent = "Mozilla/5.0 PeraFilxUpdater/2.0";
            req.AllowAutoRedirect = false;
            req.Timeout = 10000;
            req.ReadWriteTimeout = 10000;
            try
            {
                using (WebResponse resp = req.GetResponse())
                {
                    tag = TagFromLocation(resp.Headers["Location"]);
                    if (tag == null)
                    {
                        using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                            tag = TagFromReleaseHtml(sr.ReadToEnd());
                    }
                }
            }
            catch (WebException wex)
            {
                if (wex.Response != null)
                {
                    try
                    {
                        tag = TagFromLocation(wex.Response.Headers["Location"]);
                        if (tag == null)
                        {
                            using (StreamReader sr = new StreamReader(wex.Response.GetResponseStream(), Encoding.UTF8))
                                tag = TagFromReleaseHtml(sr.ReadToEnd());
                        }
                    }
                    catch { }
                }
                if (tag == null) throw new Exception("Release page redirect failed: " + wex.Message);
            }
            if (string.IsNullOrEmpty(tag)) throw new Exception("Could not resolve latest release tag");

            ReleaseInfo rel = new ReleaseInfo();
            rel.Tag = tag;
            rel.Name = "PeraFlix " + StripV(tag);
            rel.Body = "";
            rel.PublishedAt = "";

            string assetsHtml = HttpGetString("https://github.com/" + Repo + "/releases/expanded_assets/" + Uri.EscapeDataString(tag), "text/html", 10000);
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            foreach (Match m in Regex.Matches(assetsHtml, "/" + Regex.Escape(Repo) + "/releases/download/[^\"'<>\\s]+", RegexOptions.IgnoreCase))
            {
                string path = WebUtility.HtmlDecode(m.Value);
                string name = Uri.UnescapeDataString(path.Substring(path.LastIndexOf('/') + 1));
                Dictionary<string, object> a = new Dictionary<string, object>();
                a["name"] = name;
                a["browser_download_url"] = "https://github.com" + path;
                a["size"] = 0;
                list.Add(a);
            }
            Dictionary<string, object> pick = PickAsset(list, tag);
            if (pick != null)
            {
                rel.AssetName = Convert.ToString(Get(pick, "name") ?? "");
                rel.AssetUrl = Convert.ToString(Get(pick, "browser_download_url") ?? "");
                rel.AssetSize = ProbeContentLength(rel.AssetUrl);
            }

            // Reuse notes/date/digest if the same tag was previously seen through the API.
            try
            {
                ReleaseInfo cached = LoadCachedRelease(false, EarlyAccess);
                if (cached != null && StripV(cached.Tag).Equals(StripV(tag), StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(rel.Body)) rel.Body = cached.Body;
                    if (string.IsNullOrEmpty(rel.PublishedAt)) rel.PublishedAt = cached.PublishedAt;
                    if (rel.AssetName == cached.AssetName)
                    {
                        if (string.IsNullOrEmpty(rel.Digest)) rel.Digest = cached.Digest;
                        if (rel.AssetSize <= 0) rel.AssetSize = cached.AssetSize;
                    }
                }
            }
            catch { }
            return rel;
        }

        static ReleaseInfo ParseReleaseJson(string json)
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 16 * 1024 * 1024;
            Dictionary<string, object> d = ser.DeserializeObject(json) as Dictionary<string, object>;
            if (d == null)
            {
                object[] arr = ser.DeserializeObject(json) as object[];
                if (arr != null)
                {
                    foreach (object o in arr)
                    {
                        Dictionary<string, object> cand = o as Dictionary<string, object>;
                        if (cand == null) continue;
                        string tn = Convert.ToString(Get(cand, "tag_name") ?? "");
                        if (!string.IsNullOrEmpty(tn)) { d = cand; break; }
                    }
                }
            }
            if (d == null) throw new Exception("Bad release data");

            ReleaseInfo rel = new ReleaseInfo();
            rel.Tag = Convert.ToString(Get(d, "tag_name") ?? "").Trim();
            rel.Name = Convert.ToString(Get(d, "name") ?? "");
            rel.Body = Convert.ToString(Get(d, "body") ?? "");
            rel.PublishedAt = Convert.ToString(Get(d, "published_at") ?? "");

            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            object[] assets = Get(d, "assets") as object[];
            if (assets != null)
            {
                foreach (object o in assets)
                {
                    Dictionary<string, object> a = o as Dictionary<string, object>;
                    if (a != null) list.Add(a);
                }
            }
            Dictionary<string, object> pick = PickAsset(list, rel.Tag);
            if (pick != null)
            {
                rel.AssetName = Convert.ToString(Get(pick, "name") ?? "");
                rel.AssetUrl = Convert.ToString(Get(pick, "browser_download_url") ?? "");
                object sz = Get(pick, "size");
                if (sz != null)
                {
                    try { rel.AssetSize = Convert.ToInt64(sz); } catch { rel.AssetSize = 0; }
                }
                rel.Digest = Convert.ToString(Get(pick, "digest") ?? "");
            }
            return rel;
        }

        // Prefer the exact versioned installer (PeraFilxSetup-<tag>.exe), then any
        // setup/installer .exe, then any other .exe asset.
        static Dictionary<string, object> PickAsset(List<Dictionary<string, object>> assets, string tag)
        {
            Dictionary<string, object> best = null;
            Dictionary<string, object> firstExe = null;
            int bestScore = -1;
            string expected = ("PeraFilxSetup-" + StripV(tag) + ".exe").ToLowerInvariant();
            foreach (Dictionary<string, object> a in assets)
            {
                string name = Convert.ToString(Get(a, "name") ?? "");
                string lower = name.ToLowerInvariant();
                if (!lower.EndsWith(".exe")) continue;
                int score = 10;
                if (lower.Contains("setup") || lower.Contains("installer")) score = 50;
                if (lower == expected) score = 100;
                if (firstExe == null) firstExe = a;
                if (score > bestScore) { bestScore = score; best = a; }
            }
            return best ?? firstExe;
        }

        // ---- download directory, verification, cleanup ----
        public static string DownloadDir
        {
            get
            {
                string d = Path.Combine(StateDir, "downloads");
                try { Directory.CreateDirectory(d); } catch { }
                return d;
            }
        }

        static string SafeFileName(string name)
        {
            string n = Path.GetFileName(name ?? "");
            foreach (char c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
            if (string.IsNullOrEmpty(n)) n = "PeraFilxSetup.exe";
            return n;
        }

        public static void CleanupOldDownloads(string keepPath)
        {
            try
            {
                string dir = DownloadDir;
                if (!Directory.Exists(dir)) return;
                foreach (string f in Directory.GetFiles(dir))
                {
                    try
                    {
                        if (keepPath != null && string.Equals(Path.GetFullPath(f), Path.GetFullPath(keepPath), StringComparison.OrdinalIgnoreCase)) continue;
                        if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalDays > 3) File.Delete(f);
                    }
                    catch { }
                }
                // Also clear stale installers left in %TEMP% by older updater builds.
                try
                {
                    foreach (string f in Directory.GetFiles(Path.GetTempPath(), "PeraFilxSetup-*.exe"))
                    {
                        try { if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalDays > 3) File.Delete(f); } catch { }
                    }
                }
                catch { }
                // Old relocated agent copies (fallback names) from earlier runs.
                try
                {
                    string agentDir = Path.Combine(StateDir, "agent");
                    if (Directory.Exists(agentDir))
                    {
                        foreach (string f in Directory.GetFiles(agentDir))
                        {
                            string n = Path.GetFileName(f);
                            if (n.Equals("PeraFilxUpdater.exe", StringComparison.OrdinalIgnoreCase)) continue;
                            try { File.Delete(f); } catch { }
                        }
                    }
                }
                catch { }
            }
            catch { }
        }

        public static string ComputeSha256(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] h = sha.ComputeHash(fs);
                StringBuilder sb = new StringBuilder(h.Length * 2);
                foreach (byte b in h) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        static string NormalizeDigest(string digest)
        {
            if (string.IsNullOrEmpty(digest)) return "";
            string d = digest.Trim();
            if (d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) d = d.Substring(7);
            return d.Trim().ToLowerInvariant();
        }

        public static bool VerifyDownloadedFile(string path, ReleaseInfo rel, out string reason)
        {
            reason = null;
            try
            {
                if (!File.Exists(path)) { reason = "file missing"; return false; }
                long len = new FileInfo(path).Length;
                if (rel.AssetSize > 0 && len != rel.AssetSize)
                {
                    reason = "size mismatch (" + len + " != " + rel.AssetSize + ")";
                    return false;
                }
                string expected = NormalizeDigest(rel.Digest);
                if (expected.Length == 64)
                {
                    string actual = ComputeSha256(path);
                    if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = "SHA-256 mismatch";
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex) { reason = ex.Message; return false; }
        }

        public static string DownloadAsset(ReleaseInfo rel, Action<int> onProgress)
        {
            if (string.IsNullOrEmpty(rel.AssetUrl)) throw new Exception("No download URL for this release");
            string dest = Path.Combine(DownloadDir, SafeFileName(rel.AssetName ?? ("PeraFilxSetup-" + StripV(rel.Tag) + ".exe")));
            string part = dest + ".part";

            // Already downloaded and verified in an earlier attempt: reuse it.
            string why;
            if (File.Exists(dest))
            {
                if (VerifyDownloadedFile(dest, rel, out why)) return dest;
                try { File.Delete(dest); } catch { }
            }

            // Resume an interrupted download when a .part file exists.
            long existing = 0;
            if (File.Exists(part))
            {
                try { existing = new FileInfo(part).Length; } catch { existing = 0; }
                if (rel.AssetSize > 0 && existing > rel.AssetSize) { try { File.Delete(part); } catch { } existing = 0; }
            }

            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(rel.AssetUrl);
            req.UserAgent = "PeraFilxUpdater/2.0";
            req.Timeout = 30000;
            req.ReadWriteTimeout = 60000;
            req.AllowAutoRedirect = true;
            if (existing > 0) req.AddRange(existing);

            WebResponse resp;
            try { resp = req.GetResponse(); }
            catch (WebException)
            {
                if (existing <= 0) throw;
                // Server refused the resume range: start from scratch.
                existing = 0;
                req = (HttpWebRequest)WebRequest.Create(rel.AssetUrl);
                req.UserAgent = "PeraFlixUpdater/2.0";
                req.Timeout = 30000;
                req.ReadWriteTimeout = 60000;
                req.AllowAutoRedirect = true;
                resp = req.GetResponse();
            }

            using (resp)
            {
                bool append = false;
                HttpWebResponse hresp = resp as HttpWebResponse;
                if (existing > 0 && hresp != null && hresp.StatusCode == HttpStatusCode.PartialContent) append = true;
                else existing = 0;

                long total = 0;
                if (rel.AssetSize > 0) total = rel.AssetSize;
                else if (resp.ContentLength > 0) total = existing + resp.ContentLength;

                using (Stream s = resp.GetResponseStream())
                using (FileStream fs = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] buf = new byte[65536];
                    int n;
                    long read = existing;
                    int lastPct = -1;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (AbortUpdate) throw new OperationCanceledException("Update cancelled");
                        fs.Write(buf, 0, n);
                        read += n;
                        if (total > 0)
                        {
                            int pct = (int)((read * 100) / total);
                            if (pct > 100) pct = 100;
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                try { onProgress(pct); } catch { }
                            }
                        }
                    }
                }
            }

            if (!VerifyDownloadedFile(part, rel, out why))
            {
                try { File.Delete(part); } catch { }
                throw new Exception("Downloaded installer failed verification: " + why);
            }
            try { if (File.Exists(dest)) File.Delete(dest); } catch { }
            File.Move(part, dest);
            return dest;
        }


        public static string StateDir
        {
            get
            {
                string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PeraFlix", "update-state");
                try { Directory.CreateDirectory(d); } catch { }
                return d;
            }
        }

        // Small rolling diagnostic log (%LOCALAPPDATA%\PeraFlix\update-state\updater.log)
        // so install / rollback failures can be diagnosed after the window is gone.
        public static void Log(string msg)
        {
            try
            {
                string f = Path.Combine(StateDir, "updater.log");
                try
                {
                    FileInfo fi = new FileInfo(f);
                    if (fi.Exists && fi.Length > 128 * 1024)
                    {
                        string old = Path.Combine(StateDir, "updater.old.log");
                        try { if (File.Exists(old)) File.Delete(old); } catch { }
                        try { File.Move(f, old); } catch { }
                    }
                }
                catch { }
                File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + Process.GetCurrentProcess().Id + "] " + msg + "\r\n");
            }
            catch { }
        }

        public static bool IsBlocked(string tag)
        {
            try
            {
                string f = Path.Combine(StateDir, "blocklist.txt");
                if (!File.Exists(f)) return false;
                string v = StripV(tag);
                foreach (string line in File.ReadAllLines(f))
                {
                    string t = line.Trim();
                    if (t.Equals(v, StringComparison.OrdinalIgnoreCase) || t.Equals(tag, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        public static void BlockTag(string tag)
        {
            try
            {
                if (IsBlocked(tag)) return;
                File.AppendAllText(Path.Combine(StateDir, "blocklist.txt"), StripV(tag) + "\r\n");
            }
            catch { }
        }

        // ---- "Update Available" state, read by shuffler.dll (Sidebar indicator) ----
        // The file exists IFF a newer release is known and has not been installed yet.
        // Written/cleared by every mode so the in-app indicator is always accurate.
        public static string AvailableStateFile
        {
            get { return Path.Combine(StateDir, "available.txt"); }
        }

        public static void SetAvailableState(string tag)
        {
            try { File.WriteAllText(AvailableStateFile, StripV(tag)); }
            catch { }
        }

        public static void ClearAvailableState()
        {
            try { if (File.Exists(AvailableStateFile)) File.Delete(AvailableStateFile); }
            catch { }
        }

        static readonly string[] RollbackFiles = new string[] {
            "shuffler.exe", "shuffler.dll", "Shuffler.Core.dll", "PeraFilxUpdater.exe", "version.txt",
            "Assets\\peraflix_logo.png", "Assets\\app_icon.ico", "Assets\\developer_avatar.png" };

        public static bool BackupCurrent()
        {
            try
            {
                string bak = Path.Combine(StateDir, "backup");
                if (Directory.Exists(bak)) Directory.Delete(bak, true);
                Directory.CreateDirectory(bak);
                foreach (string rel in RollbackFiles)
                {
                    string src = Path.Combine(AppDir, rel);
                    if (!File.Exists(src)) continue;
                    string dst = Path.Combine(bak, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                    File.Copy(src, dst, true);
                }
                foreach (string sub in new string[] { "Assets\\Strings", "Assets\\Fonts" })
                {
                    string srcDir = Path.Combine(AppDir, sub);
                    if (!Directory.Exists(srcDir)) continue;
                    string dstDir = Path.Combine(bak, sub);
                    Directory.CreateDirectory(dstDir);
                    foreach (string f in Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories))
                    {
                        string rel2 = f.Substring(srcDir.Length).TrimStart(Path.DirectorySeparatorChar);
                        string dst = Path.Combine(dstDir, rel2);
                        Directory.CreateDirectory(Path.GetDirectoryName(dst));
                        File.Copy(f, dst, true);
                    }
                }
                foreach (string pri in Directory.GetFiles(AppDir, "*.pri"))
                {
                    File.Copy(pri, Path.Combine(bak, Path.GetFileName(pri)), true);
                }
                return File.Exists(Path.Combine(bak, "shuffler.dll"));
            }
            catch { return false; }
        }

        public static bool RestoreBackup()
        {
            try
            {
                string bak = Path.Combine(StateDir, "backup");
                if (!Directory.Exists(bak)) return false;
                foreach (string rel in RollbackFiles)
                {
                    string src = Path.Combine(bak, rel);
                    if (!File.Exists(src)) continue;
                    string dst = Path.Combine(AppDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                    File.Copy(src, dst, true);
                }
                foreach (string sub in new string[] { "Assets\\Strings", "Assets\\Fonts" })
                {
                    string srcDir = Path.Combine(bak, sub);
                    if (!Directory.Exists(srcDir)) continue;
                    string dstDir = Path.Combine(AppDir, sub);
                    Directory.CreateDirectory(dstDir);
                    foreach (string f in Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories))
                    {
                        string rel2 = f.Substring(srcDir.Length).TrimStart(Path.DirectorySeparatorChar);
                        string dst = Path.Combine(dstDir, rel2);
                        Directory.CreateDirectory(Path.GetDirectoryName(dst));
                        File.Copy(f, dst, true);
                    }
                }
                foreach (string pri in Directory.GetFiles(bak, "*.pri"))
                {
                    File.Copy(pri, Path.Combine(AppDir, Path.GetFileName(pri)), true);
                }
                return File.Exists(Path.Combine(AppDir, "shuffler.dll"));
            }
            catch { return false; }
        }

        public static bool HealthCheckApp(out Process proc)
        {
            proc = null;
            try
            {
                string exe = Path.Combine(AppDir, AppExe);
                if (!File.Exists(exe)) return false;
                // Setup's [Run] entry (nowait) starts the updated app right after a silent
                // install. Reuse that fresh instance when present - every app process was
                // killed before installing, so anything named shuffler now is the new build.
                // Otherwise make sure no stale instance can swallow the launch and start
                // the app ourselves.
                Process[] running = Process.GetProcessesByName("shuffler");
                if (running.Length > 0)
                {
                    proc = running[0];
                    for (int i = 1; i < running.Length; i++) { try { running[i].Kill(); } catch { } }
                    Log("health: reusing installer-launched app pid=" + proc.Id);
                }
                else
                {
                    KillAppProcesses();
                    Thread.Sleep(300);
                    proc = Process.Start(exe);
                    Log("health: started app pid=" + (proc != null ? proc.Id.ToString() : "null"));
                }
                if (proc == null) return false;
                DateTime start = DateTime.UtcNow;
                // Generous window: the freshly started app may run its own startup gate
                // (nested update check) before its main window appears.
                while ((DateTime.UtcNow - start).TotalSeconds < 25)
                {
                    Thread.Sleep(400);
                    try { proc.Refresh(); } catch { return false; }
                    if (proc.HasExited)
                    {
                        // The installer-launched instance died: retry once with a fresh start.
                        if ((DateTime.UtcNow - start).TotalSeconds < 20)
                        {
                            Log("health: app exited early, retrying launch");
                            KillAppProcesses();
                            Thread.Sleep(300);
                            proc = Process.Start(exe);
                            if (proc == null) return false;
                            start = DateTime.UtcNow;
                            continue;
                        }
                        Log("health: app exited during health check");
                        return false;
                    }
                    if ((DateTime.UtcNow - start).TotalSeconds >= 4 && proc.MainWindowHandle != IntPtr.Zero)
                    {
                        Log("health: window visible after " + ((DateTime.UtcNow - start).TotalSeconds).ToString("0.0") + "s");
                        return true;
                    }
                }
                Log("health: no main window within 25s");
                return false;
            }
            catch (Exception ex) { Log("health: exception " + ex.Message); return false; }
        }

        public static bool HasAppProcess()
        {
            try { return Process.GetProcessesByName("shuffler").Length > 0; }
            catch { return false; }
        }

        public static void KillAppProcesses()
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName("shuffler"))
                {
                    try { p.Kill(); p.WaitForExit(3000); } catch { }
                }
            }
            catch { }
        }

        // The relocated agent is started by a shim copy of PeraFilxUpdater.exe that lives in
        // the install folder and waits for the agent. That shim must be gone before Setup
        // runs: Setup's Restart Manager would otherwise shut down the shim's process tree
        // (which includes this agent) in the middle of the install.
        public static void KillShimProcesses()
        {
            int self = 0;
            try { self = Process.GetCurrentProcess().Id; } catch { }
            try
            {
                if (ShimPid > 0 && ShimPid != self)
                {
                    try { Process sp = Process.GetProcessById(ShimPid); sp.Kill(); sp.WaitForExit(3000); } catch { }
                }
            }
            catch { }
            try
            {
                string dir = Path.GetFullPath(AppDir).TrimEnd('\\') + "\\";
                foreach (Process p in Process.GetProcessesByName("PeraFilxUpdater"))
                {
                    try
                    {
                        if (p.Id == self) continue;
                        string exe = null;
                        try { exe = p.MainModule.FileName; } catch { }
                        if (exe == null) continue;
                        if (Path.GetFullPath(exe).StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                        {
                            Log("shim: killing install-dir updater pid=" + p.Id + " (" + exe + ")");
                            p.Kill();
                            p.WaitForExit(3000);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    // App Update workspace (Settings > App Update agent window).
    // Theme strictly: Primary #1B1B1B, Secondary #D7263D.
    // Gate/auto mode: non-closable, no Skip. Direct mode (opened from Settings): Skip/Close allowed.
    public class UpdateForm : Form
    {
        static readonly Color Primary = Color.FromArgb(27, 27, 27);        // #1B1B1B
        static readonly Color Secondary = Color.FromArgb(215, 38, 61);     // #D7263D
        static readonly Color SecondarySoft = Color.FromArgb(48, 27, 27);  // #D7263D at low alpha over Primary
        static readonly Color Surface = Color.FromArgb(35, 35, 35);        // white 4% over Primary
        static readonly Color SurfaceHover = Color.FromArgb(43, 43, 43);
        static readonly Color BorderSubtle = Color.FromArgb(48, 48, 48);
        static readonly Color BorderStrong = Color.FromArgb(66, 66, 66);
        static readonly Color TextSecondary = Color.FromArgb(190, 190, 190);
        static readonly Color TextMuted = Color.FromArgb(140, 140, 140);
        static readonly Color TrackColor = Color.FromArgb(51, 51, 51);

        readonly string currentVersion;
        ReleaseInfo rel;
        readonly bool autoStart;
        readonly bool noAssetMode;
        readonly bool directMode;

        readonly Label lblTitle;
        readonly Panel pill;
        readonly Label lblPillDot;
        readonly Label lblPill;
        readonly Button btnCheck;
        readonly Panel heroCard;
        readonly PictureBox picLogo;
        readonly Label lblLogoFallback;
        readonly Label lblHeroName;
        readonly Label lblHeroSub;
        readonly Button btnUpdate;
        readonly Button btnSkip;
        readonly Panel progressBlock;
        readonly Label lblProgressStatus;
        readonly Label lblPct;
        readonly Panel track;
        readonly Panel fill;
        readonly Label lblStatus;
        readonly Label lblNotesLabel;
        readonly Panel notesCard;
        readonly TextBox txtNotes;
        readonly Label lblPrefsLabel;
        readonly Panel prefAutoCard;
        readonly Panel prefEarlyCard;
        readonly Label lblAutoTitle;
        readonly Label lblAutoDesc;
        readonly Label lblEarlyTitle;
        readonly Label lblEarlyDesc;
        readonly Button swAuto;
        readonly Panel swAutoThumb;
        readonly Button swEarly;
        readonly Panel swEarlyThumb;
        readonly Button btnContinue;

        bool busy = false;
        bool done = false;
        bool closable = false;
        volatile bool installing = false;
        bool closing = false;
        readonly object stateLock = new object();
        readonly System.Windows.Forms.Timer lifeTimer;
        Button btnCloseX;

        public UpdateForm(string currentVersion, ReleaseInfo rel, bool autoStart, bool noAssetMode)
        {
            this.currentVersion = currentVersion;
            this.rel = rel;
            this.autoStart = autoStart;
            this.noAssetMode = noAssetMode;
            this.directMode = !Program.GateMode && !Program.LaunchMode;

            Text = "PeraFlix Update";
            FormBorderStyle = FormBorderStyle.None;
            ControlBox = false;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            BackColor = Primary;
            ForeColor = Color.White;
            ClientSize = new Size(800, 600);
            Font = new Font("Segoe UI", 9.5f);

            int pad = 28;
            int W = ClientSize.Width - pad * 2;

            // Header: title + version pill (left), Check button (right)
            lblTitle = new Label();
            lblTitle.Text = "App Update";
            lblTitle.Font = new Font("Segoe UI", 22f, FontStyle.Bold);
            lblTitle.ForeColor = Color.White;
            lblTitle.Location = new Point(pad, 22);
            lblTitle.Size = new Size(240, 40);

            pill = new Panel();
            pill.BackColor = SecondarySoft;
            pill.Location = new Point(pad + 252, 34);
            pill.Size = new Size(185, 26);
            pill.Region = RoundedRegion(pill.Width, pill.Height, 13);
            pill.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen pen = new Pen(Color.FromArgb(215, 38, 61), 1f))
                    e.Graphics.DrawPath(pen, RoundedPath(pill.Width, pill.Height, 13));
            };
            lblPillDot = new Label();
            lblPillDot.Text = "\u25CF";
            lblPillDot.ForeColor = Secondary;
            lblPillDot.Font = new Font("Segoe UI", 8f);
            lblPillDot.Location = new Point(10, 5);
            lblPillDot.Size = new Size(14, 14);
            lblPill = new Label();
            lblPill.ForeColor = Color.White;
            lblPill.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            lblPill.Location = new Point(26, 4);
            lblPill.Size = new Size(152, 18);
            pill.Controls.Add(lblPillDot);
            pill.Controls.Add(lblPill);

            btnCheck = GhostButton("Check for updates", pad + W - 180, 28, 180, 36, 10);
            btnCheck.Click += OnCheckClick;

            // Direct mode (opened from the app / Check for Updates shortcut): explicit X so
            // the borderless window can always be dismissed while it is not installing.
            if (directMode)
            {
                btnCloseX = new Button();
                btnCloseX.Text = "\u2715";
                btnCloseX.FlatStyle = FlatStyle.Flat;
                btnCloseX.FlatAppearance.BorderSize = 0;
                btnCloseX.BackColor = Surface;
                btnCloseX.ForeColor = TextSecondary;
                btnCloseX.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
                btnCloseX.Location = new Point(pad + W - 180 - 40, 30);
                btnCloseX.Size = new Size(32, 32);
                btnCloseX.Cursor = Cursors.Hand;
                btnCloseX.TabStop = false;
                btnCloseX.Region = RoundedRegion(32, 32, 16);
                btnCloseX.Click += delegate { Close(); };
            }

            // Hero card
            heroCard = CardPanel(pad, 84, W, 118, 20);
            picLogo = new PictureBox();
            picLogo.Location = new Point(24, 24);
            picLogo.Size = new Size(56, 56);
            picLogo.SizeMode = PictureBoxSizeMode.StretchImage;
            try
            {
                string logoPath = Path.Combine(Program.AppDir, "Assets", "peraflix_logo.png");
                if (File.Exists(logoPath)) picLogo.Image = Program.LoadImageUnlocked(logoPath);
            }
            catch { }
            lblLogoFallback = new Label();
            lblLogoFallback.Text = "P";
            lblLogoFallback.Font = new Font("Segoe UI", 20f, FontStyle.Bold);
            lblLogoFallback.ForeColor = Secondary;
            lblLogoFallback.TextAlign = ContentAlignment.MiddleCenter;
            lblLogoFallback.Location = new Point(24, 38);
            lblLogoFallback.Size = new Size(56, 28);
            lblLogoFallback.Visible = picLogo.Image == null;

            lblHeroName = new Label();
            lblHeroName.Font = new Font("Segoe UI", 15f, FontStyle.Bold);
            lblHeroName.ForeColor = Color.White;
            lblHeroName.Location = new Point(98, 28);
            lblHeroName.Size = new Size(300, 28);

            lblHeroSub = new Label();
            lblHeroSub.Font = new Font("Segoe UI", 10.5f);
            lblHeroSub.ForeColor = TextSecondary;
            lblHeroSub.Location = new Point(98, 60);
            lblHeroSub.Size = new Size(320, 22);

            btnUpdate = new Button();
            btnUpdate.Text = "Update Now";
            btnUpdate.FlatStyle = FlatStyle.Flat;
            btnUpdate.FlatAppearance.BorderSize = 0;
            btnUpdate.BackColor = Secondary;
            btnUpdate.ForeColor = Color.White;
            btnUpdate.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
            btnUpdate.Size = new Size(150, 42);
            btnUpdate.Location = new Point(W - 24 - 150, 24);
            btnUpdate.Cursor = Cursors.Hand;
            btnUpdate.Region = RoundedRegion(btnUpdate.Width, btnUpdate.Height, 21);
            btnUpdate.Click += OnButtonClick;

            btnSkip = new Button();
            btnSkip.Text = "Skip version";
            btnSkip.FlatStyle = FlatStyle.Flat;
            btnSkip.FlatAppearance.BorderSize = 1;
            btnSkip.FlatAppearance.BorderColor = BorderSubtle;
            btnSkip.BackColor = Primary;
            btnSkip.ForeColor = TextSecondary;
            btnSkip.Font = new Font("Segoe UI", 10f);
            btnSkip.Size = new Size(130, 42);
            btnSkip.Location = new Point(W - 24 - 150 - 130 - 10, 24);
            btnSkip.Cursor = Cursors.Hand;
            btnSkip.Region = RoundedRegion(btnSkip.Width, btnSkip.Height, 21);
            btnSkip.Click += delegate { RequestClose(); };
            btnSkip.Visible = directMode && !noAssetMode;

            // Progress (inside hero card, hidden until downloading)
            progressBlock = new Panel();
            progressBlock.Location = new Point(24, 86);
            progressBlock.Size = new Size(W - 48, 24);
            progressBlock.Visible = false;
            lblProgressStatus = new Label();
            lblProgressStatus.Text = "Downloading\u2026";
            lblProgressStatus.ForeColor = TextSecondary;
            lblProgressStatus.Font = new Font("Segoe UI", 10f);
            lblProgressStatus.Location = new Point(0, 2);
            lblProgressStatus.Size = new Size(W - 160, 18);
            lblPct = new Label();
            lblPct.Text = "0%";
            lblPct.ForeColor = Color.White;
            lblPct.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            lblPct.TextAlign = ContentAlignment.MiddleRight;
            lblPct.Location = new Point(W - 48 - 80, 2);
            lblPct.Size = new Size(80, 18);
            track = new Panel();
            track.BackColor = TrackColor;
            track.Location = new Point(0, 22 - 6);
            // track sits below labels: place at y=20 within block via separate positioning below
            track.Location = new Point(0, 20);
            track.Size = new Size(W - 48, 6);
            track.Region = RoundedRegion(track.Width, track.Height, 3);
            fill = new Panel();
            fill.BackColor = Secondary;
            fill.Location = new Point(0, 0);
            fill.Size = new Size(0, 6);
            track.Controls.Add(fill);
            progressBlock.Controls.Add(lblProgressStatus);
            progressBlock.Controls.Add(lblPct);
            progressBlock.Controls.Add(track);

            heroCard.Controls.Add(picLogo);
            heroCard.Controls.Add(lblLogoFallback);
            heroCard.Controls.Add(lblHeroName);
            heroCard.Controls.Add(lblHeroSub);
            heroCard.Controls.Add(btnUpdate);
            heroCard.Controls.Add(btnSkip);
            heroCard.Controls.Add(progressBlock);
            btnUpdate.BringToFront();
            btnSkip.BringToFront();

            lblStatus = new Label();
            lblStatus.ForeColor = TextSecondary;
            lblStatus.Font = new Font("Segoe UI", 10f);
            lblStatus.Location = new Point(pad, 210);
            lblStatus.Size = new Size(W, 20);

            // What's New
            lblNotesLabel = SectionLabel("WHAT\u2019S NEW", pad, 242);
            notesCard = CardPanel(pad, 270, W, 150, 16);
            txtNotes = new TextBox();
            txtNotes.Multiline = true;
            txtNotes.ReadOnly = true;
            txtNotes.ScrollBars = ScrollBars.Vertical;
            txtNotes.BorderStyle = BorderStyle.None;
            txtNotes.BackColor = Surface;
            txtNotes.ForeColor = Color.FromArgb(225, 225, 225);
            txtNotes.Font = new Font("Segoe UI", 10.5f);
            txtNotes.Location = new Point(20, 16);
            txtNotes.Size = new Size(W - 40, 118);
            notesCard.Controls.Add(txtNotes);

            // Preferences
            lblPrefsLabel = SectionLabel("PREFERENCES", pad, 436);
            int prefW = (W - 12) / 2;
            prefAutoCard = CardPanel(pad, 464, prefW, 72, 16);
            lblAutoTitle = PrefTitle(prefAutoCard, "Automatic updates");
            lblAutoDesc = PrefDesc(prefAutoCard, "Download releases in the background");
            swAuto = MakeSwitch(prefAutoCard, prefW, Program.AutoUpdates);
            swAutoThumb = MakeThumb(swAuto, Program.AutoUpdates);
            swAuto.Click += delegate
            {
                Program.AutoUpdates = !Program.AutoUpdates;
                SavePrefs();
                RefreshSwitch(swAuto, swAutoThumb, Program.AutoUpdates);
            };

            prefEarlyCard = CardPanel(pad + prefW + 12, 464, prefW, 72, 16);
            lblEarlyTitle = PrefTitle(prefEarlyCard, "Early access channel");
            lblEarlyDesc = PrefDesc(prefEarlyCard, "Receive preview builds before public release");
            swEarly = MakeSwitch(prefEarlyCard, prefW, Program.EarlyAccess);
            swEarlyThumb = MakeThumb(swEarly, Program.EarlyAccess);
            swEarly.Click += delegate
            {
                Program.EarlyAccess = !Program.EarlyAccess;
                SavePrefs();
                RefreshSwitch(swEarly, swEarlyThumb, Program.EarlyAccess);
                OnCheckClick(swEarly, EventArgs.Empty);
            };

            btnContinue = new Button();
            btnContinue.Text = "Continue to PeraFlix";
            btnContinue.FlatStyle = FlatStyle.Flat;
            btnContinue.FlatAppearance.BorderSize = 0;
            btnContinue.BackColor = Primary;
            btnContinue.ForeColor = TextMuted;
            btnContinue.Font = new Font("Segoe UI", 9.5f);
            btnContinue.Size = new Size(200, 28);
            btnContinue.Location = new Point(pad + W - 200, 544);
            btnContinue.Cursor = Cursors.Hand;
            btnContinue.Visible = false;
            btnContinue.Click += delegate
            {
                closable = true;
                if (busy) Program.AbortUpdate = true;
                try { if (!Program.HasAppProcess()) Program.StartApp(); } catch { }
                Close();
            };

            Controls.Add(lblTitle);
            Controls.Add(pill);
            Controls.Add(btnCheck);
            Controls.Add(heroCard);
            Controls.Add(lblStatus);
            Controls.Add(lblNotesLabel);
            Controls.Add(notesCard);
            Controls.Add(lblPrefsLabel);
            Controls.Add(prefAutoCard);
            Controls.Add(prefEarlyCard);
            Controls.Add(btnContinue);

            if (btnCloseX != null) Controls.Add(btnCloseX);

            KeyPreview = true;
            KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape && directMode) { e.Handled = true; Close(); }
            };

            // Tie this window to the PeraFlix app process: if the app was running when the
            // updater opened and it is now gone, the user closed the software -> close this
            // window too (cancelling an in-flight download, never interrupting an install).
            lifeTimer = new System.Windows.Forms.Timer();
            lifeTimer.Interval = 400;
            lifeTimer.Tick += delegate
            {
                if (!Program.AppWasRunning) return;
                if (Program.HasAppProcess()) return;
                lock (stateLock)
                {
                    if (installing || closing) return;
                    closing = true;
                    if (busy) Program.AbortUpdate = true;
                }
                closable = true;
                lifeTimer.Stop();
                Program.Log("form: app process gone -> auto close (installing=" + installing + " busy=" + busy + ")");
                Close();
            };

            Paint += OnPaint;
            Shown += delegate
            {
                lifeTimer.Start();
                if (autoStart) StartUpdate();
            };
            RefreshFromRelease();
        }

        // User-initiated close (in-window Close/Skip buttons). During an install the
        // window stays; otherwise an in-flight download is cancelled cleanly.
        void RequestClose()
        {
            if (installing) return;
            closable = true;
            if (busy) Program.AbortUpdate = true;
            Close();
        }

        Label SectionLabel(string text, int x, int y)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            l.ForeColor = TextMuted;
            l.Location = new Point(x, y);
            l.Size = new Size(400, 18);
            return l;
        }

        Label PrefTitle(Panel card, string text)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
            l.ForeColor = Color.White;
            l.Location = new Point(18, 14);
            l.Size = new Size(card.Width - 90, 20);
            card.Controls.Add(l);
            return l;
        }

        Label PrefDesc(Panel card, string text)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = new Font("Segoe UI", 9.5f);
            l.ForeColor = TextMuted;
            l.AutoSize = false;
            l.Location = new Point(18, 36);
            l.Size = new Size(card.Width - 96, 32);
            card.Controls.Add(l);
            return l;
        }

        Button MakeSwitch(Panel card, int cardW, bool on)
        {
            Button b = new Button();
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = on ? Secondary : BorderStrong;
            b.BackColor = on ? Secondary : TrackColor;
            b.Size = new Size(44, 24);
            b.Location = new Point(cardW - 62, 24);
            b.Cursor = Cursors.Hand;
            b.Region = RoundedRegion(44, 24, 12);
            card.Controls.Add(b);
            return b;
        }

        Panel MakeThumb(Button sw, bool on)
        {
            Panel th = new Panel();
            th.BackColor = Color.White;
            th.Size = new Size(16, 16);
            th.Location = new Point(on ? 24 : 4, 3);
            th.Region = RoundedRegion(16, 16, 8);
            th.Enabled = false;
            sw.Controls.Add(th);
            return th;
        }

        void RefreshSwitch(Button sw, Panel thumb, bool on)
        {
            sw.BackColor = on ? Secondary : TrackColor;
            sw.FlatAppearance.BorderColor = on ? Secondary : BorderStrong;
            thumb.Location = new Point(on ? 24 : 4, 3);
            thumb.BackColor = on ? Color.White : TextSecondary;
        }

        static void SavePrefs()
        {
            try
            {
                File.WriteAllText(Path.Combine(Program.AppDir, "update-preferences.txt"),
                    "autoUpdates=" + (Program.AutoUpdates ? "true" : "false") + "\r\nearlyAccess=" + (Program.EarlyAccess ? "true" : "false") + "\r\n");
            }
            catch { }
        }

        Button GhostButton(string text, int x, int y, int w, int h, int radius)
        {
            Button b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = BorderSubtle;
            b.BackColor = Surface;
            b.ForeColor = TextSecondary;
            b.Font = new Font("Segoe UI", 10f);
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.Cursor = Cursors.Hand;
            b.Region = RoundedRegion(w, h, radius);
            b.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen pen = new Pen(BorderSubtle, 1f))
                    e.Graphics.DrawPath(pen, RoundedPath(w, h, radius));
            };
            return b;
        }

        Panel CardPanel(int x, int y, int w, int h, int radius)
        {
            Panel p = new Panel();
            p.Location = new Point(x, y);
            p.Size = new Size(w, h);
            p.BackColor = Surface;
            p.Region = RoundedRegion(w, h, radius);
            p.Paint += delegate(object s, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (Pen pen = new Pen(BorderSubtle, 1f))
                    e.Graphics.DrawPath(pen, RoundedPath(w, h, radius));
            };
            return p;
        }

        static GraphicsPath RoundedPath(int w, int h, int r)
        {
            GraphicsPath p = new GraphicsPath();
            int d = r * 2;
            if (d > w) d = w;
            if (d > h) d = h;
            p.AddArc(0, 0, d, d, 180, 90);
            p.AddArc(w - d, 0, d, d, 270, 90);
            p.AddArc(w - d, h - d, d, d, 0, 90);
            p.AddArc(0, h - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static Region RoundedRegion(int w, int h, int r)
        {
            return new Region(RoundedPath(w, h, r));
        }

        void OnPaint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Brush b1 = new SolidBrush(Color.FromArgb(10, Secondary)))
            {
                g.FillEllipse(b1, -80, -70, 340, 240);
                g.FillEllipse(b1, Width - 280, Height - 180, 360, 260);
            }
        }

        void RefreshFromRelease()
        {
            if (rel == null)
            {
                lblPill.Text = "v" + currentVersion;
                lblHeroName.Text = "PeraFlix Desktop";
                lblHeroSub.Text = "Could not check for updates. Check your internet connection and try again.";
                lblStatus.Text = "";
                txtNotes.Text = "Check your internet connection, then tap Check for updates.";
                btnUpdate.Visible = false;
                btnSkip.Visible = false;
                closable = directMode;
                return;
            }

            string latest = Program.StripV(rel.Tag);
            bool available = Program.CompareVersions(latest, currentVersion) > 0;
            lblPill.Text = available ? ("v" + currentVersion + " \u2192 v" + latest) : ("v" + currentVersion);
            lblPill.Size = new Size(Math.Max(120, lblPill.Text.Length * 9), 18);
 pill.Region = RoundedRegion(pill.Width, pill.Height, 13);
            lblHeroName.Text = "PeraFlix Desktop " + latest;

            string datePart = "";
            try
            {
                if (!string.IsNullOrEmpty(rel.PublishedAt))
                {
                    DateTime dt = DateTime.Parse(rel.PublishedAt);
                    datePart = "Released " + dt.ToString("MMM d, yyyy") + " \u00B7 ";
                }
            }
            catch { }
            string sizePart = rel.AssetSize > 0 ? ((rel.AssetSize / 1024.0 / 1024.0).ToString("0.0") + " MB \u00B7 ") : "";

            if (Program.IsBlocked(rel.Tag))
            {
                lblHeroSub.Text = datePart + sizePart + "This update was rolled back. You are on the stable version.";
                lblStatus.Text = "Rolled back: this version failed its health check and will not be installed again.";
                txtNotes.Text = FormatNotes(rel.Body);
                btnUpdate.Visible = false;
                btnSkip.Visible = false;
                btnContinue.Visible = true;
                btnContinue.Text = "Continue";
                closable = true;
                return;
            }

            if (noAssetMode || (available && rel.AssetUrl == null))
            {
                lblHeroSub.Text = datePart + sizePart + "Direct download isn\u2019t available for this release.";
                lblStatus.Text = "Direct download is not available for this release.";
                txtNotes.Text = FormatNotes(rel.Body);
                btnUpdate.Visible = false;
                btnSkip.Visible = false;
                btnContinue.Visible = true;
                btnContinue.Text = "Continue";
                closable = true;
                return;
            }

            if (!available)
            {
                lblHeroSub.Text = "You have the latest version (v" + currentVersion + ").";
                lblStatus.Text = "PeraFlix is up to date.";
                txtNotes.Text = FormatNotes(rel.Body);
                btnUpdate.Visible = false;
                btnSkip.Visible = directMode;
                btnSkip.Text = "Close";
                closable = directMode;
                return;
            }

            lblHeroSub.Text = datePart + sizePart + "Ready to install";
            lblStatus.Text = "A new version is available. Updates download and install inside PeraFlix.";
            txtNotes.Text = FormatNotes(rel.Body);
            btnUpdate.Visible = true;
            btnUpdate.Text = autoStart ? "Updating\u2026" : "Update Now";
            btnUpdate.Enabled = !autoStart;
            btnSkip.Visible = directMode;
            closable = directMode;
        }

        void OnCheckClick(object sender, EventArgs e)
        {
            if (busy || installing) return;
            btnCheck.Enabled = false;
            string oldText = btnCheck.Text;
            btnCheck.Text = "Checking\u2026";
            lblStatus.Text = "Checking for updates\u2026";
            Thread t = new Thread(delegate()
            {
                ReleaseInfo fresh = null;
                try { fresh = Program.FetchLatestRelease(); } catch { }
                SafeBeginInvoke(delegate
                {
                    if (IsDisposed) return;
                    btnCheck.Enabled = true;
                    btnCheck.Text = oldText;
                    if (fresh != null)
                    {
                        rel = fresh;
                        bool newer = Program.CompareVersions(Program.StripV(rel.Tag), currentVersion) > 0;
                        // Keep the persistent in-app "Update Available" indicator in sync
                        // with what a manual check just found.
                        if (newer && !Program.IsBlocked(rel.Tag)) Program.SetAvailableState(rel.Tag);
                        else Program.ClearAvailableState();
                        // Recompute no-asset presentation for this form instance.
                        RefreshFromRelease();
                        if (newer && rel.AssetUrl != null && autoStart)
                            StartUpdate();
                    }
                    else
                    {
                        lblStatus.Text = "Could not check for updates. Check your internet connection and try again.";
                    }
                });
            });
            t.IsBackground = true;
            t.Start();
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
                if (sb.Length > 0) sb.Append("\r\n\r\n");
                sb.Append(line);
            }
            return sb.ToString();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            Program.Log("form: closing reason=" + e.CloseReason + " installing=" + installing + " busy=" + busy + " closable=" + closable + " direct=" + directMode);
            // Never interrupt an install / backup / rollback in progress.
            if (installing) { e.Cancel = true; return; }
            // Gate/launch mode keeps the mandatory update window locked; direct mode
            // (opened by the user from the app) can always be dismissed.
            if (!closable && !directMode) { e.Cancel = true; return; }
            if (busy) Program.AbortUpdate = true;
            try { lifeTimer.Stop(); } catch { }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Program.Log("form: closed reason=" + e.CloseReason + " installing=" + installing + " gateInstalled=" + Program.GateInstalled + " gateRolledBack=" + Program.GateRolledBack);
            try { lifeTimer.Stop(); } catch { }
            base.OnFormClosed(e);
        }

        void OnButtonClick(object sender, EventArgs e)
        {
            if (done) { closable = true; Close(); return; }
            if (rel == null) { closable = true; Close(); return; }
            if (Program.CompareVersions(Program.StripV(rel.Tag), currentVersion) <= 0) { closable = true; Close(); return; }
            StartUpdate();
        }

        void SafeBeginInvoke(Action a)
        {
            try
            {
                if (IsDisposed || Disposing || !IsHandleCreated) return;
                BeginInvoke(a);
            }
            catch { }
        }

        void SetStatus(string text)
        {
            if (InvokeRequired) { SafeBeginInvoke(delegate { SetStatus(text); }); return; }
            if (IsDisposed) return;
            lblStatus.Text = text;
            lblProgressStatus.Text = text;
        }

        void ShowProgress(int pct)
        {
            if (InvokeRequired) { SafeBeginInvoke(delegate { ShowProgress(pct); }); return; }
            if (IsDisposed) return;
            progressBlock.Visible = true;
            int w = (int)(track.Width * Math.Max(0, Math.Min(100, pct)) / 100.0);
            fill.Width = w;
            fill.Region = RoundedRegion(Math.Max(1, fill.Width), fill.Height, 3);
            lblPct.Text = pct + "%";
        }

        void StartUpdate()
        {
            if (busy || installing || rel == null) return;
            if (string.IsNullOrEmpty(rel.AssetUrl)) return;
            Program.AbortUpdate = false;
            busy = true;
            btnUpdate.Enabled = false;
            btnUpdate.Text = "Downloading\u2026";
            btnSkip.Visible = false;
            SetStatus("Downloading PeraFlix " + Program.StripV(rel.Tag) + "\u2026");
            ShowProgress(0);

            Thread t = new Thread(delegate()
            {
                Program.Log("update: start tag=" + rel.Tag + " asset=" + rel.AssetName + " url=" + rel.AssetUrl + " size=" + rel.AssetSize + " digest=" + (rel.Digest ?? ""));
                string installerPath = null;
                try { installerPath = Program.DownloadAsset(rel, ShowProgress); }
                catch (OperationCanceledException) { Program.Log("update: download aborted"); return; }
                catch (Exception ex)
                {
                    Program.Log("update: download failed: " + ex.Message);
                    if (Program.AbortUpdate) return;
                    Fail("Update failed. Check your connection and try again.\r\n" + ex.Message);
                    return;
                }
                Program.Log("update: downloaded " + installerPath);
                if (Program.AbortUpdate) { Program.Log("update: aborted after download"); return; }

                if (Program.NoInstall)
                {
                    Finish("Downloaded: " + installerPath, "Close");
                    return;
                }

                // From here on the app is being replaced: the window must stay alive until
                // install + health check (or rollback) finishes, even if the app exits.
                lock (stateLock)
                {
                    if (closing || Program.AbortUpdate) return;
                    installing = true;
                }
                try
                {
                    Program.Log("update: killing app processes");
                    Program.KillAppProcesses();
                    Program.KillShimProcesses();
                    SetStatus("Backing up current version\u2026");
                    bool backedUp = Program.BackupCurrent();
                    Program.Log("update: backup=" + backedUp);
                    if (!backedUp)
                        throw new Exception("Rollback backup failed - update aborted before install.");
                    SafeBeginInvoke(delegate
                    {
                        if (IsDisposed) return;
                        ShowProgress(100);
                        SetStatus("Installing PeraFlix " + Program.StripV(rel.Tag) + "\u2026");
                        btnUpdate.Text = "Installing\u2026";
                    });
                    string installLog = Path.Combine(Program.StateDir, "install.log");
                    try { if (File.Exists(installLog)) File.Delete(installLog); } catch { }
                    // No /CLOSEAPPLICATIONS: Restart Manager would tear down this agent's
                    // process tree (it descends from the install-folder shim). App and shim
                    // are already stopped above, so no file is in use during the install.
                    ProcessStartInfo psi = new ProcessStartInfo(installerPath,
                        "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOCLOSEAPPLICATIONS /SP- /LOG=\"" + installLog + "\"");
                    psi.UseShellExecute = false;
                    Program.Log("update: starting installer " + installerPath);
                    using (Process p = Process.Start(psi))
                    {
                        p.WaitForExit();
                        Program.Log("update: installer exited code=" + p.ExitCode);
                        if (p.ExitCode != 0) throw new Exception("Installer exit code " + p.ExitCode);
                    }
                }
                catch (Exception ex)
                {
                    Program.Log("update: install failed: " + ex.Message);
                    try { File.Delete(installerPath); } catch { }
                    Rollback(ex.Message);
                    return;
                }

                // The new version is on disk: the "Update Available" state is resolved.
                Program.ClearAvailableState();
                Program.Log("update: available state cleared; installed version=" + Program.ReadInstalledVersion());

                // Health check: launch the updated app and verify it starts stably.
                SetStatus("Verifying update\u2026");
                Process proc;
                bool healthy = Program.HealthCheckApp(out proc);
                Program.Log("update: healthcheck=" + healthy + " proc=" + (proc != null ? proc.Id.ToString() : "null"));
                if (!healthy)
                {
                    try { if (proc != null) proc.Kill(); } catch { }
                    try { File.Delete(installerPath); } catch { }
                    Rollback("Updated app failed health check (did not start stably).");
                    return;
                }

                Program.GateInstalled = true;
                try { File.Delete(installerPath); } catch { }
                Program.CleanupOldDownloads(null);
                Program.Log("update: finish, installed OK");
                Finish("Update installed. PeraFlix " + Program.StripV(rel.Tag) + " is ready and verified stable.", "Restart Now");
                // App already launched by the health check - do not start it again.
            });
            t.IsBackground = true;
            t.Start();
        }

        void Rollback(string reason)
        {
            Program.Log("update: rollback: " + reason);
            bool ok = false;
            try
            {
                Program.KillAppProcesses();
                Thread.Sleep(800);
                ok = Program.RestoreBackup();
            }
            catch { ok = false; }
            try { Program.BlockTag(rel.Tag); } catch { }
            try { Program.ClearAvailableState(); } catch { }
            Program.GateInstalled = true;
            Program.GateRolledBack = true;
            SafeBeginInvoke(delegate
            {
                if (IsDisposed) return;
                lock (stateLock) { installing = false; closing = false; }
                busy = false;
                done = false;
                closable = false;
                progressBlock.Visible = false;
                btnSkip.Visible = false;
                btnUpdate.Visible = false;
                btnContinue.Visible = true;
                btnContinue.Text = "Continue to PeraFlix";
                lblStatus.Text = ok
                    ? "Update rolled back.\r\nPrevious stable version restored. This update will not be tried again.\r\n\r\n" + reason
                    : "Rollback failed.\r\nPlease reinstall PeraFlix manually.\r\n\r\n" + reason;
                lblProgressStatus.Text = lblStatus.Text;
                // Bring the restored stable app back up (the install flow kills the app
                // before replacing files, including the gate's parent process).
                if (!Program.HasAppProcess()) Program.StartApp();
            });
        }

        void Finish(string status, string buttonText)
        {
            if (InvokeRequired) { SafeBeginInvoke(delegate { Finish(status, buttonText); }); return; }
            if (IsDisposed) return;
            done = true;
            busy = false;
            lock (stateLock) { installing = false; closing = false; }
            closable = true;
            SetStatus(status);
            progressBlock.Visible = true;
            lblPct.Text = "100%";
            btnUpdate.Visible = true;
            btnUpdate.Enabled = true;
            btnUpdate.Text = buttonText;
            btnUpdate.BackColor = Secondary;
            btnUpdate.ForeColor = Color.White;
            if (!Program.NoInstall)
            {
                // The update is installed and the new app is already running: close this
                // window automatically in every mode (no stranded "Restart Now" window).
                System.Windows.Forms.Timer tm = new System.Windows.Forms.Timer();
                tm.Interval = 900;
                tm.Tick += delegate { tm.Stop(); closable = true; Close(); };
                tm.Start();
            }
        }

        void Fail(string message)
        {
            if (InvokeRequired) { SafeBeginInvoke(delegate { Fail(message); }); return; }
            if (IsDisposed) return;
            busy = false;
            lock (stateLock) { installing = false; closing = false; }
            closable = false;
            SetStatus(message);
            progressBlock.Visible = false;
            btnUpdate.Enabled = true;
            btnUpdate.Text = "Retry";
            btnUpdate.BackColor = Color.White;
            btnUpdate.ForeColor = Primary;
            btnContinue.Visible = true;
            btnContinue.Text = "Continue to PeraFlix";
        }
    }
    // About PeraFlix window (Sidebar > About PeraFlix). Theme: Primary #1B1B1B, Secondary #D7263D.
    // Single double-buffered custom-drawn surface with eased smooth scrolling and fade-in entrance.
    public class AboutForm : Form
    {
        static readonly Color Primary = Color.FromArgb(27, 27, 27);
        static readonly Color Secondary = Color.FromArgb(215, 38, 61);
        static readonly Color SecondarySoft = Color.FromArgb(48, 27, 27);
        static readonly Color Surface = Color.FromArgb(35, 35, 35);
        static readonly Color SurfaceHover = Color.FromArgb(43, 43, 43);
        static readonly Color BorderSubtle = Color.FromArgb(48, 48, 48);
        static readonly Color TextSoft = Color.FromArgb(190, 190, 190);
        static readonly Color TextMuted = Color.FromArgb(140, 140, 140);
        static readonly Color TextBody = Color.FromArgb(215, 215, 215);

        const int ContentH = 1400;

        readonly Font displayFont;
        readonly PrivateFontCollection privFonts;
        readonly Image logoImg;
        readonly System.Windows.Forms.Timer timer;
        double scrollCurrent = 0;
        double scrollTarget = 0;
        double fade = 0;
        bool draggingBar = false;
        double dragStartY = 0;
        double dragStartScroll = 0;
        float closeHoverT = 0f;

        public AboutForm()
        {
            Text = "About PeraFlix";
            FormBorderStyle = FormBorderStyle.None;
            ControlBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            BackColor = Primary;
            ForeColor = Color.White;
            ClientSize = new Size(920, 660);
            Font = new Font("Segoe UI", 9.5f);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
            Opacity = 0;

            Font df = new Font("Segoe UI", 19f, FontStyle.Bold);
            try
            {
                string fontPath = Path.Combine(Program.AppDir, "Assets", "Fonts", "Boldonse.ttf");
                if (File.Exists(fontPath))
                {
                    privFonts = new PrivateFontCollection();
                    privFonts.AddFontFile(fontPath);
                    if (privFonts.Families.Length > 0) df = new Font(privFonts.Families[0], 19f);
                }
            }
            catch { }
            displayFont = df;

            try
            {
                string lp = Path.Combine(Program.AppDir, "Assets", "peraflix_logo.png");
                if (File.Exists(lp)) logoImg = Program.LoadImageUnlocked(lp);
            }
            catch { logoImg = null; }

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 16;
            timer.Tick += OnTimerTick;
            timer.Start();

            MouseWheel += OnMouseWheel;
            MouseMove += OnMouseMove;
            MouseDown += OnMouseDown;
            MouseUp += delegate { draggingBar = false; };
            MouseClick += OnMouseClick;
        }

        void OnTimerTick(object sender, EventArgs e)
        {
            bool anim = false;
            if (fade < 1) { fade = Math.Min(1, fade + 0.07); Opacity = fade * fade * (3 - 2 * fade); anim = true; }
            double diff = scrollTarget - scrollCurrent;
            if (Math.Abs(diff) > 0.4) { scrollCurrent += diff * 0.18; anim = true; }
            else if (scrollCurrent != scrollTarget) { scrollCurrent = scrollTarget; anim = true; }
            float target = IsCloseHover ? 1f : 0f;
            if (Math.Abs(closeHoverT - target) > 0.02) { closeHoverT += (target - closeHoverT) * 0.22f; anim = true; }
            else if (closeHoverT != target) closeHoverT = target;
            if (anim) Invalidate(false);
        }

        bool IsCloseHover
        {
            get
            {
                Point p = PointToClient(Cursor.Position);
                int cy = p.Y + (int)Math.Round(scrollCurrent);
                return new Rectangle(696, 1346, 160, 38).Contains(p.X, cy);
            }
        }

        double MaxScroll() { return Math.Max(0, ContentH - ClientSize.Height + 24); }

        void OnMouseWheel(object sender, MouseEventArgs e)
        {
            int steps = e.Delta / 120;
            if (steps == 0) steps = e.Delta > 0 ? 1 : -1;
            scrollTarget = Math.Max(0, Math.Min(MaxScroll(), scrollTarget - steps * 110));
        }

        void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (draggingBar)
            {
                double trackH = ClientSize.Height - 16;
                double thumbH = Math.Max(40, trackH * ClientSize.Height / ContentH);
                double range = trackH - thumbH;
                double frac = range > 0 ? (e.Y - 8 - dragStartY) / range : 0;
                scrollTarget = Math.Max(0, Math.Min(MaxScroll(), dragStartScroll + frac * MaxScroll()));
                return;
            }
            int bx = ClientSize.Width - 14;
            bool onBar = e.X >= bx - 6 && e.X <= bx + 8;
            Cursor = (IsCloseHover || onBar) ? Cursors.Hand : Cursors.Default;
        }

        void OnMouseDown(object sender, MouseEventArgs e)
        {
            int bx = ClientSize.Width - 14;
            if (e.X >= bx - 6 && e.X <= bx + 8)
            {
                double trackH = ClientSize.Height - 16;
                double thumbH = Math.Max(40, trackH * ClientSize.Height / ContentH);
                double thumbY = 8 + (trackH - thumbH) * (MaxScroll() > 0 ? scrollCurrent / MaxScroll() : 0);
                if (e.Y >= thumbY && e.Y <= thumbY + thumbH)
                {
                    draggingBar = true;
                    dragStartY = e.Y - thumbY;
                    dragStartScroll = scrollTarget;
                }
                else
                {
                    double dir = e.Y < thumbY ? -1 : 1;
                    scrollTarget = Math.Max(0, Math.Min(MaxScroll(), scrollTarget + dir * ClientSize.Height * 0.9));
                }
            }
        }

        void OnMouseClick(object sender, MouseEventArgs e)
        {
            if (IsCloseHover) Close();
        }

        static GraphicsPath RoundedPath(Rectangle r, int rad)
        {
            GraphicsPath p = new GraphicsPath();
            int d = rad * 2;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        void FillCard(Graphics g, Rectangle r, int rad, Color fill, Color border)
        {
            using (GraphicsPath p = RoundedPath(r, rad))
            {
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                using (Pen pen = new Pen(border, 1f)) g.DrawPath(pen, p);
            }
        }

        List<string> Wrap(Graphics g, string text, Font font, float width)
        {
            List<string> lines = new List<string>();
            foreach (string para in text.Split(new string[] { "\r\n\r\n" }, StringSplitOptions.None))
            {
                string current = "";
                foreach (string word in para.Replace("\r\n", " ").Split(' '))
                {
                    string test = current.Length == 0 ? word : current + " " + word;
                    if (g.MeasureString(test, font).Width > width && current.Length > 0)
                    {
                        lines.Add(current);
                        current = word;
                    }
                    else current = test;
                }
                if (current.Length > 0) lines.Add(current);
                lines.Add("");
            }
            if (lines.Count > 0 && lines[lines.Count - 1] == "") lines.RemoveAt(lines.Count - 1);
            return lines;
        }

        float DrawWrapped(Graphics g, string text, Font font, Color color, float x, float y, float w, float lineGap = 3)
        {
            using (SolidBrush b = new SolidBrush(color))
            {
                float lh = font.GetHeight(g) + lineGap;
                foreach (string line in Wrap(g, text, font, w))
                {
                    if (line.Length > 0) g.DrawString(line, font, b, x, y);
                    y += lh;
                }
            }
            return y;
        }

        static Color LerpColor(Color a, Color b, float t)
        {
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        void CardTitleDraw(Graphics g, float x, float y, string text, Font font)
        {
            Rectangle dotR = new Rectangle((int)x, (int)y + 5, 7, 7);
            FillCard(g, dotR, 3, Secondary, Secondary);
            using (SolidBrush b = new SolidBrush(Color.White))
                g.DrawString(text, font, b, x + 16, y);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(Primary);
            using (SolidBrush glow = new SolidBrush(Color.FromArgb(10, Secondary)))
            {
                g.FillEllipse(glow, -80, -70, 340, 240);
                g.FillEllipse(glow, Width - 280, Height - 180, 360, 260);
            }

            double ease = fade * fade * (3 - 2 * fade);
            float slide = (float)((1 - ease) * 14);
            GraphicsState state = g.Save();
            g.TranslateTransform(0, (float)(-scrollCurrent + slide));

            Font fEyebrow = new Font("Segoe UI", 10f, FontStyle.Bold);
            Font fTitle = new Font("Segoe UI", 12.5f, FontStyle.Bold);
            Font fBody = new Font("Segoe UI", 10.5f);
            Font fSmall = new Font("Segoe UI", 9.5f);
            Font fBtn = new Font("Segoe UI", 10.5f, FontStyle.Bold);

            // Header
            using (SolidBrush b = new SolidBrush(Color.White))
                g.DrawString("About PeraFlix", displayFont, b, 24, 12);
            Rectangle pillR = new Rectangle(292, 22, 200, 28);
            FillCard(g, pillR, 14, SecondarySoft, Color.FromArgb(215, 38, 61));
            using (SolidBrush b = new SolidBrush(Secondary))
                g.DrawString("\u25CF", fSmall, b, 304, 29);
            string version = "v" + Program.ReadInstalledVersion();
            using (SolidBrush b = new SolidBrush(Color.White))
                g.DrawString("PeraFlix \u00B7 " + version, new Font("Segoe UI", 9.5f, FontStyle.Bold), b, 320, 28);

            // Hero card
            Rectangle heroR = new Rectangle(24, 66, 832, 330);
            FillCard(g, heroR, 20, Surface, BorderSubtle);
            Rectangle logoR = new Rectangle(48, 106, 170, 170);
            using (GraphicsPath clip = RoundedPath(logoR, 20))
            {
                g.SetClip(clip);
                if (logoImg != null) g.DrawImage(logoImg, logoR);
                else { using (SolidBrush b = new SolidBrush(SecondarySoft)) g.FillRectangle(b, logoR); }
                g.ResetClip();
                using (GraphicsPath p = RoundedPath(logoR, 20))
                using (Pen pen = new Pen(Secondary, 2f)) g.DrawPath(pen, p);
            }
            using (SolidBrush b = new SolidBrush(Secondary))
                g.DrawString("YOUR NEXT-LEVEL CINEMATIC STREAMING EXPERIENCE", fEyebrow, b, 244, 92);
            float hy = DrawWrapped(g,
                "PeraFlix \u2014 Your Next-Level Cinematic Streaming Experience.",
                new Font(displayFont.FontFamily, 17f), Color.White, 244, 114, 580, 2);
            DrawWrapped(g,
                "Welcome to PeraFlix, a modern entertainment destination designed for movie lovers who appreciate premium-quality streaming, elegant design, and effortless navigation.\r\n\r\nExperience entertainment through a beautifully crafted, smooth, and minimalist interface that puts your favourite movies and cinematic experiences at your fingertips. Built with a focus on performance, visual excellence, and user convenience, PeraFlix aims to redefine how you discover and enjoy digital entertainment.\r\n\r\nWith support for stunning 4K Ultra HD streaming, PeraFlix brings a more immersive viewing experience to compatible devices and supported content, delivering exceptional picture quality whenever available.",
                fBody, TextBody, 244, hy + 6, 580, 2);

            // What PeraFlix Offers
            using (SolidBrush b = new SolidBrush(TextMuted))
                g.DrawString("WHAT PERAFLIX OFFERS", new Font("Segoe UI", 9.5f, FontStyle.Bold), b, 24, 412);
            Rectangle offersR = new Rectangle(24, 434, 832, 392);
            FillCard(g, offersR, 16, Surface, BorderSubtle);
            string[] oTitles = {
                "Extensive Movie Collection",
                "4K Ultra HD Support",
                "Smooth Streaming Experience",
                "Clean & Minimalist UI",
                "Discover & Explore",
                "Premium-Looking Experience",
                "User-Friendly Navigation" };
            string[] oDescs = {
                "Discover movies across multiple genres, languages, and categories.",
                "Enjoy breathtaking high-resolution streaming on compatible devices and supported titles.",
                "Experience seamless playback with an interface designed for convenience and performance.",
                "Explore a beautifully designed interface with modern aesthetics and intuitive navigation.",
                "Find exciting movies and entertainment through organized categories and collections.",
                "Enjoy a sophisticated entertainment environment inspired by modern streaming platforms.",
                "Access your favorite entertainment with simplicity and ease." };
            float oy = offersR.Y + 16;
            for (int i = 0; i < oTitles.Length; i++)
            {
                Rectangle dotR = new Rectangle(offersR.X + 22, (int)oy + 5, 7, 7);
                FillCard(g, dotR, 3, Secondary, Secondary);
                using (SolidBrush b = new SolidBrush(Color.White))
                    g.DrawString(oTitles[i], fTitle, b, offersR.X + 42, oy);
                DrawWrapped(g, oDescs[i], fBody, TextSoft, offersR.X + 42, oy + 22, 770, 1);
                oy += 50;
                if (i < oTitles.Length - 1)
                {
                    using (Pen pen = new Pen(BorderSubtle, 1f))
                        g.DrawLine(pen, offersR.X + 22, oy + 2, offersR.Right - 22, oy + 2);
                    oy += 6;
                }
            }

            // Designed for Movie Enthusiasts + Vision (two cards)
            Rectangle designedR = new Rectangle(24, 842, 832, 176);
            FillCard(g, designedR, 16, Surface, BorderSubtle);
            CardTitleDraw(g, designedR.X + 20, designedR.Y + 18, "Designed for Movie Enthusiasts", fTitle);
            DrawWrapped(g,
                "PeraFlix is built around a simple philosophy: great entertainment deserves a great viewing experience.\r\n\r\nInspired by the convenience and presentation of popular streaming services like Netflix, Amazon Prime Video, and JioHotstar, PeraFlix brings its own modern identity, focusing on smooth performance, beautiful visuals, and an enjoyable movie-discovery experience.",
                fBody, TextBody, designedR.X + 20, designedR.Y + 48, 792, 3);

            Rectangle visionR = new Rectangle(24, 1034, 832, 130);
            FillCard(g, visionR, 16, Surface, BorderSubtle);
            CardTitleDraw(g, visionR.X + 20, visionR.Y + 18, "Our Vision", fTitle);
            DrawWrapped(g,
                "Our vision is to create a convenient, visually stunning, and accessible entertainment platform where users can discover cinematic content and enjoy a refined streaming experience without unnecessary complexity.",
                fBody, TextBody, visionR.X + 20, visionR.Y + 48, 792, 3);

            // Closing strip
            Rectangle closeStripR = new Rectangle(24, 1180, 832, 150);
            FillCard(g, closeStripR, 20, Color.FromArgb(42, 30, 32), Color.FromArgb(140, 215, 38, 61));
            using (Pen pen = new Pen(Secondary, 3f))
                g.DrawLine(pen, closeStripR.X + 1, closeStripR.Y + 16, closeStripR.X + 1, closeStripR.Bottom - 16);
            using (SolidBrush b = new SolidBrush(Color.White))
            {
                Font cf = new Font(displayFont.FontFamily, 17f);
                string t1 = "Your Entertainment. Your Experience.";
                SizeF sz = g.MeasureString(t1, cf);
                g.DrawString(t1, cf, b, closeStripR.X + (closeStripR.Width - sz.Width) / 2, closeStripR.Y + 22);
            }
            using (SolidBrush b = new SolidBrush(TextSoft))
            {
                string t2 = "From captivating stories to breathtaking cinematic visuals, PeraFlix is designed to make every streaming moment more enjoyable.";
                float ty = closeStripR.Y + 58;
                foreach (string line in Wrap(g, t2, fBody, 760))
                {
                    SizeF sz = g.MeasureString(line, fBody);
                    g.DrawString(line, fBody, b, closeStripR.X + (closeStripR.Width - sz.Width) / 2, ty);
                    ty += fBody.GetHeight(g) + 2;
                }
            }
            using (SolidBrush b = new SolidBrush(Secondary))
            {
                string t3 = "PeraFlix \u2014 Discover More. Stream Better. Experience Cinema.";
                Font cf3 = new Font("Segoe UI", 11f, FontStyle.Bold);
                SizeF sz = g.MeasureString(t3, cf3);
                g.DrawString(t3, cf3, b, closeStripR.X + (closeStripR.Width - sz.Width) / 2, closeStripR.Y + 92);
            }
            using (SolidBrush b2 = new SolidBrush(Color.White))
            {
                string t4 = "One Platform. Endless Cinematic Possibilities.";
                Font cf4 = new Font("Segoe UI", 11f, FontStyle.Bold);
                SizeF sz4 = g.MeasureString(t4, cf4);
                g.DrawString(t4, cf4, b2, closeStripR.X + (closeStripR.Width - sz4.Width) / 2, closeStripR.Y + 114);
            }

            // Close button
            Rectangle closeR = new Rectangle(696, 1346, 160, 38);
            FillCard(g, closeR, 19, LerpColor(Surface, SurfaceHover, closeHoverT), BorderSubtle);
            using (SolidBrush b = new SolidBrush(TextSoft))
            {
                SizeF sz = g.MeasureString("Close", fBtn);
                g.DrawString("Close", fBtn, b, closeR.X + (closeR.Width - sz.Width) / 2, closeR.Y + 9);
            }

            g.Restore(state);

            if (ContentH > ClientSize.Height)
            {
                int trackH = ClientSize.Height - 16;
                int thumbH = (int)Math.Max(40, trackH * (double)ClientSize.Height / ContentH);
                double maxScroll = Math.Max(1, MaxScroll());
                int thumbY = 8 + (int)((trackH - thumbH) * (scrollCurrent / maxScroll));
                Rectangle trackR = new Rectangle(ClientSize.Width - 14, 8, 8, trackH);
                FillCard(g, trackR, 4, Color.FromArgb(45, 45, 45), Color.FromArgb(45, 45, 45));
                Rectangle thumbR = new Rectangle(ClientSize.Width - 14, thumbY, 8, thumbH);
                FillCard(g, thumbR, 4, Color.FromArgb(95, 95, 95), Color.FromArgb(95, 95, 95));
            }
        }
    }

    // Developer Credits window (Sidebar > Developer Credit). Theme: Primary #1B1B1B, Secondary #D7263D.
    // Single double-buffered custom-drawn surface with eased smooth scrolling, fade-in entrance,
    // and animated hover states (replaces the previous many-controls design that repainted choppily).
    public class CreditsForm : Form
    {
        static readonly Color Primary = Color.FromArgb(27, 27, 27);
        static readonly Color Secondary = Color.FromArgb(215, 38, 61);
        static readonly Color SecondarySoft = Color.FromArgb(48, 27, 27);
        static readonly Color Surface = Color.FromArgb(35, 35, 35);
        static readonly Color SurfaceHover = Color.FromArgb(43, 43, 43);
        static readonly Color BorderSubtle = Color.FromArgb(48, 48, 48);
        static readonly Color TextSoft = Color.FromArgb(190, 190, 190);
        static readonly Color TextMuted = Color.FromArgb(140, 140, 140);
        static readonly Color TextBody = Color.FromArgb(215, 215, 215);

        const int ContentW = 880;
        const int ContentH = 1240;

        readonly Font displayFont;
        readonly Font displayName;
        readonly PrivateFontCollection privFonts;
        readonly Image avatar;
        readonly System.Windows.Forms.Timer timer;
        double scrollCurrent = 0;
        double scrollTarget = 0;
        double fade = 0;
        bool draggingBar = false;
        double dragStartY = 0;
        double dragStartScroll = 0;
        string hoverId = null;
        readonly Dictionary<string, float> hoverT = new Dictionary<string, float>();
        readonly List<string> linkIds = new List<string>();

        class HitRect { public Rectangle Rect; public string Id; public string Url; public bool IsClose; }
        readonly List<HitRect> hits = new List<HitRect>();

        public CreditsForm()
        {
            Text = "Developer Credits";
            FormBorderStyle = FormBorderStyle.None;
            ControlBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            BackColor = Primary;
            ForeColor = Color.White;
            ClientSize = new Size(920, 660);
            Font = new Font("Segoe UI", 9.5f);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
            Opacity = 0;

            Font df = new Font("Segoe UI", 19f, FontStyle.Bold);
            try
            {
                string fontPath = Path.Combine(Program.AppDir, "Assets", "Fonts", "Boldonse.ttf");
                if (File.Exists(fontPath))
                {
                    privFonts = new PrivateFontCollection();
                    privFonts.AddFontFile(fontPath);
                    if (privFonts.Families.Length > 0) df = new Font(privFonts.Families[0], 19f);
                }
            }
            catch { }
            displayFont = df;
            displayName = new Font(df.FontFamily, 20f);

            try
            {
                string ap = Path.Combine(Program.AppDir, "Assets", "developer_avatar.png");
                if (File.Exists(ap)) avatar = Program.LoadImageUnlocked(ap);
            }
            catch { avatar = null; }

            BuildHits();

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 16;
            timer.Tick += OnTimerTick;
            timer.Start();

            MouseWheel += OnMouseWheel;
            MouseMove += OnMouseMove;
            MouseDown += OnMouseDown;
            MouseUp += delegate { draggingBar = false; };
            MouseClick += OnMouseClick;
        }

        void BuildHits()
        {
            hits.Clear();
            linkIds.Clear();
            Action<string, Rectangle, string> add = delegate(string id, Rectangle r, string url)
            {
                hits.Add(new HitRect { Id = id, Rect = r, Url = url });
                if (!linkIds.Contains(id)) { linkIds.Add(id); hoverT[id] = 0f; }
            };
            add("site", new Rectangle(636, 18, 220, 36), "https://videshkarmakarlive.vercel.app/");
            add("feat", new Rectangle(44, 642, 792, 68), "https://videshkarmakarlive.vercel.app/");
            string[] urls = {
                "https://open.spotify.com/artist/2eJEzi0mzJB60zVJf0OjWP",
                "https://www.instagram.com/code.red_videsh/",
                "https://www.youtube.com/@videshkarmakar2000",
                "https://www.facebook.com/gfx.videsh" };
            for (int i = 0; i < 4; i++)
                add("social" + i, new Rectangle(44 + i * 201, 726, 189, 158), urls[i]);
            add("weblink", new Rectangle(640, 1086, 200, 20), "https://videshkarmakarlive.vercel.app/");
            hits.Add(new HitRect { Id = "close", Rect = new Rectangle(696, 1168, 160, 38), IsClose = true });
            if (!linkIds.Contains("close")) { linkIds.Add("close"); hoverT["close"] = 0f; }
            if (!linkIds.Contains("site")) { linkIds.Add("site"); hoverT["site"] = 0f; }
        }

        void OnTimerTick(object sender, EventArgs e)
        {
            bool anim = false;
            if (fade < 1) { fade = Math.Min(1, fade + 0.07); Opacity = fade * fade * (3 - 2 * fade); anim = true; }
            double diff = scrollTarget - scrollCurrent;
            if (Math.Abs(diff) > 0.4) { scrollCurrent += diff * 0.18; anim = true; }
            else if (scrollCurrent != scrollTarget) { scrollCurrent = scrollTarget; anim = true; }
            foreach (string id in linkIds)
            {
                float target = (hoverId == id) ? 1f : 0f;
                float cur = hoverT[id];
                if (Math.Abs(cur - target) > 0.02) { hoverT[id] = cur + (target - cur) * 0.22f; anim = true; }
                else if (cur != target) hoverT[id] = target;
            }
            if (anim) Invalidate(false);
        }

        void OnMouseWheel(object sender, MouseEventArgs e)
        {
            int steps = e.Delta / 120;
            if (steps == 0) steps = e.Delta > 0 ? 1 : -1;
            double max = Math.Max(0, ContentH - ClientSize.Height + 24);
            scrollTarget = Math.Max(0, Math.Min(max, scrollTarget - steps * 110));
        }

        void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (draggingBar)
            {
                double max = Math.Max(1, ContentH - ClientSize.Height + 24);
                double trackH = ClientSize.Height - 16;
                double thumbH = Math.Max(40, trackH * ClientSize.Height / ContentH);
                double range = trackH - thumbH;
                double frac = range > 0 ? (e.Y - 8 - dragStartY) / range : 0;
                scrollTarget = Math.Max(0, Math.Min(max, dragStartScroll + frac * max));
                return;
            }
            string found = null;
            int cy = e.Y + (int)Math.Round(scrollCurrent);
            foreach (HitRect h in hits) if (h.Rect.Contains(e.X, cy)) { found = h.Id; break; }
            // featured inner CTA / site button are inside larger rects already handled
            hoverId = found;
            Cursor = found != null ? Cursors.Hand : Cursors.Default;
            int bx = ClientSize.Width - 14;
            if (e.X >= bx - 6 && e.X <= bx + 8) Cursor = Cursors.Hand;
        }

        void OnMouseDown(object sender, MouseEventArgs e)
        {
            int bx = ClientSize.Width - 14;
            if (e.X >= bx - 6 && e.X <= bx + 8)
            {
                double trackH = ClientSize.Height - 16;
                double thumbH = Math.Max(40, trackH * ClientSize.Height / ContentH);
                double thumbY = 8 + (trackH - thumbH) * (ContentH > ClientSize.Height ? scrollCurrent / Math.Max(1, ContentH - ClientSize.Height + 24) : 0);
                if (e.Y >= thumbY && e.Y <= thumbY + thumbH)
                {
                    draggingBar = true;
                    dragStartY = e.Y - thumbY;
                    dragStartScroll = scrollTarget;
                }
                else
                {
                    double dir = e.Y < thumbY ? -1 : 1;
                    double max = Math.Max(0, ContentH - ClientSize.Height + 24);
                    scrollTarget = Math.Max(0, Math.Min(max, scrollTarget + dir * ClientSize.Height * 0.9));
                }
            }
        }

        void OnMouseClick(object sender, MouseEventArgs e)
        {
            int cy = e.Y + (int)Math.Round(scrollCurrent);
            foreach (HitRect h in hits)
            {
                if (h.Rect.Contains(e.X, cy))
                {
                    if (h.IsClose) { Close(); return; }
                    if (!string.IsNullOrEmpty(h.Url)) OpenUrl(h.Url);
                    return;
                }
            }
        }

        static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { }
        }

        static GraphicsPath RoundedPath(Rectangle r, int rad)
        {
            GraphicsPath p = new GraphicsPath();
            int d = rad * 2;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        void FillCard(Graphics g, Rectangle r, int rad, Color fill, Color border)
        {
            using (GraphicsPath p = RoundedPath(r, rad))
            {
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                using (Pen pen = new Pen(border, 1f)) g.DrawPath(pen, p);
            }
        }

        List<string> Wrap(Graphics g, string text, Font font, float width)
        {
            List<string> lines = new List<string>();
            foreach (string para in text.Split(new string[] { "\r\n\r\n" }, StringSplitOptions.None))
            {
                string current = "";
                foreach (string word in para.Replace("\r\n", " ").Split(' '))
                {
                    string test = current.Length == 0 ? word : current + " " + word;
                    if (g.MeasureString(test, font).Width > width && current.Length > 0)
                    {
                        lines.Add(current);
                        current = word;
                    }
                    else current = test;
                }
                if (current.Length > 0) lines.Add(current);
                lines.Add("");
            }
            if (lines.Count > 0 && lines[lines.Count - 1] == "") lines.RemoveAt(lines.Count - 1);
            return lines;
        }

        float DrawWrapped(Graphics g, string text, Font font, Color color, float x, float y, float w, float lineGap)
        {
            using (SolidBrush b = new SolidBrush(color))
            {
                float lh = font.GetHeight(g) + lineGap;
                foreach (string line in Wrap(g, text, font, w))
                {
                    if (line.Length > 0) g.DrawString(line, font, b, x, y);
                    y += lh;
                }
            }
            return y;
        }

        float HoverOf(string id)
        {
            float v;
            return hoverT.TryGetValue(id, out v) ? v : 0f;
        }

        static Color LerpColor(Color a, Color b, float t)
        {
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(Primary);
            using (SolidBrush glow = new SolidBrush(Color.FromArgb(10, Secondary)))
            {
                g.FillEllipse(glow, -80, -70, 340, 240);
                g.FillEllipse(glow, Width - 280, Height - 180, 360, 260);
            }

            double ease = fade * fade * (3 - 2 * fade);
            float slide = (float)((1 - ease) * 14);
            GraphicsState state = g.Save();
            g.TranslateTransform(0, (float)(-scrollCurrent + slide));

            Font fTitle = displayFont;
            Font fName = displayName;
            Font fEyebrow = new Font("Segoe UI", 10f, FontStyle.Bold);
            Font fBold = new Font("Segoe UI", 12f, FontStyle.Bold);
            Font fBody = new Font("Segoe UI", 10.5f);
            Font fSmall = new Font("Segoe UI", 9.5f);
            Font fTiny = new Font("Segoe UI", 9f, FontStyle.Bold);
            Font fBtn = new Font("Segoe UI", 10.5f, FontStyle.Bold);

            // Header
            using (SolidBrush b = new SolidBrush(Color.White))
                g.DrawString("Developer Credits", fTitle, b, 24, 14);
            // Pill
            Rectangle pillR = new Rectangle(372, 22, 242, 28);
            FillCard(g, pillR, 14, SecondarySoft, Color.FromArgb(215, 38, 61));
            using (SolidBrush b = new SolidBrush(Secondary))
                g.DrawString("\u25CF", fTiny, b, 384, 30);
            using (SolidBrush b = new SolidBrush(Color.White))
                g.DrawString("PeraFlix \u00B7 Independent Release", new Font("Segoe UI", 9.5f, FontStyle.Bold), b, 400, 28);
            // Site button
            float siteHover = HoverOf("site");
            Rectangle siteR = new Rectangle(636, 18, 220, 36);
            FillCard(g, siteR, 18, LerpColor(Surface, SurfaceHover, siteHover), BorderSubtle);
            using (SolidBrush b = new SolidBrush(siteHover > 0.4f ? Color.White : TextSoft))
                g.DrawString("videshkarmakarlive.vercel.app  \u2197", fSmall, b, 648, 27);

            // Hero card
            Rectangle heroR = new Rectangle(24, 66, 832, 226);
            FillCard(g, heroR, 20, Surface, BorderSubtle);
            Rectangle avR = new Rectangle(46, 88, 274, 152);
            using (GraphicsPath clip = RoundedPath(avR, 14))
            {
                g.SetClip(clip);
                if (avatar != null) g.DrawImage(avatar, avR);
                else { using (SolidBrush b = new SolidBrush(SecondarySoft)) g.FillRectangle(b, avR); }
                g.ResetClip();
                using (GraphicsPath p = RoundedPath(avR, 14))
                using (Pen pen = new Pen(Secondary, 2f)) g.DrawPath(pen, p);
            }
            if (avatar == null)
            {
                using (SolidBrush b = new SolidBrush(Secondary))
                using (Font f = new Font("Segoe UI", 28f, FontStyle.Bold))
                {
                    SizeF sz = g.MeasureString("VK", f);
                    g.DrawString("VK", f, b, avR.X + (avR.Width - sz.Width) / 2, avR.Y + (avR.Height - sz.Height) / 2);
                }
            }
            using (SolidBrush b = new SolidBrush(Secondary))
                g.DrawString("MEET THE DEVELOPER BEHIND THE EXPERIENCE", fEyebrow, b, 346, 94);
            using (SolidBrush b = new SolidBrush(Color.White))
                g.DrawString("Videsh Karmakar", fName, b, 346, 114);
            using (SolidBrush b = new SolidBrush(TextSoft))
                g.DrawString("Independent Developer \u00B7 Creative Designer \u00B7 Technology Enthusiast", new Font("Segoe UI", 10.5f, FontStyle.Bold), b, 346, 158);
            DrawWrapped(g,
                "PeraFlix is proudly conceptualized, designed, developed, and maintained by Videsh Karmakar, an independent developer driven by a passion for technology, innovation, digital creativity, and meaningful software experiences.\r\n\r\nBehind every application is an idea, a vision, and a commitment to transform creativity into something useful.",
                fBody, TextBody, 346, 182, 486, 3);

            // Two-col cards
            Rectangle aboutR = new Rectangle(24, 308, 409, 262);
            FillCard(g, aboutR, 16, Surface, BorderSubtle);
            CardTitleDraw(g, aboutR.X + 20, aboutR.Y + 18, "About the Developer", fBold);
            DrawWrapped(g,
                "Videsh Karmakar is passionate about exploring the intersection of software development, modern interface design, digital experiences, and creative technology.\r\n\r\nWith an independent development mindset, the focus is on creating applications that are not only visually appealing but also practical, efficient, accessible, and enjoyable to use.\r\n\r\nEvery project is an opportunity to experiment with new ideas, explore innovative technologies, overcome technical challenges, and continuously improve the quality of digital products.",
                fBody, TextBody, aboutR.X + 20, aboutR.Y + 48, 369, 3);

            Rectangle behindR = new Rectangle(447, 308, 409, 262);
            FillCard(g, behindR, 16, Surface, BorderSubtle);
            CardTitleDraw(g, behindR.X + 20, behindR.Y + 18, "Behind the Development", fBold);
            DrawWrapped(g,
                "From the initial concept and creative planning to interface development, implementation, testing, and maintenance, every stage contributes to bringing PeraFlix to life.\r\n\r\nThe objective is to maintain a balance between beautiful presentation and dependable functionality without compromising the overall user experience.\r\n\r\nPeraFlix reflects independent creativity, technical dedication, continuous learning, and the determination to turn an idea into a meaningful digital product.",
                fBody, TextBody, behindR.X + 20, behindR.Y + 48, 369, 3);

            // Connect spotlight
            Rectangle connR = new Rectangle(24, 586, 832, 318);
            FillCard(g, connR, 20, Surface, Color.FromArgb(120, 215, 38, 61));
            using (SolidBrush b = new SolidBrush(Color.White))
                g.DrawString("Connect With the Developer", new Font("Segoe UI", 13f, FontStyle.Bold), b, 46, 604);
            Rectangle badgeR = new Rectangle(350, 606, 132, 22);
            FillCard(g, badgeR, 11, SecondarySoft, Secondary);
            using (SolidBrush b = new SolidBrush(Secondary))
            {
                Font bf = new Font("Segoe UI", 8.5f, FontStyle.Bold);
                SizeF sz = g.MeasureString("OFFICIAL CHANNELS", bf);
                g.DrawString("OFFICIAL CHANNELS", bf, b, badgeR.X + (badgeR.Width - sz.Width) / 2, badgeR.Y + 4);
            }
            using (SolidBrush b = new SolidBrush(TextMuted))
                g.DrawString("Stay connected with Videsh Karmakar across web, music, and social platforms", fSmall, b, 496, 609);

            // Featured website
            float featHover = HoverOf("feat");
            Rectangle featR = new Rectangle(44, 642, 792, 68);
            Color featFill = LerpColor(Color.FromArgb(42, 35, 35), Color.FromArgb(52, 40, 42), featHover);
            FillCard(g, featR, 16, featFill, LerpColor(Color.FromArgb(120, 215, 38, 61), Secondary, featHover));
            Rectangle fIconR = new Rectangle(60, 654, 44, 44);
            FillCard(g, fIconR, 13, Secondary, Secondary);
            using (SolidBrush b = new SolidBrush(Color.White))
            {
                Font ff = fBtn;
                SizeF sz = g.MeasureString("Web", ff);
                g.DrawString("Web", ff, b, fIconR.X + (fIconR.Width - sz.Width) / 2, fIconR.Y + 12);
            }
            using (SolidBrush b = new SolidBrush(Color.White))
                g.DrawString("Official Website", fBold, b, 120, 654);
            using (SolidBrush b = new SolidBrush(Secondary))
                g.DrawString("videshkarmakarlive.vercel.app", new Font("Segoe UI", 10.5f, FontStyle.Bold), b, 324, 656);
            using (SolidBrush b = new SolidBrush(TextSoft))
                g.DrawString("Explore the developer\u2019s official digital presence, featured projects, and creative work.", fSmall, b, 120, 680);
            Rectangle ctaR = new Rectangle(676, 658, 140, 36);
            FillCard(g, ctaR, 18, LerpColor(Secondary, Color.FromArgb(196, 33, 54), featHover), Secondary);
            using (SolidBrush b = new SolidBrush(Color.White))
            {
                SizeF sz = g.MeasureString("Visit Portfolio", fBtn);
                g.DrawString("Visit Portfolio", fBtn, b, ctaR.X + (ctaR.Width - sz.Width) / 2, ctaR.Y + 9);
            }

            // Social grid
            string[] titles = { "Spotify \u00B7 Music", "Instagram", "YouTube", "Facebook" };
            string[] handles = { "Artist Profile", "@code.red_videsh", "@videshkarmakar2000", "/gfx.videsh" };
            string[] descs = {
                "Discover music, releases, and creative musical projects.",
                "Creative work, dev updates, visuals, and highlights.",
                "Explore videos, creative content, and project updates.",
                "Connect and stay updated on official social highlights." };
            string[] footers = { "Listen on Spotify", "Follow Updates", "Watch Channel", "View Profile" };
            string[] initials = { "Sp", "Ig", "Yt", "Fb" };
            for (int i = 0; i < 4; i++)
            {
                Rectangle cr = new Rectangle(44 + i * 201, 726, 189, 158);
                float hov = HoverOf("social" + i);
                Color border = LerpColor(BorderSubtle, Color.FromArgb(150, 215, 38, 61), hov);
                FillCard(g, cr, 14, LerpColor(Color.FromArgb(38, 38, 38), SurfaceHover, hov), border);
                Rectangle icR = new Rectangle(cr.X + 14, cr.Y + 14, 36, 36);
                FillCard(g, icR, 11, SecondarySoft, Color.FromArgb(120, 215, 38, 61));
                using (SolidBrush b = new SolidBrush(Secondary))
                {
                    SizeF sz = g.MeasureString(initials[i], fBold);
                    g.DrawString(initials[i], fBold, b, icR.X + (icR.Width - sz.Width) / 2, icR.Y + 8);
                }
                using (SolidBrush b = new SolidBrush(TextMuted))
                    g.DrawString(handles[i], fTiny, b, cr.X + 56, cr.Y + 24);
                using (SolidBrush b = new SolidBrush(Color.White))
                    g.DrawString(titles[i], fBold, b, cr.X + 14, cr.Y + 62);
                DrawWrapped(g, descs[i], fSmall, TextSoft, cr.X + 14, cr.Y + 84, 161, 1);
                using (SolidBrush b = new SolidBrush(Secondary))
                    g.DrawString(footers[i] + "  \u2197", new Font("Segoe UI", 10f, FontStyle.Bold), b, cr.X + 14, cr.Y + 134);
            }

            // Bottom: message + info
            Rectangle msgR = new Rectangle(24, 920, 478, 236);
            FillCard(g, msgR, 16, Surface, BorderSubtle);
            using (Pen pen = new Pen(Secondary, 3f))
                g.DrawLine(pen, msgR.X + 1, msgR.Y + 14, msgR.X + 1, msgR.Bottom - 14);
            CardTitleDraw(g, msgR.X + 20, msgR.Y + 18, "A Personal Message From the Developer", fBold);
            float my = DrawWrapped(g,
                "Every great creation begins with a simple idea. Turning that idea into reality requires dedication, patience, creativity, continuous learning, and the courage to keep improving. PeraFlix is one more step in that ongoing journey.\r\n\r\nI sincerely appreciate every user who chooses to explore, use, and support my work. Your trust, suggestions, and feedback provide valuable motivation to continue developing better applications and delivering improved digital experiences. Thank you for being a part of this journey.",
                fBody, TextBody, msgR.X + 20, msgR.Y + 48, 438, 3);
            using (SolidBrush b = new SolidBrush(Color.White))
                g.DrawString("Keep Exploring. Keep Creating. Keep Innovating.", new Font("Segoe UI", 11f, FontStyle.Bold), b, msgR.X + 20, my + 8);
            using (SolidBrush b = new SolidBrush(Secondary))
                g.DrawString("Built with passion. Crafted with creativity. Developed with dedication.", new Font("Segoe UI", 9f, FontStyle.Bold), b, msgR.X + 20, my + 30);

            Rectangle infoR = new Rectangle(516, 920, 340, 236);
            FillCard(g, infoR, 16, Surface, BorderSubtle);
            using (SolidBrush b = new SolidBrush(TextMuted))
                g.DrawString("DEVELOPMENT INFORMATION", new Font("Segoe UI", 9.5f, FontStyle.Bold), b, infoR.X + 20, infoR.Y + 16);
            string[][] rows = {
                new string[]{"Developer","Videsh Karmakar"},
                new string[]{"Identity","Independent Software Developer"},
                new string[]{"Expertise","App Development \u00B7 UI/UX \u00B7 Music Producer"},
                new string[]{"Responsibilities","Concept \u00B7 Direction \u00B7 Design \u00B7 Dev \u00B7 Testing"},
                new string[]{"Copyright","\u00A9 2026 Videsh Karmakar. All Rights Reserved."} };
            float ry = infoR.Y + 46;
            Font fVal = new Font("Segoe UI", 9f, FontStyle.Bold);
            foreach (string[] row in rows)
            {
                using (SolidBrush b = new SolidBrush(TextMuted))
                    g.DrawString(row[0], fSmall, b, infoR.X + 20, ry);
                Font vf = fVal;
                SizeF sz = g.MeasureString(row[1], vf);
                float availW = infoR.Right - 20 - (infoR.X + 128);
                if (sz.Width > availW) { vf = new Font("Segoe UI", 8.5f, FontStyle.Bold); sz = g.MeasureString(row[1], vf); }
                if (sz.Width > availW) { vf = new Font("Segoe UI", 8f, FontStyle.Bold); sz = g.MeasureString(row[1], vf); }
                using (SolidBrush b = new SolidBrush(Color.White))
                    g.DrawString(row[1], vf, b, infoR.Right - 20 - sz.Width, ry);
                ry += 24;
            }
            using (SolidBrush b = new SolidBrush(TextMuted))
                g.DrawString("Official Website", fSmall, b, infoR.X + 20, ry);
            float webHover = HoverOf("weblink");
            using (SolidBrush b = new SolidBrush(LerpColor(Secondary, Color.White, webHover * 0.35f)))
            {
                SizeF sz = g.MeasureString("videshkarmakarlive.vercel.app", fVal);
                g.DrawString("videshkarmakarlive.vercel.app", fVal, b, infoR.Right - 20 - sz.Width, ry);
            }
            ry += 30;
            using (SolidBrush b = new SolidBrush(TextMuted))
            {
                string thanks = "Thank you for using PeraFlix and supporting independent development.";
                Font fThanks = new Font("Segoe UI", 8.5f);
                SizeF sz = g.MeasureString(thanks, fThanks);
                g.DrawString(thanks, fThanks, b, infoR.X + (infoR.Width - sz.Width) / 2, ry);
            }

            // Close button
            float closeHover = HoverOf("close");
            Rectangle closeR = new Rectangle(696, 1168, 160, 38);
            FillCard(g, closeR, 19, LerpColor(Surface, SurfaceHover, closeHover), BorderSubtle);
            using (SolidBrush b = new SolidBrush(TextSoft))
            {
                SizeF sz = g.MeasureString("Close", fBtn);
                g.DrawString("Close", fBtn, b, closeR.X + (closeR.Width - sz.Width) / 2, closeR.Y + 9);
            }

            g.Restore(state);

            // Scrollbar
            if (ContentH > ClientSize.Height)
            {
                int trackH = ClientSize.Height - 16;
                int thumbH = (int)Math.Max(40, trackH * (double)ClientSize.Height / ContentH);
                double maxScroll = Math.Max(1, ContentH - ClientSize.Height + 24);
                int thumbY = 8 + (int)((trackH - thumbH) * (scrollCurrent / maxScroll));
                Rectangle trackR = new Rectangle(ClientSize.Width - 14, 8, 8, trackH);
                FillCard(g, trackR, 4, Color.FromArgb(45, 45, 45), Color.FromArgb(45, 45, 45));
                Rectangle thumbR = new Rectangle(ClientSize.Width - 14, thumbY, 8, thumbH);
                FillCard(g, thumbR, 4, Color.FromArgb(95, 95, 95), Color.FromArgb(95, 95, 95));
            }
        }

        void CardTitleDraw(Graphics g, float x, float y, string text, Font font)
        {
            Rectangle dotR = new Rectangle((int)x, (int)y + 5, 7, 7);
            FillCard(g, dotR, 3, Secondary, Secondary);
            using (SolidBrush b = new SolidBrush(Color.White))
                g.DrawString(text, font, b, x + 16, y);
        }
    }
}
