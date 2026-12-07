// ==============================================================
// STEAM SMART SHUTDOWN - CLIENT ENGINE
// ==============================================================

let reqCounter = 0;
const pendingRequests = new Map();

if (window.chrome?.webview) {
    window.chrome.webview.addEventListener('message', (event) => {
        const data = event.data;
        if (data && data.pushType === 'live-download-state' && data.state) {
            applyLiveDownloadState(data.state);
            return;
        }
        if (data && data.reqId && pendingRequests.has(data.reqId)) {
            const resolve = pendingRequests.get(data.reqId);
            pendingRequests.delete(data.reqId);
            resolve(data.result);
        }
    });
}

function callBridge(type, payload = {}) {
    return new Promise((resolve) => {
        if (window.chrome?.webview) {
            const reqId = 'req_' + (++reqCounter);
            pendingRequests.set(reqId, resolve);
            window.chrome.webview.postMessage({ type, reqId, ...payload });
        } else {
            resolve(null);
        }
    });
}

// ==========================================
// ===== GLOBAL STATE =======================
// ==========================================
let allGames = [];
let currentFilter = 'all';         // topbar tab: 'all' | 'installed'
let currentSort = 'az';            // 'az' | 'za' | 'installed' | 'size'
let currentStatusFilter = 'all';   // 'all' | 'installed' | 'not-installed'
let currentSearchQuery = '';
let activeTabId = 'tab-library';
const navHistory = ['tab-library'];
let historyIndex = 0;

let selectedAppId = '';
let selectedGameName = '';
let runningSteamAppId = 0;
let lastSteamInfo = null;

// Download Tracking State
let tracking = false;
let trackingAppId = '';
let trackingManifestPath = '';
let lastDoneBytes = 0;
let lastCheckTime = Date.now();
let speedHistory = [];
let peakSpeedMb = 0;
let completionTicks = 0;
const REQUIRED_COMPLETION_TICKS = 3;

let lastPercent = 0;
let lastSpeedMb = 0;
let lastEtaText = '--:--:--';
let detectedActiveDl = null;

// Power Countdown State
let shutdownTimer = null;
let shutdownSecondsLeft = 0;
let powerActionActive = false;

// Live Download Speed Graph
let speedGraphPoints = new Array(40).fill(0);

// Speedtest State
let speedtestRunning = false;
let speedtestAbort = null;
let activeUploadXhr = null;
let stLastDown = 0;
let stLastUp = 0;
let stTargetMbps = 0;
let stDisplayMbps = 0;
let stNeedleAnimId = null;
let stSparkPoints = new Array(50).fill(0);
let stMode = 'down'; // 'down' | 'up'

// ==========================================
// ===== INIT ===============================
// ==========================================
document.addEventListener('DOMContentLoaded', () => {
    initLanguageSystem();
    initSettingsPersistence();
    initLanWebSettings();
    initWindowDrag();
    initSpeedometerDial();
    initTutorial();

    // Window Controls
    document.getElementById('btnMin')?.addEventListener('click', () => callBridge('window-minimize'));
    document.getElementById('btnMax')?.addEventListener('click', () => callBridge('window-maximize'));
    document.getElementById('btnClose')?.addEventListener('click', () => callBridge('window-close'));

    // Navigation Arrows
    document.getElementById('btnNavBack')?.addEventListener('click', navGoBack);
    document.getElementById('btnNavForward')?.addEventListener('click', navGoForward);

    // Sidebar Links
    document.querySelectorAll('.side-link').forEach(link => {
        link.addEventListener('click', () => {
            const tabId = link.getAttribute('data-tab');
            const filter = link.getAttribute('data-filter');
            if (filter) {
                currentFilter = filter;
                currentStatusFilter = filter === 'installed' ? 'installed' : 'all';
                syncFilterUI();
                syncTopbarFilterTabs();
            }
            switchView(tabId, true);
        });
    });

    // Topbar Filter Tabs
    document.getElementById('tabFilterAll')?.addEventListener('click', () => {
        currentFilter = 'all';
        currentStatusFilter = 'all';
        syncFilterUI();
        syncTopbarFilterTabs();
        switchView('tab-library', true);
        renderPosterGrid();
    });

    document.getElementById('tabFilterInstalled')?.addEventListener('click', () => {
        currentFilter = 'installed';
        currentStatusFilter = 'installed';
        syncFilterUI();
        syncTopbarFilterTabs();
        switchView('tab-library', true);
        renderPosterGrid();
    });

    // Working Filter Popover
    initFilterPopover();

    // Topbar Search
    const topSearch = document.getElementById('topSearchInput');
    topSearch?.addEventListener('input', (e) => {
        currentSearchQuery = e.target.value.trim().toLowerCase();
        if (activeTabId !== 'tab-library') {
            switchView('tab-library', false);
        }
        renderPosterGrid();
    });

    // Download Controls
    document.getElementById('btnStartTracking')?.addEventListener('click', startTracking);
    document.getElementById('btnStopTracking')?.addEventListener('click', () => stopTracking(t('logStoppedUser')));
    document.getElementById('postActionSelect')?.addEventListener('change', pushMonitorConfig);
    document.getElementById('btnApplyAuto')?.addEventListener('click', applyAutoDownload);
    document.getElementById('btnLaunchGame')?.addEventListener('click', () => {
        const id = document.getElementById('appIdInput')?.value.trim();
        if (id) callBridge('launch-game', { appId: id });
    });
    document.getElementById('btnCancelAction')?.addEventListener('click', cancelPowerAction);
    document.getElementById('btnSideCancelCd')?.addEventListener('click', cancelPowerAction);
    document.getElementById('btnClearLog')?.addEventListener('click', clearActivityLog);

    document.getElementById('appIdInput')?.addEventListener('input', onAppIdManualInput);
    document.getElementById('btnSearchApp')?.addEventListener('click', () => {
        const id = document.getElementById('appIdInput')?.value.trim();
        if (id) {
            currentSearchQuery = id;
            if (topSearch) topSearch.value = id;
            switchView('tab-library', true);
            renderPosterGrid();
        }
    });

    // Speedtest
    document.getElementById('btnStartSpeedtest')?.addEventListener('click', toggleSpeedtest);

    // Initial Load
    loadLibrary();
    updateSteamInfo();
    pushMonitorConfig();
    callBridge('get-live-state').then(s => { if (s) applyLiveDownloadState(s); });

    // Timers (Download state is pushed live from C# FileSystemWatcher + 1s monitor)
    setInterval(updateSteamInfo, 2500);
    setInterval(syncDiscordRpc, 3000);
});

// ==========================================
// ===== WINDOW DRAG ========================
// ==========================================
function initWindowDrag() {
    const dragZones = [document.getElementById('topbarDrag'), document.getElementById('sidebarDrag')];
    dragZones.forEach(zone => {
        if (!zone) return;
        zone.addEventListener('mousedown', (e) => {
            if (e.button !== 0) return;
            if (e.target.closest('button, input, select, .filter-popover, .topbar-search')) return;
            callBridge('window-drag');
        });
    });
}

// ==========================================
// ===== I18N & SETTINGS PERSISTENCE ========
// ==========================================
function initLanguageSystem() {
    const sel = document.getElementById('languageSelect');
    if (sel) {
        sel.innerHTML = I18N_LANGUAGES.map(l => `<option value="${l.code}">${l.native}</option>`).join('');
        sel.value = currentLang;
        sel.addEventListener('change', (e) => {
            setLanguage(e.target.value, true);
            refreshDynamicLocalizedText();
            renderTutorialStep();
            syncDiscordRpc();
        });
    }
    setLanguage(currentLang, false);
}

