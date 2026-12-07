using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace SteamSmartShutdownLauncher
{
    public class LiveDownloadState
    {
        public bool SteamRunning { get; set; }
        public int SteamPid { get; set; }
        public string PersonaName { get; set; } = "";

        public bool HasActiveDownload { get; set; }
        public bool IsTracking { get; set; }
        public string AppId { get; set; } = "";
        public string GameName { get; set; } = "";
        public string ManifestPath { get; set; } = "";
        public string DownloadState { get; set; } = "Idle"; // Idle | Downloading | Staging | Paused | Completed

        public long DoneBytes { get; set; }
        public long TotalBytes { get; set; }
        public double Percent { get; set; }
        public double SpeedMb { get; set; }
        public double PeakSpeedMb { get; set; }
        public string EtaText { get; set; } = "--:--:--";

        public string PostAction { get; set; } = "shutdown"; // shutdown | sleep | launch | notify
        public bool PowerCountdownActive { get; set; }
        public int PowerCountdownSeconds { get; set; }
        public string PowerCountdownLabel { get; set; } = "";

        public List<string> RecentLogs { get; set; } = new List<string>();
        public long TimestampMs { get; set; }
    }

    public class SteamDownloadMonitor : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessIoCounters(IntPtr ProcessHandle, out IO_COUNTERS IoCounters);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("PowrProf.dll", CharSet = CharSet.Auto, ExactSpelling = true)]
        private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private static readonly HttpClient _http = new HttpClient();

        private readonly object _lock = new object();
        private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();
        private Timer _tickTimer;
        private bool _disposed;

        private string _steamPath = "";
        private string _contentLogPath = "";
        private long _contentLogOffset = 0;

        // Live detected state from content_log + manifest + IO
        private string _detectedAppId = "";
        private string _detectedGameName = "";
        private string _detectedManifestPath = "";
        private string _liveState = "Idle"; // Idle | Downloading | Staging | Paused | Completed
        private double _logRateMb = 0;
        private DateTime _logRateTime = DateTime.MinValue;

        // Tracking state
        private bool _isTracking = false;
        private string _trackingAppId = "";
        private string _trackingGameName = "";
        private string _trackingManifestPath = "";
        private string _postAction = "shutdown";
        private string _webhookUrl = "";
        private bool _autoDetectEnabled = true;

        // Byte & speed tracking
        private long _manifestDoneBytes = 0;
        private long _manifestTotalBytes = 0;
        private long _estimatedDoneBytes = 0;
        private ulong _lastSteamWriteBytes = 0;
        private DateTime _lastTickTime = DateTime.UtcNow;
        private readonly Queue<double> _speedWindow = new Queue<double>();
        private double _currentSpeedMb = 0;
        private double _peakSpeedMb = 0;
        private string _etaText = "--:--:--";
        private int _completionTicks = 0;

        // Countdown state
        private bool _powerCountdownActive = false;
        private int _powerCountdownSeconds = 0;
        private string _powerCountdownLabel = "";
        private Action _powerCountdownOnEnd = null;

        private readonly LinkedList<string> _logs = new LinkedList<string>();

        public event Action<LiveDownloadState> OnStateChanged;

        public void Start()
        {
            RefreshSteamPathsAndWatchers();
            _tickTimer = new Timer(OnTick, null, 200, 1000);
        }

        public void Configure(bool autoDetect, string postAction, string webhookUrl)
        {
            lock (_lock)
            {
                _autoDetectEnabled = autoDetect;
                if (!string.IsNullOrWhiteSpace(postAction)) _postAction = postAction;
                if (webhookUrl != null) _webhookUrl = webhookUrl.Trim();
            }
        }

        public void SetPostAction(string action)
        {
            if (string.IsNullOrWhiteSpace(action)) return;
            lock (_lock)
            {
                _postAction = action;
            }
            EmitState();
        }

        public bool StartTracking(string appId, string gameName = null, string manifestPath = null)
        {
            if (string.IsNullOrWhiteSpace(appId)) return false;

            string resolvedManifest = manifestPath;
            string resolvedName = gameName;

            if (string.IsNullOrWhiteSpace(resolvedManifest) || !File.Exists(resolvedManifest))
            {
                var info = SteamService.GetSteamProcessAndAccountInfo();
                var folders = SteamService.GetAllLibraryFolders(info.SteamPath);
                foreach (var folder in folders)
                {
                    string candidate = Path.Combine(folder, $"appmanifest_{appId}.acf");
                    if (File.Exists(candidate))
                    {
                        resolvedManifest = candidate;
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(resolvedManifest) || !File.Exists(resolvedManifest))
                return false;

            if (string.IsNullOrWhiteSpace(resolvedName))
            {
                string text = SteamService.SafeReadFile(resolvedManifest);
                resolvedName = SteamService.ReadField(text, "name");
                if (string.IsNullOrWhiteSpace(resolvedName)) resolvedName = $"AppID {appId}";
            }

            lock (_lock)
            {
                _isTracking = true;
                _trackingAppId = appId;
                _trackingGameName = resolvedName;
                _trackingManifestPath = resolvedManifest;
                _completionTicks = 0;
                _peakSpeedMb = 0;
                _speedWindow.Clear();
                _lastSteamWriteBytes = ReadSteamWriteBytes();
                _lastTickTime = DateTime.UtcNow;
                ReadManifestLocked(resolvedManifest, resetEstimate: true);
                AddLogLocked($"Takip başladı: {resolvedName} (AppID: {appId})");
            }

            EmitState();
            return true;
        }

        public void StopTracking(string reason = null)
        {
            lock (_lock)
            {
                if (!_isTracking) return;
                _isTracking = false;
                _currentSpeedMb = 0;
                _etaText = "--:--:--";
                _speedWindow.Clear();
                if (!string.IsNullOrWhiteSpace(reason))
                    AddLogLocked(reason);
            }
            EmitState();
        }

        public void TriggerShutdown(int seconds = 60)
        {
            try
            {
                Process.Start(new ProcessStartInfo("shutdown", $"/s /t {seconds}") { CreateNoWindow = true, UseShellExecute = false });
            }
            catch { }

            lock (_lock)
            {
                _powerCountdownActive = true;
                _powerCountdownSeconds = seconds;
                _powerCountdownLabel = "Shutdown";
                _powerCountdownOnEnd = null;
                AddLogLocked($"Bilgisayar {seconds} sn içinde kapatılacak.");
            }
            EmitState();
        }

        public void TriggerSleep(int seconds = 60)
        {
            lock (_lock)
            {
                _powerCountdownActive = true;
                _powerCountdownSeconds = seconds;
                _powerCountdownLabel = "Sleep";
                _powerCountdownOnEnd = () =>
                {
                    try { SetSuspendState(false, true, true); } catch { }
                };
                AddLogLocked($"Uyku modu {seconds} sn içinde başlayacak.");
            }
            EmitState();
        }

        public void CancelPowerAction()
        {
            try
            {
                Process.Start(new ProcessStartInfo("shutdown", "/a") { CreateNoWindow = true, UseShellExecute = false });
            }
            catch { }

            lock (_lock)
            {
                if (!_powerCountdownActive) return;
                _powerCountdownActive = false;
                _powerCountdownSeconds = 0;
                _powerCountdownLabel = "";
                _powerCountdownOnEnd = null;
                AddLogLocked("Kapanma / uyku iptal edildi.");
            }
            EmitState();
        }

        public void LaunchGame(string appId)
        {
            if (string.IsNullOrWhiteSpace(appId)) return;
            try
            {
                Process.Start(new ProcessStartInfo($"steam://run/{appId}") { UseShellExecute = true });
            }
            catch { }
        }

        public LiveDownloadState GetLiveState()
        {
            var steamInfo = SteamService.GetSteamProcessAndAccountInfo();
            lock (_lock)
            {
                string activeId = _isTracking ? _trackingAppId : _detectedAppId;
                string activeName = _isTracking ? _trackingGameName : _detectedGameName;
                string activeManifest = _isTracking ? _trackingManifestPath : _detectedManifestPath;

                long done = Math.Max(_manifestDoneBytes, _estimatedDoneBytes);
                if (_manifestTotalBytes > 0 && done > _manifestTotalBytes) done = _manifestTotalBytes;
                double pct = _manifestTotalBytes > 0
                    ? Math.Min(100.0, Math.Max(0.0, (done / (double)_manifestTotalBytes) * 100.0))
                    : 0.0;

                return new LiveDownloadState
                {
                    SteamRunning = steamInfo.IsRunning,
                    SteamPid = steamInfo.ProcessId,
                    PersonaName = steamInfo.PersonaName,
                    HasActiveDownload = !string.IsNullOrEmpty(_detectedAppId),
                    IsTracking = _isTracking,
                    AppId = activeId ?? "",
                    GameName = activeName ?? "",
                    ManifestPath = activeManifest ?? "",
                    DownloadState = _liveState,
                    DoneBytes = done,
                    TotalBytes = _manifestTotalBytes,
                    Percent = Math.Round(pct, 1),
                    SpeedMb = Math.Round(_currentSpeedMb, 2),
                    PeakSpeedMb = Math.Round(_peakSpeedMb, 2),
                    EtaText = _etaText,
                    PostAction = _postAction,
                    PowerCountdownActive = _powerCountdownActive,
                    PowerCountdownSeconds = _powerCountdownSeconds,
                    PowerCountdownLabel = _powerCountdownLabel,
                    RecentLogs = _logs.ToList(),
                    TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
            }
        }

        private void RefreshSteamPathsAndWatchers()
        {
            try
            {
                var info = SteamService.GetSteamProcessAndAccountInfo();
                if (string.IsNullOrWhiteSpace(info.SteamPath) || !Directory.Exists(info.SteamPath))
                    return;

                if (string.Equals(_steamPath, info.SteamPath, StringComparison.OrdinalIgnoreCase) && _watchers.Count > 0)
                    return;

                DisposeWatchers();
                _steamPath = info.SteamPath;
                _contentLogPath = Path.Combine(_steamPath, "logs", "content_log.txt");

                // Seed content_log offset near tail (last 16 KB) so we immediately catch ongoing downloads
                if (File.Exists(_contentLogPath))
                {
                    var fi = new FileInfo(_contentLogPath);
                    _contentLogOffset = Math.Max(0, fi.Length - 16384);
                    ParseContentLogDelta();

                    string logDir = Path.GetDirectoryName(_contentLogPath);
                    if (Directory.Exists(logDir))
                    {
                        var logWatcher = new FileSystemWatcher(logDir, "content_log.txt")
                        {
                            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size,
                            EnableRaisingEvents = true
                        };
                        logWatcher.Changed += (s, e) => OnFsEvent();
                        _watchers.Add(logWatcher);
                    }
                }

                // Watch every Steam library's steamapps & downloading folder
                var folders = SteamService.GetAllLibraryFolders(_steamPath);
                foreach (var folder in folders)
                {
                    if (Directory.Exists(folder))
                    {
                        var acfWatcher = new FileSystemWatcher(folder, "appmanifest_*.acf")
                        {
                            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                            EnableRaisingEvents = true
                        };
                        acfWatcher.Changed += (s, e) => OnFsEvent();
                        acfWatcher.Created += (s, e) => OnFsEvent();
                        _watchers.Add(acfWatcher);
                    }

                    string dlDir = Path.Combine(folder, "downloading");
                    if (Directory.Exists(dlDir))
                    {
                        var dlWatcher = new FileSystemWatcher(dlDir)
                        {
                            NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                            EnableRaisingEvents = true
                        };
                        dlWatcher.Created += (s, e) => OnFsEvent();
                        dlWatcher.Deleted += (s, e) => OnFsEvent();
                        _watchers.Add(dlWatcher);
                    }
                }
            }
            catch { }
        }

        private DateTime _lastFsTrigger = DateTime.MinValue;
        private void OnFsEvent()
        {
            if ((DateTime.UtcNow - _lastFsTrigger).TotalMilliseconds < 180) return;
            _lastFsTrigger = DateTime.UtcNow;
            Task.Run(() =>
            {
                ParseContentLogDelta();
                ScanActiveDownloadSnapshot();
                EmitState();
            });
        }

        private void OnTick(object state)
        {
            if (_disposed) return;

            try
            {
                RefreshSteamPathsAndWatchers();
                ParseContentLogDelta();
                ScanActiveDownloadSnapshot();

                DateTime now = DateTime.UtcNow;
                double dt = Math.Max(0.25, (now - _lastTickTime).TotalSeconds);
                _lastTickTime = now;

                ulong currentWriteBytes = ReadSteamWriteBytes();
                double ioSpeedMb = 0;
                ulong writeDelta = 0;

                if (_lastSteamWriteBytes > 0 && currentWriteBytes >= _lastSteamWriteBytes)
                {
                    writeDelta = currentWriteBytes - _lastSteamWriteBytes;
                    ioSpeedMb = (writeDelta / dt) / (1024.0 * 1024.0);
                }
                _lastSteamWriteBytes = currentWriteBytes;

                bool finishedNow = false;
                string finishedGameName = "";
                string finishedAppId = "";
                string finishedAction = "";
                string finishedWebhook = "";

                lock (_lock)
                {
                    // Update manifest bytes for either tracked app or detected app
                    string activeManifest = _isTracking ? _trackingManifestPath : _detectedManifestPath;
                    if (!string.IsNullOrEmpty(activeManifest) && File.Exists(activeManifest))
                    {
                        ReadManifestLocked(activeManifest, resetEstimate: false);
                    }

                    // Determine live speed & smooth byte interpolation
                    bool activelyTransferring = (_liveState == "Downloading" || _liveState == "Staging");
                    if (!activelyTransferring && _isTracking && ioSpeedMb > 0.25 && _manifestDoneBytes < _manifestTotalBytes)
                    {
                        activelyTransferring = true;
                        _liveState = "Downloading";
                    }

                    double instantSpeed = 0;
                    if (activelyTransferring)
                    {
                        if (ioSpeedMb > 0.05)
                        {
                            instantSpeed = ioSpeedMb;
                            if (_manifestTotalBytes > 0 && writeDelta > 0)
                            {
                                _estimatedDoneBytes = Math.Min(_manifestTotalBytes, _estimatedDoneBytes + (long)writeDelta);
                            }
                        }
                        else if ((now - _logRateTime).TotalSeconds < 15 && _logRateMb > 0.05)
                        {
                            instantSpeed = _logRateMb;
                        }
                    }

                    _speedWindow.Enqueue(instantSpeed);
                    while (_speedWindow.Count > 4) _speedWindow.Dequeue();
                    _currentSpeedMb = _speedWindow.Count > 0 ? _speedWindow.Average() : 0;

                    if (_currentSpeedMb > _peakSpeedMb) _peakSpeedMb = _currentSpeedMb;

                    long effectiveDone = Math.Max(_manifestDoneBytes, _estimatedDoneBytes);
                    if (_currentSpeedMb > 0.05 && _manifestTotalBytes > 0 && effectiveDone < _manifestTotalBytes)
                    {
                        double remSec = (_manifestTotalBytes - effectiveDone) / (_currentSpeedMb * 1024.0 * 1024.0);
                        int hrs = (int)(remSec / 3600);
                        int mins = (int)((remSec % 3600) / 60);
                        int secs = (int)(remSec % 60);
                        _etaText = $"{hrs:D2}:{mins:D2}:{secs:D2}";
                    }
                    else
                    {
                        _etaText = "--:--:--";
                    }

                    // Completion check when tracking
                    if (_isTracking && !string.IsNullOrEmpty(_trackingManifestPath) && File.Exists(_trackingManifestPath))
                    {
                        string text = SteamService.SafeReadFile(_trackingManifestPath);
                        long stateFlags = SteamService.ReadLongField(text, "StateFlags");
                        bool isDone = (stateFlags == 4) ||
                                      (_liveState == "Completed") ||
                                      (_manifestTotalBytes > 0 && _manifestDoneBytes >= _manifestTotalBytes);

                        if (isDone)
                        {
                            _completionTicks++;
                            if (_completionTicks >= 3)
                            {
                                _isTracking = false;
                                _liveState = "Completed";
                                _currentSpeedMb = 0;
                                _etaText = "--:--:--";
                                finishedNow = true;
                                finishedGameName = _trackingGameName;
                                finishedAppId = _trackingAppId;
                                finishedAction = _postAction;
                                finishedWebhook = _webhookUrl;
                                AddLogLocked($"İndirme bitti: {finishedGameName}");
                            }
                        }
                        else
                        {
                            _completionTicks = 0;
                        }
                    }

                    // Power countdown tick
                    if (_powerCountdownActive)
                    {
                        _powerCountdownSeconds--;
                        if (_powerCountdownSeconds <= 0)
                        {
                            _powerCountdownActive = false;
                            var cb = _powerCountdownOnEnd;
                            _powerCountdownOnEnd = null;
                            if (cb != null) Task.Run(cb);
                        }
                    }
                }

                if (finishedNow)
                {
                    ExecutePostDownloadAction(finishedGameName, finishedAppId, finishedAction, finishedWebhook);
                }

                EmitState();
            }
            catch { }
        }

        private void ExecutePostDownloadAction(string gameName, string appId, string action, string webhookUrl)
        {
            if (!string.IsNullOrWhiteSpace(webhookUrl) && webhookUrl.StartsWith("https://discord.com/api/webhooks/"))
            {
                Task.Run(async () =>
                {
                    try
                    {
                        var payload = JsonConvert.SerializeObject(new { content = $"**SteamDownloadManager (S-D-M)** — İndirme tamamlandı: {gameName}" });
                        await _http.PostAsync(webhookUrl, new StringContent(payload, Encoding.UTF8, "application/json"));
                    }
                    catch { }
                });
            }

            if (action == "shutdown") TriggerShutdown(60);
            else if (action == "sleep") TriggerSleep(60);
            else if (action == "launch") LaunchGame(appId);
        }

        private void ParseContentLogDelta()
        {
            if (string.IsNullOrEmpty(_contentLogPath) || !File.Exists(_contentLogPath)) return;

            try
            {
                using (var fs = new FileStream(_contentLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (fs.Length < _contentLogOffset) _contentLogOffset = 0;
                    if (fs.Length == _contentLogOffset) return;

                    fs.Seek(_contentLogOffset, SeekOrigin.Begin);
                    using (var sr = new StreamReader(fs, Encoding.UTF8, true, 4096, true))
                    {
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            ProcessContentLogLine(line);
                        }
                        _contentLogOffset = fs.Position;
                    }
                }
            }
            catch { }
        }

        private void ProcessContentLogLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;

            lock (_lock)
            {
                // Official Steam rate line: "Current download rate: 92.288 Mbps"
                var rateMatch = Regex.Match(line, @"Current download rate:\s*([\d.]+)\s*Mbps", RegexOptions.IgnoreCase);
                if (rateMatch.Success && double.TryParse(rateMatch.Groups[1].Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double mbps))
                {
                    _logRateMb = mbps / 8.0;
                    _logRateTime = DateTime.UtcNow;
                    return;
                }

                // Active download/staging change
                var updMatch = Regex.Match(line, @"AppID\s+(\d+)\s+App update changed\s*:\s*(.*)$", RegexOptions.IgnoreCase);
                if (updMatch.Success)
                {
                    string appId = updMatch.Groups[1].Value;
                    string states = updMatch.Groups[2].Value;

                    if (states.IndexOf("Downloading", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        states.IndexOf("Stopping", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        SetDetectedAppLocked(appId);
                        _liveState = "Downloading";
                    }
                    else if (states.IndexOf("Staging", StringComparison.OrdinalIgnoreCase) >= 0 &&
                             states.IndexOf("Stopping", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        SetDetectedAppLocked(appId);
                        _liveState = "Staging";
                    }
                    else if (states.Trim().Equals("None", StringComparison.OrdinalIgnoreCase))
                    {
                        if (_detectedAppId == appId || _trackingAppId == appId)
                        {
                            _liveState = "Paused";
                        }
                    }
                    return;
                }

                // Suspended / Paused
                var cancelMatch = Regex.Match(line, @"AppID\s+(\d+)\s+update canceled|AppID\s+(\d+).*Suspended", RegexOptions.IgnoreCase);
                if (cancelMatch.Success)
                {
                    string appId = !string.IsNullOrEmpty(cancelMatch.Groups[1].Value) ? cancelMatch.Groups[1].Value : cancelMatch.Groups[2].Value;
                    if (_detectedAppId == appId || _trackingAppId == appId)
                    {
                        _liveState = "Paused";
                        _logRateMb = 0;
                    }
                    return;
                }

                // Fully Installed
                var doneMatch = Regex.Match(line, @"AppID\s+(\d+)\s+state changed\s*:\s*Fully Installed", RegexOptions.IgnoreCase);
                if (doneMatch.Success)
                {
                    string appId = doneMatch.Groups[1].Value;
                    if (_trackingAppId == appId || _detectedAppId == appId)
                    {
                        _liveState = "Completed";
                        _logRateMb = 0;
                    }
                }
            }
        }

        private void ScanActiveDownloadSnapshot()
        {
            if (string.IsNullOrEmpty(_steamPath)) return;
            var active = SteamService.DetectActiveDownload(_steamPath);

            lock (_lock)
            {
                if (active != null && active.IsActive)
                {
                    bool changed = _detectedAppId != active.AppId;
                    _detectedAppId = active.AppId;
                    _detectedGameName = active.GameName;
                    _detectedManifestPath = active.ManifestPath;

                    if (changed && _liveState == "Idle")
                    {
                        _liveState = "Downloading";
                    }

                    // Auto-start tracking if enabled and not yet tracking
                    if (_autoDetectEnabled && !_isTracking && _liveState == "Downloading")
                    {
                        _isTracking = true;
                        _trackingAppId = active.AppId;
                        _trackingGameName = active.GameName;
                        _trackingManifestPath = active.ManifestPath;
                        _completionTicks = 0;
                        _peakSpeedMb = 0;
                        _speedWindow.Clear();
                        ReadManifestLocked(active.ManifestPath, resetEstimate: true);
                        AddLogLocked($"Otomatik takip başladı: {active.GameName} (AppID: {active.AppId})");
                    }
                }
                else
                {
                    if (!_isTracking)
                    {
                        _detectedAppId = "";
                        _detectedGameName = "";
                        _detectedManifestPath = "";
                        _liveState = "Idle";
                    }
                }
            }
        }

        private void SetDetectedAppLocked(string appId)
        {
            if (_detectedAppId == appId && !string.IsNullOrEmpty(_detectedManifestPath)) return;
            _detectedAppId = appId;
            var folders = SteamService.GetAllLibraryFolders(_steamPath);
            foreach (var f in folders)
            {
                string mPath = Path.Combine(f, $"appmanifest_{appId}.acf");
                if (File.Exists(mPath))
                {
                    _detectedManifestPath = mPath;
                    string text = SteamService.SafeReadFile(mPath);
                    string name = SteamService.ReadField(text, "name");
                    _detectedGameName = string.IsNullOrWhiteSpace(name) ? $"AppID {appId}" : name;
                    return;
                }
            }
            _detectedGameName = $"AppID {appId}";
        }

        private void ReadManifestLocked(string manifestPath, bool resetEstimate)
        {
            try
            {
                string text = SteamService.SafeReadFile(manifestPath);
                if (string.IsNullOrEmpty(text)) return;

                long toDl = SteamService.ReadLongField(text, "BytesToDownload");
                long dl = SteamService.ReadLongField(text, "BytesDownloaded");
                long toStage = SteamService.ReadLongField(text, "BytesToStage");
                long staged = SteamService.ReadLongField(text, "BytesStaged");
                long toWrite = SteamService.ReadLongField(text, "BytesToWrite");
                long written = SteamService.ReadLongField(text, "BytesWritten");

                long total = toDl + toStage + toWrite;
                long done = dl + staged + written;

                if (total > 0) _manifestTotalBytes = total;
                if (resetEstimate || done > _manifestDoneBytes)
                {
                    _manifestDoneBytes = done;
                    _estimatedDoneBytes = done;
                }
            }
            catch { }
        }

        private ulong ReadSteamWriteBytes()
        {
            try
            {
                var procs = Process.GetProcessesByName("steam");
                if (procs.Length == 0) return 0;

                ulong totalWrite = 0;
                foreach (var p in procs)
                {
                    IntPtr h = IntPtr.Zero;
                    try
                    {
                        h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, p.Id);
                        if (h != IntPtr.Zero && GetProcessIoCounters(h, out IO_COUNTERS io))
                        {
                            totalWrite += io.WriteTransferCount;
                        }
                    }
                    catch { }
                    finally
                    {
                        if (h != IntPtr.Zero) CloseHandle(h);
                        p.Dispose();
                    }
                }
                return totalWrite;
            }
            catch
            {
                return 0;
            }
        }

        private void AddLogLocked(string msg)
        {
            string entry = $"[{DateTime.Now:HH:mm:ss}] {msg}";
            _logs.AddFirst(entry);
            while (_logs.Count > 30) _logs.RemoveLast();
        }

        private void EmitState()
        {
            try
            {
                var handler = OnStateChanged;
                if (handler != null) handler(GetLiveState());
            }
            catch { }
        }

        private void DisposeWatchers()
        {
            foreach (var w in _watchers)
            {
                try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
            }
            _watchers.Clear();
        }

        public void Dispose()
        {
            _disposed = true;
            try { _tickTimer?.Dispose(); } catch { }
            DisposeWatchers();
        }
    }
}
