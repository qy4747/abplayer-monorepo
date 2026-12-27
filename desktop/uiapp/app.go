package uiapp

import (
	"context"
	"errors"
	"fmt"
	"net/netip"
	"os"
	"path/filepath"
	"reflect"
	"slices"
	"strings"
	"sync"
	"time"

	"github.com/egoist/mygo"
	"github.com/egoist/mygo/ui"

	"ab-player-desktop/internal/adb"
	"ab-player-desktop/internal/apk"
	"ab-player-desktop/internal/avm"
	"ab-player-desktop/internal/bootstrap"
	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/embedded"
	"ab-player-desktop/internal/qrcode"
	"ab-player-desktop/internal/service"
	"ab-player-desktop/internal/spatial"
	"ab-player-desktop/internal/syncpush"
)

// Only TabSpatial and TabAvm index App.power. PC folders share the AVM
// service. The visual order lives in topDockItems.
type NavTab int

const (
	TabSpatial NavTab = iota
	TabAvm
	TabSync
	TabCache
	TabPCFolders
)

// App is the thread-safe desktop state orchestrator backing the MyGo native GPU view.
type App struct {
	mu             sync.Mutex
	avmProbeMu     sync.Mutex
	spatialProbeMu sync.Mutex
	hwProbeMu      sync.Mutex
	itemsMu        sync.Mutex
	saveMu         sync.Mutex
	saves          sync.WaitGroup
	authMu         sync.Mutex
	authGen        uint64
	win            *mygo.Window
	openDialog     func(mygo.OpenDialogOptions) ([]string, error)
	openURL        func(string) error
	spatialManaged func() bool

	settings         config.Settings
	draft            settingsDraft
	tab              NavTab
	settingsOpen     bool
	background       bool
	settingsAdvanced bool
	avmAdvanced      bool
	avmAgeConfirmed  bool
	tools            toolChecks
	power            [2]powerAction
	prepCancel       context.CancelFunc
	prepDone         chan struct{}
	prepGen          uint64
	onboard          onboardState
	// The 3D service reads its GPU profile at launch only.
	gpuProfilePending       bool
	pendingSpatialPrompted  bool
	pendingSpatialModal     bool
	pendingSpatialSyncTried bool

	// Clients & Supervisors
	runtimeManager *bootstrap.RuntimeManager
	adbClient      *adb.Client
	spatialClient  *spatial.Client
	spatialManager *spatial.Manager
	avmManager     *avm.Manager
	apkUpdater     *apk.Updater
	biliClient     *syncpush.BiliClient

	// Live headset ADB state
	adbAvailable       bool
	adbEnumerated      bool
	adbTransientMisses int
	devices            []adb.Device
	adbAuthBusy     bool
	adbAuthStatus   string
	adbRepairBusy   bool
	adbRepairStatus string

	// Live Spatial 3D + Cache + Buffering Progress state
	spatialOnline   bool
	spatialHealth   spatial.HealthResponse
	queue           queueSnapshot
	queueLists      [3]ui.ListState // UI thread only. Per-filter scroll positions.
	spatialCache    spatial.CacheUsage
	diskCache       spatial.DiskCacheSummary
	fpsHistory      []float64
	cacheFilter     int // 0=全部 1=转换中 2=已固定
	jobMode         spatial.JobMode
	submitQuality   string // "quality" | "fast"
	showSpatialLogs bool
	ytdlpBusy       bool
	ytdlpStatus     string

	// Live AVM state
	avmOnline          bool
	avmBranch          string
	avmHealth          avm.HealthInfo
	avmInfo            avm.ServerInfo
	avmInfoOrigin      string
	avmStatsGeneration uint64
	avmMovies          *int
	folders            libraryFoldersState
	showAvmLogs        bool
	rebuildWebUI       bool
	revealToken        bool

	// Live APK & Desktop release state
	desktopVersion         string
	desktopVersionCode     int
	releaseInfo            *apk.ReleaseInfo
	releaseLoading         bool
	releaseErr             string
	desktopUpdateDismissed bool
	lastReleaseAttempt     time.Time
	nowFunc                func() time.Time
	apkScanner             apk.LocalScanner
	localAPKs              apk.LocalAPKs
	apkLocalSource         *apk.LocalAPK
	apkTargetSerial        string
	apkTargetPico          bool
	apkBusy                bool
	apkCancel              context.CancelFunc
	apkStage               string
	apkProgress            float64
	apkProgressUntil       time.Time
	apkSpeed               string
	apkLastResult          string

	// Live Sync / Bilibili QR / Pairing state
	lanAddrs          []config.LANAddress
	wifiSerial        string
	wifiPrefix        netip.Prefix
	biliSession       syncpush.BiliSession
	qrModalOpen       bool
	qrLoading         bool
	qrURL             string
	qrMatrix          *qrcode.Matrix
	qrStatus          string
	qrCancel          context.CancelFunc
	manualAvmURL      string
	manualAvmToken    string
	manualTokenOrigin string
	manualSpatial     string
	extSourceSecret    syncpush.ExternalSourceSecret
	extDraftSecret     string
	extProbeBusy       bool
	extProbeOK         bool
	extProbeStatus     string
	extProviders       []adb.InstalledProvider
	extProvidersSerial string
	extProvidersBusy   bool
	extProvidersErr    string
	extPluginBusy      bool
	scenes             scenePanel
	lastSceneDir       string
	extPluginOK        bool
	extPluginStatus    string
	cloudSecrets       syncpush.RemoteSecretMap
	embySecrets        syncpush.RemoteSecretMap
	cloudVaultErr      string
	embyVaultErr       string
	remoteDraft        remoteMediaDraft
	extPluginUntil     time.Time
	extRelaySerial    string
	extRelayLocalPort int
	pushBusy          bool
	pushDone          bool
	pushStatus        string
	activePairingGen  uint64
	activeSessionID   string
	pairCancel       context.CancelFunc
	pairSelection    *pairSelection
	lastAck          syncpush.AckResult
	lastPairSerial   string
	syncPicker       syncPickerState

	// Subtle bottom toast
	notice      string
	noticeKind  string // "info" | "ok" | "warn" | "err"
	noticeUntil time.Time

	// System tray & quit lifecycle
	trayActive  bool
	quitHandler func()

	stopCh chan struct{}
}

// NewApp initializes the clean desktop controller with zero hardcoded secrets.
func NewApp() *App {
	cfg, _ := config.LoadDesktop(embedded.HasServices())
	return NewAppWithSettings(cfg)
}

func NewAppWithSettings(cfg config.Settings) *App {
	a := &App{
		settings:        cfg,
		avmAgeConfirmed: cfg.AvmEnabled,
		tab:             TabPCFolders,
		openDialog:      mygo.Dialog.Open,
		openURL:    mygo.Shell.OpenExternal,
		adbClient:  adb.NewClient(cfg.AdbPath),
		apkUpdater: apk.NewUpdater(),
		biliClient: syncpush.NewBiliClient(),
		nowFunc:       time.Now,
		jobMode:       spatial.Full,
		submitQuality: "quality",
		fpsHistory:    make([]float64, 48),
		stopCh:     make(chan struct{}),
		lanAddrs:   config.DetectLANAddresses(),
		onboard:    initialOnboarding(cfg),
	}
	a.runtimeManager = bootstrap.NewRuntimeManager(a.invalidate)
	if cfg.DownloadMirrorManual {
		a.runtimeManager.SetDownloadMirrorManual(cfg.DownloadMirror, cfg.WheelMirror, cfg.PyPIMirror)
	} else {
		a.runtimeManager.SetDownloadMirror(cfg.DownloadMirror, cfg.WheelMirror, cfg.PyPIMirror)
	}
	a.runtimeManager.SetAutoMirrorHook(func(on bool, wheelHost, indexHost, summary string) {
		a.mu.Lock()
		if a.settings.DownloadMirrorManual || a.runtimeManager.IsMirrorManual() {
			a.mu.Unlock()
			return
		}
		a.settings.DownloadMirror = on
		a.settings.WheelMirror, a.settings.PyPIMirror = wheelHost, indexHost
		a.saveAsyncLocked()
		a.mu.Unlock()
		if summary != "" {
			a.setNotice("info", summary)
		}
		a.invalidate()
	})
	a.spatialClient = spatial.NewClient(fmt.Sprintf("http://127.0.0.1:%d", cfg.SpatialPort))
	a.spatialManager = spatial.NewManager(cfg, a.runtimeManager, a.invalidate)
	a.avmManager = avm.NewManager(cfg.AvmDir, cfg.AvmPort, a.runtimeManager, a.invalidate)
	a.desktopVersion, a.desktopVersionCode = embedded.ReadAvmVersion(cfg.AvmDir)

	if !cfg.Staging() {
		if sess, err := syncpush.LoadSession(); err == nil && sess.LoggedIn {
			a.biliSession = sess
		}
		if sec, err := syncpush.LoadExternalSourceSecret(); err == nil && sec.Origin != "" && sec.Secret != "" {
			a.extSourceSecret = sec
		}
		if m, err := syncpush.LoadCloudDriveSecrets(); err == nil {
			a.cloudSecrets = m
		} else {
			a.cloudVaultErr = err.Error()
		}
		if m, err := syncpush.LoadEmbyServerSecrets(); err == nil {
			a.embySecrets = m
		} else {
			a.embyVaultErr = err.Error()
		}
	}
	return a
}