// ==========================================
// ===== TUTORIAL / ONBOARDING MODAL ========
// ==========================================
let tutStepIndex = 0;
const TUT_STEPS = [
    {
        titleKey: 'tutStep1Title',
        bodyKey: 'tutStep1Body',
        icon: '<svg viewBox="0 0 24 24"><path d="M12 3v11m0 0l4-4m-4 4l-4-4M4 17v2a2 2 0 002 2h12a2 2 0 002-2v-2"/></svg>'
    },
    {
        titleKey: 'tutStep2Title',
        bodyKey: 'tutStep2Body',
        icon: '<svg viewBox="0 0 24 24"><rect x="3" y="3" width="7" height="7" rx="1.5"/><rect x="14" y="3" width="7" height="7" rx="1.5"/><rect x="14" y="14" width="7" height="7" rx="1.5"/><rect x="3" y="14" width="7" height="7" rx="1.5"/></svg>'
    },
    {
        titleKey: 'tutStep3Title',
        bodyKey: 'tutStep3Body',
        icon: '<svg viewBox="0 0 24 24"><path d="M18.36 6.64a9 9 0 11-12.73 0"/><line x1="12" y1="2" x2="12" y2="12"/></svg>'
    },
    {
        titleKey: 'tutStep4Title',
        bodyKey: 'tutStep4Body',
        icon: '<svg viewBox="0 0 24 24"><path d="M13 2L3 14h9l-1 8 10-12h-9l1-8z"/></svg>'
    }
];

function initTutorial() {
    document.getElementById('btnTutorial')?.addEventListener('click', () => openTutorial(0));
    document.getElementById('btnTutSkip')?.addEventListener('click', closeTutorial);
    document.getElementById('btnTutPrev')?.addEventListener('click', () => {
        if (tutStepIndex > 0) {
            tutStepIndex--;
            renderTutorialStep();
        }
    });
    document.getElementById('btnTutNext')?.addEventListener('click', () => {
        if (tutStepIndex < TUT_STEPS.length - 1) {
            tutStepIndex++;
            renderTutorialStep();
        } else {
            closeTutorial();
        }
    });

    // Show automatically on first launch
    if (!localStorage.getItem('sdm_tutorial_seen')) {
        openTutorial(0);
    }
}

function openTutorial(step = 0) {
    tutStepIndex = step;
    const overlay = document.getElementById('tutorialOverlay');
    if (overlay) overlay.style.display = 'flex';
    renderTutorialStep();
}

function closeTutorial() {
    localStorage.setItem('sdm_tutorial_seen', '1');
    const overlay = document.getElementById('tutorialOverlay');
    if (overlay) overlay.style.display = 'none';
}

function renderTutorialStep() {
    const step = TUT_STEPS[tutStepIndex];
    if (!step) return;
    const iconEl = document.getElementById('tutIconCircle');
    const titleEl = document.getElementById('tutTitle');
    const descEl = document.getElementById('tutDesc');
    const prevBtn = document.getElementById('btnTutPrev');
    const nextBtn = document.getElementById('btnTutNext');
    const dotsEl = document.getElementById('tutDots');

    if (iconEl) iconEl.innerHTML = step.icon;
    if (titleEl) titleEl.innerText = t(step.titleKey);
    if (descEl) descEl.innerText = t(step.bodyKey);
    if (prevBtn) prevBtn.style.visibility = tutStepIndex === 0 ? 'hidden' : 'visible';
    if (nextBtn) nextBtn.innerText = tutStepIndex === TUT_STEPS.length - 1 ? t('tutDone') : t('tutNext');
    if (dotsEl) {
        dotsEl.innerHTML = TUT_STEPS.map((_, idx) =>
            `<span class="tut-dot${idx === tutStepIndex ? ' active' : ''}"></span>`
        ).join('');
    }
}

function refreshDynamicLocalizedText() {
    syncTopbarFilterTabs();
    renderPosterGrid();
    updateDownloadStatePill();
    if (!selectedAppId) {
        const lbl = document.getElementById('gameLabel');
        const fb = document.getElementById('dlPosterFallbackName');
        if (lbl) lbl.innerText = t('dlNoGameSelected');
        if (fb) fb.innerText = t('dlNoGameSelected');
    }
    const peakEl = document.getElementById('peakSpeedText');
    if (peakEl) peakEl.innerText = t('dlPeakSpeed', { v: peakSpeedMb.toFixed(1) });

    if (!speedtestRunning) {
        const stBtn = document.getElementById('stBtnLabel');
        if (stBtn) stBtn.innerText = t('stStartBtn');
    }
    if (lastSteamInfo) renderSteamInfoUI(lastSteamInfo);
    if (activeTabId === 'tab-system') updateSystemDetails();
}

function initSettingsPersistence() {
    const autoCheck = document.getElementById('autoDetectCheck');
    const rpcCheck = document.getElementById('discordRpcCheck');
    const webhookInput = document.getElementById('webhookInput');

    if (autoCheck) {
        const saved = localStorage.getItem('sssl_autoDetect');
        if (saved !== null) autoCheck.checked = saved === 'true';
        autoCheck.addEventListener('change', () => {
            localStorage.setItem('sssl_autoDetect', String(autoCheck.checked));
            pushMonitorConfig();
        });
    }

    if (rpcCheck) {
        const saved = localStorage.getItem('sssl_discordRpc');
        if (saved !== null) rpcCheck.checked = saved === 'true';
        rpcCheck.addEventListener('change', () => {
            localStorage.setItem('sssl_discordRpc', String(rpcCheck.checked));
            syncDiscordRpc();
        });
    }

    if (webhookInput) {
        webhookInput.value = localStorage.getItem('sssl_webhook') || '';
        webhookInput.addEventListener('input', () => {
            localStorage.setItem('sssl_webhook', webhookInput.value.trim());
            pushMonitorConfig();
        });
    }
}

function pushMonitorConfig() {
    const autoDetect = document.getElementById('autoDetectCheck')?.checked ?? true;
    const postAction = document.getElementById('postActionSelect')?.value || 'shutdown';
    const webhookUrl = document.getElementById('webhookInput')?.value.trim() || '';
    callBridge('monitor-config', { autoDetect, postAction, webhookUrl });
}

// ==========================================
// ===== LAN WEB REMOTE SETTINGS ============
// ==========================================
function initLanWebSettings() {
    const check = document.getElementById('lanWebCheck');
    const portInput = document.getElementById('lanWebPort');
    const copyBtn = document.getElementById('btnCopyLanUrl');
    if (!check || !portInput) return;

    const savedPort = localStorage.getItem('sdm_lan_port');
    if (savedPort) portInput.value = savedPort;

    const savedEnabled = localStorage.getItem('sdm_lan_enabled') === 'true';
    check.checked = savedEnabled;

    if (savedEnabled) {
        startLanWebServer(parseInt(portInput.value, 10) || 8080);
    }

    check.addEventListener('change', async () => {
        localStorage.setItem('sdm_lan_enabled', String(check.checked));
        if (check.checked) {
            const port = parseInt(portInput.value, 10) || 8080;
            localStorage.setItem('sdm_lan_port', String(port));
            await startLanWebServer(port);
        } else {
            await callBridge('web-server-stop');
            renderLanPanel({ running: false });
        }
    });

    portInput.addEventListener('change', async () => {
        const port = Math.min(65535, Math.max(1024, parseInt(portInput.value, 10) || 8080));
        portInput.value = port;
        localStorage.setItem('sdm_lan_port', String(port));
        if (check.checked) {
            await startLanWebServer(port);
        }
    });

    copyBtn?.addEventListener('click', () => {
        const url = document.getElementById('lanUrlText')?.innerText || '';
        if (url && navigator.clipboard) {
            navigator.clipboard.writeText(url);
            copyBtn.innerText = t('setLanCopied');
            setTimeout(() => { copyBtn.innerText = t('setLanCopy'); }, 1500);
        }
    });
}

async function startLanWebServer(port) {
    const res = await callBridge('web-server-start', { port });
    if (res) renderLanPanel(res);
}

function renderLanPanel(info) {
    const panel = document.getElementById('lanActivePanel');
    const urlEl = document.getElementById('lanUrlText');
    const qrImg = document.getElementById('lanQrImg');
    const check = document.getElementById('lanWebCheck');
    if (!panel) return;

    if (info && info.running) {
        panel.style.display = 'flex';
        const url = info.lanUrl || info.localUrl;
        if (urlEl) urlEl.innerText = url;
        if (qrImg) {
            qrImg.src = `https://api.qrserver.com/v1/create-qr-code/?size=140x140&bgcolor=10121c&color=ffffff&margin=6&data=${encodeURIComponent(url)}`;
        }
    } else {
        panel.style.display = 'none';
        if (check && info && info.ok === false) check.checked = false;
    }
}

