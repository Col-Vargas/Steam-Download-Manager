using Microsoft.Win32;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SteamSmartShutdownLauncher
{
    public class SteamAppInfo
    {
        public string AppId { get; set; }
        public string Name { get; set; }
        public string ManifestPath { get; set; } = "";
        public bool IsInstalled { get; set; }
        public string StatusText => IsInstalled ? "Yüklü" : "Kütüphanede";
        public string SizeFormatted { get; set; } = "-";
    }

    public class SteamAccountInfo
    {
        public bool IsRunning { get; set; }
        public int ProcessId { get; set; }
        public string AccountName { get; set; } = "Bilinmiyor";
        public string PersonaName { get; set; } = "Giriş Yapılmadı";
        public string SteamId64 { get; set; } = "";
        public string SteamPath { get; set; } = "";
        public long MemoryUsageMb { get; set; }
        public int RunningAppId { get; set; }
    }

    public class ActiveDownloadInfo
    {
        public string AppId { get; set; }
        public string GameName { get; set; }
        public string ManifestPath { get; set; }
        public string DownloadDirPath { get; set; }
        public long BytesToDownload { get; set; }
        public long BytesDownloaded { get; set; }
        public int StateFlags { get; set; }
        public bool IsActive { get; set; }
    }

    public static class SteamService
    {
        private static readonly ConcurrentDictionary<string, string> _nameCache = new ConcurrentDictionary<string, string>();
        private static readonly string _cacheFile = "steam_games_cache.json";

        static SteamService()
        {
            LoadDiskCache();
        }

        private static void LoadDiskCache()
        {
            try
            {
                if (File.Exists(_cacheFile))
                {
                    string json = File.ReadAllText(_cacheFile);
                    var dict = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>(json);
                    if (dict != null)
                    {
                        foreach (var kvp in dict) _nameCache[kvp.Key] = kvp.Value;
                    }
                }
            }
            catch { }
        }

        private static void SaveDiskCache()
        {
            try
            {
                string json = Newtonsoft.Json.JsonConvert.SerializeObject(_nameCache);
                File.WriteAllText(_cacheFile, json);
            }
            catch { }
        }

        public static SteamAccountInfo GetSteamProcessAndAccountInfo()
        {
            var info = new SteamAccountInfo();

            try
            {
                var steamProcesses = Process.GetProcessesByName("steam");
                if (steamProcesses.Length > 0)
                {
                    var p = steamProcesses[0];
                    info.IsRunning = true;
                    info.ProcessId = p.Id;
                    info.MemoryUsageMb = p.WorkingSet64 / (1024 * 1024);
                }
            }
            catch { }

            try
            {
                using (var activeKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess"))
                {
                    if (activeKey != null)
                    {
                        var pidVal = activeKey.GetValue("pid");
                        if (pidVal != null && int.TryParse(pidVal.ToString(), out int pid) && pid > 0)
                        {
                            info.ProcessId = pid;
                            info.IsRunning = true;
                        }

                        var activeUserVal = activeKey.GetValue("ActiveUser");
                        if (activeUserVal != null && long.TryParse(activeUserVal.ToString(), out long steamId32) && steamId32 > 0)
                        {
                            long steamId64 = 76561197960265728L + steamId32;
                            info.SteamId64 = steamId64.ToString();
                        }
                    }
                }

                using (var steamKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    if (steamKey != null)
                    {
                        var path = steamKey.GetValue("SteamPath") as string;
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            info.SteamPath = path.Replace('/', '\\');
                        }

                        var autoLogin = steamKey.GetValue("AutoLoginUser") as string;
                        if (!string.IsNullOrWhiteSpace(autoLogin))
                        {
                            info.AccountName = autoLogin;
                        }

                        var lastGameName = steamKey.GetValue("LastGameNameUsed") as string;
                        if (!string.IsNullOrWhiteSpace(lastGameName))
                        {
                            info.PersonaName = lastGameName;
                        }

                        var runningApp = steamKey.GetValue("RunningAppId");
                        if (runningApp != null && int.TryParse(runningApp.ToString(), out int rApp))
                        {
                            info.RunningAppId = rApp;
                        }
                    }
                }
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(info.SteamPath))
            {
                try
                {
                    string loginUsersFile = Path.Combine(info.SteamPath, "config", "loginusers.vdf");
                    if (File.Exists(loginUsersFile))
                    {
                        string content = File.ReadAllText(loginUsersFile);
                        if (!string.IsNullOrEmpty(info.SteamId64))
                        {
                            var match = Regex.Match(content, $"\"{info.SteamId64}\"\\s*\\{{([^\\}}]+)\\}}", RegexOptions.Singleline);
                            if (match.Success)
                            {
                                string userBlock = match.Groups[1].Value;
                                var personaMatch = Regex.Match(userBlock, "\"PersonaName\"\\s*\"([^\"]+)\"");
                                if (personaMatch.Success) info.PersonaName = personaMatch.Groups[1].Value;

                                var accountMatch = Regex.Match(userBlock, "\"AccountName\"\\s*\"([^\"]+)\"");
                                if (accountMatch.Success && string.IsNullOrEmpty(info.AccountName)) info.AccountName = accountMatch.Groups[1].Value;
                            }
                        }
                    }
                }
                catch { }
            }

            return info;
        }

        public static List<string> GetAllLibraryFolders(string steamRoot)
        {
            var folders = new List<string>();
            if (string.IsNullOrWhiteSpace(steamRoot) || !Directory.Exists(steamRoot))
                return folders;

            string mainApps = Path.Combine(steamRoot, "steamapps");
            if (Directory.Exists(mainApps))
                folders.Add(mainApps);

            string vdfPath = Path.Combine(mainApps, "libraryfolders.vdf");
            if (!File.Exists(vdfPath))
                return folders;

            try
            {
                string vdf = File.ReadAllText(vdfPath);
                var matches = Regex.Matches(vdf, "\"path\"\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
                foreach (Match m in matches)
                {
                    if (!m.Success) continue;
                    string p = m.Groups[1].Value.Replace("\\\\", "\\").Trim();
                    if (string.IsNullOrWhiteSpace(p)) continue;

                    string apps = Path.Combine(p, "steamapps");
                    if (Directory.Exists(apps)) folders.Add(apps);
                }
            }
            catch { }

            return folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Kullanıcının Steam kütüphanesindeki TÜM oyunları (yüklü ve yüklü olmayan tüm hesap lisansları)
        /// userdata, localconfig ve manifest dosyalarını birleştirerek döner.
        /// </summary>
        public static List<SteamAppInfo> GetAllSteamGames(string steamRoot)
        {
            var result = new Dictionary<string, SteamAppInfo>();
            if (string.IsNullOrWhiteSpace(steamRoot) || !Directory.Exists(steamRoot)) return new List<SteamAppInfo>();

            // 1. Bilgisayarda Yüklü Olan Oyunlar (Manifest dosyalarından)
            var folders = GetAllLibraryFolders(steamRoot);
            foreach (var folder in folders)
            {
                if (!Directory.Exists(folder)) continue;
                try
                {
                    var files = Directory.EnumerateFiles(folder, "appmanifest_*.acf", SearchOption.TopDirectoryOnly);
                    foreach (var f in files)
                    {
                        try
                        {
                            string fileName = Path.GetFileNameWithoutExtension(f);
                            string appId = Regex.Match(fileName, @"appmanifest_(\d+)").Groups[1].Value;
                            if (string.IsNullOrEmpty(appId)) continue;

                            string text = SafeReadFile(f);
                            string name = ReadField(text, "name");
                            if (string.IsNullOrWhiteSpace(name)) name = $"Steam Oyunu ({appId})";
                            long sizeOnDisk = ReadLongField(text, "SizeOnDisk");

                            string sizeStr = sizeOnDisk > 0 ? $"{(sizeOnDisk / 1024.0 / 1024.0 / 1024.0):F1} GB" : "-";

                            _nameCache[appId] = name;
                            result[appId] = new SteamAppInfo
                            {
                                AppId = appId,
                                Name = name,
                                ManifestPath = f,
                                IsInstalled = true,
                                SizeFormatted = sizeStr
                            };
                        }
                        catch { }
                    }
                }
                catch { }
            }

            // 2. Hesaba Ait Tüm Oyunlar (userdata\<AccountID>\config\localconfig.vdf)
            string userDataDir = Path.Combine(steamRoot, "userdata");
            if (Directory.Exists(userDataDir))
            {
                try
                {
                    var userDirs = Directory.GetDirectories(userDataDir);
                    foreach (var uDir in userDirs)
                    {
                        string localConfig = Path.Combine(uDir, "config", "localconfig.vdf");
                        if (File.Exists(localConfig))
                        {
                            string content = SafeReadFile(localConfig);
                            // Apps bloğundaki tüm AppID'leri yakala
                            var matches = Regex.Matches(content, "\"(\\d{2,8})\"\\s*\\{[^\\}]*\"LastPlayed\"");
                            foreach (Match m in matches)
                            {
                                string appId = m.Groups[1].Value;
                                if (!result.ContainsKey(appId))
                                {
                                    string knownName = _nameCache.ContainsKey(appId) ? _nameCache[appId] : $"Steam Oyunu (ID: {appId})";
                                    result[appId] = new SteamAppInfo
                                    {
                                        AppId = appId,
                                        Name = knownName,
                                        ManifestPath = "Kurulu Değil",
                                        IsInstalled = false,
                                        SizeFormatted = "-"
                                    };
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            SaveDiskCache();

            // Eksik isimleri arka planda asenkron Steam Store API ile zenginleştir
            var missing = result.Values.Where(v => v.Name.StartsWith("Steam Oyunu (ID:")).Take(25).ToList();
            if (missing.Count > 0)
            {
                Task.Run(async () =>
                {
                    using (var client = new HttpClient())
                    {
                        client.Timeout = TimeSpan.FromSeconds(5);
                        foreach (var app in missing)
                        {
                            try
                            {
                                string url = $"https://store.steampowered.com/api/appdetails?appids={app.AppId}&filters=basic";
                                string json = await client.GetStringAsync(url);
                                var mName = Regex.Match(json, "\"name\"\\s*:\\s*\"([^\"]+)\"");
                                if (mName.Success)
                                {
                                    string fixedName = System.Net.WebUtility.HtmlDecode(mName.Groups[1].Value);
                                    app.Name = fixedName;
                                    _nameCache[app.AppId] = fixedName;
                                }
                            }
                            catch { }
                        }
                        SaveDiskCache();
                    }
                });
            }

            return result.Values.OrderByDescending(x => x.IsInstalled).ThenBy(x => x.Name).ToList();
        }

        public static ActiveDownloadInfo DetectActiveDownload(string steamRoot)
        {
            var folders = GetAllLibraryFolders(steamRoot);

            foreach (var folder in folders)
            {
                string dlFolder = Path.Combine(folder, "downloading");
                if (Directory.Exists(dlFolder))
                {
                    try
                    {
                        var dirs = Directory.GetDirectories(dlFolder);
                        foreach (var d in dirs)
                        {
                            string dirName = Path.GetFileName(d);
                            if (Regex.IsMatch(dirName, @"^\d+$"))
                            {
                                string manifestPath = Path.Combine(folder, "appmanifest_" + dirName + ".acf");
                                string gameName = $"App {dirName}";
                                long bytesToDownload = 0;
                                long bytesDownloaded = 0;
                                int stateFlags = 0;

                                if (File.Exists(manifestPath))
                                {
                                    string text = SafeReadFile(manifestPath);
                                    gameName = ReadField(text, "name");
                                    bytesToDownload = ReadLongField(text, "BytesToDownload");
                                    bytesDownloaded = ReadLongField(text, "BytesDownloaded");
                                    stateFlags = (int)ReadLongField(text, "StateFlags");
                                }

                                return new ActiveDownloadInfo
                                {
                                    AppId = dirName,
                                    GameName = string.IsNullOrEmpty(gameName) ? $"AppID {dirName}" : gameName,
                                    ManifestPath = manifestPath,
                                    DownloadDirPath = d,
                                    BytesToDownload = bytesToDownload,
                                    BytesDownloaded = bytesDownloaded,
                                    StateFlags = stateFlags,
                                    IsActive = true
                                };
                            }
                        }
                    }
                    catch { }
                }
            }

            foreach (var folder in folders)
            {
                if (!Directory.Exists(folder)) continue;
                try
                {
                    var files = Directory.EnumerateFiles(folder, "appmanifest_*.acf", SearchOption.TopDirectoryOnly);
                    foreach (var f in files)
                    {
                        string text = SafeReadFile(f);
                        long stateFlags = ReadLongField(text, "StateFlags");
                        if ((stateFlags & 1024) != 0 || (stateFlags & 2) != 0 || (stateFlags & 512) != 0)
                        {
                            string appId = Regex.Match(Path.GetFileNameWithoutExtension(f), @"\d+").Value;
                            string name = ReadField(text, "name");
                            long toDl = ReadLongField(text, "BytesToDownload");
                            long dl = ReadLongField(text, "BytesDownloaded");

                            if (toDl > 0 && dl < toDl)
                            {
                                return new ActiveDownloadInfo
                                {
                                    AppId = appId,
                                    GameName = name,
                                    ManifestPath = f,
                                    BytesToDownload = toDl,
                                    BytesDownloaded = dl,
                                    StateFlags = (int)stateFlags,
                                    IsActive = true
                                };
                            }
                        }
                    }
                }
                catch { }
            }

            return null;
        }

        public static string SafeReadFile(string path)
        {
            if (!File.Exists(path)) return string.Empty;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs))
            {
                return sr.ReadToEnd();
            }
        }

        public static string ReadField(string text, string key)
        {
            var match = Regex.Match(text, "\"" + key + "\"\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : string.Empty;
        }

        public static long ReadLongField(string text, string key)
        {
            var match = Regex.Match(text, "\"" + key + "\"\\s*\"(\\d+)\"", RegexOptions.IgnoreCase);
            return (match.Success && long.TryParse(match.Groups[1].Value, out long value)) ? value : 0;
        }
    }
}