// AttachWindow binds the live mygo.Window, starts pollers and prepares the library.
func (a *App) AttachWindow(win *mygo.Window) {
	a.mu.Lock()
	a.win = win
	a.mu.Unlock()
	a.applyNativeTheme()
	a.startPollers()
	a.autoProvisionOnStartup()
}

func (a *App) autoProvisionOnStartup() {
	a.mu.Lock()
	cfg := a.settings
	if a.prepCancel != nil {
		a.prepCancel()
	}
	oldDone := a.prepDone
	a.prepGen++
	gen := a.prepGen
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	a.prepCancel = cancel
	a.prepDone = done
	a.power[TabAvm].failure = ""
	a.power[TabAvm].pending = "准备环境"
	a.power[TabSpatial].pending = "准备环境"
	a.mu.Unlock()
	go func() {
		defer func() {
			cancel()
			close(done)
		}()
		if oldDone != nil {
			<-oldDone
		}
		// Model downloads need the bundled Spatial scripts. Leave its CUDA
		// environment to an explicit service start or 3D model download.
		var libraryErr error
		for _, tab := range [...]NavTab{TabSpatial, TabAvm} {
			select {
			case <-a.stopCh:
				return
			case <-ctx.Done():
				return
			default:
			}
			extracted, err := unpackService(cfg, tab)
			if err == nil && tab == TabSpatial && extracted {
				go a.spatialManager.RefreshModels()
			}
			if err == nil && tab == TabAvm && cfg.AvmDir != "" {
				_, err = a.runtimeManager.EnsureServiceVenv(ctx, cfg.AvmDir, "avm")
			}
			if ctx.Err() != nil {
				return
			}
			if tab == TabAvm {
				libraryErr = err
			}
			a.mu.Lock()
			if tab == TabAvm && a.prepGen != gen {
				a.mu.Unlock()
				return
			}
			a.power[tab].pending = ""
			if err != nil {
				a.power[tab].failure = err.Error()
			}
			a.mu.Unlock()
			a.invalidate()
		}
		if libraryErr == nil && autoStartsLibrary(cfg) {
			a.startLibrary()
		}
	}()
}

func (a *App) applyMirrorSettings(on bool, wheel, index string) {
	a.runtimeManager.SetDownloadMirrorManual(on, wheel, index)
	a.mu.Lock()
	a.settings.DownloadMirror = on
	a.settings.DownloadMirrorManual = true
	a.settings.WheelMirror, a.settings.PyPIMirror = wheel, index
	restartPrepare := a.onboardingActiveLocked() && (a.power[TabAvm].pending == "准备环境" || a.power[TabAvm].failure != "")
	a.saveAsyncLocked()
	a.mu.Unlock()
	a.invalidate()
	if restartPrepare {
		a.restartOnboardPrepare()
	}
}

// The library starts with the desktop unless the user turned it off. An
// isolated acceptance snapshot is only ever started by hand.
func autoStartsLibrary(cfg config.Settings) bool {
	return !cfg.Staging() && !cfg.LibraryDisabled && cfg.AvmDir != ""
}

// startLibrary launches the managed library unless one already answers on
// its port; an external instance is adopted as is.
func (a *App) startLibrary() {
	a.mu.Lock()
	cfg := a.settings
	action := &a.power[TabAvm]
	if action.pending != "" || a.avmManager.Ownership() != service.None {
		a.mu.Unlock()
		return
	}
	action.pending = "启动中"
	a.mu.Unlock()
	a.invalidate()
	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 1500*time.Millisecond)
		h, probeErr := a.avmManager.Probe(ctx)
		cancel()
		var err error
		launch := probeErr != nil || !h.OK
		if launch {
			err = a.avmManager.Start(cfg)
		}
		a.mu.Lock()
		action.pending = ""
		if err == nil {
			action.failure, action.launched = "", launch
		} else {
			action.failure = err.Error()
		}
		a.mu.Unlock()
		a.refreshAVM(context.Background(), false)
		a.stopSkippedLibrary()
		a.invalidate()
	}()
}

func unpackService(cfg config.Settings, tab NavTab) (bool, error) {
	if tab == TabAvm {
		return bootstrap.EnsureServiceFiles(cfg.AvmDir, "avm")
	}
	return bootstrap.EnsureServiceFiles(cfg.SpatialDir, "spatial")
}

// Shutdown cleanly stops background pollers, pairing tunnels, and child server processes.
func (a *App) Shutdown() {
	a.mu.Lock()
	var prepCancel context.CancelFunc
	select {
	case <-a.stopCh:
		a.mu.Unlock()
		return
	default:
		a.commitDraftLocked()
		prepCancel = a.prepCancel
		close(a.stopCh)
	}
	a.mu.Unlock()
	if prepCancel != nil {
		prepCancel()
	}
	a.saves.Wait()
	a.CancelAPKDownload()
	a.stopQRLogin()
	a.stopPairing()
	a.spatialManager.Shutdown()
	a.avmManager.Shutdown()
}

// View returns the root ui.View callback for mygo.WindowOptions.Content.
func (a *App) View() func(*ui.Context) {
	return a.renderRoot
}

func (a *App) ToggleSettings() {
	a.mu.Lock()
	a.commitDraftLocked()
	a.settingsOpen = !a.settingsOpen
	a.mu.Unlock()
	a.invalidate()
}

// The UI is always drawn light; keep native menus and dialogs in step.
func (a *App) applyNativeTheme() {
	mygo.Theme.SetSource(mygo.ThemeLight)
}

func (a *App) invalidate() {
	a.mu.Lock()
	w := a.win
	a.mu.Unlock()
	if w != nil {
		w.Invalidate()
	}
}

func (a *App) setNotice(kind, msg string) {
	a.mu.Lock()
	a.noticeKind = kind
	a.notice = msg
	a.noticeUntil = time.Now().Add(4 * time.Second)
	a.mu.Unlock()
	a.invalidate()
}

func (a *App) switchTab(t NavTab) {
	a.mu.Lock()
	if a.tab == TabPCFolders && t != TabPCFolders && (a.folders.shares.saving || a.folders.photos.saving) {
		a.mu.Unlock()
		a.setNotice("info", "正在保存文件夹，请稍后再切换")
		return
	}
	a.commitDraftLocked()
	a.tab = t
	a.settingsOpen = false
	if t != TabSync {
		a.qrModalOpen = false
	}
	needRelease := t == TabSync && a.releaseInfo == nil && !a.releaseLoading
	a.mu.Unlock()
	if t == TabSync {
		go a.refreshBindings(context.Background(), true)
	}
	if t == TabPCFolders {
		a.refreshLibraryFolders(true)
	}
	if t == TabAvm {
		go a.refreshMovieCount()
	}
	if needRelease {
		a.CheckAPKRelease()
	}
	a.invalidate()
}

// Serialize all writers and take the latest snapshot after getting the slot.
// The render lock is never held across a filesystem operation.
func (a *App) persistSettings() error {
	a.saveMu.Lock()
	defer a.saveMu.Unlock()
	a.mu.Lock()
	cfg := a.settings
	a.mu.Unlock()
	return config.Save(cfg)
}

func (a *App) saveAsyncLocked() {
	select {
	case <-a.stopCh:
		return
	default:
	}
	a.saves.Go(func() {
		if err := a.persistSettings(); err != nil {
			a.setNotice("err", "设置保存失败："+err.Error())
		}
	})
}