// ==========================================
// ===== WORKING FILTER POPOVER =============
// ==========================================
function initFilterPopover() {
    const btn = document.getElementById('btnFilterToggle');
    const popover = document.getElementById('filterPopover');
    const wrap = document.getElementById('filterDropdownWrap');
    if (!btn || !popover) return;

    btn.addEventListener('click', (e) => {
        e.stopPropagation();
        popover.classList.toggle('open');
    });

    document.addEventListener('click', (e) => {
        if (wrap && !wrap.contains(e.target)) {
            popover.classList.remove('open');
        }
    });

    popover.querySelectorAll('.fp-option').forEach(opt => {
        opt.addEventListener('click', () => {
            currentSort = opt.getAttribute('data-sort');
            syncFilterUI();
            if (activeTabId !== 'tab-library') switchView('tab-library', false);
            renderPosterGrid();
        });
    });

    popover.querySelectorAll('.fp-status-option').forEach(opt => {
        opt.addEventListener('click', () => {
            currentStatusFilter = opt.getAttribute('data-status');
            currentFilter = currentStatusFilter === 'installed' ? 'installed' : 'all';
            syncFilterUI();
            syncTopbarFilterTabs();
            if (activeTabId !== 'tab-library') switchView('tab-library', false);
            renderPosterGrid();
        });
    });

    document.getElementById('btnResetFilters')?.addEventListener('click', () => {
        currentSort = 'az';
        currentStatusFilter = 'all';
        currentFilter = 'all';
        currentSearchQuery = '';
        const topSearch = document.getElementById('topSearchInput');
        if (topSearch) topSearch.value = '';
        syncFilterUI();
        syncTopbarFilterTabs();
        renderPosterGrid();
        popover.classList.remove('open');
    });
}

function syncFilterUI() {
    document.querySelectorAll('.fp-option').forEach(o => {
        o.classList.toggle('active', o.getAttribute('data-sort') === currentSort);
    });
    document.querySelectorAll('.fp-status-option').forEach(o => {
        o.classList.toggle('active', o.getAttribute('data-status') === currentStatusFilter);
    });
    const dot = document.getElementById('filterActiveDot');
    const hasFilter = currentSort !== 'az' || currentStatusFilter !== 'all';
    if (dot) dot.style.display = hasFilter ? 'inline-block' : 'none';
}

// ==========================================
// ===== NAVIGATION =========================
// ==========================================
function switchView(tabId, pushHistory = true) {
    if (!tabId) return;

    document.querySelectorAll('.view-pane').forEach(p => p.classList.remove('active'));
    const targetPane = document.getElementById(tabId);
    if (targetPane) targetPane.classList.add('active');

    document.querySelectorAll('.side-link').forEach(link => {
        const lTab = link.getAttribute('data-tab');
        const lFilter = link.getAttribute('data-filter');
        if (lTab === tabId && (!lFilter || lFilter === currentFilter)) {
            link.classList.add('active');
        } else {
            link.classList.remove('active');
        }
    });

    activeTabId = tabId;

    if (pushHistory && navHistory[historyIndex] !== tabId) {
        navHistory.splice(historyIndex + 1);
        navHistory.push(tabId);
        historyIndex = navHistory.length - 1;
    }

    if (tabId === 'tab-library') {
        renderPosterGrid();
    } else if (tabId === 'tab-system') {
        updateSystemDetails();
    } else if (tabId === 'tab-download') {
        drawSpeedGraph();
    }

    syncDiscordRpc();
}

function navGoBack() {
    if (historyIndex > 0) {
        historyIndex--;
        switchView(navHistory[historyIndex], false);
    }
}

function navGoForward() {
    if (historyIndex < navHistory.length - 1) {
        historyIndex++;
        switchView(navHistory[historyIndex], false);
    }
}

function syncTopbarFilterTabs() {
    const tabAll = document.getElementById('tabFilterAll');
    const tabInst = document.getElementById('tabFilterInstalled');
    const heading = document.getElementById('libraryHeading');

    if (currentFilter === 'installed') {
        tabAll?.classList.remove('active');
        tabInst?.classList.add('active');
        if (heading) heading.innerText = t('headingInstalled');
    } else {
        tabAll?.classList.add('active');
        tabInst?.classList.remove('active');
        if (heading) heading.innerText = t('headingOwned');
    }
}

// ==========================================
// ===== STEAM PROCESS & ACTIVE DOWNLOAD ====
// ==========================================
async function updateSteamInfo() {
    try {
        const info = await callBridge('get-steam-info');
        if (!info) return;
        lastSteamInfo = info;
        renderSteamInfoUI(info);

        // Auto-detect active download
        const autoCheck = document.getElementById('autoDetectCheck')?.checked ?? true;
        if (!tracking && autoCheck) {
            const active = await callBridge('detect-active-download');
            const banner = document.getElementById('autoBanner');
            const dlDot = document.getElementById('activeDlDot');

            if (active && (active.IsActive || active.isActive)) {
                detectedActiveDl = active;
                if (banner) banner.style.display = 'flex';
                if (dlDot) dlDot.style.display = 'inline-block';
                const name = active.GameName || active.gameName;
                const id = active.AppId || active.appId;
                const bannerGame = document.getElementById('autoBannerGameName');
                if (bannerGame) bannerGame.innerText = `${name} (AppID: ${id})`;
            } else {
                detectedActiveDl = null;
                if (banner) banner.style.display = 'none';
                if (dlDot) dlDot.style.display = 'none';
            }
        }
    } catch (e) { }
}

function renderSteamInfoUI(info) {
    const isRunning = info.IsRunning || info.isRunning;
    const personaName = info.PersonaName || info.personaName || 'Steam';
    const pid = info.ProcessId || info.pid;
    const memoryMb = info.MemoryUsageMb || info.memoryMb;
    const steamPath = info.SteamPath || info.steamPath;
    const accountName = info.AccountName || info.accountName;
    const steamId64 = info.SteamId64 || info.steamId64;
    runningSteamAppId = info.RunningAppId || info.runningAppId || 0;

    const sideName = document.getElementById('sidePersonaName');
    const sideStatus = document.getElementById('sideStatusText');
    const brandDot = document.getElementById('brandStatusDot');

    if (isRunning) {
        if (sideName) sideName.innerText = personaName;
        if (sideStatus) sideStatus.innerText = `PID: ${pid} • ${memoryMb} MB • ${t('online')}`;
        if (brandDot) brandDot.className = 'brand-status-dot online';

        document.getElementById('sysSteamStatus').innerText = t('sysConnected');
        document.getElementById('sysSteamPid').innerText = pid;
        document.getElementById('sysSteamRam').innerText = `${memoryMb} MB`;
        document.getElementById('sysSteamPath').innerText = steamPath || '-';
        document.getElementById('sysPersonaName').innerText = personaName;
        document.getElementById('sysAccountName').innerText = accountName || '-';
        document.getElementById('sysSteamId64').innerText = steamId64 || '-';

        const runningName = getGameNameById(String(runningSteamAppId));
        document.getElementById('sysRunningApp').innerText = runningSteamAppId > 0
            ? (runningName ? `${runningName} (${runningSteamAppId})` : `AppID: ${runningSteamAppId}`)
            : t('sysNone');

        const pathInput = document.getElementById('steamPathInput');
        if (pathInput && !pathInput.value && steamPath) {
            pathInput.value = steamPath;
        }
    } else {
        if (sideName) sideName.innerText = t('steamClosed');
        if (sideStatus) sideStatus.innerText = t('processNotFound');
        if (brandDot) brandDot.className = 'brand-status-dot offline';
        document.getElementById('sysSteamStatus').innerText = t('sysDisconnected');
    }
}

function getGameNameById(appId) {
    if (!appId || appId === '0') return '';
    const found = allGames.find(g => String(g.AppId || g.appId) === String(appId));
    return found ? (found.Name || found.name) : '';
}

