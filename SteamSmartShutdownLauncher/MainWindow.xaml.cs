using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using DiscordRPC;
using Microsoft.Web.WebView2.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SteamSmartShutdownLauncher
{
    public partial class MainWindow : Window
    {
        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, int Msg, int wParam, int lParam);

        private const int WM_NCLBUTTONDOWN = 0xA1;
        private const int HT_CAPTION = 0x2;

        private const string DEFAULT_DISCORD_APP_ID = "1441992353979170936";
        private string _activeDiscordAppId = DEFAULT_DISCORD_APP_ID;
        private DiscordRpcClient _rpcClient;
        private bool _rpcConnected = false;
        private string _rpcUser = "";
        private string _lastActivityKey = "";
        private Timestamps _currentTimestamps = Timestamps.Now;
        private static readonly HttpClient _httpClient = new HttpClient();

        private readonly SteamDownloadMonitor _monitor;
        private readonly EmbeddedWebServer _webServer;
        private bool _webViewReady = false;

        public MainWindow()
        {
            InitializeComponent();
            _monitor = new SteamDownloadMonitor();
            _webServer = new EmbeddedWebServer(_monitor);

            _monitor.OnStateChanged += OnMonitorStateChanged;

            Loaded += MainWindow_Loaded;
            Closed += MainWindow_Closed;
            MouseDown += (s, e) =>
            {
                if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed)
                {
                    try { DragMove(); } catch { }
                }
            };
        }

        private void OnMonitorStateChanged(LiveDownloadState state)
        {
            if (!_webViewReady || webView?.CoreWebView2 == null) return;
            try
            {
                string json = JsonConvert.SerializeObject(new { pushType = "live-download-state", state });
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (_webViewReady && webView?.CoreWebView2 != null)
                        {
                            webView.CoreWebView2.PostWebMessageAsJson(json);
                        }
                    }
                    catch { }
                }));
            }
            catch { }
        }

        private void InitDiscordRpc(string clientId = null)
        {
            try
            {
                string targetId = string.IsNullOrWhiteSpace(clientId) ? DEFAULT_DISCORD_APP_ID : clientId.Trim();
                if (_rpcClient != null)
                {
                    try
                    {
                        _rpcClient.ClearPresence();
                        _rpcClient.Dispose();
                    }
                    catch { }
                    _rpcClient = null;
                }

                _rpcConnected = false;
                _rpcUser = "";
                _activeDiscordAppId = targetId;

                _rpcClient = new DiscordRpcClient(targetId);
                _rpcClient.OnReady += (sender, e) =>
                {
                    _rpcConnected = true;
                    _rpcUser = e.User?.Username ?? "Discord";
                };
                _rpcClient.OnConnectionFailed += (sender, e) => _rpcConnected = false;
                _rpcClient.OnClose += (sender, e) => _rpcConnected = false;
                _rpcClient.OnError += (sender, e) => Debug.WriteLine("Discord RPC Error: " + e.Message);

                _rpcClient.Initialize();
                _rpcClient.SetPresence(new RichPresence()
                {
                    Details = "SteamDownloadManager (S-D-M)",
                    State = "Library",
                    Timestamps = _currentTimestamps,
                    Assets = new Assets()
                    {
                        LargeImageKey = "https://wsrv.nl/?url=shared.steamstatic.com/store_item_assets/steam/apps/730/library_600x900.jpg&w=512&h=512&fit=cover",
                        LargeImageText = "SteamDownloadManager (S-D-M)"
                    }
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Discord RPC Init Failed: " + ex.Message);
            }
        }

        private void MainWindow_Closed(object sender, EventArgs e)
        {
            _webViewReady = false;
            try { _webServer?.Dispose(); } catch { }
            try { _monitor?.Dispose(); } catch { }
            try
            {
                if (_rpcClient != null)
                {
                    _rpcClient.ClearPresence();
                    _rpcClient.Dispose();
                    _rpcClient = null;
                }
            }
            catch { }
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            _monitor.Start();
            InitDiscordRpc();

            try
            {
                string userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SteamDownloadManager_WebView2"
                );
                var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
                await webView.EnsureCoreWebView2Async(env);

                webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                webView.CoreWebView2.Settings.AreDevToolsEnabled = true;

                webView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;

                // Serve all UI files directly from embedded assembly resources via virtual host https://sdm.app/
                webView.CoreWebView2.AddWebResourceRequestedFilter("https://sdm.app/*", CoreWebView2WebResourceContext.All);
                webView.CoreWebView2.WebResourceRequested += CoreWebView2_WebResourceRequested;

                _webViewReady = true;
                webView.CoreWebView2.Navigate("https://sdm.app/index.html");
            }
            catch (Exception ex)
            {
                MessageBox.Show("WebView2 başlatılamadı: " + ex.Message, "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CoreWebView2_WebResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            try
            {
                var uri = new Uri(e.Request.Uri);
                string fileName = uri.AbsolutePath.TrimStart('/');
                if (string.IsNullOrEmpty(fileName)) fileName = "index.html";

                var asm = Assembly.GetExecutingAssembly();
                var stream = asm.GetManifestResourceStream(fileName);
                if (stream == null)
                {
                    string match = asm.GetManifestResourceNames()
                        .FirstOrDefault(n => n.EndsWith("." + fileName, StringComparison.OrdinalIgnoreCase));
                    if (match != null) stream = asm.GetManifestResourceStream(match);
                }

                if (stream != null)
                {
                    string mime = GetMimeType(fileName);
                    e.Response = webView.CoreWebView2.Environment.CreateWebResourceResponse(
                        stream, 200, "OK", $"Content-Type: {mime}\r\nCache-Control: no-cache");
                }
            }
            catch { }
        }

        private static string GetMimeType(string fileName)
        {
            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            switch (ext)
            {
                case ".html": return "text/html; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".js": return "application/javascript; charset=utf-8";
                case ".png": return "image/png";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".svg": return "image/svg+xml";
                case ".json": return "application/json; charset=utf-8";
                default: return "application/octet-stream";
            }
        }

        private async void CoreWebView2_WebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                string rawJson = e.WebMessageAsJson;
                var obj = JObject.Parse(rawJson);
                string type = obj["type"]?.ToString();
                string reqId = obj["reqId"]?.ToString();

                object result = null;

                if (type == "window-minimize")
                {
                    Dispatcher.Invoke(() => WindowState = WindowState.Minimized);
                    return;
                }
                else if (type == "window-maximize")
                {
                    Dispatcher.Invoke(() =>
                    {
                        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                    });
                    return;
                }
                else if (type == "window-close")
                {
                    Dispatcher.Invoke(Close);
                    return;
                }
                else if (type == "window-drag")
                {
                    Dispatcher.Invoke(() =>
                    {
                        try
                        {
                            ReleaseCapture();
                            var helper = new WindowInteropHelper(this);
                            SendMessage(helper.Handle, WM_NCLBUTTONDOWN, HT_CAPTION, 0);
                        }
                        catch { }
                    });
                    return;
                }
                else if (type == "get-steam-info")
                {
                    result = await Task.Run(() => SteamService.GetSteamProcessAndAccountInfo());
                }
                else if (type == "get-all-games")
                {
                    result = await Task.Run(() =>
                    {
                        var info = SteamService.GetSteamProcessAndAccountInfo();
                        return SteamService.GetAllSteamGames(info.SteamPath);
                    });
                }
                else if (type == "get-live-state")
                {
                    result = await Task.Run(() => _monitor.GetLiveState());
                }
                else if (type == "monitor-start")
                {
                    string appId = obj["appId"]?.ToString();
                    string gameName = obj["gameName"]?.ToString();
                    string manifestPath = obj["manifestPath"]?.ToString();
                    result = await Task.Run(() => _monitor.StartTracking(appId, gameName, manifestPath));
                }
                else if (type == "monitor-stop")
                {
                    string reason = obj["reason"]?.ToString();
                    _monitor.StopTracking(reason);
                    result = true;
                }
                else if (type == "monitor-config")
                {
                    bool autoDetect = obj["autoDetect"]?.ToObject<bool>() ?? true;
                    string postAction = obj["postAction"]?.ToString();
                    string webhookUrl = obj["webhookUrl"]?.ToString();
                    _monitor.Configure(autoDetect, postAction, webhookUrl);
                    result = true;
                }
                else if (type == "detect-active-download")
                {
                    result = await Task.Run(() =>
                    {
                        var info = SteamService.GetSteamProcessAndAccountInfo();
                        return SteamService.DetectActiveDownload(info.SteamPath);
                    });
                }
                else if (type == "get-disk-info")
                {
                    result = await Task.Run(() =>
                    {
                        var drives = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed);
                        return drives.Select(d => new
                        {
                            Name = d.Name.Replace(":\\", ""),
                            Used = d.TotalSize - d.AvailableFreeSpace,
                            Free = d.AvailableFreeSpace
                        }).ToList();
                    });
                }
                else if (type == "power-shutdown")
                {
                    int sec = obj["seconds"]?.ToObject<int>() ?? 60;
                    _monitor.TriggerShutdown(sec);
                    result = true;
                }
                else if (type == "power-sleep")
                {
                    _monitor.TriggerSleep(60);
                    result = true;
                }
                else if (type == "power-cancel")
                {
                    _monitor.CancelPowerAction();
                    result = true;
                }
                else if (type == "launch-game")
                {
                    string appId = obj["appId"]?.ToString();
                    _monitor.LaunchGame(appId);
                    result = true;
                }
                else if (type == "web-server-start")
                {
                    int port = obj["port"]?.ToObject<int>() ?? 8080;
                    if (port < 1024 || port > 65535) port = 8080;
                    bool ok = _webServer.Start(port);
                    result = new
                    {
                        running = _webServer.IsRunning,
                        ok,
                        port = _webServer.Port,
                        lanUrl = _webServer.LanUrl,
                        localUrl = _webServer.LocalUrl
                    };
                }
                else if (type == "web-server-stop")
                {
                    _webServer.Stop();
                    result = new { running = false, port = _webServer.Port, lanUrl = _webServer.LanUrl, localUrl = _webServer.LocalUrl };
                }
                else if (type == "web-server-status")
                {
                    result = new
                    {
                        running = _webServer.IsRunning,
                        port = _webServer.Port,
                        lanUrl = _webServer.LanUrl,
                        localUrl = _webServer.LocalUrl
                    };
                }
                else if (type == "update-discord-rpc")
                {
                    bool enabled = obj["enabled"]?.ToObject<bool>() ?? true;
                    string customClientId = obj["clientId"]?.ToString()?.Trim();
                    string targetClientId = string.IsNullOrWhiteSpace(customClientId) ? DEFAULT_DISCORD_APP_ID : customClientId;
                    string details = obj["details"]?.ToString() ?? "SteamDownloadManager (S-D-M)";
                    string state = obj["state"]?.ToString() ?? "";
                    string largeImageUrl = obj["largeImageUrl"]?.ToString() ?? "";
                    string largeImageText = obj["largeImageText"]?.ToString() ?? "SteamDownloadManager (S-D-M)";
                    string activityKey = obj["activityKey"]?.ToString() ?? "";

                    try
                    {
                        if (enabled && (_rpcClient == null || _activeDiscordAppId != targetClientId))
                        {
                            InitDiscordRpc(targetClientId);
                        }

                        if (_rpcClient != null && _rpcClient.IsInitialized)
                        {
                            if (!enabled)
                            {
                                _rpcClient.ClearPresence();
                            }
                            else
                            {
                                if (activityKey != _lastActivityKey)
                                {
                                    _lastActivityKey = activityKey;
                                    _currentTimestamps = Timestamps.Now;
                                }

                                if (details.Length > 125) details = details.Substring(0, 122) + "...";
                                if (state.Length > 125) state = state.Substring(0, 122) + "...";
                                if (largeImageText.Length > 125) largeImageText = largeImageText.Substring(0, 122) + "...";

                                _rpcClient.SetPresence(new RichPresence()
                                {
                                    Details = details,
                                    State = state,
                                    Timestamps = _currentTimestamps,
                                    Assets = new Assets()
                                    {
                                        LargeImageKey = string.IsNullOrWhiteSpace(largeImageUrl)
                                            ? "https://wsrv.nl/?url=shared.steamstatic.com/store_item_assets/steam/apps/730/library_600x900.jpg&w=512&h=512&fit=cover"
                                            : largeImageUrl,
                                        LargeImageText = largeImageText
                                    }
                                });
                            }
                        }
                    }
                    catch (Exception rpcEx)
                    {
                        Debug.WriteLine("RPC Update Error: " + rpcEx.Message);
                    }

                    result = new { connected = _rpcConnected, user = _rpcUser };
                }
                else if (type == "get-rpc-status")
                {
                    result = new { connected = _rpcConnected, user = _rpcUser };
                }
                else if (type == "send-webhook")
                {
                    string webhookUrl = obj["url"]?.ToString();
                    string content = obj["content"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(webhookUrl) && webhookUrl.StartsWith("https://discord.com/api/webhooks/"))
                    {
                        try
                        {
                            var payload = JsonConvert.SerializeObject(new { content });
                            var httpContent = new StringContent(payload, Encoding.UTF8, "application/json");
                            var resp = await _httpClient.PostAsync(webhookUrl, httpContent);
                            result = resp.IsSuccessStatusCode;
                        }
                        catch { result = false; }
                    }
                    else
                    {
                        result = false;
                    }
                }

                if (!string.IsNullOrEmpty(reqId))
                {
                    var response = new { reqId, result };
                    string responseJson = JsonConvert.SerializeObject(response);
                    webView.CoreWebView2.PostWebMessageAsJson(responseJson);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("WebMessage Error: " + ex.Message);
            }
        }
    }
}