func (a *App) saveSettings() {
	a.mu.Lock()
	cfg := a.settings
	base := fmt.Sprintf("http://127.0.0.1:%d", cfg.SpatialPort)
	if a.spatialClient.BaseURL != base {
		a.spatialClient = spatial.NewClient(base)
		a.spatialOnline = false
		a.spatialHealth = spatial.HealthResponse{}
		a.queue = queueSnapshot{}
		a.fpsHistory = make([]float64, len(a.fpsHistory))
		a.spatialCache = spatial.CacheUsage{}
	}
	if a.adbClient.Binary != cfg.AdbPath {
		a.adbClient = adb.NewClient(cfg.AdbPath)
		a.adbAvailable, a.adbEnumerated, a.adbTransientMisses, a.devices = false, false, 0, nil
	}
	if a.avmInfoOrigin != a.localAvmOriginLocked() {
		a.clearAvmInfoLocked()
	}
	a.spatialManager.Configure(cfg)
	a.avmManager.Configure(cfg.AvmDir, cfg.AvmPort)
	a.saveAsyncLocked()
	a.mu.Unlock()
	a.invalidate()
}

func (a *App) primaryDeviceLocked() *adb.Device {
	return adb.SelectHeadset(a.devices, a.settings.TargetDeviceSerial)
}

// activeLANIPLocked selects the best cached LAN IPv4 with ZERO syscalls (safe on render thread).
func (a *App) activeLANIPLocked() string {
	if a.settings.Staging() {
		return a.settings.BindHost()
	}
	var wifi netip.Prefix
	if d := a.primaryDeviceLocked(); d != nil && d.Serial == a.wifiSerial {
		wifi = a.wifiPrefix
	}
	return a.settings.SyncLANIP(a.lanAddrs, wifi)
}

func (a *App) resolvedAvmOriginLocked() string {
	if s := strings.TrimSpace(a.manualAvmURL); !a.settings.Staging() && s != "" {
		return strings.TrimRight(s, "/")
	}
	return a.localAvmOriginLocked()
}

func (a *App) resolvedAvmTokenLocked() string {
	target := a.resolvedAvmOriginLocked()
	if s := strings.TrimSpace(a.manualAvmToken); !a.settings.Staging() && s != "" && target == a.manualTokenOrigin {
		return s
	}
	if !a.avmOnline || target != a.localAvmOriginLocked() || a.avmInfoOrigin != target {
		return ""
	}
	return strings.TrimSpace(a.avmInfo.AccessToken)
}

func (a *App) resolvedSpatialOriginLocked() string {
	if s := strings.TrimSpace(a.manualSpatial); !a.settings.Staging() && s != "" {
		return strings.TrimRight(s, "/")
	}
	return fmt.Sprintf("http://%s:%d", a.activeLANIPLocked(), a.settings.SpatialPort)
}

func (a *App) startPollers() {
	// No shared ticker or timeout: even a stalled queue cannot delay AVM.
	const fast = 1600 * time.Millisecond
	go a.pollEvery(fast, func() { a.refreshAVM(context.Background(), false) })
	go a.pollEvery(fast, func() { a.refreshLibraryFolders(false) })
	go a.pollEvery(fast, a.pollSpatialOnce)
	go a.pollHardwareLoop()
	go a.pollEvery(updatePollInterval, a.checkReleaseIfDue)
}

func (a *App) needsFastHeadsetPollLocked() bool {
	if a.onboardingActiveLocked() && a.onboard.step == obHeadset {
		return true
	}
	for _, d := range a.devices {
		if d.IsWireless() {
			continue
		}
		if d.State == "unauthorized" || d.State == "offline" {
			return true
		}
	}
	return false
}

// Keep headset discovery responsive while the user puts on the headset to
// approve USB debugging (the desktop window often loses focus at that moment).
func (a *App) pollHardwareLoop() {
	const fast = 2 * time.Second
	ticker := time.NewTicker(fast)
	defer ticker.Stop()
	tick := 0
	for {
		a.mu.Lock()
		urgent := a.needsFastHeadsetPollLocked()
		background := a.background
		a.mu.Unlock()
		runNow := urgent || (!background && tick%2 == 0) || (background && tick%8 == 0)
		if runNow {
			a.pollHardwareOnce()
		}
		tick = (tick + 1) % 8
		select {
		case <-a.stopCh:
			return
		case <-ticker.C:
		}
	}
}

// RetryQuestAuth triggers a fresh ADB RSA handshake (or backs up stale local
// adbkey files and restarts ADB) so the headset re-displays the USB debugging dialog.
func (a *App) RetryQuestAuth(resetKeys bool) {
	a.mu.Lock()
	if a.adbAuthBusy {
		a.mu.Unlock()
		return
	}
	client := a.adbClient
	a.adbAuthBusy = true
	if resetKeys {
		a.adbAuthStatus = "正在备份旧密钥、重启 ADB 并生成新密钥…"
	} else {
		a.adbAuthStatus = "正在向头显重新发送 USB 调试授权请求…"
	}
	a.mu.Unlock()
	a.invalidate()

	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
		defer cancel()
		var (
			backedUp bool
			err      error
		)
		if resetKeys {
			backedUp, err = client.ResetAuthKeys(ctx)
		} else {
			err = client.ReconnectOffline(ctx)
		}
		a.pollHardwareOnce()
		a.mu.Lock()
		a.adbAuthBusy = false
		authorized := a.primaryDeviceLocked() != nil
		if authorized {
			a.adbAuthStatus = ""
		} else if err != nil {
			a.adbAuthStatus = "重连失败：" + err.Error()
		} else if resetKeys {
			if backedUp {
				a.adbAuthStatus = "已生成新密钥并重连（旧密钥已备份）。请戴上亮屏头显查看「允许 USB 调试」弹窗；若仍无弹窗，请拔线重启一次头显"
			} else {
				a.adbAuthStatus = "已重启 ADB 并重新发起授权。请戴上亮屏头显查看「允许 USB 调试」弹窗；若仍无弹窗，请拔线重启一次头显"
			}
		} else {
			a.adbAuthStatus = "已重发授权请求，请戴上亮屏头显确认（不要先点文件传输）；若仍不弹框，请点「重置密钥重连」或重启头显"
		}
		a.mu.Unlock()
		a.invalidate()
		if authorized {
			a.setNotice("ok", "头显已完成 USB 调试授权")
		} else if err != nil {
			a.setNotice("err", "重新请求授权失败："+err.Error())
		} else if resetKeys {
			a.setNotice("info", "已生成新 ADB 密钥，请戴上亮屏头显确认弹窗")
		} else {
			a.setNotice("info", "已重新发送授权请求，请戴上亮屏头显查看")
		}
	}()
}

func (a *App) pollEvery(interval time.Duration, poll func()) {
	ticker := time.NewTicker(interval)
	defer ticker.Stop()
	skipped := 0
	for {
		a.mu.Lock()
		background := a.background
		a.mu.Unlock()
		if !background || skipped == 0 {
			poll()
		}
		if background {
			skipped = (skipped + 1) % 4
		} else {
			skipped = 0
		}
		select {
		case <-a.stopCh:
			return
		case <-ticker.C:
		}
	}
}

func (a *App) pollSpatialOnce() {
	a.refreshSpatial(context.Background())
	a.refreshItems()
}

// Item and metrics lifetimes are identical. Replacing the snapshot drops
// deleted tasks in one step, including completed jobs and stale FPS samples.
func (a *App) applyItemsLocked(resp spatial.ItemsResponse) bool {
	changed := a.spatialCache != resp.Cache || !slices.EqualFunc(a.queue.items, resp.Items, func(x, y spatial.Item) bool {
		x.Metrics.UpdatedAt, y.Metrics.UpdatedAt = 0, 0
		return x == y
	})
	if changed {
		a.queue = snapshotQueue(resp.Items)
		a.spatialCache = resp.Cache
	}
	fps := a.queue.liveFPS
	if len(a.fpsHistory) > 0 && (a.queue.animating || a.fpsHistory[len(a.fpsHistory)-1] != fps) &&
		slices.ContainsFunc(a.fpsHistory, func(v float64) bool { return v != fps }) {
		a.fpsHistory = append(slices.Clone(a.fpsHistory[1:]), fps)
		changed = true
	}
	return changed
}