function applyAutoDownload() {
    if (!detectedActiveDl) return;
    const id = detectedActiveDl.AppId || detectedActiveDl.appId;
    const name = detectedActiveDl.GameName || detectedActiveDl.gameName;
    const mPath = detectedActiveDl.ManifestPath || detectedActiveDl.manifestPath;

    selectGameForDownload(id, name, mPath);
    switchView('tab-download', true);
    startTracking();
}

// ==========================================
// ===== DISCORD RICH PRESENCE (AUTO + 512x512 SQUARE COVER) ==
// ==========================================
function getRpcSquareImageUrl(appId) {
    if (!appId) return '';
    // Resize Steam vertical poster to clean 512x512 square for Discord Rich Presence
    return `https://wsrv.nl/?url=shared.steamstatic.com/store_item_assets/steam/apps/${appId}/library_600x900.jpg&w=512&h=512&fit=cover`;
}

async function syncDiscordRpc() {
    const rpcEnabled = document.getElementById('discordRpcCheck')?.checked ?? true;
    if (!rpcEnabled) {
        await callBridge('update-discord-rpc', { enabled: false });
        return;
    }

    let details = 'SteamDownloadManager (S-D-M)';
    let state = '';
    let largeImageUrl = '';
    let largeImageText = 'SteamDownloadManager (S-D-M)';
    let activityKey = 'idle';

    // Priority 1: Actively tracking a Steam download
    if (tracking && trackingAppId) {
        const gName = selectedGameName || getGameNameById(trackingAppId) || `AppID ${trackingAppId}`;
        const speedStr = lastSpeedMb > 0.01 ? `${lastSpeedMb.toFixed(1)} MB/s` : '--';
        details = t('rpcDownloading', { name: gName });
        state = t('rpcDownloadingState', { pct: lastPercent.toFixed(1), speed: speedStr, eta: lastEtaText });
        largeImageUrl = getRpcSquareImageUrl(trackingAppId);
        largeImageText = gName;
        activityKey = `dl_${trackingAppId}`;
    }
    // Priority 2: Auto-detected active Steam download (even before clicking Start)
    else if (detectedActiveDl && (detectedActiveDl.IsActive || detectedActiveDl.isActive)) {
        const dlId = detectedActiveDl.AppId || detectedActiveDl.appId;
        const dlName = detectedActiveDl.GameName || detectedActiveDl.gameName || `AppID ${dlId}`;
        details = t('rpcDownloading', { name: dlName });
        state = `AppID: ${dlId}`;
        largeImageUrl = getRpcSquareImageUrl(dlId);
        largeImageText = dlName;
        activityKey = `autodetect_${dlId}`;
    }
    // Priority 3: User is currently playing a game on Steam (auto-detected via RunningAppId)
    else if (runningSteamAppId > 0) {
        const gName = getGameNameById(String(runningSteamAppId)) || `AppID ${runningSteamAppId}`;
        details = t('rpcPlaying', { name: gName });
        state = `Steam • AppID ${runningSteamAppId}`;
        largeImageUrl = getRpcSquareImageUrl(runningSteamAppId);
        largeImageText = gName;
        activityKey = `play_${runningSteamAppId}`;
    }
    // Priority 4: Running Speedtest
    else if (speedtestRunning) {
        details = t('rpcSpeedtest');
        state = t('rpcSpeedtestState', {
            down: stLastDown > 0 ? stLastDown.toFixed(1) : '--',
            up: stLastUp > 0 ? stLastUp.toFixed(1) : '--'
        });
        largeImageUrl = getRpcSquareImageUrl(selectedAppId || getFirstInstalledAppId() || '730');
        largeImageText = 'Speedtest';
        activityKey = 'speedtest';
    }
    // Priority 5: Viewing Download Manager with a selected game
    else if (activeTabId === 'tab-download' && selectedAppId) {
        const gName = selectedGameName || `AppID ${selectedAppId}`;
        details = t('rpcViewingDownload', { name: gName });
        state = t('dlStatusIdle');
        largeImageUrl = getRpcSquareImageUrl(selectedAppId);
        largeImageText = gName;
        activityKey = `view_dl_${selectedAppId}`;
    }
    // Priority 6: Browsing Library / System / Settings
    else {
        const installedCount = allGames.filter(g => g.IsInstalled || g.isInstalled).length;
        if (activeTabId === 'tab-system') {
            details = t('rpcViewingSystem');
            state = t('rpcLibraryState', { total: allGames.length, installed: installedCount });
            activityKey = 'system';
        } else if (activeTabId === 'tab-settings') {
            details = t('rpcViewingSettings');
            state = t('rpcLibraryState', { total: allGames.length, installed: installedCount });
            activityKey = 'settings';
        } else {
            details = t('rpcBrowsingLibrary');
            state = t('rpcLibraryState', { total: allGames.length, installed: installedCount });
            activityKey = 'library';
        }
        const coverId = selectedAppId || getFirstInstalledAppId() || '730';
        largeImageUrl = getRpcSquareImageUrl(coverId);
        largeImageText = getGameNameById(coverId) || 'SteamDownloadManager (S-D-M)';
    }

    const res = await callBridge('update-discord-rpc', {
        enabled: true,
        details,
        state,
        largeImageUrl,
        largeImageText,
        activityKey
    });

    if (res) {
        const rpcStatusEl = document.getElementById('sysRpcStatus');
        const rpcUserEl = document.getElementById('sysRpcUser');
        if (rpcStatusEl) {
            rpcStatusEl.innerText = res.connected ? t('sysRpcConnected') : t('sysRpcOffline');
            rpcStatusEl.style.color = res.connected ? 'var(--accent-green)' : 'var(--text-muted)';
        }
        if (rpcUserEl) {
            rpcUserEl.innerText = res.connected && res.user ? res.user : '-';
        }
    }
}

function getFirstInstalledAppId() {
    const inst = allGames.find(g => g.IsInstalled || g.isInstalled);
    return inst ? String(inst.AppId || inst.appId) : '';
}

// ==========================================
// ===== LIBRARY & POSTER GRID ==============
// ==========================================
async function loadLibrary() {
    const grid = document.getElementById('posterGrid');
    if (!grid) return;

    try {
        const games = await callBridge('get-all-games');
        if (Array.isArray(games) && games.length > 0) {
            allGames = games;

            const installedCount = allGames.filter(g => g.IsInstalled || g.isInstalled).length;
            const badgeAll = document.getElementById('badgeAllGames');
            const badgeInst = document.getElementById('badgeInstalledGames');
            if (badgeAll) badgeAll.innerText = allGames.length;
            if (badgeInst) badgeInst.innerText = installedCount;

            renderPosterGrid();
            syncDiscordRpc();
        }
    } catch (e) {
        grid.innerHTML = `<div style="color: var(--danger); padding: 40px;">${escapeHtml(t('libraryError'))}</div>`;
    }
}

function parseSizeGb(sizeStr) {
    if (!sizeStr || sizeStr === '-') return 0;
    const m = String(sizeStr).match(/([\d.,]+)\s*(GB|MB)/i);
    if (!m) return 0;
    const val = parseFloat(m[1].replace(',', '.')) || 0;
    return m[2].toUpperCase() === 'GB' ? val : val / 1024;
}

