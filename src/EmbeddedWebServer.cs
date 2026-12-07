using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SteamSmartShutdownLauncher
{
    public class EmbeddedWebServer : IDisposable
    {
        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private bool _isRunning;
        private int _port = 8080;
        private readonly SteamDownloadMonitor _monitor;

        public EmbeddedWebServer(SteamDownloadMonitor monitor)
        {
            _monitor = monitor;
        }

        public bool IsRunning => _isRunning;
        public int Port => _port;
        public string LanIp => GetLocalLanIp();
        public string LanUrl => $"http://{LanIp}:{_port}";
        public string LocalUrl => $"http://127.0.0.1:{_port}";

        public bool Start(int port = 8080)
        {
            if (_isRunning && _port == port) return true;
            Stop();

            try
            {
                _port = port;
                _cts = new CancellationTokenSource();
                _listener = new TcpListener(IPAddress.Any, _port);
                _listener.Start();
                _isRunning = true;

                Task.Run(() => AcceptLoopAsync(_cts.Token));
                return true;
            }
            catch
            {
                _isRunning = false;
                return false;
            }
        }

        public void Stop()
        {
            _isRunning = false;
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _listener = null;
        }

        public void Dispose()
        {
            Stop();
        }

        public static string GetLocalLanIp()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    string desc = (ni.Description ?? "").ToLowerInvariant();
                    if (desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("vbox") || desc.Contains("hyper-v") || desc.Contains("wsl"))
                        continue;

                    var props = ni.GetIPProperties();
                    if (props.GatewayAddresses.Count == 0) continue;

                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string ip = ua.Address.ToString();
                            if (!ip.StartsWith("169.254.") && !ip.StartsWith("127."))
                                return ip;
                        }
                    }
                }
            }
            catch { }

            try
            {
                using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
                {
                    socket.Connect("8.8.8.8", 65530);
                    var endPoint = socket.LocalEndPoint as IPEndPoint;
                    if (endPoint != null) return endPoint.Address.ToString();
                }
            }
            catch { }

            return "127.0.0.1";
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _isRunning && _listener != null)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    _ = Task.Run(() => HandleClientAsync(client));
                }
                catch
                {
                    if (!_isRunning || ct.IsCancellationRequested) break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 5000;

                    using (var stream = client.GetStream())
                    {
                        var buffer = new byte[16384];
                        int bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length);
                        if (bytesRead <= 0) return;

                        string rawReq = Encoding.UTF8.GetString(buffer, 0, bytesRead);
                        int headerEnd = rawReq.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        string headerPart = headerEnd >= 0 ? rawReq.Substring(0, headerEnd) : rawReq;
                        string bodyPart = headerEnd >= 0 ? rawReq.Substring(headerEnd + 4) : "";

                        var lines = headerPart.Split(new[] { "\r\n" }, StringSplitOptions.None);
                        if (lines.Length == 0) return;

                        var reqLine = lines[0].Split(' ');
                        if (reqLine.Length < 2) return;

                        string method = reqLine[0].ToUpperInvariant();
                        string rawPath = reqLine[1];
                        int qIdx = rawPath.IndexOf('?');
                        string path = (qIdx >= 0 ? rawPath.Substring(0, qIdx) : rawPath).ToLowerInvariant();

                        if (method == "OPTIONS")
                        {
                            await SendResponseAsync(stream, 200, "text/plain", Encoding.UTF8.GetBytes("OK"));
                            return;
                        }

                        if (path == "/" || path == "/index.html")
                        {
                            byte[] htmlBytes = Encoding.UTF8.GetBytes(GetMobileWebHtml());
                            await SendResponseAsync(stream, 200, "text/html; charset=utf-8", htmlBytes);
                        }
                        else if (path == "/app-icon.png")
                        {
                            byte[] iconBytes = ReadEmbeddedBytes("app-icon.png");
                            if (iconBytes != null)
                                await SendResponseAsync(stream, 200, "image/png", iconBytes);
                            else
                                await SendResponseAsync(stream, 404, "text/plain", Encoding.UTF8.GetBytes("Not found"));
                        }
                        else if (path == "/api/state")
                        {
                            var state = _monitor.GetLiveState();
                            var drives = DriveInfo.GetDrives()
                                .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
                                .Select(d => new
                                {
                                    name = d.Name.Replace(":\\", ""),
                                    freeGb = Math.Round(d.AvailableFreeSpace / 1073741824.0, 1),
                                    totalGb = Math.Round(d.TotalSize / 1073741824.0, 1)
                                }).ToList();

                            string json = JsonConvert.SerializeObject(new { state, drives, lanUrl = LanUrl });
                            await SendResponseAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
                        }
                        else if (path == "/api/games")
                        {
                            var info = SteamService.GetSteamProcessAndAccountInfo();
                            var games = SteamService.GetAllSteamGames(info.SteamPath);
                            string json = JsonConvert.SerializeObject(games);
                            await SendResponseAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
                        }
                        else if (path == "/api/action" && method == "POST")
                        {
                            var obj = string.IsNullOrWhiteSpace(bodyPart) ? new JObject() : JObject.Parse(bodyPart);
                            string action = obj["action"]?.ToString() ?? "";
                            string appId = obj["appId"]?.ToString() ?? "";
                            string postAction = obj["postAction"]?.ToString() ?? "";
                            bool ok = true;

                            if (action == "start") ok = _monitor.StartTracking(appId);
                            else if (action == "stop") _monitor.StopTracking("Web üzerinden durduruldu.");
                            else if (action == "set-post-action") _monitor.SetPostAction(postAction);
                            else if (action == "cancel-power") _monitor.CancelPowerAction();
                            else if (action == "shutdown") _monitor.TriggerShutdown(60);
                            else if (action == "sleep") _monitor.TriggerSleep(60);
                            else if (action == "launch") _monitor.LaunchGame(appId);

                            string json = JsonConvert.SerializeObject(new { ok, state = _monitor.GetLiveState() });
                            await SendResponseAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
                        }
                        else
                        {
                            await SendResponseAsync(stream, 404, "text/plain", Encoding.UTF8.GetBytes("Not found"));
                        }
                    }
                }
                catch { }
            }
        }

        private static async Task SendResponseAsync(NetworkStream stream, int statusCode, string contentType, byte[] body)
        {
            string statusText = statusCode == 200 ? "OK" : "Not Found";
            string headers =
                $"HTTP/1.1 {statusCode} {statusText}\r\n" +
                $"Content-Type: {contentType}\r\n" +
                $"Content-Length: {body.Length}\r\n" +
                "Access-Control-Allow-Origin: *\r\n" +
                "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
                "Access-Control-Allow-Headers: Content-Type\r\n" +
                "Cache-Control: no-store\r\n" +
                "Connection: close\r\n\r\n";

            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
            if (body.Length > 0)
                await stream.WriteAsync(body, 0, body.Length);
            await stream.FlushAsync();
        }

        private static byte[] ReadEmbeddedBytes(string fileName)
        {
            var asm = Assembly.GetExecutingAssembly();
            string resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("." + fileName, StringComparison.OrdinalIgnoreCase) ||
                                     n.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            if (resName == null) return null;
            using (var s = asm.GetManifestResourceStream(resName))
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static string GetMobileWebHtml()
        {
            return @"<!DOCTYPE html>
<html lang=""tr"">
<head>
<meta charset=""UTF-8"">
<meta name=""viewport"" content=""width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no"">
<title>S-D-M • LAN Remote</title>
<style>
  :root{--bg:#0E0F17;--card:#141622;--in:#10121C;--bd:rgba(255,255,255,.08);--green:#10B981;--purple:#8B5CF6;--warn:#F59E0B;--red:#EF4444;--txt:#fff;--sec:#94A3B8;--mut:#64748B}
  *{box-sizing:border-box;margin:0;padding:0;-webkit-tap-highlight-color:transparent}
  body{background:var(--bg);color:var(--txt);font-family:-apple-system,BlinkMacSystemFont,'Inter',sans-serif;padding:16px;max-width:680px;margin:0 auto;padding-bottom:40px}
  .top{display:flex;align-items:center;justify-content:space-between;margin-bottom:16px}
  .brand{display:flex;align-items:center;gap:10px}
  .brand img{width:34px;height:34px;border-radius:8px}
  .brand h1{font-size:16px;font-weight:800}
  .brand small{display:block;font-size:11px;color:var(--sec)}
  .pill{font-size:11px;font-weight:700;padding:4px 10px;border-radius:999px;background:rgba(16,185,129,.15);color:#34D399}
  .pill.off{background:rgba(148,163,184,.14);color:var(--sec)}
  .card{background:var(--card);border:1px solid var(--bd);border-radius:14px;padding:16px;margin-bottom:14px}
  .hero{display:flex;gap:14px;align-items:center}
  .poster{width:76px;height:114px;border-radius:8px;object-fit:cover;background:#1A1D2E;flex-shrink:0}
  .hbody{flex:1;min-width:0}
  .gname{font-size:17px;font-weight:800;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
  .gsub{font-size:12px;color:var(--sec);margin-top:3px;display:flex;gap:8px;align-items:center}
  .pct{font-size:28px;font-weight:800;color:var(--green);margin-top:6px;font-variant-numeric:tabular-nums}
  .bar{height:8px;background:rgba(255,255,255,.07);border-radius:999px;overflow:hidden;margin:12px 0}
  .fill{height:100%;background:linear-gradient(90deg,#38BDF8,#10B981);width:0%;transition:width .3s}
  .stats{display:grid;grid-template-columns:repeat(3,1fr);gap:8px}
  .st{background:var(--in);border:1px solid var(--bd);border-radius:9px;padding:9px}
  .st label{display:block;font-size:10px;color:var(--mut);text-transform:uppercase;font-weight:700}
  .st span{display:block;font-size:13px;font-weight:700;margin-top:3px;font-variant-numeric:tabular-nums}
  .row{display:flex;gap:8px;flex-wrap:wrap;margin-top:12px}
  select,input{background:var(--in);border:1px solid var(--bd);border-radius:8px;color:#fff;padding:10px 12px;font-size:13px;outline:none;width:100%}
  .btn{flex:1;min-width:110px;height:40px;border-radius:9px;border:1px solid transparent;font-size:13px;font-weight:700;cursor:pointer;color:#fff;background:rgba(255,255,255,.08)}
  .btn.green{background:var(--green);color:#06281E}
  .btn.red{background:rgba(239,68,68,.18);border-color:rgba(239,68,68,.4);color:#FCA5A5}
  .btn.warn{background:rgba(245,158,11,.2);border-color:rgba(245,158,11,.45);color:#FDE68A}
  .cd{background:rgba(245,158,11,.12);border:1px solid rgba(245,158,11,.4);border-radius:12px;padding:14px;margin-bottom:14px;display:none;align-items:center;justify-content:space-between;gap:12px}
  .cd strong{font-size:15px;color:#FDE68A}
  .tabs{display:flex;gap:8px;margin-bottom:14px}
  .tab{flex:1;height:38px;border-radius:9px;border:1px solid var(--bd);background:var(--card);color:var(--sec);font-weight:700;font-size:13px;cursor:pointer}
  .tab.active{background:rgba(139,92,246,.2);border-color:rgba(139,92,246,.5);color:#fff}
  .grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(100px,1fr));gap:10px;margin-top:12px}
  .gcard{cursor:pointer;text-align:center}
  .gcard img{width:100%;aspect-ratio:2/3;border-radius:6px;object-fit:cover;background:#1A1D2E;border:1px solid var(--bd)}
  .gcard div{font-size:11px;margin-top:4px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;color:var(--sec)}
  .disk{display:flex;justify-content:space-between;padding:8px 10px;background:var(--in);border-radius:8px;font-size:12px;margin-top:6px}
  .sec-title{font-size:11px;font-weight:800;color:var(--mut);text-transform:uppercase;letter-spacing:.6px;margin-bottom:8px}
</style>
</head>
<body>
  <div class=""top"">
    <div class=""brand"">
      <img src=""/app-icon.png"" alt=""S-D-M"">
      <div><h1>SteamDownloadManager</h1><small id=""persona"">LAN Remote • S-D-M</small></div>
    </div>
    <span class=""pill off"" id=""steamPill"">Steam</span>
  </div>

  <div class=""cd"" id=""cdBox"">
    <div><div style=""font-size:10px;color:#F59E0B;font-weight:800"">POWER TIMER</div><strong id=""cdText"">60s</strong></div>
    <button class=""btn warn"" style=""flex:0 0 auto;padding:0 16px"" onclick=""sendAction('cancel-power')"">Cancel</button>
  </div>

  <div class=""tabs"">
    <button class=""tab active"" id=""tDl"" onclick=""showTab('dl')"">Downloads</button>
    <button class=""tab"" id=""tLib"" onclick=""showTab('lib')"">Library</button>
  </div>

  <div id=""viewDl"">
    <div class=""card"">
      <div class=""hero"">
        <img class=""poster"" id=""poster"" src="""" style=""display:none"">
        <div class=""hbody"">
          <div class=""gname"" id=""gName"">No active download</div>
          <div class=""gsub""><span id=""gState"">Idle</span><span id=""gApp""></span></div>
          <div class=""pct"" id=""pct"">%0.0</div>
        </div>
      </div>
      <div class=""bar""><div class=""fill"" id=""fill""></div></div>
      <div class=""stats"">
        <div class=""st""><label>Speed</label><span id=""spd"" style=""color:var(--green)"">--</span></div>
        <div class=""st""><label>ETA</label><span id=""eta"">--:--:--</span></div>
        <div class=""st""><label>Downloaded</label><span id=""sz"">0 / 0 MB</span></div>
      </div>
      <div class=""row"">
        <select id=""postAct"" onchange=""sendAction('set-post-action',{postAction:this.value})"">
          <option value=""shutdown"">Shut down PC (60s)</option>
          <option value=""sleep"">Put PC to sleep</option>
          <option value=""launch"">Launch game</option>
          <option value=""notify"">Notify only</option>
        </select>
      </div>
      <div class=""row"">
        <button class=""btn green"" id=""btnStart"" onclick=""sendAction('start',{appId:curAppId})"">Start Tracking</button>
        <button class=""btn red"" id=""btnStop"" style=""display:none"" onclick=""sendAction('stop')"">Stop</button>
        <button class=""btn"" onclick=""sendAction('launch',{appId:curAppId})"">Play</button>
      </div>
    </div>

    <div class=""card"">
      <div class=""sec-title"">Remote Power</div>
      <div class=""row"" style=""margin-top:0"">
        <button class=""btn red"" onclick=""sendAction('shutdown')"">Shut Down (60s)</button>
        <button class=""btn warn"" onclick=""sendAction('sleep')"">Sleep (60s)</button>
      </div>
    </div>

    <div class=""card"">
      <div class=""sec-title"">Storage</div>
      <div id=""disks"">-</div>
    </div>
  </div>

  <div id=""viewLib"" style=""display:none"">
    <div class=""card"">
      <input type=""text"" id=""q"" placeholder=""Search game..."" oninput=""renderGames()"">
      <div class=""grid"" id=""grid""></div>
    </div>
  </div>

<script>
let curAppId='';let games=[];
function showTab(t){
  document.getElementById('viewDl').style.display=t==='dl'?'block':'none';
  document.getElementById('viewLib').style.display=t==='lib'?'block':'none';
  document.getElementById('tDl').classList.toggle('active',t==='dl');
  document.getElementById('tLib').classList.toggle('active',t==='lib');
  if(t==='lib'&&games.length===0)loadGames();
}
async function sendAction(action,extra={}){
  await fetch('/api/action',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({action,...extra})});
  poll();
}
async function poll(){
  try{
    const r=await fetch('/api/state');const d=await r.json();const s=d.state;
    document.getElementById('persona').innerText=(s.PersonaName||'Steam')+' • S-D-M';
    const sp=document.getElementById('steamPill');
    sp.innerText=s.SteamRunning?'Online':'Offline';
    sp.className='pill'+(s.SteamRunning?'':' off');
    curAppId=s.AppId||'';
    document.getElementById('gName').innerText=s.GameName||'No active download';
    document.getElementById('gState').innerText=s.DownloadState||'Idle';
    document.getElementById('gApp').innerText=curAppId?('AppID: '+curAppId):'';
    document.getElementById('pct').innerText='%'+Number(s.Percent||0).toFixed(1);
    document.getElementById('fill').style.width=(s.Percent||0)+'%';
    document.getElementById('spd').innerText=s.SpeedMb>0.01?(s.SpeedMb.toFixed(2)+' MB/s'):'--';
    document.getElementById('eta').innerText=s.EtaText||'--:--:--';
    document.getElementById('sz').innerText=((s.DoneBytes||0)/1048576).toFixed(1)+' / '+((s.TotalBytes||0)/1048576).toFixed(1)+' MB';
    const p=document.getElementById('poster');
    if(curAppId){p.style.display='block';const u='https://shared.steamstatic.com/store_item_assets/steam/apps/'+curAppId+'/library_600x900.jpg';if(p.src!==u)p.src=u;}else{p.style.display='none';}
    document.getElementById('postAct').value=s.PostAction||'shutdown';
    document.getElementById('btnStart').style.display=s.IsTracking?'none':'block';
    document.getElementById('btnStop').style.display=s.IsTracking?'block':'none';
    const cd=document.getElementById('cdBox');
    cd.style.display=s.PowerCountdownActive?'flex':'none';
    if(s.PowerCountdownActive)document.getElementById('cdText').innerText=s.PowerCountdownSeconds+'s ('+s.PowerCountdownLabel+')';
    document.getElementById('disks').innerHTML=(d.drives||[]).map(x=>'<div class=""disk""><strong>'+x.name+':</strong><span>'+x.freeGb+' GB free / '+x.totalGb+' GB</span></div>').join('');
  }catch(e){}
}
async function loadGames(){
  const r=await fetch('/api/games');games=await r.json();renderGames();
}
function renderGames(){
  const q=(document.getElementById('q').value||'').toLowerCase();
  const list=games.filter(g=>(g.Name||'').toLowerCase().includes(q)||String(g.AppId).includes(q)).slice(0,80);
  document.getElementById('grid').innerHTML=list.map(g=>'<div class=""gcard"" onclick=""if(confirm(\'Launch '+g.Name.replace(/'/g,'')+'?\'))sendAction(\'launch\',{appId:\''+g.AppId+'\'})""><img loading=""lazy"" src=""https://shared.steamstatic.com/store_item_assets/steam/apps/'+g.AppId+'/library_600x900.jpg"" onerror=""this.src=\'https://cdn.cloudflare.steamstatic.com/steam/apps/'+g.AppId+'/header.jpg\'""><div>'+g.Name+'</div></div>').join('');
}
poll();setInterval(poll,1000);
</script>
</body>
</html>";
        }
    }
}