func (a *App) refreshItems() {
	a.itemsMu.Lock()
	defer a.itemsMu.Unlock()
	a.mu.Lock()
	sc, online, library := a.spatialClient, a.spatialOnline, a.spatialHealth.AvmLibraryID
	a.mu.Unlock()
	if !online {
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), 2500*time.Millisecond)
	defer cancel()
	resp, err := sc.Items(ctx)
	if err != nil {
		return
	}
	a.mu.Lock()
	changed := sc == a.spatialClient && a.spatialOnline && library == a.spatialHealth.AvmLibraryID && a.applyItemsLocked(resp)
	a.mu.Unlock()
	if changed {
		a.invalidate()
	}
}

// Retire acknowledged IDs even if the next list request fails. Serialize with
// in-flight reads so an older response cannot resurrect the removed entries.
func (a *App) removeItems(client *spatial.Client, ids []string) {
	if len(ids) == 0 {
		return
	}
	removed := make(map[string]bool, len(ids))
	for _, id := range ids {
		removed[id] = true
	}
	a.itemsMu.Lock()
	defer a.itemsMu.Unlock()
	a.mu.Lock()
	previous := len(a.queue.items)
	if client == a.spatialClient {
		// Renderers can still hold the previous immutable snapshot.
		a.queue = snapshotQueue(slices.DeleteFunc(slices.Clone(a.queue.items), func(it spatial.Item) bool {
			return removed[it.ID]
		}))
	}
	changed := previous != len(a.queue.items)
	a.mu.Unlock()
	if changed {
		a.invalidate()
	}
}

func (a *App) pollHardwareOnce() {
	a.hwProbeMu.Lock()
	defer a.hwProbeMu.Unlock()
	a.pollHardwareOnceLocked()
}

func (a *App) pollHardwareOnceLocked() {
	ctx, cancel := context.WithTimeout(context.Background(), 25*time.Second)
	defer cancel()

	a.mu.Lock()
	adbCli := a.adbClient
	target := a.settings.TargetDeviceSerial
	staging := a.settings.Staging()
	abDir := a.settings.ABPlayerDir
	lastAPK := a.settings.LastLocalAPK
	checkDisk := a.tab == TabCache && !a.background
	checkGit := !embedded.HasServices() && a.tab == TabAvm && a.avmAdvanced && !a.background
	a.mu.Unlock()

	avail := adbCli.Available(ctx)
	checks := inspectTools(avail)
	enumerated := false
	var devs []adb.Device
	if avail {
		if d, err := adbCli.Devices(ctx, config.DefaultAppID); err == nil {
			devs = d
			enumerated = true
		}
	}
	var disk spatial.DiskCacheSummary
	if checkDisk {
		disk = a.spatialManager.DiskCache()
	}
	var branch string
	if checkGit {
		branch = a.avmManager.GitBranch(ctx)
	}
	lans := config.DetectLANAddresses()
	var wifi netip.Prefix
	var wifiSerial string
	if d := adb.SelectHeadset(devs, target); d != nil && !staging && len(lans) > 1 {
		wifiSerial = d.Serial
		wifi = adbCli.WiFiPrefix(ctx, *d)
	}
	// Publish the device and both platform candidates together, before the
	// guide can proceed. Reading arbitrary APK manifests stays off the UI thread.
	packages := a.apkScanner.Discover(abDir, lastAPK)

	a.mu.Lock()
	if adbCli != a.adbClient || abDir != a.settings.ABPlayerDir || lastAPK != a.settings.LastLocalAPK {
		a.mu.Unlock()
		return
	}
	// Preserve previously connected devices across up to 2 consecutive transient
	// ADB command timeouts (e.g. heavy wheel extraction / Windows Defender spikes).
	// A real `adb devices` returning 0 devices has enumerated=true and clears immediately.
	if !enumerated && !a.adbRepairBusy && !a.adbAuthBusy && a.adbEnumerated && len(a.devices) > 0 && a.adbTransientMisses < 2 {
		a.adbTransientMisses++
		avail = a.adbAvailable
		checks.adb = a.tools.adb
		enumerated = a.adbEnumerated
		devs = a.devices
	} else {
		a.adbTransientMisses = 0
	}
	changed := a.tools != checks || a.adbEnumerated != enumerated || !slices.Equal(a.devices, devs) ||
		checkDisk && a.diskCache != disk || checkGit && a.avmBranch != branch ||
		!slices.Equal(a.lanAddrs, lans) || !reflect.DeepEqual(a.localAPKs, packages)
	a.adbAvailable = avail
	a.tools, a.adbEnumerated = checks, enumerated
	a.devices = devs
	if a.primaryDeviceLocked() != nil && a.adbAuthStatus != "" && !a.adbAuthBusy {
		a.adbAuthStatus = ""
		changed = true
	}
	if avail && a.adbRepairStatus != "" && !a.adbRepairBusy {
		a.adbRepairStatus = ""
		changed = true
	}
	if d := a.primaryDeviceLocked(); d != nil && a.settings.TargetDeviceSerial == "" {
		a.settings.TargetDeviceSerial = d.Serial
		a.saveAsyncLocked()
		changed = true
	}
	if d := a.primaryDeviceLocked(); d == nil || (a.extProvidersSerial != "" && a.extProvidersSerial != d.Serial) {
		if len(a.extProviders) > 0 || a.extProvidersSerial != "" || a.extProvidersErr != "" {
			a.extProviders = nil
			a.extProvidersSerial = ""
			a.extProvidersErr = ""
			changed = true
		}
		if !a.extPluginBusy && a.extPluginStatus != "" {
			a.extPluginStatus = ""
			a.extPluginOK = false
			changed = true
		}
		if a.extRelayLocalPort > 0 && a.extRelaySerial != "" {
			oldSerial, oldPort, client := a.extRelaySerial, a.extRelayLocalPort, a.adbClient
			a.extRelaySerial = ""
			a.extRelayLocalPort = 0
			go func() {
				ctx, cancel := context.WithTimeout(context.Background(), 4*time.Second)
				defer cancel()
				_ = client.ForwardRemove(ctx, oldSerial, oldPort)
			}()
		}
	} else if d != nil && a.settingsOpen && a.settingsAdvanced && !a.extProvidersBusy && a.extProvidersErr == "" && a.extProvidersSerial != d.Serial {
		go a.RefreshInstalledProviders()
	}
	if checkDisk {
		a.diskCache = disk
	}
	if checkGit {
		a.avmBranch = branch
	}
	a.lanAddrs = lans
	if pinned := a.settings.PinnedLAN(lans); pinned.IP != "" &&
		(pinned.IP != a.settings.PreferredLAN || pinned.AdapterID != a.settings.PreferredAdapter) {
		a.settings.PreferredLAN, a.settings.PreferredAdapter = pinned.IP, pinned.AdapterID
		a.saveAsyncLocked()
	}
	if !a.pushBusy && enumerated && (wifiSerial != a.wifiSerial || wifi != a.wifiPrefix) {
		a.wifiSerial, a.wifiPrefix = wifiSerial, wifi
		changed = true
	}
	if a.avmInfoOrigin != "" && a.avmInfoOrigin != a.localAvmOriginLocked() {
		a.clearAvmInfoLocked()
		changed = true
	}
	a.localAPKs = packages
	a.mu.Unlock()
	if changed {
		a.invalidate()
	}
}

// --- Interactive Command Actions ---

func (a *App) spatialManagedRunning() bool {
	if a.spatialManaged != nil {
		return a.spatialManaged()
	}
	return a.spatialManager.ManagedRunning()
}

func (a *App) SubmitLocalVideoJob() {
	a.mu.Lock()
	mode, quality, win := a.jobMode, a.submitQuality, a.win
	a.mu.Unlock()
	if quality != "fast" && quality != "quality" {
		quality = "quality"
	}
	qualityLabel := "精细 3D"
	if quality == "fast" {
		qualityLabel = "快速 3D"
	}
	go func() {
		paths, err := a.openDialog(mygo.OpenDialogOptions{
			Parent: win,
			Title:  "选择本地视频 · " + jobModeLabel(mode) + " · " + qualityLabel,
			Filters: []mygo.FileFilter{
				{Name: "视频文件", Extensions: []string{"mp4", "mkv", "mov", "webm", "avi", "m4v"}},
			},
		})
		if err != nil || len(paths) == 0 {
			return
		}
		fp := paths[0]
		title := strings.TrimSuffix(filepath.Base(fp), filepath.Ext(fp))
		ctx, cancel := context.WithTimeout(context.Background(), 8*time.Second)
		defer cancel()
		client, library := a.spatialTarget()
		if client == nil {
			return
		}
		if _, err := client.SubmitLocalJob(ctx, fp, title, quality, library, mode); err != nil {
			a.setNotice("err", "提交转码失败: "+err.Error())
			return
		}
		a.setNotice("ok", "已提交"+jobModeLabel(mode)+"（"+qualityLabel+"）· "+title)
		a.refreshItems()
	}()
}