function renderPosterGrid() {
    const grid = document.getElementById('posterGrid');
    if (!grid) return;

    let filtered = [...allGames];

    // Status Filter
    if (currentStatusFilter === 'installed') {
        filtered = filtered.filter(g => g.IsInstalled || g.isInstalled);
    } else if (currentStatusFilter === 'not-installed') {
        filtered = filtered.filter(g => !(g.IsInstalled || g.isInstalled));
    }

    // Search Query
    if (currentSearchQuery) {
        filtered = filtered.filter(g => {
            const name = (g.Name || g.name || '').toLowerCase();
            const id = String(g.AppId || g.appId || '');
            return name.includes(currentSearchQuery) || id.includes(currentSearchQuery);
        });
    }

    // Sort
    filtered.sort((a, b) => {
        const nameA = (a.Name || a.name || '').toLowerCase();
        const nameB = (b.Name || b.name || '').toLowerCase();
        const instA = (a.IsInstalled || a.isInstalled) ? 1 : 0;
        const instB = (b.IsInstalled || b.isInstalled) ? 1 : 0;

        if (currentSort === 'za') return nameB.localeCompare(nameA);
        if (currentSort === 'installed') {
            if (instB !== instA) return instB - instA;
            return nameA.localeCompare(nameB);
        }
        if (currentSort === 'size') {
            const sizeDiff = parseSizeGb(b.SizeFormatted || b.sizeFormatted) - parseSizeGb(a.SizeFormatted || a.sizeFormatted);
            if (sizeDiff !== 0) return sizeDiff;
            return nameA.localeCompare(nameB);
        }
        return nameA.localeCompare(nameB);
    });

    const totalCountEl = document.getElementById('libraryTotalCount');
    if (totalCountEl) totalCountEl.innerText = t('gamesCount', { n: filtered.length });

    grid.innerHTML = '';

    if (filtered.length === 0) {
        grid.innerHTML = `<div style="grid-column: 1/-1; color: var(--text-muted); text-align: center; padding: 60px;">${escapeHtml(t('noResults'))}</div>`;
        return;
    }

    const frag = document.createDocumentFragment();
    filtered.forEach(game => {
        const appId = game.AppId || game.appId;
        const name = game.Name || game.name;
        const isInstalled = game.IsInstalled || game.isInstalled;
        const sizeFormatted = game.SizeFormatted || game.sizeFormatted || '-';
        const mPath = game.ManifestPath || game.manifestPath || '';

        const posterUrl = `https://shared.steamstatic.com/store_item_assets/steam/apps/${appId}/library_600x900.jpg`;

        const card = document.createElement('div');
        card.className = 'poster-card' + (String(appId) === String(selectedAppId) ? ' selected' : '');
        card.setAttribute('data-appid', appId);

        card.innerHTML = `
            <div class="poster-img-wrap">
                <img class="poster-img" src="${posterUrl}" loading="lazy" alt="${escapeHtml(name)}" onerror="onPosterImageError(this, '${appId}', '${escapeAttr(name)}')">
                ${isInstalled ? `<span class="poster-badge badge-inst">${escapeHtml(t('badgeInstalled'))}</span>` : ''}
            </div>
            <div class="poster-title" title="${escapeHtml(name)}">${escapeHtml(name)}</div>
            <div class="poster-sub">${isInstalled ? escapeHtml(sizeFormatted) : 'AppID: ' + escapeHtml(appId)}</div>
        `;

        card.addEventListener('click', () => {
            document.querySelectorAll('.poster-card').forEach(c => c.classList.remove('selected'));
            card.classList.add('selected');
            selectGameForDownload(appId, name, mPath);
        });

        card.addEventListener('dblclick', () => {
            selectGameForDownload(appId, name, mPath);
            switchView('tab-download', true);
            addLog(t('logSelected', { name, id: appId }));
        });

        frag.appendChild(card);
    });
    grid.appendChild(frag);
}

window.onPosterImageError = function (img, appId, gameName) {
    if (!img.dataset.failedOnce) {
        img.dataset.failedOnce = 'true';
        img.src = `https://cdn.cloudflare.steamstatic.com/steam/apps/${appId}/header.jpg`;
    } else {
        const wrap = img.parentElement;
        if (wrap) {
            wrap.innerHTML = `
                <div style="width:100%;height:100%;display:flex;flex-direction:column;align-items:center;justify-content:center;padding:12px;text-align:center;background:linear-gradient(145deg,#1A1E32,#0E101B);gap:8px;">
                    <svg style="width:28px;height:28px;stroke:#64748B;stroke-width:1.7;fill:none;" viewBox="0 0 24 24">
                        <path d="M6 11h4m-2-2v4m7-3h.01m2.99 2h.01M6.5 19l2.2-6.5a2 2 0 011.9-1.5h2.8a2 2 0 011.9 1.5L17.5 19M5 7h14a3 3 0 013 3v4a5 5 0 01-5 5H7a5 5 0 01-5-5v-4a3 3 0 013-3z"/>
                    </svg>
                    <span style="font-size:11px;font-weight:700;color:#94A3B8;line-height:1.25;overflow:hidden;display:-webkit-box;-webkit-line-clamp:3;-webkit-box-orient:vertical;">${escapeHtml(gameName)}</span>
                </div>
            `;
        }
    }
};

function selectGameForDownload(appId, name, mPath) {
    selectedAppId = String(appId);
    selectedGameName = name;

    const input = document.getElementById('appIdInput');
    const label = document.getElementById('gameLabel');
    const chip = document.getElementById('dlAppIdChip');
    const poster = document.getElementById('dlPosterImg');
    const fallback = document.getElementById('dlPosterFallback');
    const fallbackName = document.getElementById('dlPosterFallbackName');

    if (input) input.value = appId;
    if (label) label.innerText = name;
    if (chip) {
        chip.innerText = `AppID: ${appId}`;
        chip.style.display = 'inline-block';
    }
    if (fallbackName) fallbackName.innerText = name;

    if (poster && fallback) {
        poster.style.display = 'none';
        fallback.style.display = 'flex';
        poster.dataset.triedHeader = '';

        poster.onload = () => {
            poster.style.display = 'block';
            fallback.style.display = 'none';
        };
        poster.onerror = () => {
            if (!poster.dataset.triedHeader) {
                poster.dataset.triedHeader = '1';
                poster.src = `https://cdn.cloudflare.steamstatic.com/steam/apps/${appId}/header.jpg`;
            } else {
                poster.style.display = 'none';
                fallback.style.display = 'flex';
            }
        };
        poster.src = `https://shared.steamstatic.com/store_item_assets/steam/apps/${appId}/library_600x900.jpg`;
    }

    syncDiscordRpc();
}

function onAppIdManualInput() {
    const id = document.getElementById('appIdInput')?.value.trim();
    if (/^\d+$/.test(id)) {
        const found = allGames.find(g => String(g.AppId || g.appId) === id);
        if (found) {
            selectGameForDownload(id, found.Name || found.name, found.ManifestPath || found.manifestPath);
        } else {
            selectGameForDownload(id, `Steam App ${id}`, '');
        }
    }
}

// ==========================================
// ===== DOWNLOAD MONITOR & SMART SHUTDOWN ==
// ==========================================
function updateDownloadStatePill(state = null) {
    const pill = document.getElementById('dlStatePill');
    if (!pill) return;
    if (state === 'done') {
        pill.className = 'dl-state-pill done';
        pill.innerText = t('dlStatusDone');
    } else if (tracking) {
        pill.className = 'dl-state-pill active';
        pill.innerText = t('dlStatusTracking');
    } else {
        pill.className = 'dl-state-pill idle';
        pill.innerText = t('dlStatusIdle');
    }
}

function syncDownloadButtons() {
    const btnStart = document.getElementById('btnStartTracking');
    const btnStop = document.getElementById('btnStopTracking');
    const btnCancel = document.getElementById('btnCancelAction');
    const input = document.getElementById('appIdInput');

    if (btnStart) btnStart.style.display = tracking ? 'none' : 'inline-flex';
    if (btnStop) btnStop.style.display = tracking ? 'inline-flex' : 'none';
    if (btnCancel) btnCancel.style.display = powerActionActive ? 'inline-flex' : 'none';
    if (input) input.disabled = tracking;
}

let lastLiveDownloadState = null;

