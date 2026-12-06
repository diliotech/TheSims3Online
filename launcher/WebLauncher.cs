using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace TheSims3OnlineLauncher
{
    internal static class LauncherStrings
    {
        public static Dictionary<string, string> Load(string root, string language)
        {
            Dictionary<string, Dictionary<string, string>> sections = new Dictionary<string, Dictionary<string, string>>();
            string current = "";
            string catalog = Path.Combine(root, "launcher", "strings.txt");
            using (var stream = File.Exists(catalog) ? File.OpenRead(catalog) :
                typeof(LauncherStrings).Assembly.GetManifestResourceStream("LauncherStrings"))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
              for (string raw; (raw = reader.ReadLine()) != null; )
              {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    current = line.Substring(1, line.Length - 2);
                    if (sections.ContainsKey(current)) throw new InvalidDataException("Duplicate language: " + current);
                    sections[current] = new Dictionary<string, string>();
                    continue;
                }
                int equals = line.IndexOf('=');
                if (equals <= 0 || !sections.ContainsKey(current)) throw new InvalidDataException("Invalid translation line: " + line);
                string key = line.Substring(0, equals);
                if (sections[current].ContainsKey(key)) throw new InvalidDataException("Duplicate translation: " + key);
                sections[current][key] = line.Substring(equals + 1);
              }
            }
            if (!sections.ContainsKey(language)) throw new InvalidDataException("Missing language: " + language);
            return sections[language];
        }
    }

    internal static class Program
    {
        private const string Bootstrapper = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--language" &&
                (args[1] == "en" || args[1] == "pt-BR" || args[1] == "es"))
                Environment.SetEnvironmentVariable("TS3_LAUNCHER_LANGUAGE", args[1]);
            string root = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".."));
            string[] required = {
                Path.Combine(root, "tools", "direct-link-session.js"),
                Path.Combine(root, "tools", "setup-multiplayer.js"),
                Path.Combine(root, "tools", "check-launcher-game.js"),
                Path.Combine(root, "launcher", "ui", "index.html"),
                Path.Combine(root, "launcher", "ui", "style.css"),
                Path.Combine(root, "launcher", "ui", "app.js"),
                Path.Combine(root, "launcher", "strings.txt"),
                Path.Combine(root, "assets", "launcher", "background.png"),
                Path.Combine(root, "assets", "launcher", "logo.png"),
                Path.Combine(root, "assets", "launcher", "icon.ico")
            };
            foreach (string file in required)
            {
                if (File.Exists(file)) continue;
                if (args.Length > 0 && args[0] == "--self-test")
                {
                    Console.Error.WriteLine("Missing: " + file);
                    return 1;
                }
                MessageBox.Show(LauncherStrings.Load(root, LauncherForm.Language())["missingFile"] + "\n" + file, "TheSims3Online");
                return 1;
            }
            if (args.Length > 0 && args[0] == "--self-test")
            {
                if (args.Length > 1) System.Threading.Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo(args[1]);
                LauncherStrings.Load(root, LauncherForm.Language());
                using (System.Drawing.Icon icon = new System.Drawing.Icon(Path.Combine(root, "assets", "launcher", "icon.ico")))
                    if (icon.Width < 16) throw new InvalidDataException("Launcher icon is invalid.");
                Console.WriteLine("Launcher assets and scripts found; language=" + LauncherForm.Language());
                return 0;
            }
            if (!RuntimeAvailable())
            {
                string language = LauncherForm.Language();
                Dictionary<string, string> words = LauncherStrings.Load(root, language);
                MessageBox.Show(words["installingWebView"], "TheSims3Online", MessageBoxButtons.OK, MessageBoxIcon.Information);
                string error;
                if (!InstallRuntime(words, out error))
                {
                    MessageBox.Show(words["installWebViewFailed"] + "\n" + error + "\n" + Bootstrapper,
                        "TheSims3Online", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new LauncherForm(root));
            return 0;
        }

        private static bool RuntimeAvailable()
        {
            try { return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
            catch (WebView2RuntimeNotFoundException) { return false; }
            catch (FileNotFoundException) { return false; }
        }

        private static bool InstallRuntime(Dictionary<string, string> words, out string error)
        {
            string file = Path.Combine(Path.GetTempPath(), "TS3Online-WebView2-" + Guid.NewGuid().ToString("N") + ".exe");
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                using (WebClient client = new WebClient()) client.DownloadFile(Bootstrapper, file);
                ProcessStartInfo start = new ProcessStartInfo(file, "/silent /install");
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                using (Process installer = Process.Start(start))
                {
                    if (!installer.WaitForExit(5 * 60 * 1000))
                    {
                        try { installer.Kill(); } catch (InvalidOperationException) { }
                        error = words["runtimeTimeout"];
                        return false;
                    }
                    if (installer.ExitCode != 0)
                    {
                        error = String.Format(words["runtimeExitCode"], installer.ExitCode);
                        return false;
                    }
                }
                if (!RuntimeAvailable()) { error = words["runtimeNotDetected"]; return false; }
                error = "";
                return true;
            }
            catch (Exception exception) { error = exception.Message; return false; }
            finally { try { if (File.Exists(file)) File.Delete(file); } catch (IOException) { } }
        }
    }

    internal sealed class LauncherForm : Form
    {
        private readonly string root;
        private readonly WebView2 webView = new WebView2();
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly string pageUri;
        private readonly Dictionary<string, string> strings;
        private readonly string directoryUrl;
        private List<Dictionary<string, object>> rooms = new List<Dictionary<string, object>>();
        private string directoryStatus = "unconfigured";
        private string publicRoomId = "";
        private Process directoryProcess;
        private string language;
        private string gameLocale = "";
        private readonly List<string> gameLocales = new List<string>();
        private static string GameLocalePath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TheSims3Online", "launcher-game-locale.txt"); }
        }
        private string mode = "join";
        private string hostNetwork = "internet";
        private string virtualIp = "";
        private string name;
        private string link = "";
        private string invite = "";
        private string invitePreview = "";
        private string status = "";
        private string errorTitle = "";
        private string errorDetail = "";
        private string lastError = "";
        private string gameStatus = "checking";
        private string internetStatus = "checking";
        private string gameMessage = "";
        private string gameVersion = "";
        private string gamePath = "";
        private bool setupNeeded;
        private bool internetCheckInFlight;
        private Process gameCheckProcess;
        private readonly System.Windows.Forms.Timer internetTimer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer endGameTimer = new System.Windows.Forms.Timer();
        private bool busy;
        private bool ready;
        private bool running;
        private bool gameClosing;
        private bool testMode;
        private readonly List<int> gamePids = new List<int>();
        private readonly Dictionary<int, int> gameStages = new Dictionary<int, int>();
        private readonly Dictionary<int, DateTime> gameStartTimes = new Dictionary<int, DateTime>();
        private bool publicVisible;
        private bool gameStartRequested;
        private bool stopRequested;
        private bool closeWhenStopped;
        private Process setupProcess;
        private Process sessionProcess;
        private System.Drawing.Point dragScreen;
        private System.Drawing.Point dragWindow;

        public static string Language()
        {
            string chosen = Environment.GetEnvironmentVariable("TS3_LAUNCHER_LANGUAGE");
            if (chosen == "en" || chosen == "pt-BR" || chosen == "es") return chosen;
            string code = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return code == "pt" ? "pt-BR" : code == "es" ? "es" : "en";
        }

        public LauncherForm(string rootPath)
        {
            root = rootPath;
            language = Language();
            strings = LauncherStrings.Load(root, language);
            directoryUrl = LoadDirectoryUrl();
            if (directoryUrl.Length > 0) directoryStatus = "checking";
            name = LoadName();
            try
            {
                string saved = File.ReadAllText(GameLocalePath).Trim();
                gameLocale = saved.ToLowerInvariant();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            pageUri = new Uri(Path.Combine(root, "launcher", "ui", "index.html")).AbsoluteUri;
            Text = "TheSims3Online";
            ClientSize = new System.Drawing.Size(1024, 690);
            MinimumSize = MaximumSize = Size;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = System.Drawing.Color.FromArgb(26, 22, 48);
            Icon = new System.Drawing.Icon(Path.Combine(root, "assets", "launcher", "icon.ico"));
            webView.Dock = DockStyle.Fill;
            Controls.Add(webView);
            Shown += delegate { StartBrowser(); StartGameCheck(null); CheckInternet(); StartDirectoryCheck(); internetTimer.Start(); };
            internetTimer.Interval = 30000;
            internetTimer.Tick += delegate { CheckInternet(); StartDirectoryCheck(); };
            endGameTimer.Interval = 5000;
            endGameTimer.Tick += delegate { FinishEndGame(); };
            FormClosing += OnClosing;
            FormClosed += delegate
            {
                internetTimer.Stop(); internetTimer.Dispose();
                endGameTimer.Stop(); endGameTimer.Dispose();
            };
        }

        private void StartBrowser()
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TheSims3Online", "WebView2");
            Directory.CreateDirectory(folder);
            CoreWebView2Environment.CreateAsync(null, folder).ContinueWith(task =>
            {
                Ui(delegate
                {
                    if (task.IsFaulted) { BrowserError(task.Exception.GetBaseException().Message); return; }
                    webView.CoreWebView2InitializationCompleted += BrowserInitialized;
                    webView.EnsureCoreWebView2Async(task.Result);
                });
            });
        }

        private void BrowserInitialized(object sender, CoreWebView2InitializationCompletedEventArgs e)
        {
            if (!e.IsSuccess) { BrowserError(e.InitializationException.Message); return; }
            CoreWebView2 core = webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.NavigationStarting += delegate(object source, CoreWebView2NavigationStartingEventArgs args)
            {
                if (!string.Equals(args.Uri, pageUri, StringComparison.OrdinalIgnoreCase)) args.Cancel = true;
            };
            core.NewWindowRequested += delegate(object source, CoreWebView2NewWindowRequestedEventArgs args) { args.Handled = true; };
            core.WebMessageReceived += OnMessage;
            core.NavigationCompleted += delegate { SendState(); };
            core.Navigate(pageUri);
        }

        private void BrowserError(string detail)
        {
            MessageBox.Show(this, strings["webViewFailed"] + "\n" + detail, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }

        private void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (!string.Equals(e.Source, pageUri, StringComparison.OrdinalIgnoreCase)) return;
            Dictionary<string, object> message;
            try { message = json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson); }
            catch (ArgumentException) { return; }
            if (message == null) return;
            string action = TextValue(message, "action");
            object raw = message.ContainsKey("value") ? message["value"] : null;
            Dictionary<string, object> value = raw as Dictionary<string, object>;
            if (action == "close") { Close(); return; }
            if (action == "minimize") { WindowState = FormWindowState.Minimized; return; }
            if (action == "dragStart" && value != null)
            {
                dragScreen = new System.Drawing.Point(IntValue(value, "x"), IntValue(value, "y"));
                dragWindow = Location;
                return;
            }
            if (action == "dragMove" && value != null)
            {
                Location = new System.Drawing.Point(dragWindow.X + IntValue(value, "x") - dragScreen.X,
                    dragWindow.Y + IntValue(value, "y") - dragScreen.Y);
                return;
            }
            if (action == "dismiss") { errorTitle = errorDetail = ""; SendState(); return; }
            if (action == "update" && !busy && !ready && !running)
            {
                busy = true; lastError = ""; status = "checkingUpdate"; SendState();
                if (RunNode(Quote(Path.Combine(root, "tools", "launcher-update.js")), null, delegate(int exit)
                {
                    busy = false;
                    if (exit == 10) { Close(); return; }
                    status = exit == 0 ? "noUpdate" : "";
                    if (exit != 0) ShowError("updateFailed", lastError);
                    SendState();
                }) == null) { busy = false; status = ""; SendState(); }
                return;
            }
            if (action == "name" && raw is string) { name = (string)raw; return; }
            if (action == "gameLocale" && raw is string && !busy && !ready && !running && sessionProcess == null)
            {
                string selected = (string)raw;
                if (selected.Length != 0 && !gameLocales.Contains(selected)) return;
                gameLocale = selected;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(GameLocalePath));
                    File.WriteAllText(GameLocalePath, gameLocale);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                SendState();
                return;
            }
            if (action == "virtualIp" && raw is string && ((string)raw).Length <= 15 && !busy && !ready)
            { virtualIp = (string)raw; return; }
            if (action == "selectGame" && gameCheckProcess == null)
            {
                using (OpenFileDialog dialog = new OpenFileDialog())
                {
                    dialog.Title = strings["chooseGame"];
                    dialog.Filter = "The Sims 3|TS3W.exe;TS3.exe";
                    if (dialog.ShowDialog(this) == DialogResult.OK) StartGameCheck(dialog.FileName);
                }
                return;
            }
            if (action == "copyError") { CopyText(errorTitle + Environment.NewLine + errorDetail); return; }
            if (action == "copyLink") { if (invite.Length > 0) { CopyText(invite); status = "copied"; SendState(); } return; }
            if (action == "paste")
            {
                try
                {
                    if (!Clipboard.ContainsText()) { ShowError("clipboardEmpty", ""); return; }
                    string pasted = Clipboard.GetText().Trim();
                    webView.ExecuteScriptAsync("window.launcher.setCode(" + json.Serialize(pasted) + ")");
                }
                catch (Exception error) { ShowError("clipboardFailed", error.Message); }
                return;
            }
            if (action == "mode" && value != null && !busy && !ready && !running)
            {
                string choice = TextValue(value, "mode");
                if (choice == "join" || choice == "host" || choice == "public") mode = choice;
                publicRoomId = "";
                testMode = false;
                name = TextValue(value, "name");
                status = "";
                SendState();
                return;
            }
            if (action == "hostNetwork" && raw is string && !busy && !ready && !running)
            {
                string choice = (string)raw;
                if (choice == "internet" || choice == "lan" || choice == "virtual") hostNetwork = choice;
                SendState();
                return;
            }
            if (action == "host" && value != null && !busy && sessionProcess == null)
            {
                name = TextValue(value, "name");
                virtualIp = TextValue(value, "virtualIp").Trim();
                mode = "host";
                testMode = false;
                StartWorkflow();
                return;
            }
            if (action == "join" && value != null && !busy && sessionProcess == null)
            {
                name = TextValue(value, "name");
                link = TextValue(value, "link").Trim();
                publicRoomId = "";
                mode = "join";
                testMode = false;
                if (!ValidInvitation(link)) { ShowError("invalid", ""); return; }
                StartWorkflow();
                return;
            }
            if (action == "publicJoin" && value != null && !busy && sessionProcess == null)
            {
                string id = TextValue(value, "id");
                if (!Regex.IsMatch(id, @"\A[a-f0-9]{32}\z") ||
                    !rooms.Exists(room => TextValue(room, "id") == id && IntValue(room, "players") < 2)) return;
                name = TextValue(value, "name");
                publicRoomId = id;
                mode = "public";
                testMode = false;
                StartWorkflow();
                return;
            }
            if (action == "localTest" && value != null && !busy && sessionProcess == null)
            {
                name = TextValue(value, "name");
                publicRoomId = "";
                testMode = true;
                StartWorkflow();
                return;
            }
            if (action == "endGame") { EndGame(); return; }
            if (action == "start") StartHostGame();
            if (action == "publish" && mode == "host" && hostNetwork == "internet" && ready && !busy && !publicVisible &&
                directoryStatus == "available" && sessionProcess != null)
            {
                busy = true; status = "publishing"; SendState();
                try { sessionProcess.StandardInput.WriteLine("PUBLIC"); sessionProcess.StandardInput.Flush(); }
                catch (Exception error) { busy = false; ShowError("failed", error.Message); }
            }
            if (action == "hide" && mode == "host" && ready && !busy && publicVisible && sessionProcess != null)
            {
                busy = true; status = "hiding"; SendState();
                try { sessionProcess.StandardInput.WriteLine("PRIVATE"); sessionProcess.StandardInput.Flush(); }
                catch (Exception error) { busy = false; ShowError("failed", error.Message); }
            }
            if (action == "stop") StopHostedRoom();
        }

        private static string TextValue(Dictionary<string, object> value, string key)
        {
            object item;
            return value != null && value.TryGetValue(key, out item) && item is string ? (string)item : "";
        }

        private static int IntValue(Dictionary<string, object> value, string key)
        {
            object item;
            if (!value.TryGetValue(key, out item)) return 0;
            try { return Convert.ToInt32(item); } catch (Exception) { return 0; }
        }

        private void SendState()
        {
            if (webView.CoreWebView2 == null) return;
            string state = json.Serialize(new {language, gameLocale, gameLocales, strings, mode, hostNetwork, virtualIp, name, status, busy, ready, running,
                gameClosing, testMode, testGamesStarted = gamePids.Count, stages = gamePids.ConvertAll(pid => gameStages.ContainsKey(pid) ? gameStages[pid] : 0),
                invitePreview, gameStatus, internetStatus, gameMessage, gameVersion, errorTitle, errorDetail,
                rooms, directoryStatus, publicVisible});
            webView.ExecuteScriptAsync("window.launcher && window.launcher.receive(" + state + ")");
        }

        private void ShowError(string title, string detail)
        {
            errorTitle = title;
            errorDetail = string.IsNullOrWhiteSpace(detail) ? strings[title] : detail.Trim();
            SendState();
        }

        private void CopyText(string value)
        {
            try { Clipboard.SetText(value); }
            catch (Exception error) { ShowError("clipboardFailed", error.Message); }
        }

        private void StartGameCheck(string selected)
        {
            if (gameCheckProcess != null) return;
            gameStatus = "checking"; gameMessage = gameVersion = "";
            gameLocales.Clear();
            SendState();
            string result = "";
            string script = Path.Combine(root, "tools", "check-launcher-game.js");
            string args = Quote(script) + (selected == null ? "" : " --game " + Quote(selected));
            gameCheckProcess = RunNode(args, delegate(string line)
            {
                if (line.StartsWith("TS3_LAUNCHER_GAME\t", StringComparison.Ordinal))
                    result = line.Substring("TS3_LAUNCHER_GAME\t".Length);
            }, delegate(int exit)
            {
                gameCheckProcess = null;
                try
                {
                    Dictionary<string, object> record = json.Deserialize<Dictionary<string, object>>(result);
                    gameStatus = TextValue(record, "status");
                    gameMessage = TextValue(record, "message");
                    gameVersion = TextValue(record, "version");
                    gamePath = TextValue(record, "game");
                    object availableLocales;
                    if (record.TryGetValue("locales", out availableLocales) && availableLocales is System.Collections.IEnumerable)
                        foreach (object locale in (System.Collections.IEnumerable)availableLocales)
                            if (locale is string && Regex.IsMatch((string)locale, @"\A[a-z]{2,3}-[a-z]{2}\z"))
                                gameLocales.Add((string)locale);
                    object needed;
                    setupNeeded = record.TryGetValue("setupNeeded", out needed) && needed is bool && (bool)needed;
                    if (exit != 0 || Array.IndexOf(new [] {"ready", "missing", "unsupported"}, gameStatus) < 0)
                        gameStatus = "error";
                }
                catch (Exception error) { gameStatus = "error"; gameMessage = error.Message; }
                SendState();
            });
            if (gameCheckProcess == null) { gameStatus = "error"; gameMessage = lastError; SendState(); }
        }

        private void CheckInternet()
        {
            if (internetCheckInFlight) return;
            internetCheckInFlight = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool online = ProbeInternet();
                Ui(delegate
                {
                    internetCheckInFlight = false;
                    internetStatus = online ? "online" : "offline";
                    SendState();
                });
            });
        }

        private string LoadDirectoryUrl()
        {
            string value = Environment.GetEnvironmentVariable("TS3_PUBLIC_DIRECTORY_URL") ?? "";
            string file = Path.Combine(root, "launcher", "directory-url.txt");
            if (value.Length == 0 && File.Exists(file)) value = File.ReadAllText(file).Trim();
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || uri.Scheme != "https" ||
                uri.UserInfo.Length > 0 || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
                return "";
            return uri.GetLeftPart(UriPartial.Authority);
        }

        private void StartDirectoryCheck()
        {
            if (directoryUrl.Length == 0 || directoryProcess != null) return;
            string result = "";
            directoryProcess = RunNode(Quote(Path.Combine(root, "tools", "public-room-directory.js")) + " list",
                delegate(string line)
                {
                    if (line.StartsWith("TS3_PUBLIC_ROOMS\t", StringComparison.Ordinal))
                        result = line.Substring("TS3_PUBLIC_ROOMS\t".Length);
                }, delegate(int exit)
                {
                    directoryProcess = null;
                    try
                    {
                        if (exit != 0) throw new InvalidDataException("Directory request failed.");
                        rooms = json.Deserialize<List<Dictionary<string, object>>>(result);
                        if (rooms == null || rooms.Count > 100) throw new InvalidDataException("Invalid room list.");
                        directoryStatus = "available";
                    }
                    catch { rooms = new List<Dictionary<string, object>>(); directoryStatus = "offline"; }
                    SendState();
                });
            if (directoryProcess == null) { directoryStatus = "offline"; SendState(); }
        }

        private static bool ProbeInternet()
        {
            try
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create("http://www.msftconnecttest.com/connecttest.txt");
                request.Timeout = request.ReadWriteTimeout = 4000;
                request.AllowAutoRedirect = false;
                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                using (StreamReader reader = new StreamReader(response.GetResponseStream()))
                {
                    char[] probe = new char[64];
                    int count = reader.Read(probe, 0, probe.Length);
                    if (response.StatusCode == HttpStatusCode.OK && new string(probe, 0, count).Trim() == "Microsoft Connect Test") return true;
                }
            }
            catch (Exception) { }
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create("https://localhost.run/docs");
                request.Timeout = request.ReadWriteTimeout = 4000;
                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    return (int)response.StatusCode < 500;
            }
            catch (WebException error) { return error.Response is HttpWebResponse && (int)((HttpWebResponse)error.Response).StatusCode < 500; }
            catch (Exception) { return false; }
        }

        private string LoadName()
        {
            try
            {
                string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TheSims3Online", "launcher-name.txt");
                if (File.Exists(file))
                {
                    string saved = File.ReadAllText(file).Trim().Normalize(NormalizationForm.FormC);
                    if (ValidName(saved)) return saved;
                }
            }
            catch (IOException) { }
            catch (ArgumentException) { }
            string local = Environment.UserName.Trim();
            return ValidName(local) ? local : strings["defaultName"];
        }

        private static bool ValidName(string value)
        {
            return value.Length >= 2 && value.Length <= 24 &&
                Regex.IsMatch(value, @"\A[A-Za-zÀ-ÖØ-öø-ÿ0-9]+(?: [A-Za-zÀ-ÖØ-öø-ÿ0-9]+)*\z");
        }

        private bool SaveName()
        {
            try { name = name.Trim().Normalize(NormalizationForm.FormC); }
            catch (ArgumentException) { ShowError("invalidName", strings["nameRules"]); return false; }
            if (!ValidName(name)) { ShowError("invalidName", strings["nameRules"]); return false; }
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TheSims3Online");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "launcher-name.txt"), name);
            }
            catch (IOException) { }
            return true;
        }

        private static bool ValidInvitation(string value)
        {
            if (value.Length > 260) return false;
            Match local = Regex.Match(value, @"\ATS3(LAN|VPN)-(\d{1,3}(?:\.\d{1,3}){3})-(\d{1,5})-(room_[a-f0-9]{16})\z");
            if (local.Success)
            {
                string[] parts = local.Groups[2].Value.Split('.');
                int[] octets = new int[4];
                for (int i = 0; i < 4; i++) if (!int.TryParse(parts[i], out octets[i]) || octets[i] > 255) return false;
                int port;
                if (!int.TryParse(local.Groups[3].Value, out port) || port < 1 || port > 65535) return false;
                bool privateAddress = octets[0] == 10 || octets[0] == 192 && octets[1] == 168 ||
                    octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31;
                bool virtualAddress = privateAddress || octets[0] == 25 || octets[0] == 26 ||
                    octets[0] == 100 && octets[1] >= 64 && octets[1] <= 127;
                return local.Groups[1].Value == "LAN" ? privateAddress : virtualAddress;
            }
            Match match = Regex.Match(value, @"\ATS3-([A-Za-z0-9_-]{4,128})\.([a-f0-9]{64})\.([A-Za-z0-9_-]{1,64})\z");
            if (!match.Success) return false;
            string encoded = match.Groups[1].Value.Replace('-', '+').Replace('_', '/');
            try
            {
                byte[] bytes = Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='));
                string host = Encoding.UTF8.GetString(bytes);
                string canonical = Convert.ToBase64String(Encoding.UTF8.GetBytes(host)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                return canonical == match.Groups[1].Value &&
                    Regex.IsMatch(host, @"\A[a-z0-9.-]{1,253}\z") &&
                    host.EndsWith(".app.lhr.life", StringComparison.Ordinal);
            }
            catch (FormatException) { return false; }
        }

        private static bool ValidVirtualIp(string value)
        {
            string[] parts = value.Split('.');
            if (parts.Length != 4) return false;
            int[] octets = new int[4];
            for (int i = 0; i < 4; i++)
                if (!Regex.IsMatch(parts[i], @"\A(0|[1-9][0-9]{0,2})\z") ||
                    !int.TryParse(parts[i], out octets[i]) || octets[i] > 255) return false;
            return octets[0] == 10 || octets[0] == 192 && octets[1] == 168 ||
                octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31 ||
                octets[0] == 25 || octets[0] == 26 ||
                octets[0] == 100 && octets[1] >= 64 && octets[1] <= 127;
        }

        private void StartWorkflow()
        {
            if (setupProcess != null || sessionProcess != null) return;
            bool requiresInternet = !testMode && (publicRoomId.Length > 0 || mode == "host" && hostNetwork == "internet" ||
                mode == "join" && !link.StartsWith("TS3LAN-", StringComparison.Ordinal) &&
                !link.StartsWith("TS3VPN-", StringComparison.Ordinal));
            if (gameStatus != "ready" || requiresInternet && internetStatus != "online") return;
            if (!SaveName()) return;
            if (!testMode && mode == "host" && hostNetwork == "virtual" && !ValidVirtualIp(virtualIp))
            { ShowError("invalidVirtualIp", ""); return; }
            busy = true; ready = false; running = false; invite = invitePreview = ""; errorTitle = errorDetail = "";
            status = "preparing";
            SendState();
            if (setupNeeded || !File.Exists(Path.Combine(root, "multiplayer.config.json")) ||
                !File.Exists(Path.Combine(root, "artifacts", "server-compatibility.json"))) RunSetup(gamePath);
            else StartSession();
        }

        private void RunSetup(string gamePath)
        {
            string script = Path.Combine(root, "tools", "setup-multiplayer.js");
            string args = Quote(script) + (gamePath == null ? "" : " --game " + Quote(gamePath));
            lastError = "";
            setupProcess = RunNode(args, null, delegate(int exit)
            {
                setupProcess = null;
                if (exit == 0) { setupNeeded = false; StartSession(); return; }
                if (lastError.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    using (OpenFileDialog dialog = new OpenFileDialog())
                    {
                        dialog.Title = strings["chooseGame"]; dialog.Filter = "The Sims 3|TS3W.exe;TS3.exe";
                        if (dialog.ShowDialog(this) == DialogResult.OK) { RunSetup(dialog.FileName); return; }
                    }
                }
                busy = false;
                ShowError("setupFailed", lastError);
            });
            if (setupProcess == null) busy = false;
            SendState();
        }

        private void StartSession()
        {
            gameStages.Clear();
            ready = false; running = false; publicVisible = false; gameStartRequested = false; stopRequested = false;
            endGameTimer.Stop(); gameClosing = false; gamePids.Clear(); gameStartTimes.Clear();
            closeWhenStopped = false; lastError = "";
            status = testMode ? "startingTest" : mode == "host" ? "hosting" : "joining";
            SendState();
            string script = Path.Combine(root, "tools", testMode ? "test-two-games-local-isolated.js" : "direct-link-session.js");
            string args = testMode ? Quote(script) + " --launcher" : mode == "host" ? Quote(script) + " host --play --launcher" +
                (hostNetwork == "lan" ? " --lan" : hostNetwork == "virtual" ? " --virtual --virtual-ip " + virtualIp : "") :
                publicRoomId.Length > 0 ? Quote(script) + " public " + publicRoomId + " --play --launcher" :
                Quote(script) + " join --stdin --play --launcher";
            sessionProcess = RunNode(args, HandleOutput, delegate(int exit)
            {
                bool wasTest = testMode;
                sessionProcess = null; busy = false; running = false; publicVisible = false;
                endGameTimer.Stop(); gameClosing = false; gamePids.Clear(); gameStartTimes.Clear();
                publicRoomId = ""; testMode = false;
                if (stopRequested) { ready = false; invite = invitePreview = ""; status = ""; }
                else if (exit == 0 && (ready || wasTest)) { ready = false; invite = invitePreview = ""; status = wasTest ? "testEnded" : "ended"; }
                else { ready = false; invite = invitePreview = ""; ShowError("failed", lastError); }
                SendState();
                if (closeWhenStopped) { closeWhenStopped = false; Close(); }
            });
            if (sessionProcess == null) { busy = false; SendState(); }
            else if (mode == "join" && publicRoomId.Length == 0)
            {
                try { sessionProcess.StandardInput.WriteLine(link); sessionProcess.StandardInput.Flush(); }
                catch (Exception error) { ShowError("failed", error.Message); }
            }
        }

        private void HandleOutput(string line)
        {
            Match progress = Regex.Match(line, @"\ATS3_LAUNCHER_STAGE\t([0-9]+)\t([1-5])\z");
            if (progress.Success)
            {
                int pid;
                if (int.TryParse(progress.Groups[1].Value, out pid) && gamePids.Contains(pid))
                {
                    gameStages[pid] = int.Parse(progress.Groups[2].Value);
                    SendState();
                }
                return;
            }
            if (line.StartsWith("TS3_LAUNCHER_READY\t", StringComparison.Ordinal))
            {
                ready = true; busy = false;
                invite = line.Substring("TS3_LAUNCHER_READY\t".Length);
                invitePreview = invite.StartsWith("TS3LAN-", StringComparison.Ordinal) ||
                    invite.StartsWith("TS3VPN-", StringComparison.Ordinal) ? invite :
                    "TS3-••••••••••••-" + invite.Substring(Math.Max(0, invite.Length - 6));
                status = "";
                SendState();
            }
            else if (line == "TS3_LAUNCHER_CONNECTED")
            {
                ready = true;
                status = "opening";
                SendState();
            }
            else if (line.StartsWith("TS3_LAUNCHER_PUBLIC_REGISTERED\t", StringComparison.Ordinal))
            {
                publicVisible = true; busy = false; status = "visible"; StartDirectoryCheck(); SendState();
            }
            else if (line == "TS3_LAUNCHER_PUBLIC_HIDDEN")
            {
                publicVisible = false; busy = false; status = "hiddenRoom"; StartDirectoryCheck(); SendState();
            }
            else if (line.StartsWith("TS3_LAUNCHER_PUBLIC_FAILED\t", StringComparison.Ordinal))
            {
                publicVisible = false; busy = false;
                ShowError("publishFailed", line.Substring("TS3_LAUNCHER_PUBLIC_FAILED\t".Length));
            }
            else if (testMode && line.StartsWith("TS3_LAUNCHER_GAME_STARTED\t", StringComparison.Ordinal))
            {
                int parsedPid;
                if (int.TryParse(line.Substring("TS3_LAUNCHER_GAME_STARTED\t".Length), out parsedPid))
                    MarkGameStarted(parsedPid);
            }
            else if (line.IndexOf("TS3 iniciado:", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Match gameStart = Regex.Match(line, @"\ATS3 iniciado: PID ([0-9]+)\.\z");
                int parsedPid;
                if (!gameStart.Success || !int.TryParse(gameStart.Groups[1].Value, out parsedPid)) return;
                MarkGameStarted(parsedPid);
            }
        }

        private void MarkGameStarted(int pid)
        {
            if (pid <= 0 || gamePids.Contains(pid)) return;
            try
            {
                using (Process game = Process.GetProcessById(pid))
                {
                    if (game.HasExited || !game.ProcessName.Equals("TS3W", StringComparison.OrdinalIgnoreCase)) return;
                    gameStartTimes[pid] = game.StartTime;
                }
            }
            catch (Exception) { return; }
            gamePids.Add(pid);
            running = true; busy = true;
            status = testMode ? "activeTest" : mode == "host" ? "activeHost" : "activeJoin";
            SendState();
        }

        private void EndGame()
        {
            if (!running || gameClosing || gamePids.Count == 0 || sessionProcess == null) return;
            if (testMode)
            {
                try { sessionProcess.StandardInput.WriteLine("STOP_TEST"); sessionProcess.StandardInput.Flush(); }
                catch (IOException) { }
            }
            gameClosing = true;
            SendState();
            foreach (int pid in gamePids)
            {
                using (Process game = TrackedGame(pid))
                {
                    if (game == null) continue;
                    try { game.CloseMainWindow(); }
                    catch (InvalidOperationException) { }
                }
            }
            endGameTimer.Start();
        }

        private Process TrackedGame(int pid)
        {
            DateTime started;
            if (!gameStartTimes.TryGetValue(pid, out started)) return null;
            try
            {
                Process game = Process.GetProcessById(pid);
                if (game.HasExited || !game.ProcessName.Equals("TS3W", StringComparison.OrdinalIgnoreCase) ||
                    game.StartTime != started) { game.Dispose(); return null; }
                return game;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (System.ComponentModel.Win32Exception) { return null; }
        }

        private void FinishEndGame()
        {
            endGameTimer.Stop();
            string failure = "";
            foreach (int pid in gamePids)
            {
                using (Process game = TrackedGame(pid))
                {
                    if (game == null) continue;
                    try
                    {
                        game.Kill();
                        if (!game.WaitForExit(1000)) failure = "The Sims 3 did not exit after termination.";
                    }
                    catch (InvalidOperationException) { }
                    catch (Exception error) { failure = error.Message; }
                }
            }
            if (failure.Length > 0)
            {
                gameClosing = false;
                ShowError("closeGameFailed", failure);
            }
        }

        private void StartHostGame()
        {
            if (mode != "host" || !ready || sessionProcess == null || gameStartRequested) return;
            gameStartRequested = true; busy = true; status = "opening";
            SendState();
            try { sessionProcess.StandardInput.WriteLine("START"); sessionProcess.StandardInput.Flush(); }
            catch (Exception error) { ShowError("failed", error.Message); }
        }

        private void StopHostedRoom()
        {
            if (mode != "host" || sessionProcess == null || gameStartRequested || stopRequested) return;
            stopRequested = true; busy = true; status = "closing";
            SendState();
            try { sessionProcess.StandardInput.WriteLine("STOP"); sessionProcess.StandardInput.Flush(); }
            catch (Exception) { }
        }

        private Process RunNode(string arguments, Action<string> onOutput, Action<int> onExit)
        {
            Process process = new Process();
            string bundledNode = Path.Combine(root, "runtime", "node.exe");
            process.StartInfo.FileName = File.Exists(bundledNode) ? bundledNode : "node.exe";
            process.StartInfo.Arguments = arguments;
            process.StartInfo.WorkingDirectory = root;
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.RedirectStandardInput = true;
            process.StartInfo.EnvironmentVariables["TS3_MP_PLAYER_NAME"] = name;
            process.StartInfo.EnvironmentVariables["TS3_LAUNCHER_LANGUAGE"] = language;
            process.StartInfo.EnvironmentVariables["TS3_GAME_LOCALE"] = gameLocales.Contains(gameLocale) ? gameLocale : "";
            process.StartInfo.EnvironmentVariables["TS3_LOCAL_TEST_PLAYER_1"] = String.Format(strings["testPlayer"], 1);
            process.StartInfo.EnvironmentVariables["TS3_LOCAL_TEST_PLAYER_2"] = String.Format(strings["testPlayer"], 2);
            process.StartInfo.EnvironmentVariables["TS3_LAUNCHER_PROGRESS"] = "1";
            if (directoryUrl.Length > 0) process.StartInfo.EnvironmentVariables["TS3_PUBLIC_DIRECTORY_URL"] = directoryUrl;
            process.StartInfo.EnvironmentVariables["TS3_PUBLIC_ROOM_LANGUAGE"] = language;
            process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data != null && onOutput != null) Ui(delegate { onOutput(e.Data); });
            };
            process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data != null) Ui(delegate
                {
                    lastError += e.Data + Environment.NewLine;
                    if (lastError.Length > 2000) lastError = lastError.Substring(lastError.Length - 2000);
                });
            };
            process.EnableRaisingEvents = true;
            process.Exited += delegate
            {
                process.WaitForExit();
                int code = process.ExitCode;
                Ui(delegate { onExit(code); process.Dispose(); });
            };
            try
            {
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                return process;
            }
            catch (Exception error)
            {
                process.Dispose();
                ShowError("nodeMissing", error.Message);
                return null;
            }
        }

        private void Ui(Action action)
        {
            if (!IsDisposed && IsHandleCreated) BeginInvoke(action);
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\\", "/").Replace("\"", "\\\"") + "\"";
        }

        private void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (sessionProcess != null && mode == "host" && !testMode && !gameStartRequested)
            {
                e.Cancel = true;
                closeWhenStopped = true;
                StopHostedRoom();
                return;
            }
            if (setupProcess != null || sessionProcess != null)
            {
                e.Cancel = true;
                ShowError(setupProcess != null ? "waitSetup" : "closeGame", "");
            }
        }
    }
}