func (a *App) ToggleRetainItem(id string, retained bool) {
	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		client := a.writableSpatial()
		if client == nil {
			return
		}
		if _, err := client.SetRetain(ctx, id, retained); err != nil {
			a.setNotice("err", err.Error())
			return
		}
		if retained {
			a.setNotice("ok", "已固定缓存，自动回收时保留")
		} else {
			a.setNotice("info", "已取消固定")
		}
		a.refreshItems()
	}()
}

func (a *App) FocusItem(id string) {
	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		client := a.writableSpatial()
		if client == nil {
			return
		}
		if _, err := client.Focus(ctx, id); err != nil {
			a.setNotice("err", err.Error())
			return
		}
		a.setNotice("ok", "已设为优先转换")
		a.refreshItems()
	}()
}

func (a *App) CancelOrDeleteItem(item spatial.Item) {
	go func() {
		client := a.writableSpatial()
		if client == nil {
			return
		}
		ctx, cancel := context.WithTimeout(context.Background(), 6*time.Second)
		defer cancel()
		if converting(item) {
			if err := client.Cancel(ctx, item.ID); err != nil {
				a.setNotice("err", "取消失败: "+err.Error())
				return
			}
			a.setNotice("info", "已取消转码任务")
		} else {
			if err := client.Delete(ctx, item.ID); err != nil {
				a.setNotice("err", "回收缓存失败: "+err.Error())
				return
			}
			a.setNotice("ok", "已移入系统回收站")
		}
		a.removeItems(client, []string{item.ID})
		a.refreshItems()
	}()
}

func (a *App) ClearUnretainedCache() {
	go func() {
		client, library := a.spatialTarget()
		if client == nil {
			return
		}
		a.mu.Lock()
		win := a.win
		a.mu.Unlock()
		resp, err := client.Items(context.Background())
		if err != nil {
			a.setNotice("err", "读取缓存明细失败，未执行清理")
			return
		}
		result, err := mygo.Dialog.Message(mygo.MessageOptions{
			Parent: win, Type: mygo.MessageWarning, Title: "清理未固定缓存",
			Message: clearPrompt(resp.Items),
			Detail:  "同时清理 Quest 和 PICO 的未固定缓存及共享 2D 预览。只回收已完成或失败的任务。固定缓存和正在转换的任务会保留。实际数量以清理时为准。",
			Buttons: []string{"取消", "清理缓存"}, DefaultButton: 0, CancelButton: 0, DestructiveButtons: []int{1},
		})
		if err != nil || result.Button != 1 {
			return
		}
		if current, id := a.spatialTarget(); current != client || id != library {
			a.setNotice("warn", "连接已变化，未执行清理")
			return
		}
		ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
		defer cancel()
		out, err := client.ClearUnretained(ctx)
		if err != nil {
			a.setNotice("err", "清理缓存失败: "+err.Error())
			a.refreshItems()
			return
		}
		a.removeItems(client, out.Removed)
		msg := fmt.Sprintf("已回收 %d 项未固定缓存 · %s", out.RemovedCount, humanBytes(out.FreedBytes))
		if len(out.Failed) > 0 {
			a.setNotice("warn", fmt.Sprintf("%s · %d 项失败", msg, len(out.Failed)))
		} else {
			a.setNotice("ok", msg)
		}
		a.refreshItems()
	}()
}

func clearPrompt(items []spatial.Item) string {
	var bytes int64
	var count, unknown int
	for _, it := range items {
		if it.Retained || it.Status != "ready_full" && it.Status != "error" {
			continue
		}
		count++
		if it.Metrics.DiskBytes > 0 || it.Metrics.Stage != "" {
			bytes += it.Metrics.DiskBytes
		} else {
			unknown++
		}
	}
	if unknown > 0 {
		return fmt.Sprintf("确认回收 %d 项缓存？已知容量 %s，另有 %d 项容量待更新。", count, humanBytes(bytes), unknown)
	}
	return fmt.Sprintf("确认回收 %d 项缓存（预计 %s）？", count, humanBytes(bytes))
}

func (a *App) DownloadCloudModel(id spatial.ModelID) {
	if err := a.spatialManager.DownloadModel(id); err != nil {
		a.setNotice("err", err.Error())
		return
	}
	a.setNotice("info", "开始云端下载模型权重…")
}

func itemActiveForYtDlp(it spatial.Item) bool {
	if converting(it) {
		return true
	}
	switch it.Stage {
	case "queued", "downloading", "weak_net_caching", "rendering_prebuffer", "rendering_full", "converting":
		return true
	}
	return false
}

func (a *App) hasActiveSpatialJobsLocked() bool {
	if len(a.queue.active) > 0 {
		return true
	}
	for _, it := range a.queue.items {
		if itemActiveForYtDlp(it) {
			return true
		}
	}
	return false
}

// UpgradeYtDlp upgrades only yt-dlp in the managed spatial venv (--upgrade --no-deps)
// so Bilibili PC 3D fallback picks up the update on the next conversion without restart.
func (a *App) UpgradeYtDlp() {
	a.mu.Lock()
	if a.ytdlpBusy {
		a.mu.Unlock()
		return
	}
	if a.hasActiveSpatialJobsLocked() {
		a.mu.Unlock()
		a.setNotice("warn", "当前有活跃转换任务，请待任务结束后再更新取流组件")
		return
	}
	if a.spatialOnline && !a.spatialManagedRunning() {
		a.mu.Unlock()
		a.setNotice("warn", "当前为外部 3D 服务，仅桌面托管模式支持一键更新 yt-dlp")
		return
	}
	if a.runtimeManager.ServiceStatus("spatial").Active {
		a.mu.Unlock()
		a.setNotice("warn", "PC 3D 转换环境正在准备中，请稍后再试")
		return
	}
	a.ytdlpBusy = true
	a.ytdlpStatus = "正在更新取流组件（yt-dlp）…"
	sc, online, spatialDir := a.spatialClient, a.spatialOnline, a.settings.SpatialDir
	a.mu.Unlock()
	a.invalidate()

	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 5*time.Minute)
		defer cancel()
		go func() {
			select {
			case <-a.stopCh:
				cancel()
			case <-ctx.Done():
			}
		}()

		finish := func(kind, statusText, noticeMsg string) {
			a.mu.Lock()
			a.ytdlpBusy = false
			a.ytdlpStatus = statusText
			a.mu.Unlock()
			if noticeMsg != "" {
				a.setNotice(kind, noticeMsg)
			} else {
				a.invalidate()
			}
		}

		if online && sc != nil {
			checkCtx, checkCancel := context.WithTimeout(ctx, 2*time.Second)
			resp, err := sc.Items(checkCtx)
			checkCancel()
			if err != nil {
				finish("warn", "", "无法确认当前转换任务状态，请稍后再试")
				return
			}
			for _, it := range resp.Items {
				if itemActiveForYtDlp(it) {
					finish("warn", "", "当前有活跃转换任务，请待任务结束后再更新取流组件")
					return
				}
			}
		}

		before, after, err := a.runtimeManager.UpgradeYtDlp(ctx, spatialDir)
		if err != nil {
			if errors.Is(err, context.Canceled) {
				finish("info", "", "")
				return
			}
			finish("err", "更新失败："+err.Error(), "更新取流组件失败："+err.Error())
			return
		}
		var msg, status string
		switch {
		case before != "" && after != "" && before != after:
			msg = fmt.Sprintf("取流组件已更新（yt-dlp %s → %s），下次转换立即生效", before, after)
			status = fmt.Sprintf("已更新 yt-dlp %s → %s（无需重启 3D 服务）", before, after)
		case after != "":
			msg = fmt.Sprintf("取流组件已是最新（yt-dlp %s），无需重启 3D 服务", after)
			status = fmt.Sprintf("yt-dlp %s 已是最新（无需重启 3D 服务）", after)
		default:
			msg = "取流组件（yt-dlp）已更新，下次转换立即生效"
			status = "取流组件（yt-dlp）已更新（无需重启 3D 服务）"
		}
		finish("ok", status, msg)
	}()
}