function applyLiveDownloadState(s) {
    if (!s) return;
    lastLiveDownloadState = s;

    tracking = !!s.IsTracking;
    powerActionActive = !!s.PowerCountdownActive;

    const dlDot = document.getElementById('activeDlDot');
    if (dlDot) dlDot.style.display = (s.HasActiveDownload || s.IsTracking) ? 'inline-block' : 'none';

    const banner = document.getElementById('autoBanner');
    if (s.HasActiveDownload && !s.IsTracking && s.AppId) {
        detectedActiveDl = { AppId: s.AppId, GameName: s.GameName, ManifestPath: s.ManifestPath, IsActive: true };
        if (banner) banner.style.display = 'flex';
        const bg = document.getElementById('autoBannerGameName');
        if (bg) bg.innerText = `${s.GameName} (AppID: ${s.AppId})`;
    } else {
        if (!s.HasActiveDownload) detectedActiveDl = null;
        if (banner) banner.style.display = 'none';
    }

    // If tracking or active download detected and nothing manually selected yet, bind UI to it
    if ((s.IsTracking || s.HasActiveDownload) && s.AppId && String(selectedAppId) !== String(s.AppId)) {
        selectGameForDownload(s.AppId, s.GameName || `AppID ${s.AppId}`, s.ManifestPath || '');
    }

    if (s.IsTracking) {
        trackingAppId = s.AppId;
        lastPercent = s.Percent || 0;
        lastSpeedMb = s.SpeedMb || 0;
        peakSpeedMb = s.PeakSpeedMb || 0;
        lastEtaText = s.EtaText || '--:--:--';

        const pctEl = document.getElementById('percentVal');
        const progEl = document.getElementById('progressFluid');
        const sizeEl = document.getElementById('sizeVal');
        const speedEl = document.getElementById('dlSpeedVal');
        const etaEl = document.getElementById('dlEtaVal');
        const peakEl = document.getElementById('peakSpeedText');

        if (pctEl) pctEl.innerText = `%${lastPercent.toFixed(1)}`;
        if (progEl) progEl.style.width = `${lastPercent}%`;
        if (sizeEl) sizeEl.innerText = `${((s.DoneBytes || 0) / 1048576).toFixed(1)} / ${((s.TotalBytes || 0) / 1048576).toFixed(1)} MB`;
        if (speedEl) speedEl.innerText = lastSpeedMb > 0.01 ? `${lastSpeedMb.toFixed(2)} MB/s` : '--';
        if (etaEl) etaEl.innerText = lastEtaText;
        if (peakEl) peakEl.innerText = t('dlPeakSpeed', { v: peakSpeedMb.toFixed(2) });

        speedGraphPoints.push(lastSpeedMb);
        if (speedGraphPoints.length > 40) speedGraphPoints.shift();
        if (activeTabId === 'tab-download') drawSpeedGraph();
    }

    // Sync post action dropdown if changed from Mobile LAN Web UI
    const postSel = document.getElementById('postActionSelect');
    if (postSel && s.PostAction && postSel.value !== s.PostAction) {
        postSel.value = s.PostAction;
    }

    // Sync sidebar power countdown
    const sideCd = document.getElementById('sideCountdown');
    const sideCdTime = document.getElementById('sideCountdownTime');
    if (sideCd) sideCd.style.display = s.PowerCountdownActive ? 'block' : 'none';
    if (sideCdTime && s.PowerCountdownActive) {
        const lbl = s.PowerCountdownLabel === 'Sleep' ? t('labelSleep') : t('labelShutdown');
        sideCdTime.innerText = `${s.PowerCountdownSeconds}s (${lbl})`;
    }

    // State Pill
    const pill = document.getElementById('dlStatePill');
    if (pill) {
        if (s.DownloadState === 'Completed') {
            pill.className = 'dl-state-pill done';
            pill.innerText = t('dlStatusDone');
        } else if (s.DownloadState === 'Paused') {
            pill.className = 'dl-state-pill paused';
            pill.innerText = t('dlStatusPaused');
        } else if (s.DownloadState === 'Staging') {
            pill.className = 'dl-state-pill active';
            pill.innerText = t('dlStatusStaging');
        } else if (s.IsTracking || s.DownloadState === 'Downloading') {
            pill.className = 'dl-state-pill active';
            pill.innerText = t('dlStatusTracking');
        } else {
            pill.className = 'dl-state-pill idle';
            pill.innerText = t('dlStatusIdle');
        }
    }

    syncDownloadButtons();
}

async function startTracking() {
    if (tracking) return;

    const appId = document.getElementById('appIdInput')?.value.trim();
    if (!/^\d+$/.test(appId)) {
        alert(t('alertInvalidAppId'));
        return;
    }

    const match = allGames.find(g => String(g.AppId || g.appId) === appId && (g.IsInstalled || g.isInstalled));
    const mPath = match ? (match.ManifestPath || match.manifestPath) : '';
    const gName = selectedGameName || (match ? (match.Name || match.name) : '');

    pushMonitorConfig();
    const ok = await callBridge('monitor-start', { appId, gameName: gName, manifestPath: mPath });
    if (!ok) {
        alert(t('alertNoManifest'));
        return;
    }

    speedGraphPoints = new Array(40).fill(0);
    addLog(t('logStarted', { name: gName || appId, id: appId }));
    syncDiscordRpc();
}

function stopTracking(msg) {
    callBridge('monitor-stop', { reason: msg || '' });
    tracking = false;
    syncDownloadButtons();
    if (msg) addLog(msg);
    syncDiscordRpc();
}

function cancelPowerAction() {
    if (!powerActionActive) return;
    callBridge('power-cancel');
    powerActionActive = false;
    syncDownloadButtons();
    const sideCd = document.getElementById('sideCountdown');
    if (sideCd) sideCd.style.display = 'none';
    addLog(t('logPowerCancelled'));
}

// ==========================================
// ===== DOWNLOAD SPEED GRAPH (CANVAS) ======
// ==========================================
function drawSpeedGraph() {
    const canvas = document.getElementById('speedCanvas');
    if (!canvas) return;
    const ctx = canvas.getContext('2d');
    const w = canvas.width = canvas.clientWidth || 500;
    const h = canvas.height = 68;

    ctx.clearRect(0, 0, w, h);

    const max = Math.max(1, ...speedGraphPoints);
    const step = w / (speedGraphPoints.length - 1);

    const gradient = ctx.createLinearGradient(0, 0, 0, h);
    gradient.addColorStop(0, 'rgba(16, 185, 129, 0.35)');
    gradient.addColorStop(1, 'rgba(16, 185, 129, 0.0)');

    ctx.beginPath();
    ctx.moveTo(0, h);
    speedGraphPoints.forEach((val, i) => {
        const x = i * step;
        const y = h - ((val / max) * (h - 10));
        ctx.lineTo(x, y);
    });
    ctx.lineTo(w, h);
    ctx.closePath();
    ctx.fillStyle = gradient;
    ctx.fill();

    ctx.beginPath();
    speedGraphPoints.forEach((val, i) => {
        const x = i * step;
        const y = h - ((val / max) * (h - 10));
        if (i === 0) ctx.moveTo(x, y);
        else ctx.lineTo(x, y);
    });
    ctx.strokeStyle = '#10B981';
    ctx.lineWidth = 2;
    ctx.stroke();
}

// ==========================================
// ===== LIVE ANIMATED NEEDLE SPEEDTEST =====
// ==========================================
const ST_SCALE_STOPS = [0, 5, 10, 25, 50, 100, 250, 500, 1000];
const ST_CX = 160;
const ST_CY = 160;
const ST_R = 118;
const ST_START_DEG = 150;
const ST_SWEEP_DEG = 240;

function polarToCartesian(cx, cy, r, deg) {
    const rad = (deg * Math.PI) / 180;
    return { x: cx + r * Math.cos(rad), y: cy + r * Math.sin(rad) };
}

function describeArc(cx, cy, r, startDeg, endDeg) {
    const start = polarToCartesian(cx, cy, r, startDeg);
    const end = polarToCartesian(cx, cy, r, endDeg);
    const largeArc = endDeg - startDeg > 180 ? 1 : 0;
    return `M ${start.x.toFixed(2)} ${start.y.toFixed(2)} A ${r} ${r} 0 ${largeArc} 1 ${end.x.toFixed(2)} ${end.y.toFixed(2)}`;
}

// Map Mbps smoothly onto non-linear scale stops [0,5,10,25,50,100,250,500,1000]
function mbpsToRatio(mbps) {
    if (mbps <= 0) return 0;
    const maxStop = ST_SCALE_STOPS[ST_SCALE_STOPS.length - 1];
    if (mbps >= maxStop) return 1;
    for (let i = 0; i < ST_SCALE_STOPS.length - 1; i++) {
        const lo = ST_SCALE_STOPS[i];
        const hi = ST_SCALE_STOPS[i + 1];
        if (mbps >= lo && mbps <= hi) {
            const segFrac = (mbps - lo) / (hi - lo);
            return (i + segFrac) / (ST_SCALE_STOPS.length - 1);
        }
    }
    return 0;
}

function initSpeedometerDial() {
    const track = document.getElementById('stTrackArc');
    const ticksGroup = document.getElementById('stTicksGroup');
    if (!track || !ticksGroup) return;

    track.setAttribute('d', describeArc(ST_CX, ST_CY, ST_R, ST_START_DEG, ST_START_DEG + ST_SWEEP_DEG));

    let ticksHtml = '';
    ST_SCALE_STOPS.forEach((val, idx) => {
        const ratio = idx / (ST_SCALE_STOPS.length - 1);
        const deg = ST_START_DEG + ratio * ST_SWEEP_DEG;
        const pOuter = polarToCartesian(ST_CX, ST_CY, ST_R - 12, deg);
        const pInner = polarToCartesian(ST_CX, ST_CY, ST_R - 20, deg);
        const pLabel = polarToCartesian(ST_CX, ST_CY, ST_R - 34, deg);

        ticksHtml += `<line x1="${pOuter.x.toFixed(1)}" y1="${pOuter.y.toFixed(1)}" x2="${pInner.x.toFixed(1)}" y2="${pInner.y.toFixed(1)}" stroke="rgba(255,255,255,0.22)" stroke-width="2" stroke-linecap="round"/>`;
        ticksHtml += `<text x="${pLabel.x.toFixed(1)}" y="${pLabel.y.toFixed(1)}" class="st-tick-label">${val === 1000 ? '1G' : val}</text>`;
    });
    ticksGroup.innerHTML = ticksHtml;

    renderDialAt(0);
}

function renderDialAt(mbps) {
    const ratio = mbpsToRatio(mbps);
    const endDeg = ST_START_DEG + Math.max(0.002, ratio) * ST_SWEEP_DEG;

    const valArc = document.getElementById('stValueArc');
    if (valArc) {
        valArc.setAttribute('d', ratio > 0.002 ? describeArc(ST_CX, ST_CY, ST_R, ST_START_DEG, endDeg) : '');
        valArc.setAttribute('stroke', stMode === 'up' ? 'url(#stArcGradUp)' : 'url(#stArcGradDown)');
    }

    const needle = document.getElementById('stNeedleGroup');
    if (needle) {
        // -120° = 0 Mbps, +120° = 1000 Mbps
        const angle = -120 + ratio * 240;
        needle.setAttribute('transform', `rotate(${angle.toFixed(2)} ${ST_CX} ${ST_CY})`);
    }
}

function startNeedleAnimationLoop() {
    if (stNeedleAnimId) cancelAnimationFrame(stNeedleAnimId);
    const loop = () => {
        stDisplayMbps += (stTargetMbps - stDisplayMbps) * 0.14;
        if (Math.abs(stTargetMbps - stDisplayMbps) < 0.02) stDisplayMbps = stTargetMbps;
        renderDialAt(stDisplayMbps);
        const numEl = document.getElementById('stNumText');
        if (numEl && speedtestRunning) {
            numEl.innerText = stDisplayMbps.toFixed(1);
        }
        if (speedtestRunning || Math.abs(stTargetMbps - stDisplayMbps) > 0.05) {
            stNeedleAnimId = requestAnimationFrame(loop);
        } else {
            stNeedleAnimId = null;
        }
    };
    stNeedleAnimId = requestAnimationFrame(loop);
}

function drawSpeedtestSparkline() {
    const canvas = document.getElementById('stLiveCanvas');
    if (!canvas) return;
    const ctx = canvas.getContext('2d');
    const w = canvas.width = canvas.clientWidth || 560;
    const h = canvas.height = 58;
    ctx.clearRect(0, 0, w, h);

    const max = Math.max(10, ...stSparkPoints);
    const step = w / (stSparkPoints.length - 1);
    const strokeCol = stMode === 'up' ? '#F59E0B' : '#10B981';
    const fillTop = stMode === 'up' ? 'rgba(245, 158, 11, 0.30)' : 'rgba(16, 185, 129, 0.30)';

    const grad = ctx.createLinearGradient(0, 0, 0, h);
    grad.addColorStop(0, fillTop);
    grad.addColorStop(1, 'rgba(0,0,0,0)');

    ctx.beginPath();
    ctx.moveTo(0, h);
    stSparkPoints.forEach((v, i) => {
        const x = i * step;
        const y = h - ((v / max) * (h - 10));
        ctx.lineTo(x, y);
    });
    ctx.lineTo(w, h);
    ctx.closePath();
    ctx.fillStyle = grad;
    ctx.fill();

    ctx.beginPath();
    stSparkPoints.forEach((v, i) => {
        const x = i * step;
        const y = h - ((v / max) * (h - 10));
        if (i === 0) ctx.moveTo(x, y);
        else ctx.lineTo(x, y);
    });
    ctx.strokeStyle = strokeCol;
    ctx.lineWidth = 2;
    ctx.stroke();
}