func (a *App) StartCleanAvmPack() {
	a.mu.Lock()
	rebuild := a.rebuildWebUI
	a.mu.Unlock()
	if err := a.avmManager.StartCleanPack(rebuild); err != nil {
		a.setNotice("err", err.Error())
		return
	}
	a.setNotice("info", "开始构建 AVM 独立可执行程序…")
}

const (
	dailyUpdateInterval       = 24 * time.Hour
	failedUpdateRetryInterval = time.Hour
	updatePollInterval        = time.Hour
)

func (a *App) nowLocked() time.Time {
	if a.nowFunc != nil {
		return a.nowFunc()
	}
	return time.Now()
}

func (a *App) openExternal(url string) {
	if url == "" || a.openURL == nil {
		return
	}
	_ = a.openURL(url)
}

func (a *App) desktopUpdateAvailableLocked() bool {
	return a.releaseInfo != nil && a.releaseInfo.DesktopNewerThan(a.desktopVersionCode)
}

func (a *App) checkReleaseIfDue() {
	a.mu.Lock()
	if a.settings.Staging() || a.releaseLoading {
		a.mu.Unlock()
		return
	}
	now := a.nowLocked()
	if a.settings.LastUpdateCheck > 0 && now.Sub(time.Unix(a.settings.LastUpdateCheck, 0)) < dailyUpdateInterval {
		a.mu.Unlock()
		return
	}
	if !a.lastReleaseAttempt.IsZero() && now.Sub(a.lastReleaseAttempt) < failedUpdateRetryInterval {
		a.mu.Unlock()
		return
	}
	a.mu.Unlock()
	a.checkRelease(false)
}

func (a *App) CheckAPKRelease() {
	a.checkRelease(false)
}

func (a *App) CheckAPKReleaseManual() {
	a.checkRelease(true)
}

func (a *App) checkRelease(manual bool) {
	a.mu.Lock()
	if a.releaseLoading {
		a.mu.Unlock()
		return
	}
	a.releaseLoading = true
	a.releaseErr = ""
	a.lastReleaseAttempt = a.nowLocked()
	if manual {
		a.desktopUpdateDismissed = false
	}
	repo := a.settings.GitHubRepo
	a.mu.Unlock()
	a.invalidate()

	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
		defer cancel()
		rel, err := a.apkUpdater.FetchLatest(ctx, repo)
		var noticeKind, noticeMsg string
		a.mu.Lock()
		a.releaseLoading = false
		if repo != a.settings.GitHubRepo {
			a.mu.Unlock()
			a.invalidate()
			return
		}
		if err != nil {
			a.releaseInfo = nil
			a.releaseErr = err.Error()
			if manual {
				noticeKind, noticeMsg = "warn", "检查更新失败："+err.Error()
			}
		} else {
			a.releaseInfo = rel
			a.settings.LastUpdateCheck = a.nowLocked().Unix()
			a.saveAsyncLocked()
			if manual {
				dev := a.primaryDeviceLocked()
				picoMessage := picoUpdateMessage(dev, rel)
				switch {
				case picoMessage != "":
					noticeKind, noticeMsg = "info", picoMessage
				case a.desktopUpdateAvailableLocked():
					noticeKind, noticeMsg = "warn", fmt.Sprintf("主应用有新版（%s），请前往 GitHub 下载新 EXE 覆盖安装", rel.DesktopAsset.Version)
				case dev != nil && dev.IsPico() && dev.Installed && dev.AppCode > 0 && rel != nil && rel.PicoAsset != nil:
					noticeKind, noticeMsg = "ok", "PICO 头显已是最新版本"
				case a.picoSelectedLocked(dev):
					noticeKind, noticeMsg = "ok", "桌面端已检查更新，PICO 头显请使用本地安装包"
				case rel != nil && rel.APKAsset != nil && dev != nil && dev.Installed && rel.NewerThan(dev.AppCode):
					noticeKind, noticeMsg = "info", fmt.Sprintf("已连通 GitHub · 发现头显新版 %s，可点击「GH 更新」安装", rel.TagName)
				case rel != nil && rel.TagName != "":
					noticeKind, noticeMsg = "ok", fmt.Sprintf("已连通 GitHub · 当前已是最新（%s）", rel.TagName)
				default:
					noticeKind, noticeMsg = "ok", "已连通 GitHub · 检查更新完成"
				}
			}
		}
		installing := a.onboardingActiveLocked() && a.onboard.step == obInstall
		a.mu.Unlock()
		if noticeMsg != "" {
			a.setNotice(noticeKind, noticeMsg)
		}
		if installing {
			a.autoInstallAPK()
		}
		a.invalidate()
	}()
}

func (a *App) DownloadAndInstallReleaseAPK() {
	a.downloadAndInstallReleaseAPK("")
}

func (a *App) CancelAPKDownload() {
	a.mu.Lock()
	cancel := a.apkCancel
	a.apkCancel = nil
	a.mu.Unlock()
	if cancel != nil {
		cancel()
	}
}

func (a *App) downloadAndInstallReleaseAPK(expectedSerial string) {
	a.mu.Lock()
	if a.headsetBusyLocked() {
		a.mu.Unlock()
		return
	}
	rel := a.releaseInfo
	dev := a.primaryDeviceLocked()
	if expectedSerial != "" && (!a.onboardingActiveLocked() || a.onboard.step != obInstall ||
		!a.onboard.matchesHeadset(dev) || a.onboard.serial != expectedSerial) {
		a.mu.Unlock()
		return
	}
	if dev != nil && dev.IsPico() {
		a.mu.Unlock()
		a.setNotice("warn", "PICO Space Pro 请使用本地 PICO 安装包")
		return
	}
	if rel == nil || rel.APKAsset == nil {
		a.mu.Unlock()
		a.setNotice("warn", "当前 Release 无可下载的 APK，可使用本地 APK 安装")
		return
	}
	if dev == nil {
		a.mu.Unlock()
		a.setNotice("warn", "请先通过数据线连接头显")
		return
	}
	if dev.Installed && !rel.NewerThan(dev.AppCode) {
		a.mu.Unlock()
		a.setNotice("info", "头显 APK 已是最新版本")
		return
	}
	serial := dev.Serial
	ctx, cancel := context.WithCancel(context.Background())
	a.apkBusy = true
	a.apkTargetSerial, a.apkTargetPico = serial, false
	a.apkLocalSource = nil
	a.apkCancel = cancel
	a.apkStage = "正在从 GitHub 拉取 APK…"
	a.apkProgress = 0.02
	a.apkSpeed = ""
	a.apkLastResult = ""
	a.mu.Unlock()
	a.invalidate()

	go func() {
		defer func() {
			cancel()
			a.mu.Lock()
			a.apkBusy = false
			a.apkCancel = nil
			a.mu.Unlock()
			a.pollHardwareOnce()
			a.invalidate()
		}()
		dlDir := filepath.Join(config.AppDataDir(), "downloads")
		apkPath, err := a.apkUpdater.DownloadReleaseAPK(ctx, rel, dlDir, func(got, total int64, bps float64) {
			a.mu.Lock()
			if total > 0 {
				a.apkProgress = float64(got) / float64(total) * 0.72
			}
			if bps > 0 {
				a.apkSpeed = humanBytes(int64(bps)) + "/s"
			}
			a.mu.Unlock()
			a.invalidate()
		})
		var verified *apk.VerifiedAPK
		if err == nil {
			verified, err = a.apkUpdater.VerifiedDownload(ctx, apkPath, rel.APKAsset)
		}
		if err != nil {
			if errors.Is(err, context.Canceled) || ctx.Err() != nil {
				a.mu.Lock()
				a.apkProgress = 0
				a.apkLastResult = "已取消在线下载，可使用同目录包或本地安装包"
				a.mu.Unlock()
				a.setNotice("info", "已取消 GitHub APK 下载")
				return
			}
			a.mu.Lock()
			a.apkLastResult = "下载失败: " + err.Error()
			a.mu.Unlock()
			a.setNotice("err", err.Error())
			return
		}
		defer verified.Close()
		a.mu.Lock()
		a.apkCancel = nil
		a.mu.Unlock()
		if ctx.Err() == nil {
			a.installAPKToSerial(context.Background(), serial, verified.InstallPath(), 0.75)
		}
	}()
}

func (a *App) installLocalAPK(apkPath string, expected *adb.Device, remember bool) {
	a.mu.Lock()
	if a.headsetBusyLocked() {
		a.mu.Unlock()
		return
	}
	dev := a.primaryDeviceLocked()
	if dev == nil || expected == nil || dev.Serial != expected.Serial || dev.IsPico() != expected.IsPico() {
		a.mu.Unlock()
		a.setNotice("warn", "头显已变化，已取消安装")
		return
	}
	var candidates []apk.LocalAPK
	if !remember {
		// A hardware poll can replace the list between rendering and clicking.
		// A stale button must never turn into an unchecked manual file pick.
		found := false
		for _, local := range a.localAPKs.For(dev.IsPico()) {
			if local.Path == apkPath {
				found = true
				if local.Adjacent && a.apkUpdater.HasReleasePin() {
					candidates = []apk.LocalAPK{local}
				}
				break
			}
		}
		if !found {
			a.mu.Unlock()
			a.setNotice("warn", "安装包列表已变化，请重新选择")
			return
		}
	}
	a.startLocalAPKLocked(*dev, apkPath, remember, candidates)
	a.mu.Unlock()
	a.invalidate()
}

// The guide may pick the newest trusted sibling. A direct install checks only
// the displayed file. Explicit file picks still pass through InstallAPK.
func (a *App) startLocalAPKLocked(dev adb.Device, apkPath string, remember bool, candidates []apk.LocalAPK) {
	serial, pico := dev.Serial, dev.IsPico()
	automatic := apkPath == ""
	guide := a.onboardingActiveLocked() && a.onboard.step == obInstall
	a.apkTargetSerial, a.apkTargetPico = serial, pico
	a.apkBusy = true
	a.apkLocalSource = nil
	a.apkStage = "正在检查安装包…"
	a.apkProgress = 0
	a.apkSpeed = ""
	a.apkLastResult = ""
	if guide {
		a.onboard.installTried = true
	}
	ctx, cancel := context.WithCancel(context.Background())
	if len(candidates) != 0 {
		a.apkStage = "正在校验同目录安装包的正式签名…"
		a.apkCancel = cancel
	}

	go func() {
		defer func() {
			cancel()
			a.mu.Lock()
			a.apkBusy = false
			a.apkCancel = nil
			a.mu.Unlock()
			a.pollHardwareOnce()
			a.invalidate()
		}()
		if len(candidates) != 0 {
			minCode := 0
			if automatic {
				minCode = dev.AppCode
			}
			chosen, err := a.apkUpdater.VerifiedSibling(ctx, candidates, pico, minCode)
			if err == nil {
				defer chosen.Close()
			}
			a.mu.Lock()
			a.apkCancel = nil
			current := a.primaryDeviceLocked()
			switch {
			case ctx.Err() != nil || (guide && (!a.onboardingActiveLocked() || a.onboard.step != obInstall)):
				a.apkLastResult = "已取消安装，可手动选择安装包"
			case current == nil || current.Serial != serial || current.IsPico() != pico || (guide && !a.onboard.matchesHeadset(current)):
				a.apkLastResult = "头显已变化，已取消安装"
			case err != nil:
				a.apkLastResult = err.Error()
			case automatic && current.Installed && current.AppCode >= chosen.Source.VersionCode:
				a.apkLastResult = "头显已安装相同或更高版本，无需重复安装"
			default:
				source := chosen.Source
				a.apkLocalSource = &source
				apkPath = chosen.InstallPath()
			}
			ready := a.apkLocalSource != nil
			a.mu.Unlock()
			if !ready {
				return
			}
		}
		if a.installAPKToSerial(context.Background(), serial, apkPath, 0.35) && remember && !pico {
			a.mu.Lock()
			a.settings.LastLocalAPK = apkPath
			a.saveAsyncLocked()
			a.mu.Unlock()
		}
	}()
}

func apkFileFilters() []mygo.FileFilter {
	return []mygo.FileFilter{
		{Name: "Android 安装包（含 .apk.1）", Extensions: []string{"apk", "1", "apk.*"}},
		{Name: "所有文件", Extensions: []string{"*"}},
	}
}

func (a *App) PickLocalAPKAndInstall() {
	a.mu.Lock()
	win, dev := a.win, a.primaryDeviceLocked()
	blocked := dev == nil || a.headsetBusyLocked()
	if !blocked && a.onboardingActiveLocked() && a.onboard.step == obInstall {
		// A delayed GitHub response must not start an install behind the picker.
		a.onboard.installTried = true
	}
	a.mu.Unlock()
	if blocked {
		return
	}
	go func() {
		paths, err := a.openDialog(mygo.OpenDialogOptions{
			Parent:  win,
			Title:   "选择 ABPlayer 主程序 · " + dev.DisplayModel() + "（插件请用「装插件包」）",
			Filters: apkFileFilters(),
		})
		if err != nil {
			a.setNotice("err", "选择安装包失败："+err.Error())
			return
		}
		if len(paths) == 0 {
			return
		}
		a.installLocalAPK(paths[0], dev, true)
	}()
}

func (a *App) installAPKToSerial(ctx context.Context, serial, apkPath string, startProg float64) bool {
	a.mu.Lock()
	a.apkStage = "正在通过 ADB 安装到头显…"
	client := a.adbClient
	a.apkProgress = startProg
	a.apkSpeed = ""
	a.mu.Unlock()
	a.invalidate()

	err := client.InstallAPK(ctx, serial, apkPath, func(line string) {
		a.mu.Lock()
		a.apkStage = line
		// Only a successful ADB exit may complete the installation step.
		a.apkProgress = min(0.94, a.apkProgress+0.12)
		a.mu.Unlock()
		a.invalidate()
	})
	if err != nil {
		a.mu.Lock()
		a.apkLastResult = err.Error()
		a.mu.Unlock()
		a.setNotice("err", err.Error())
		return false
	}
	a.mu.Lock()
	a.apkProgress = 1.0
	a.apkProgressUntil = a.nowLocked().Add(headsetSuccessDuration)
	a.apkLastResult = a.apkStage
	a.mu.Unlock()
	a.setNotice("ok", "头显应用安装完成")
	return true
}

// --- Bilibili QR Login & Ephemeral One-Click Push ---

func (a *App) StartBiliQRLogin() {
	a.stopQRLogin()
	ctx, cancel := context.WithCancel(context.Background())

	a.mu.Lock()
	a.qrModalOpen = true
	a.qrLoading = true
	a.qrURL = ""
	a.qrMatrix = nil
	a.qrStatus = "正在生成 B 站登录二维码…"
	a.qrCancel = cancel
	gen := a.authGen
	a.mu.Unlock()
	a.invalidate()

	go func() {
		res, err := a.biliClient.GenerateQR(ctx)
		if err != nil {
			a.mu.Lock()
			a.qrLoading = false
			a.qrStatus = err.Error()
			a.mu.Unlock()
			a.invalidate()
			return
		}
		mat, err := qrcode.Encode(res.URL)
		if err != nil {
			a.mu.Lock()
			a.qrLoading = false
			a.qrStatus = "生成二维码矩阵失败: " + err.Error()
			a.mu.Unlock()
			a.invalidate()
			return
		}
		a.mu.Lock()
		a.qrLoading = false
		a.qrURL = res.URL
		a.qrMatrix = mat
		a.qrStatus = "请用手机 B 站扫码授权"
		a.mu.Unlock()
		a.invalidate()

		ticker := time.NewTicker(1800 * time.Millisecond)
		defer ticker.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-ticker.C:
				poll, perr := a.biliClient.PollQR(ctx, res.QRCodeKey)
				if perr != nil && poll.State == "error" {
					a.mu.Lock()
					a.qrStatus = poll.Message
					a.mu.Unlock()
					a.invalidate()
					continue
				}
				switch poll.State {
				case "waiting", "scanned":
					a.mu.Lock()
					a.qrStatus = poll.Message
					a.mu.Unlock()
					a.invalidate()
				case "expired":
					a.mu.Lock()
					a.qrStatus = poll.Message
					a.mu.Unlock()
					a.invalidate()
					return
				case "confirmed":
					if poll.Session != nil {
						if ctx.Err() == nil {
							a.storeBili(gen, *poll.Session)
						}
					}
					return
				}
			}
		}
	}()
}