async function toggleSpeedtest() {
    if (speedtestRunning) {
        if (speedtestAbort) speedtestAbort.abort();
        if (activeUploadXhr) {
            try { activeUploadXhr.abort(); } catch { }
            activeUploadXhr = null;
        }
        speedtestRunning = false;
        stTargetMbps = 0;
        document.getElementById('stBtnLabel').innerText = t('stStartBtn');
        document.getElementById('stStateText').innerText = t('stCancelled');
        syncDiscordRpc();
        return;
    }

    speedtestRunning = true;
    speedtestAbort = new AbortController();
    const signal = speedtestAbort.signal;

    stLastDown = 0;
    stLastUp = 0;
    stTargetMbps = 0;
    stDisplayMbps = 0;
    stMode = 'down';
    stSparkPoints = new Array(50).fill(0);
    drawSpeedtestSparkline();

    document.getElementById('stBtnLabel').innerText = t('stStopBtn');
    document.getElementById('stPingText').innerText = '-- ms';
    document.getElementById('stJitterText').innerText = '-- ms';
    document.getElementById('stDownloadText').innerText = '-- Mbps';
    document.getElementById('stUploadText').innerText = '-- Mbps';
    document.getElementById('stNumText').innerText = '0.0';

    startNeedleAnimationLoop();
    syncDiscordRpc();

    try {
        // ==========================================
        // PHASE 1: LIVE PING & JITTER (6 probes)
        // ==========================================
        document.getElementById('stStateText').innerText = t('stMeasuringPing');
        const pings = [];
        for (let i = 0; i < 6; i++) {
            if (signal.aborted) throw new Error('aborted');
            const t0 = performance.now();
            await fetch(`https://speed.cloudflare.com/__down?bytes=0&r=${Date.now()}_${i}`, { signal, cache: 'no-store' });
            const ms = performance.now() - t0;
            pings.push(ms);

            const avgPing = pings.reduce((a, b) => a + b, 0) / pings.length;
            document.getElementById('stPingText').innerText = `${Math.round(avgPing)} ms`;
            if (pings.length > 1) {
                let diffs = 0;
                for (let j = 1; j < pings.length; j++) diffs += Math.abs(pings[j] - pings[j - 1]);
                const jitter = diffs / (pings.length - 1);
                document.getElementById('stJitterText').innerText = `${jitter.toFixed(1)} ms`;
            }
            await new Promise(r => setTimeout(r, 140));
        }

        // ==========================================
        // PHASE 2: SUSTAINED LIVE DOWNLOAD (~7.5s)
        // ==========================================
        stMode = 'down';
        stSparkPoints = new Array(50).fill(0);
        document.getElementById('stStateText').innerText = t('stMeasuringDown');

        const DOWN_DURATION_MS = 7500;
        const downStart = performance.now();
        let downTotalBytes = 0;
        let lastSampleTime = downStart;
        let lastSampleBytes = 0;
        const downSamples = [];

        while (performance.now() - downStart < DOWN_DURATION_MS && !signal.aborted) {
            const res = await fetch(`https://speed.cloudflare.com/__down?bytes=8000000&r=${Date.now()}`, { signal, cache: 'no-store' });
            const reader = res.body.getReader();
            while (true) {
                const { done, value } = await reader.read();
                if (done || signal.aborted) break;
                downTotalBytes += value.length;

                const now = performance.now();
                const dt = (now - lastSampleTime) / 1000;
                if (dt >= 0.14) {
                    const instMbps = ((downTotalBytes - lastSampleBytes) * 8) / (dt * 1000000);
                    const elapsedTotal = (now - downStart) / 1000;
                    const avgMbps = (downTotalBytes * 8) / (elapsedTotal * 1000000);
                    const smoothMbps = (instMbps * 0.65) + (avgMbps * 0.35);

                    stTargetMbps = smoothMbps;
                    stLastDown = avgMbps;
                    downSamples.push(smoothMbps);
                    document.getElementById('stDownloadText').innerText = `${avgMbps.toFixed(1)} Mbps`;

                    stSparkPoints.push(smoothMbps);
                    if (stSparkPoints.length > 50) stSparkPoints.shift();
                    drawSpeedtestSparkline();

                    lastSampleTime = now;
                    lastSampleBytes = downTotalBytes;
                }
                if (now - downStart >= DOWN_DURATION_MS) {
                    try { reader.cancel(); } catch { }
                    break;
                }
            }
        }

        const finalDown = (downTotalBytes * 8) / (((performance.now() - downStart) / 1000) * 1000000);
        stLastDown = finalDown;
        document.getElementById('stDownloadText').innerText = `${finalDown.toFixed(1)} Mbps`;

        // Brief settle before Upload
        stTargetMbps = 0;
        await new Promise(r => setTimeout(r, 500));
        if (signal.aborted) throw new Error('aborted');

        // ==========================================
        // PHASE 3: SUSTAINED LIVE UPLOAD (~7.5s via XHR progress)
        // ==========================================
        stMode = 'up';
        stSparkPoints = new Array(50).fill(0);
        drawSpeedtestSparkline();
        document.getElementById('stStateText').innerText = t('stMeasuringUp');

        const UP_DURATION_MS = 7500;
        const upStart = performance.now();
        let upCompletedBytes = 0;
        const chunkPayload = new Uint8Array(2000000); // 2 MB per chunk for continuous live progress

        while (performance.now() - upStart < UP_DURATION_MS && !signal.aborted) {
            await new Promise((resolve, reject) => {
                const xhr = new XMLHttpRequest();
                activeUploadXhr = xhr;
                let chunkStart = performance.now();
                let prevLoaded = 0;
                let prevTime = chunkStart;

                xhr.open('POST', `https://speed.cloudflare.com/__up?r=${Date.now()}`, true);

                xhr.upload.onprogress = (ev) => {
                    if (signal.aborted) {
                        xhr.abort();
                        return;
                    }
                    const now = performance.now();
                    const dt = (now - prevTime) / 1000;
                    const loadedDelta = ev.loaded - prevLoaded;
                    const totalSoFar = upCompletedBytes + ev.loaded;
                    const totalElapsed = Math.max(0.1, (now - upStart) / 1000);

                    if (dt >= 0.12 && loadedDelta > 0) {
                        const instMbps = (loadedDelta * 8) / (dt * 1000000);
                        const avgMbps = (totalSoFar * 8) / (totalElapsed * 1000000);
                        const smoothMbps = (instMbps * 0.55) + (avgMbps * 0.45);

                        stTargetMbps = smoothMbps;
                        stLastUp = avgMbps;
                        document.getElementById('stUploadText').innerText = `${avgMbps.toFixed(1)} Mbps`;

                        stSparkPoints.push(smoothMbps);
                        if (stSparkPoints.length > 50) stSparkPoints.shift();
                        drawSpeedtestSparkline();

                        prevLoaded = ev.loaded;
                        prevTime = now;
                    }

                    if (now - upStart >= UP_DURATION_MS) {
                        upCompletedBytes += ev.loaded;
                        xhr.abort();
                        resolve();
                    }
                };

                xhr.onload = () => {
                    upCompletedBytes += chunkPayload.length;
                    activeUploadXhr = null;
                    resolve();
                };

                xhr.onerror = () => {
                    activeUploadXhr = null;
                    reject(new Error('upload_error'));
                };

                xhr.onabort = () => {
                    activeUploadXhr = null;
                    resolve();
                };

                xhr.send(chunkPayload);
            });
        }

        const finalUp = (upCompletedBytes * 8) / (Math.max(0.1, (performance.now() - upStart) / 1000) * 1000000);
        stLastUp = finalUp;
        document.getElementById('stUploadText').innerText = `${finalUp.toFixed(1)} Mbps`;

        // Finish: settle needle to final download speed
        stMode = 'down';
        stTargetMbps = finalDown;
        document.getElementById('stNumText').innerText = finalDown.toFixed(1);
        document.getElementById('stStateText').innerText = t('stCompleted');
    } catch (e) {
        if (!signal.aborted) {
            document.getElementById('stStateText').innerText = t('stFailed');
            stTargetMbps = 0;
        }
    } finally {
        speedtestRunning = false;
        activeUploadXhr = null;
        document.getElementById('stBtnLabel').innerText = t('stStartBtn');
        syncDiscordRpc();
    }
}

// ==========================================
// ===== SYSTEM & DISKS =====================
// ==========================================
async function updateSystemDetails() {
    try {
        const [disks, rpc] = await Promise.all([
            callBridge('get-disk-info'),
            callBridge('get-rpc-status')
        ]);

        const container = document.getElementById('diskListContainer');
        if (Array.isArray(disks) && disks.length > 0 && container) {
            container.innerHTML = disks.map(d => {
                const total = ((d.Used || d.used) + (d.Free || d.free)) / 1024 / 1024 / 1024;
                const free = (d.Free || d.free) / 1024 / 1024 / 1024;
                const name = d.Name || d.name;
                const usedPct = total > 0 ? Math.round(((total - free) / total) * 100) : 0;
                return `<div class="sys-item">
                    <span class="sys-label">${escapeHtml(t('sysDrive'))} [${escapeHtml(name)}:]</span>
                    <span class="sys-val">${escapeHtml(t('sysFreeOfTotal', { free: free.toFixed(1), total: total.toFixed(1), pct: usedPct }))}</span>
                </div>`;
            }).join('');
        }

        if (rpc) {
            const rpcStatusEl = document.getElementById('sysRpcStatus');
            const rpcUserEl = document.getElementById('sysRpcUser');
            if (rpcStatusEl) {
                rpcStatusEl.innerText = rpc.connected ? t('sysRpcConnected') : t('sysRpcOffline');
                rpcStatusEl.style.color = rpc.connected ? 'var(--accent-green)' : 'var(--text-muted)';
            }
            if (rpcUserEl) {
                rpcUserEl.innerText = rpc.connected && rpc.user ? rpc.user : '-';
            }
        }
    } catch (e) { }
}

// ==========================================
// ===== LOG & HELPERS ======================
// ==========================================
function addLog(msg) {
    const list = document.getElementById('logList');
    if (!list) return;
    const now = new Date();
    const timeStr = now.toTimeString().split(' ')[0];
    const item = document.createElement('div');
    item.className = 'log-row';
    item.innerHTML = `<span class="log-tag">[${timeStr}]</span> ${escapeHtml(msg)}`;
    list.prepend(item);
}

function clearActivityLog() {
    const list = document.getElementById('logList');
    if (!list) return;
    list.innerHTML = `<div class="log-row"><span class="log-tag">[--:--:--]</span> ${escapeHtml(t('dlLogReady'))}</div>`;
}

function escapeHtml(str) {
    return String(str).replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
}

function escapeAttr(str) {
    return String(str).replace(/\\/g, '\\\\').replace(/'/g, "\\'").replace(/"/g, '&quot;');
}