func (a *App) stopQRLogin() {
	a.mu.Lock()
	a.authGen++
	cancel := a.qrCancel
	a.qrCancel = nil
	a.qrModalOpen = false
	a.mu.Unlock()
	if cancel != nil {
		cancel()
	}
	a.invalidate()
}

func (a *App) ImportCookiesFile() {
	a.stopQRLogin()
	a.mu.Lock()
	gen := a.authGen
	a.mu.Unlock()
	go func() {
		paths, err := mygo.Dialog.Open(mygo.OpenDialogOptions{
			Parent: a.win,
			Title:  "导入 B 站 Netscape cookies.txt",
			Filters: []mygo.FileFilter{
				{Name: "Cookie 文件", Extensions: []string{"txt", "cookies"}},
			},
		})
		if err != nil || len(paths) == 0 {
			return
		}
		raw, err := os.ReadFile(paths[0])
		if err != nil {
			a.setNotice("err", "读取文件失败: "+err.Error())
			return
		}
		ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
		defer cancel()
		sess, err := a.biliClient.VerifyCookieHeader(ctx, string(raw))
		if err != nil {
			a.setNotice("err", err.Error())
			return
		}
		a.storeBili(gen, sess)
	}()
}

func boolPtr(v bool) *bool { return &v }

func (a *App) avmWebSettingsURL() string {
	return a.avmManager.BaseURL() + "/#/settings"
}

func (a *App) openAvmWeb() {
	if err := a.openURL(a.avmManager.BaseURL()); err != nil {
		a.setNotice("err", "打开 AVM 片匣 Web 失败："+err.Error())
	}
}

func (a *App) openAvmWebSettings() {
	if err := a.openURL(a.avmWebSettingsURL()); err != nil {
		a.setNotice("err", "打开 AVM 片匣 Web 失败："+err.Error())
	}
}

func (a *App) EnableAndSyncAvm() {
	a.mu.Lock()
	if a.settings.Staging() {
		a.mu.Unlock()
		return
	}
	if !a.avmAgeConfirmed && !a.settings.AvmEnabled {
		a.mu.Unlock()
		a.setNotice("err", "开启 AVM 片匣（R18）前请先勾选年满 18 周岁确认")
		return
	}
	a.avmAgeConfirmed = true
	a.settings.LibraryDisabled = false
	a.settings.PushAvm = true
	a.settings.AvmEnabled = true
	a.saveAsyncLocked()
	online := a.avmOnline && matchesLibrary(a.settings, a.avmHealth)
	questOn := a.primaryDeviceLocked() != nil
	a.mu.Unlock()
	a.invalidate()
	if !online {
		a.startLibrary()
		a.setNotice("info", "已开启 AVM 片匣，正在启动服务；就绪后连接数据线即可同步到头显")
		return
	}
	if !questOn {
		a.setNotice("info", "已开启 AVM 片匣，请通过数据线连接头显后同步")
		return
	}
	a.beginPairing("avm-sync")
}

func (a *App) SyncAvmToQuest() {
	a.mu.Lock()
	a.settings.PushAvm = true
	a.saveAsyncLocked()
	a.mu.Unlock()
	a.beginPairing("avm-sync")
}

func (a *App) buildPushPayloadLocked() syncpush.ConfigPayload {
	pushExt := a.settings.PushExternal && a.externalSyncStatusLocked().ready
	pushCloud := a.settings.PushCloudDrives && a.cloudSyncStatusLocked().ready
	pushEmby := a.settings.PushEmbyServers && a.embySyncStatusLocked().ready
	return a.buildPushPayloadForSelectionLocked(a.settings.PushAvm, a.settings.PushSpatial, a.settings.PushBilibili, pushExt, pushCloud, pushEmby)
}

func (a *App) buildPushPayloadForLocked(pushAvm, pushSpatial, pushBili bool) syncpush.ConfigPayload {
	return a.buildPushPayloadForSelectionLocked(pushAvm, pushSpatial, pushBili, false, false, false)
}

func (a *App) buildPushPayloadForAllLocked(pushAvm, pushSpatial, pushBili, pushExt bool) syncpush.ConfigPayload {
	return a.buildPushPayloadForSelectionLocked(pushAvm, pushSpatial, pushBili, pushExt, false, false)
}

func (a *App) buildPushPayloadForSelectionLocked(pushAvm, pushSpatial, pushBili, pushExt, pushCloud, pushEmby bool) syncpush.ConfigPayload {
	var p syncpush.ConfigPayload
	p.DesktopID = a.settings.DesktopID
	p.DesktopName, _ = os.Hostname()
	if strings.TrimSpace(p.DesktopName) == "" {
		p.DesktopName = "ABPlayer PC"
	}
	if pushAvm {
		p.AvmOrigin = a.resolvedAvmOriginLocked()
		p.AvmToken = a.resolvedAvmTokenLocked()
		p.AvmEnabled = boolPtr(a.settings.AvmEnabled)
	}
	if pushSpatial {
		p.SpatialOrigin = a.resolvedSpatialOriginLocked()
	}
	if !a.settings.Staging() && pushBili && a.biliSession.LoggedIn {
		p.BilibiliCookie = a.biliSession.CookieHeader
		p.BilibiliAccessKey = a.biliSession.AccessKey
	}
	if !a.settings.Staging() && pushExt {
		if origin, ok := syncpush.ValidateExternalOrigin(a.settings.ExternalSource.Origin); ok {
			p.ExtSourceOrigin = origin
			p.ExtSourceName = strings.TrimSpace(a.settings.ExternalSource.Name)
			p.ExtSourceDial = config.NormalizeExternalDialect(a.settings.ExternalSource.Dialect)
			p.ExtSourceAuth = config.NormalizeExternalAuthMode(a.settings.ExternalSource.AuthMode)
			if p.ExtSourceAuth != "none" {
				p.ExtSourceSecret = a.resolvedExternalSecretLocked(origin)
			}
		}
	}
	if !a.settings.Staging() && pushCloud {
		p.CloudDriveEnabled = boolPtr(a.settings.CloudDriveEnabled)
		p.CloudDrives = a.buildCloudPayloadsLocked()
	}
	if !a.settings.Staging() && pushEmby {
		p.EmbyEnabled = boolPtr(a.settings.EmbyEnabled)
		p.EmbyServers = a.buildEmbyPayloadsLocked()
	}
	return p
}

func (a *App) PickDirectory(title string, apply func(string)) {
	go func() {
		paths, err := a.openDialog(mygo.OpenDialogOptions{
			Parent:    a.win,
			Title:     title,
			Directory: true,
		})
		if err != nil || len(paths) == 0 {
			return
		}
		apply(paths[0])
		a.saveSettings()
	}()
}

// RepairADB re-extracts bundled ADB if needed and re-probes ADB availability and USB headsets.
func (a *App) RepairADB() {
	a.mu.Lock()
	if a.adbRepairBusy {
		a.mu.Unlock()
		return
	}
	a.adbRepairBusy = true
	a.adbRepairStatus = "正在重新释放并检测 ADB…"
	a.mu.Unlock()
	a.invalidate()

	go func() {
		a.hwProbeMu.Lock()
		select {
		case <-a.stopCh:
			a.hwProbeMu.Unlock()
			a.mu.Lock()
			a.adbRepairBusy = false
			a.mu.Unlock()
			return
		default:
		}
		installErr := adb.InstallBundled()
		a.pollHardwareOnceLocked()
		a.mu.Lock()
		a.adbRepairBusy = false
		avail := a.adbAvailable
		switch {
		case avail:
			a.adbRepairStatus = ""
		case installErr != nil:
			a.adbRepairStatus = "重新释放随包 ADB 失败：" + installErr.Error()
		default:
			a.adbRepairStatus = "仍未检测到可用 ADB，请检查安全软件拦截或重新安装桌面端"
		}
		a.mu.Unlock()
		a.hwProbeMu.Unlock()
		a.invalidate()
		if avail {
			a.setNotice("ok", "ADB 已恢复可用")
		} else if installErr != nil {
			a.setNotice("err", "重新释放随包 ADB 失败："+installErr.Error())
		} else {
			a.setNotice("warn", "仍未检测到可用 ADB，请检查安全软件拦截")
		}
	}()
}
