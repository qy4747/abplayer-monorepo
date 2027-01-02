package uiapp

import (
	"context"
	"fmt"
	"strings"
	"time"

	"github.com/egoist/mygo/ui"

	"ab-player-desktop/internal/adb"
	"ab-player-desktop/internal/apk"
	"ab-player-desktop/internal/bootstrap"
	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/qrcode"
	"ab-player-desktop/internal/syncpush"
	"ab-player-desktop/internal/sysproxy"
)

type onboardStep int

const (
	obWelcome onboardStep = iota
	obPrepare
	obHeadset
	obInstall
	obLibrary
	obAvm
	obSpatial
	obBili
	obSync
	obReady
	obStepCount
)

// onboardState is the first-run guide's progress. It lives only in memory:
// an interrupted guide starts again from the welcome page.
type onboardState struct {
	step            onboardStep
	skipLibrary     bool
	skipAvm         bool
	avmAgeConfirmed bool
	skip3D          bool
	syncBili        bool
	serial          string
	pico            bool
	manualAPK       bool
	installTried    bool
	synced          *pairSelection
	welcomeStart    time.Time
	welcomeHover    int
}

func (s onboardState) matchesHeadset(d *adb.Device) bool {
	return d != nil && d.Serial == s.serial && d.IsPico() == s.pico
}

func initialOnboarding(cfg config.Settings) onboardState {
	return onboardState{
		skipLibrary:     cfg.LibraryDisabled,
		skipAvm:         cfg.LibraryDisabled || !cfg.AvmEnabled,
		avmAgeConfirmed: cfg.AvmEnabled,
		skip3D:          cfg.LibraryDisabled || !(cfg.PushSpatial || cfg.SpatialSyncPending),
		syncBili:        cfg.PushBilibili,
		welcomeHover:    -1,
	}
}

func (a *App) onboardingActiveLocked() bool {
	return !a.settings.OnboardingDone && !a.settings.Staging()
}

func (a *App) restartOnboarding() {
	a.mu.Lock()
	a.commitDraftLocked()
	a.settings.OnboardingDone = false
	a.settingsOpen = false
	a.onboard = initialOnboarding(a.settings)
	if a.primaryDeviceLocked() == nil && a.settings.TargetDeviceSerial != "" {
		a.settings.TargetDeviceSerial = ""
	}
	a.cancelPairingLocked()
	a.pushStatus = ""
	a.pendingSpatialPrompted = false
	a.pendingSpatialModal = false
	a.saveAsyncLocked()
	a.mu.Unlock()
	a.invalidate()
}

func (a *App) finishOnboarding() {
	a.mu.Lock()
	a.settings.OnboardingDone = true
	a.onboard.synced = nil
	a.saveAsyncLocked()
	a.mu.Unlock()
	a.switchTab(TabPCFolders)
}

// goOnboard moves the guide and starts whatever the new page checks, so the
// user only watches the items tick.
func (a *App) goOnboard(to onboardStep) {
	a.mu.Lock()
	from := a.onboard.step
	a.onboard.step = to
	if to == obWelcome {
		a.onboard.welcomeStart = time.Time{}
		a.onboard.welcomeHover = -1
	}
	skipLibrary := a.onboard.skipLibrary
	skipAvm := a.onboard.skipAvm
	loggedIn := a.biliSession.LoggedIn
	needRelease := a.releaseInfo == nil && !a.releaseLoading
	if to == obInstall && !a.apkBusy {
		a.onboard.installTried = false
		a.apkLocalSource = nil
		a.apkLastResult = ""
		a.apkProgress = 0
	}
	if from == obSync && (to != obReady || a.pushBusy) {
		a.cancelPairingLocked()
		a.pushStatus = ""
	}
	a.mu.Unlock()
	if from == obBili && to != obBili {
		a.stopQRLogin()
	}
	if from == obInstall && to != obInstall {
		a.CancelAPKDownload()
	}
	switch to {
	case obHeadset:
		if needRelease {
			a.CheckAPKRelease()
		}
	case obInstall:
		a.autoInstallAPK()
	case obLibrary:
		if !skipLibrary {
			a.startLibrary()
			a.refreshLibraryFolders(true)
		}
	case obAvm:
		if !skipLibrary && !skipAvm {
			a.startLibrary()
		}
	case obBili:
		if !loggedIn {
			a.StartBiliQRLogin()
		}
	case obSync:
		a.startOnboardSync()
	}
	a.invalidate()
}

func apkCurrent(dev *adb.Device, rel *apk.ReleaseInfo) bool {
	return dev != nil && !dev.IsPico() && dev.Installed && rel != nil && rel.APKAsset != nil && !rel.NewerThan(dev.AppCode)
}

// Entering the guide's install step is the trigger, not plugging in a headset.
// An adjacent release takes priority over GitHub, even during a slow lookup.
func (a *App) autoInstallAPK() {
	a.mu.Lock()
	dev := a.primaryDeviceLocked()
	rel := a.releaseInfo
	if !a.onboardingActiveLocked() || a.onboard.step != obInstall || a.onboard.manualAPK ||
		!a.onboard.matchesHeadset(dev) || a.onboard.installTried || a.headsetBusyLocked() {
		a.mu.Unlock()
		return
	}
	candidates := a.localAPKs.For(dev.IsPico())
	if len(candidates) > 0 && candidates[0].Adjacent {
		if a.apkUpdater.HasReleasePin() && (!dev.Installed || dev.AppCode > 0 && dev.AppCode < candidates[0].VersionCode) {
			a.startLocalAPKLocked(*dev, "", false, candidates)
		}
		a.mu.Unlock()
		a.invalidate()
		return
	}
	if dev.IsPico() || apkCurrent(dev, rel) || rel == nil || rel.APKAsset == nil {
		a.mu.Unlock()
		return
	}
	a.onboard.installTried = true
	a.mu.Unlock()
	a.downloadAndInstallReleaseAPK(dev.Serial)
}

func (a *App) retryOnboardInstall() {
	a.mu.Lock()
	a.onboard.installTried = false
	a.apkLastResult = ""
	needRelease := a.releaseInfo == nil && !a.releaseLoading
	a.mu.Unlock()
	if needRelease {
		a.CheckAPKRelease()
	}
	a.autoInstallAPK()
}

// Keep the user's choice across restarts, but never block library pairing
// on a CUDA install. A later sync is always initiated by the user.
func (a *App) startOnboardSync() {
	a.mu.Lock()
	a.cancelPairingLocked()
	a.pushStatus = ""
	a.settings.PushAvm = !a.onboard.skipLibrary
	a.settings.AvmEnabled = !a.onboard.skipLibrary && !a.onboard.skipAvm && a.onboard.avmAgeConfirmed
	a.avmAgeConfirmed = a.settings.AvmEnabled
	a.settings.SpatialSyncPending = a.settings.PushAvm && !a.onboard.skip3D
	a.settings.PushSpatial = a.settings.SpatialSyncPending && a.sameLibraryLocked()
	if a.settings.SpatialSyncPending && !a.settings.PushSpatial {
		a.pendingSpatialPrompted = false
		a.pendingSpatialModal = false
	}
	a.settings.PushBilibili = a.biliSession.LoggedIn && a.onboard.syncBili
	nothing := !a.settings.PushAvm && !a.settings.PushBilibili
	a.saveAsyncLocked()
	a.mu.Unlock()
	if !nothing {
		a.beginPairing("")
	}
}

func (a *App) retryOnboardPrepare() {
	a.mu.Lock()
	if a.power[TabAvm].pending != "" || a.runtimeManager.ServiceStatus("avm").Active {
		a.mu.Unlock()
		return
	}
	a.mu.Unlock()
	a.restartOnboardPrepare()
}

func (a *App) restartOnboardPrepare() {
	a.mu.Lock()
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
	cfg := a.settings
	a.power[TabAvm].failure = ""
	a.power[TabAvm].pending = "准备环境"
	a.mu.Unlock()
	a.invalidate()
	go func() {
		defer func() {
			cancel()
			close(done)
		}()
		if oldDone != nil {
			<-oldDone
		}
		if ctx.Err() != nil {
			return
		}
		_, err := unpackService(cfg, TabAvm)
		if err == nil && cfg.AvmDir != "" {
			_, err = a.runtimeManager.EnsureServiceVenv(ctx, cfg.AvmDir, "avm")
		}
		if ctx.Err() != nil {
			return
		}
		a.mu.Lock()
		if a.prepGen != gen {
			a.mu.Unlock()
			return
		}
		a.power[TabAvm].pending = ""
		if err != nil {
			a.power[TabAvm].failure = err.Error()
		}
		a.mu.Unlock()
		a.invalidate()
		if err == nil && autoStartsLibrary(cfg) {
			a.startLibrary()
		}
	}()
}

func friendlyPrepareError(raw string) string {
	s := strings.TrimSpace(raw)
	if s == "" {
		return "运行环境准备失败，请重试"
	}
	low := strings.ToLower(s)
	switch {
	case strings.Contains(low, "sha256"):
		return "组件校验未通过，可能是下载中断或被安全软件拦截，请重试"
	case strings.Contains(low, "http ") || strings.Contains(low, "timeout") || strings.Contains(low, "timed out") ||
		strings.Contains(low, "connection") || strings.Contains(low, "eof") || strings.Contains(low, "tls") ||
		strings.Contains(low, "dns") || strings.Contains(low, "failed to download") || strings.Contains(s, "依赖安装失败") ||
		strings.Contains(s, "下载便携环境失败"):
		return "下载运行环境失败，请检查网络或开启下方「下载镜像」后重试"
	}
	if line, _, ok := strings.Cut(s, "\n"); ok {
		s = strings.TrimSpace(line)
	}
	if len([]rune(s)) > 72 {
		s = string([]rune(s)[:72]) + "…"
	}
	return s
}

func (a *App) setOnboardSkipLibrary(skip bool) {
	a.mu.Lock()
	a.onboard.skipLibrary = skip
	if skip {
		a.onboard.skipAvm = true
		a.onboard.skip3D = true
	}
	a.mu.Unlock()
	if !skip {
		a.startLibrary()
		a.refreshLibraryFolders(true)
	}
	a.invalidate()
}

func (a *App) setOnboardSkipAvm(skip bool) {
	a.mu.Lock()
	a.onboard.skipAvm = skip
	skipLibrary := a.onboard.skipLibrary
	a.mu.Unlock()
	if !skip && !skipLibrary {
		a.startLibrary()
	}
	a.invalidate()
}

func (a *App) leaveOnboardLibrary() {
	a.mu.Lock()
	skip := a.onboard.skipLibrary
	changed := false
	if a.settings.LibraryDisabled != skip {
		a.settings.LibraryDisabled = skip
		changed = true
	}
	if skip && a.settings.AvmEnabled {
		a.settings.AvmEnabled = false
		changed = true
	}
	if changed {
		a.saveAsyncLocked()
	}
	a.mu.Unlock()
	if skip {
		a.stopSkippedLibrary()
	}
	a.goOnboard(obAvm)
}

func (a *App) setOnboardAvmAgeConfirmed(confirmed bool) {
	a.mu.Lock()
	a.onboard.avmAgeConfirmed = confirmed
	if !confirmed {
		a.avmAgeConfirmed = a.settings.AvmEnabled
	}
	a.mu.Unlock()
	a.invalidate()
}

func (a *App) leaveOnboardAvm() {
	a.mu.Lock()
	enabled := !a.onboard.skipLibrary && !a.onboard.skipAvm && a.onboard.avmAgeConfirmed
	a.avmAgeConfirmed = enabled
	if a.settings.AvmEnabled != enabled {
		a.settings.AvmEnabled = enabled
		a.saveAsyncLocked()
	}
	a.mu.Unlock()
	a.goOnboard(obSpatial)
}

// Choosing PC 3D prepares it in the background; the guide does not wait for
// the large CUDA download.
func (a *App) leaveOnboardSpatial() {
	a.mu.Lock()
	start := !a.onboard.skip3D && !a.onboard.skipLibrary
	a.settings.SpatialSyncPending = start
	a.settings.PushSpatial = start && a.sameLibraryLocked()
	if start && !a.settings.PushSpatial {
		a.pendingSpatialPrompted = false
		a.pendingSpatialModal = false
	}
	a.saveAsyncLocked()
	v := a.powerLocked(TabSpatial)
	start = start && !v.running && !v.locked && a.avmOnline && matchesLibrary(a.settings, a.avmHealth)
	a.mu.Unlock()
	if start {
		a.toggleService(TabSpatial, v)
	}
	a.goOnboard(obBili)
}

type checkState int

const (
	checkIdle checkState = iota
	checkBusy
	checkDone
	checkWarn
)

func checkIndicator(c *ui.Context, key string, pal Palette, state checkState) {
	switch state {
	case checkBusy:
		drawProgressRing(c, key, pal, 22, 2.2, 0, pal.Accent, true, nil)
	case checkDone:
		ui.Box(c.Key(key)).Size(22, 22).Radius(11).Background(pal.StatusOK).Center().Children(func() {
			ui.Icon(c, iconCheck).Size(13, 13).TextColor(pal.AccentText)
		})
	case checkWarn:
		ui.Box(c.Key(key)).Size(22, 22).Radius(11).Background(pal.StatusWarn).Center().Children(func() {
			ui.Text(c, "!").FontSize(12).FontWeight(700).TextColor(pal.AccentText)
		})
	default:
		ui.Box(c.Key(key)).Size(22, 22).Draw(func(p *ui.Painter, r ui.Rect) {
			p.Stroke(ui.Rect{X: r.X + 1, Y: r.Y + 1, W: r.W - 2, H: r.H - 2}, pal.TrackBg, 10, 1.5)
		})
	}
}

// checkRow is one line of a guide page: an indicator the program sets, a
// title and a short plain explanation. extra adds trailing buttons.
func checkRow(c *ui.Context, key string, pal Palette, state checkState, title, detail string, extra func()) {
	surfaceCard(c.Key(key), pal, 14, 12, 14).FillWidth().Children(func() {
		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(12).Children(func() {
			checkIndicator(c, key+"-ind", pal, state)
			ui.Column(c).Grow(1).Gap(3).Children(func() {
				ui.Text(c, title).FontSize(13).FontWeight(600).TextColor(pal.TextPrimary)
				if detail != "" {
					col := pal.TextSecondary
					if state == checkWarn {
						col = pal.StatusWarn
					}
					ui.Text(c, detail).FontSize(11.5).TextColor(col)
				}
			})
			if extra != nil {
				extra()
			}
		})
	})
}

func skipBox(c *ui.Context, key string, pal Palette, checked bool, disabled bool, label, note string) (bool, bool) {
	changed := false
	surfaceCard(c.Key(key), pal, 14, 12, 14).FillWidth().Gap(6).Children(func() {
		box := ui.Checkbox(c.Key(key+"-box"), &checked, label).Disabled(disabled)
		changed = box.Changed()
		ui.Text(c, note).FontSize(11.5).TextColor(pal.TextSecondary).Padding(0, 0, 0, 26)
	})
	return checked, changed && !disabled
}

type onboardPage struct {
	icon        *ui.SVG
	title, desc string
	primary     string
	primaryOK   bool
	onPrimary   func()
	secondary   string
	onSecondary func()
	back        onboardStep
	hasBack     bool
	content     func()
}

type onboardView struct {
	st              onboardState
	dev             *adb.Device
	onlineHeadsets  []adb.Device
	found           bool
	unauthorized    bool
	offline         bool
	adbAuthBusy     bool
	adbAuthStatus   string
	adbRepairBusy   bool
	adbRepairStatus string
	tools           toolChecks
	avmPower        powerView
	avmPrepStage    string
	avmPrepFrac     float64
	mirrorCfg       config.Settings
	spatialPower    powerView
	avmOnline       bool
	avmReady        bool
	folderSaving    bool
	headsetAPKView
	apkBusy        bool
	apkCanCancel   bool
	apkStage       string
	bili           string
	loggedIn       bool
	qrMat          *qrcode.Matrix
	qrStatus       string
	pushBusy       bool
	pushDone       bool
	pushStatus     string
	pushAvm        bool
	pushSpatial    bool
	spatialPending bool
	spatialReady   bool
	pushBili       bool
	ack            syncpush.AckResult
	spatialStage   string
}

func (a *App) onboardSnapshot() onboardView {
	a.mu.Lock()
	defer a.mu.Unlock()
	a.invalidateChangedPairingLocked()
	dev := a.primaryDeviceLocked()
	v := onboardView{
		st:              a.onboard,
		dev:             dev,
		adbAuthBusy:     a.adbAuthBusy,
		adbAuthStatus:   a.adbAuthStatus,
		adbRepairBusy:   a.adbRepairBusy,
		adbRepairStatus: a.adbRepairStatus,
		tools:           a.tools,
		avmPower:        a.powerLocked(TabAvm),
		mirrorCfg:       a.settings,
		spatialPower:    a.powerLocked(TabSpatial),
		avmOnline:       a.avmOnline,
		avmReady:        a.avmOnline && matchesLibrary(a.settings, a.avmHealth),
		folderSaving:    a.folders.shares.saving || a.folders.photos.saving,
		headsetAPKView:  a.headsetAPKLocked(dev),
		apkBusy:         a.apkBusy,
		apkCanCancel:    a.apkCancel != nil,
		apkStage:        a.apkStage,
		bili:            a.biliSession.Username,
		loggedIn:        a.biliSession.LoggedIn,
		qrMat:           a.qrMatrix,
		qrStatus:        a.qrStatus,
		pushBusy:        a.pushBusy,
		pushDone:        a.pushDone,
		pushStatus:      a.pushStatus,
		pushAvm:         a.settings.PushAvm,
		pushSpatial:     a.settings.PushSpatial,
		spatialPending:  a.settings.SpatialSyncPending,
		spatialReady:    a.sameLibraryLocked(),
		pushBili:        a.settings.PushBilibili,
		ack:             a.lastAck,
	}
	for _, d := range a.devices {
		if d.IsWireless() {
			continue
		}
		if d.State == "unauthorized" {
			v.unauthorized = true
		}
		if d.State == "offline" {
			v.offline = true
		}
		if d.OnlineHeadset() {
			v.onlineHeadsets = append(v.onlineHeadsets, d)
			v.found = true
		}
	}
	v.found = v.found || v.unauthorized || v.offline
	if rt := a.runtimeManager.ServiceStatus("avm"); rt.Active {
		v.avmPrepStage, v.avmPrepFrac = rt.Stage, rt.Fraction
		if g := a.runtimeManager.Status(); g.Active && g.Stage != "" {
			v.avmPrepStage, v.avmPrepFrac = g.Stage, g.Fraction
		}
	}
	if rt := a.runtimeManager.ServiceStatus("spatial"); rt.Active {
		v.spatialStage = rt.Stage
	}
	return v
}

func (a *App) renderOnboarding(c *ui.Context, pal Palette) {
	v := a.onboardSnapshot()

	ui.Row(c.Key("ob-bar")).FillWidth().Height(44).Padding(6, 14, 0, 18).AlignItems(ui.Center).DragWindow().Children(func() {
		ui.Row(c).AlignItems(ui.Center).Gap(7).Children(func() {
			ui.Image(c, brandDesktopSVG).Size(20, 20)
			ui.Text(c, "ABPlayer").FontSize(12.5).FontWeight(600).TextColor(pal.TextPrimary)
			if v.st.step == obWelcome {
				ui.Box(c).Padding(2, 7).Radius(99).Background(pal.SubtleBg).Children(func() {
					ui.Text(c, "头显桌面伴侣").FontSize(10.5).FontWeight(500).TextColor(pal.TextSecondary).SingleLine()
				})
			}
		})
		ui.Spacer(c)
		a.renderWindowControls(c, pal)
	})
	if v.st.step == obWelcome {
		a.renderWelcomeScreen(c, pal, v)
		return
	}
	page := a.onboardPageFor(c, pal, v)
	ui.Column(c.Key("ob-body")).Grow(1).FillWidth().AlignItems(ui.Center).Padding(0, 24, 20, 24).Children(func() {
		ui.Column(c.Key("ob-panel")).Width(560).Grow(1).Gap(14).Children(func() {
			ui.Row(c.Key("ob-dots")).FillWidth().Justify(ui.Center).Gap(6).Children(func() {
				steps := obStepCount
				if (v.st.skipAvm || v.st.skipLibrary) && v.st.step < obReady {
					steps = obReady
				}
				for i := range steps {
					w, col := float32(6), pal.TrackBg
					if i == v.st.step {
						w, col = 18, pal.Accent
					} else if i < v.st.step {
						col = pal.Accent.Alpha(0.35)
					}
					ui.Box(c).Size(w, 6).Radius(3).Background(col)
				}
			})
			ui.Column(c.Key("ob-head")).FillWidth().AlignItems(ui.Center).Gap(8).Padding(4, 0, 2, 0).Children(func() {
				tile, ink := pal.AccentSoft, pal.Accent
				iconSize := float32(24)
				if v.st.step == obReady {
					tile, ink = pal.StatusOK, pal.AccentText
				} else if v.st.step == obAvm {
					tile, ink, iconSize = pal.StatusErr.Alpha(0.14), pal.StatusErr, 28
				}
				ui.Box(c).Size(52, 52).Radius(16).Background(tile).Center().Children(func() {
					ui.Icon(c, page.icon).Size(iconSize, iconSize).TextColor(ink)
				})
				ui.Text(c, page.title).FontSize(22).FontWeight(700).TextColor(pal.TextPrimary)
				ui.Text(c, page.desc).FontSize(13).TextColor(pal.TextSecondary).TextAlign(ui.Center).MaxWidth(500)
			})
			ui.Scroll(c.Key(fmt.Sprintf("ob-scroll-%d", v.st.step))).Grow(1).FillWidth().Scrollbars(false).Children(func() {
				ui.Column(c).FillWidth().Gap(8).Padding(2, 0).Children(page.content)
			})
			ui.Row(c.Key("ob-footer")).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
				if page.hasBack && largePillButton(c, "ob-back", pal, "返回", false, false) {
					a.goOnboard(page.back)
				}
				ui.Spacer(c)
				if page.secondary != "" && largePillButton(c, "ob-secondary", pal, page.secondary, false, false) {
					page.onSecondary()
				}
				if largePillButton(c, "ob-primary", pal, page.primary, true, !page.primaryOK) {
					page.onPrimary()
				}
			})
		})
	})
}

func (a *App) onboardPageFor(c *ui.Context, pal Palette, v onboardView) onboardPage {
	next := func(s onboardStep) func() { return func() { a.goOnboard(s) } }
	step := v.st.step
	p := onboardPage{primary: "继续", primaryOK: true, hasBack: step > obWelcome && step < obReady, back: step - 1}
	switch step {
	case obWelcome:
		p.icon, p.title = iconQuest, "欢迎使用 ABPlayer"
		p.desc = "连接头显后，可以通过局域网播放电脑上的视频，也可以登录 B 站。"
		p.primary, p.onPrimary = "开始", next(obPrepare)
		p.content = func() {
			for i, f := range [...]struct {
				icon        *ui.SVG
				title, text string
			}{
				{iconFolder, "PC 文件夹", "选择一个或多个文件夹，在头显中按目录浏览和播放视频"},
				{iconModel, "PC 3D 转换", "借助电脑的 NVIDIA 显卡，将普通 2D 视频实时转为 3D"},
				{iconQR, "B 站", "扫码登录一次，即可在头显中直接观看 B 站视频"},
			} {
				surfaceCard(c.Key(fmt.Sprintf("ob-feature-%d", i)), pal, 14, 12, 14).FillWidth().Children(func() {
					ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(12).Children(func() {
						ui.Icon(c, f.icon).Size(18, 18).TextColor(pal.Accent)
						ui.Column(c).Grow(1).Gap(3).Children(func() {
							ui.Text(c, f.title).FontSize(13).FontWeight(600).TextColor(pal.TextPrimary)
							ui.Text(c, f.text).FontSize(11.5).TextColor(pal.TextSecondary)
						})
					})
				})
			}
		}

	case obPrepare:
		p.icon, p.title = iconGear, "检查电脑环境"
		p.desc = "正在自动检查并准备所需组件，稍候即可继续。"
		preparing := v.avmPower.stage == "准备环境"
		p.primaryOK = v.tools.checked && v.tools.adb && !preparing
		p.onPrimary = next(obHeadset)
		p.content = func() {
			lib, libText := checkDone, "已就绪 · Python 3.11 与运行依赖完整"
			switch {
			case preparing:
				lib, libText = checkBusy, "正在准备运行环境，首次使用需自动下载组件…"
				if v.avmPrepStage != "" {
					libText = v.avmPrepStage
				}
			case v.avmPower.stage == "失败" && v.avmPower.detail != "":
				lib, libText = checkWarn, friendlyPrepareError(v.avmPower.detail)
			}
			checkRow(c, "ob-prep-lib", pal, lib, "电脑播放服务", libText, func() {
				if lib == checkWarn && pillButton(c, "ob-prep-retry", pal, iconRefresh, "重试", false, false) {
					a.retryOnboardPrepare()
				}
			})
			if preparing && v.avmPrepFrac > 0 {
				drawDualLinearBar(c, "ob-prep-bar", pal, 0, float32(v.avmPrepFrac), true, 4, pal.Accent)
			}
			media, mediaText := checkBusy, "正在检查…"
			if v.tools.checked {
				media, mediaText = checkDone, "已就绪 · FFmpeg 与 FFprobe 可用"
				if !v.tools.ffmpeg || !v.tools.ffprobe {
					media, mediaText = checkWarn, "缺少 FFmpeg，预览与转码暂不可用；请重启软件重新释放或检查安全软件拦截"
				}
			}
			checkRow(c, "ob-prep-media", pal, media, "视频解析与转码", mediaText, nil)
			tool, toolText := checkBusy, "正在检查…"
			if v.adbRepairBusy {
				tool, toolText = checkBusy, "正在重新释放并检测 ADB…"
			} else if v.tools.checked {
				tool, toolText = checkDone, "已就绪 · 支持通过数据线安装与同步"
				if !v.tools.adb {
					tool = checkWarn
					toolText = "ADB 不可用，请点击右侧按钮重新释放并检测，或检查安全软件拦截"
					if v.adbRepairStatus != "" {
						toolText = v.adbRepairStatus
					}
				}
			}
			checkRow(c, "ob-prep-adb", pal, tool, "数据线连接支持", toolText, func() {
				if v.tools.checked && !v.tools.adb && pillButton(c, "ob-prep-adb-repair", pal, iconRefresh, "修复并检测", false, v.adbRepairBusy) {
					a.RepairADB()
				}
			})
			a.renderOnboardMirrorCard(c, pal, v.mirrorCfg)
		}

	case obHeadset:
		p.icon, p.title = iconQuest, "连接头显"
		p.desc = "用数据线连接 Quest 或 PICO，戴上头显允许 USB 调试。"
		p.primaryOK = v.dev != nil && !v.apkBusy
		openInstaller := func(manual bool) {
			a.mu.Lock()
			a.onboard.serial = v.dev.Serial
			a.onboard.pico = v.dev.IsPico()
			a.onboard.manualAPK = manual
			a.mu.Unlock()
			a.goOnboard(obInstall)
		}
		p.onPrimary = func() { openInstaller(false) }
		p.content = func() {
			found, foundText := checkBusy, "正在等待数据线连接…"
			if v.found {
				found, foundText = checkDone, "已识别"
			}
			checkRow(c, "ob-hs-found", pal, found, "识别头显", foundText, nil)
			auth, authText := checkIdle, "连接后在头显中确认"
			switch {
			case v.dev != nil:
				auth, authText = checkDone, v.dev.DisplayModel()+" 已授权"
			case len(v.onlineHeadsets) > 0:
				auth, authText = checkWarn, "检测到已授权头显，请在下方选择要使用的设备"
			case v.unauthorized:
				auth, authText = checkBusy, "请戴上头显，在弹窗中选择「允许 USB 调试」（不要先点文件传输）"
			case v.offline:
				auth, authText = checkWarn, "头显连接中断（offline），请重新插拔数据线或点击重新请求授权"
			}
			checkRow(c, "ob-hs-auth", pal, auth, "头显授权", authText, func() {
				if v.dev != nil && pillButton(c, "ob-hs-local", pal, iconFolder, "本地安装", false, v.apkBusy) {
					openInstaller(true)
				}
			})
			if len(v.onlineHeadsets) > 0 && (v.dev == nil || len(v.onlineHeadsets) > 1) {
				options := make([]string, 0, len(v.onlineHeadsets))
				selected := "请选择头显"
				for _, d := range v.onlineHeadsets {
					label := d.DisplayModel() + " · " + d.Serial
					options = append(options, label)
					if v.dev != nil && v.dev.Serial == d.Serial {
						selected = label
					}
				}
				surfaceCard(c.Key("ob-hs-pick-card"), pal, 14, 10, 14).FillWidth().Children(func() {
					ui.Row(c).FillWidth().Gap(10).AlignItems(ui.Center).Children(func() {
						ui.Text(c, "选择头显").FontSize(12).TextColor(pal.TextMuted)
						if ui.Select(c.Key("ob-hs-select"), &selected, options).Grow(1).Changed() {
							if _, serial, ok := strings.Cut(selected, " · "); ok {
								a.mu.Lock()
								a.cancelPairingLocked()
								a.pushStatus = ""
								a.settings.TargetDeviceSerial = serial
								a.saveAsyncLocked()
								a.mu.Unlock()
								a.invalidate()
							}
						}
					})
				})
			}
			if v.dev == nil && (v.unauthorized || v.offline) {
				a.renderHeadsetAuthHelpCard(c, pal, "ob-hs-auth-help", v.adbAuthBusy, v.adbAuthStatus)
			}
			if v.tools.checked && !v.tools.adb {
				detail := "ADB 不可用，请点击右侧按钮重新释放并检测，或检查安全软件拦截"
				if v.adbRepairStatus != "" {
					detail = v.adbRepairStatus
				}
				checkRow(c, "ob-hs-noadb", pal, checkWarn, "数据线连接暂不可用", detail, func() {
					if pillButton(c, "ob-hs-adb-repair", pal, iconRefresh, "修复并检测", false, v.adbRepairBusy) {
						a.RepairADB()
					}
				})
			}
		}

	case obInstall:
		p.icon, p.title = iconApk, "安装 ABPlayer"
		p.desc = "同目录没有匹配的 Quest 主程序，将尝试从 GitHub 获取。也可手动选择安装包。"
		connected := v.st.matchesHeadset(v.dev)
		local := v.localAPK
		if v.installedFrom != nil {
			local = v.installedFrom
		}
		adjacentAPK := local != nil && local.Adjacent
		localOnly := v.st.manualAPK || v.pico
		platform := "Quest"
		if v.pico {
			platform = "PICO"
			p.desc = "请选择 PICO 主程序，或把 APK 放在桌面端同一目录。"
		}
		switch {
		case v.apkBusy:
			p.desc = "正在为 " + platform + " 安装 ABPlayer，请保持数据线连接。"
		case v.apkResult != "" && v.apkProgress < 1:
			p.desc = "请选择适用于 " + platform + " 的 ABPlayer 主程序。"
		case v.st.manualAPK:
			p.desc = "请选择 " + platform + " 主程序。媒体源插件请在完成引导后单独安装。"
		case adjacentAPK:
			p.desc = "已按头显类型识别同目录的 " + platform + " 主程序，无需联网。"
		case connected && v.dev.Installed:
			p.desc = "头显上已有 ABPlayer，可以继续或手动选择安装包。"
		}
		canReuse := !v.st.manualAPK && (adjacentAPK || !v.relLoading)
		if v.pico && v.apkResult != "" && v.apkProgress < 1 {
			canReuse = canReuse && connected && v.dev.Installed && v.dev.AppCode > 0 && !v.apkBusy
			if canReuse {
				p.primary = "沿用已装版本"
				p.desc = "本次安装未完成。可沿用头显上的 " + v.dev.AppVer + "，或重新选择 PICO 安装包。"
			}
		}
		p.primaryOK = connected && v.dev.Installed && !v.apkBusy && (v.apkProgress == 1 || canReuse)
		p.onPrimary = next(obLibrary)
		p.content = func() {
			if !connected {
				checkRow(c, "ob-inst-nodev", pal, checkWarn, "头显已断开", "请重新连接数据线，或返回上一步", nil)
				return
			}
			current := !localOnly && apkCurrent(v.dev, v.rel) && (!adjacentAPK || local.VersionCode <= v.dev.AppCode)
			localCurrent := adjacentAPK && !v.st.manualAPK && v.dev.Installed && local.VersionCode > 0 && local.VersionCode <= v.dev.AppCode
			srcTitle := "获取安装包"
			src, srcText := checkWarn, "未能查询最新版本，可重试或手动选择安装包"
			switch {
			case adjacentAPK:
				srcTitle = "同目录 · " + platform + " " + local.Version
				src, srcText = checkDone, local.Name
			case v.pico:
				src, srcText = checkIdle, "请选择 PICO 主程序 APK"
			case v.st.manualAPK:
				src, srcText = checkIdle, "手动选择本地 APK"
			case current:
				src, srcText = checkDone, "头显已是最新版本"
			case v.rel != nil && v.rel.APKAsset != nil:
				src, srcText = checkDone, "GitHub 提供 Quest 版本 "+v.rel.TagName
			case v.relLoading:
				src, srcText = checkBusy, "正在查找最新版本…"
			}
			if !adjacentAPK && !current && v.localHint != "" && v.apkResult != adb.ErrProviderAPK.Error() {
				srcText = v.localHint + " " + srcText
			}
			checkRow(c, "ob-inst-src", pal, src, srcTitle, srcText, func() {
				if adjacentAPK && !current && !localCurrent && !v.apkBusy && v.apkProgress != 1 && pillButton(c, "ob-inst-adjacent", pal, iconApk, "安装同目录包", true, false) {
					a.installLocalAPK(local.Path, v.dev, false)
				}
				offerDownload := adjacentAPK || (v.st.installTried && v.apkResult == "")
				if offerDownload && !localOnly && !v.apkBusy && v.rel != nil && v.rel.APKAsset != nil && !apkCurrent(v.dev, v.rel) && pillButton(c, "ob-inst-online", pal, iconCloud, "在线下载", false, false) {
					a.downloadAndInstallReleaseAPK(v.dev.Serial)
				}
				if !localOnly && !adjacentAPK && (v.rel == nil || v.rel.APKAsset == nil) && !v.relLoading && pillButton(c, "ob-inst-lookup", pal, iconRefresh, "重试", false, v.apkBusy) {
					a.retryOnboardInstall()
				}
				if pillButton(c, "ob-inst-pick", pal, iconFolder, "选择安装包", false, v.apkBusy) {
					a.PickLocalAPKAndInstall()
				}
			})
			inst, instText := checkIdle, "等待安装"
			switch {
			case v.apkBusy:
				inst, instText = checkBusy, v.apkStage
			case v.apkResult != "" && v.apkProgress < 1:
				inst, instText = checkWarn, v.apkResult
			case v.apkProgress == 1 && v.dev.Installed:
				inst, instText = checkDone, fmt.Sprintf("已安装 %s", v.dev.AppVer)
			case localCurrent:
				inst, instText = checkDone, "已安装 "+v.dev.AppVer+"，无需重复安装"
			case current:
				inst, instText = checkDone, fmt.Sprintf("已安装 %s", v.dev.AppVer)
			case v.pico && !v.st.manualAPK && v.dev.Installed:
				inst, instText = checkDone, fmt.Sprintf("已安装 %s，可直接继续", v.dev.AppVer)
			case localOnly && adjacentAPK && v.apkProgress < 1:
				instText = "点击上方「安装同目录包」或「选择安装包」开始安装"
			case localOnly && v.apkProgress < 1:
				instText = "等待选择安装包"
			case v.dev.Installed:
				inst, instText = checkDone, fmt.Sprintf("已安装 %s", v.dev.AppVer)
			case adjacentAPK:
				instText = "点击上方「安装同目录包」开始安装"
			}
			checkRow(c, "ob-inst-run", pal, inst, "安装到头显", instText, func() {
				if v.apkBusy && v.apkCanCancel && pillButton(c, "ob-inst-cancel", pal, iconStop, "取消", false, false) {
					a.CancelAPKDownload()
				}
				if !localOnly && !adjacentAPK && inst == checkWarn && src != checkWarn && pillButton(c, "ob-inst-retry", pal, iconRefresh, "重试", false, false) {
					a.retryOnboardInstall()
				}
			})
			if v.apkBusy {
				drawDualLinearBar(c, "ob-inst-bar", pal, 0, float32(v.apkProgress), true, 4, pal.Accent)
			}
		}

	case obLibrary:
		p.icon, p.title = iconFolder, "PC 文件夹"
		p.desc = "可选添加要在头显中直接浏览的视频或图片文件夹；也可以先留空直接继续，后续随时在「PC 文件夹」页添加。"
		p.primaryOK = v.st.skipLibrary || (v.avmReady && !v.folderSaving)
		p.onPrimary = a.leaveOnboardLibrary
		p.content = func() {
			if skip, changed := skipBox(c, "ob-lib-skip", pal, v.st.skipLibrary, v.folderSaving, "跳过电脑共享",
				"只看 B 站可勾选跳过，后续依赖电脑服务的选项也会一并跳过；之后可在主界面随时开启。"); changed {
				a.setOnboardSkipLibrary(skip)
			}
			if v.st.skipLibrary {
				return
			}
			run, runText := checkBusy, "正在启动…"
			switch {
			case v.avmReady:
				run, runText = checkDone, "运行中"
			case v.avmPower.stage == "失败":
				run, runText = checkWarn, v.avmPower.detail
			case v.avmPower.locked:
				runText = v.avmPower.stage + "…"
			}
			checkRow(c, "ob-lib-run", pal, run, "电脑共享服务", runText, func() {
				if run == checkWarn && pillButton(c, "ob-lib-retry", pal, iconRefresh, "重试", false, false) {
					a.mu.Lock()
					a.power[TabAvm].failure, a.power[TabAvm].launched = "", false
					a.mu.Unlock()
					a.startLibrary()
				}
			})
			a.renderFolderList(c, pal, false)
			a.renderFolderList(c, pal, true)
		}

	case obAvm:
		p.icon, p.title = iconAvm, "AVM 片匣（R18 成人影片 · 可选）"
		p.desc = "面向成年用户的本地成人影片（R18）专属管理片匣，支持在 Web 端设置扫描目录、识别番号与刮削资料。与「PC 文件夹」相互独立，不需要或介意成人内容请直接保持跳过。"
		skip := v.st.skipAvm || v.st.skipLibrary
		p.primaryOK = skip || v.st.avmAgeConfirmed
		p.onPrimary = a.leaveOnboardAvm
		p.content = func() {
			note := "跳过后头显不会显示 AVM 片匣入口，不影响 PC 文件夹与 PC 3D 转换；之后可在「AVM 片匣」页随时开启。"
			if v.st.skipLibrary {
				note = "AVM 片匣依赖电脑共享服务，已随上一步自动跳过。"
			} else if !skip && !v.st.avmAgeConfirmed {
				note = "已取消跳过；请先勾选下方年满 18 周岁确认后方可启用，或重新勾选跳过。"
			} else if !skip {
				note = "已启用 AVM 片匣（R18）；扫描目录与刮削配置均在 AVM 片匣 Web 端完成，无需在此等待。"
			}
			if nextSkip, changed := skipBox(c, "ob-avm-skip", pal, skip, v.st.skipLibrary, "跳过 AVM 片匣", note); changed {
				a.setOnboardSkipAvm(nextSkip)
			}
			if skip {
				return
			}
			if confirmed, changed := skipBox(c, "ob-avm-age", pal, v.st.avmAgeConfirmed, false,
				"我已满 18 周岁，确认开启成人影片管理功能（AVM 片匣）",
				"此功能用于管理本地成人影片（R18），请确认符合当地法律法规且已年满 18 周岁。"); changed {
				a.setOnboardAvmAgeConfirmed(confirmed)
			}
			if !v.st.avmAgeConfirmed {
				return
			}
			checkRow(c, "ob-avm-web-note", pal, checkDone, "将在头显启用 AVM 片匣",
				"完成头显同步后，引导最后一步将提供「去设置 AVM 文件夹位置」入口，直接打开 AVM 片匣 Web 配置目录。", nil)
		}

	case obSpatial:
		p.icon, p.title = iconModel, "PC 3D 转换（可选）"
		p.desc = "用电脑的 NVIDIA 显卡生成更高清、更稳定的 3D 画面，立体效果优于头显自带的端侧 3D。"
		p.onPrimary = a.leaveOnboardSpatial
		p.content = func() {
			note := "只看 2D 或使用头显自带的端侧 3D 时，可直接保持勾选跳过。开启后需联网下载较大体积的运行环境与 AI 模型，并占用一定硬盘空间存放模型和 3D 缓存；之后也可在「3D 转换」页随时开启。"
			if v.st.skipLibrary {
				note = "PC 3D 转换依赖电脑共享服务，已随前面步骤自动跳过。"
			}
			skip := v.st.skip3D || v.st.skipLibrary
			if skip, changed := skipBox(c, "ob-3d-skip", pal, skip, v.st.skipLibrary, "跳过 PC 3D 转换", note); changed {
				a.mu.Lock()
				a.onboard.skip3D = skip
				a.mu.Unlock()
				a.invalidate()
			}
			if skip {
				return
			}
			envNote := "点击「继续」后会在后台自动下载并配置 3D 运行环境，无需在此等待（首次体积较大）。"
			switch {
			case v.spatialPower.running:
				envNote = "3D 运行环境已在运行中，可直接点击「继续」。"
			case v.spatialStage != "":
				envNote = "3D 运行环境：" + v.spatialStage + "（无需在此等待）。"
			}
			ui.Column(c.Key("ob-3d-notes")).FillWidth().Padding(12, 16).Gap(8).Radius(14).Background(pal.SubtleBg).Children(func() {
				ui.Text(c, "功能特性与技术路线").FontSize(12.5).FontWeight(600).TextColor(pal.TextPrimary)
				for _, item := range [...]struct{ tag, body string }{
					{
						"视频 3D · VDA + MLBW",
						"采用 Video-Depth-Anything 时序一致深度估计（结合 DepthAA 与切镜重置减少闪烁），搭配 iw3 多层反向形变（MLBW）立体合成与 HEVC NVENC 硬件编码。实时边转边看最高每眼 1080P 控延迟保流畅，全片离线缓存独立按显卡解锁高端卡每眼 1440P（5120×1440）与自适应码率。",
					},
					{
						"图片 3D · DA3 / V2",
						"默认支持精细深度模型 Depth Anything 3（V3，兼容轻量 V2），将电脑本地 2D 照片转为立体照片在头显中沉浸浏览。",
					},
					{
						"AI 字幕 · Whisper（可选）",
						"支持按需下载本地 Whisper 语音模型（large-v3-turbo 多语 / distil-large-v3 英语），离线生成字幕，2D 与 3D 播放均可使用。",
					},
				} {
					ui.Column(c).FillWidth().Gap(2).Children(func() {
						ui.Text(c, item.tag).FontSize(11.5).FontWeight(600).TextColor(pal.Accent)
						ui.Text(c, item.body).FontSize(11.5).TextColor(pal.TextSecondary)
					})
				}
				ui.Box(c).FillWidth().Height(1).Background(pal.Divider)
				ui.Text(c, envNote+" 实时 3D 效果默认按显卡自动匹配（不劣化原片画质），模型下载与存储位置可在进入后的「3D 转换」和「设置」页随时调整。").
					FontSize(11).TextColor(pal.TextMuted)
			})
		}

	case obBili:
		p.icon, p.title = iconQR, "登录 B 站（可选）"
		p.desc = "扫码登录后，可在头显中直接观看 B 站视频。账号信息仅保存在本机和头显中，不会上传。"
		p.onPrimary = next(obSync)
		if !v.loggedIn {
			p.primary = "跳过"
		}
		p.content = func() {
			if v.loggedIn {
				checkRow(c, "ob-bili-done", pal, checkDone, "已登录 B 站", v.bili, nil)
				if nextSync, changed := skipBox(c, "ob-bili-sync", pal, v.st.syncBili, false, "同步 B 站账号到头显",
					"勾选后将在下一步把当前 B 站登录态同步到头显；取消勾选则仅保留电脑端登录。"); changed {
					a.mu.Lock()
					a.onboard.syncBili = nextSync
					a.mu.Unlock()
					a.invalidate()
				}
				return
			}
			surfaceCard(c.Key("ob-bili-qr"), pal, 14, 14, 16).FillWidth().Children(func() {
				ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(18).Children(func() {
					if v.qrMat != nil {
						drawQRMatrix(c, "ob-bili-qr-canvas", v.qrMat, 150)
					} else {
						ui.Box(c).Size(150, 150).Center().Children(func() {
							drawProgressRing(c, "ob-bili-wait", pal, 36, 3, 0, pal.Accent, true, nil)
						})
					}
					ui.Column(c).Grow(1).Gap(8).Children(func() {
						ui.Text(c, "手机打开 B 站扫一扫").FontSize(13).FontWeight(600).TextColor(pal.TextPrimary)
						ui.Text(c, v.qrStatus).FontSize(11.5).TextColor(pal.TextSecondary)
						if pillButton(c, "ob-bili-refresh", pal, iconRefresh, "刷新二维码", false, false) {
							a.StartBiliQRLogin()
						}
					})
				})
			})
		}

	case obSync:
		p.icon, p.title = iconSync, "同步到头显"
		p.desc = "首次引导必须通过数据线完成头显配对，无需在头显内手动输入。若头显已息屏，请按一下电源键点亮（无需佩戴）；配对完成后即可拔线走局域网。"
		nothing := !v.pushAvm && !v.pushSpatial && !v.pushBili
		p.primaryOK = v.pushDone || nothing
		if v.st.skipAvm || v.st.skipLibrary {
			p.primary, p.onPrimary = "完成", a.finishOnboarding
		} else {
			p.primary, p.onPrimary = "继续", next(obReady)
		}
		p.content = func() {
			if nothing {
				checkRow(c, "ob-sync-none", pal, checkDone, "暂无需要同步的内容", "未开启电脑共享，也未勾选同步 B 站账号", nil)
				return
			}
			failed := !v.pushBusy && !v.pushDone && v.pushStatus != ""
			shareTitle := "电脑连接（PC 文件夹）"
			shareText := "同步 PC 文件夹连接并关闭头显 AVM 片匣入口"
			if !v.st.skipAvm {
				shareTitle = "电脑连接（PC 文件夹与 AVM 片匣）"
				shareText = "在头显中启用 PC 文件夹与 AVM 片匣"
			}
			for _, it := range [...]struct {
				on         bool
				key, title string
				text       string
				result     syncpush.ItemResult
			}{
				{v.pushAvm, "avm", shareTitle, shareText, v.ack.Results.Avm},
				{v.pushBili, "bili", "B 站账号", "头显端免扫码直接使用当前账号", v.ack.Results.Bilibili},
				{v.pushSpatial, "spatial", "PC 3D 转换", "头显播放时可直接开启 3D 转换", v.ack.Results.Spatial},
			} {
				if !it.on {
					continue
				}
				state := checkIdle
				switch {
				case (v.pushDone || v.ack.Status == "partial") && it.result.Requested && !it.result.Failed():
					state = checkDone
				case v.pushBusy:
					state = checkBusy
				case it.result.Failed() || failed && v.ack.Status != "partial":
					state = checkWarn
				}
				checkRow(c, "ob-sync-"+it.key, pal, state, it.title, it.text, nil)
			}
			if v.pushBusy && !v.pushDone {
				checkRow(c, "ob-sync-wake", pal, checkBusy, "正在通过数据线自动同步", "若头显已息屏，请按一下电源键点亮（无需佩戴）", nil)
			}
			if v.pushDone {
				checkRow(c, "ob-sync-unplug", pal, checkDone, "配对已完成，可拔下数据线", "之后头显将自动通过局域网连接电脑，无需保持插线。", nil)
			}
			if v.spatialPending && !v.pushSpatial {
				title := "运行环境就绪后会自动弹出同步提示，也可以随时到「头显」页补同步。"
				if v.spatialReady {
					title = "现在可以重新同步，加入 PC 3D 转换地址。"
				}
				checkRow(c, "ob-sync-later", pal, checkIdle, "PC 3D 转换待同步", title, func() {
					if v.spatialReady && v.dev != nil && pillButton(c, "ob-sync-later-run", pal, iconSync, "同步所选项", false, v.pushBusy) {
						a.startOnboardSync()
					}
				})
			}
			if v.pushStatus != "" || (!v.pushBusy && !v.pushDone) {
				ui.Row(c).FillWidth().Justify(ui.Center).AlignItems(ui.Center).Gap(10).Children(func() {
					if v.pushStatus != "" {
						col := pal.TextSecondary
						if failed {
							col = pal.StatusWarn
						}
						ui.Text(c, v.pushStatus).FontSize(11.5).TextColor(col)
					}
					if !v.pushBusy && !v.pushDone && pillButton(c, "ob-sync-retry", pal, iconRefresh, "重新同步", false, false) {
						a.startOnboardSync()
					}
				})
			}
		}

	case obReady:
		p.icon = iconCheck
		if v.st.skipAvm || v.st.skipLibrary {
			p.title = "引导已完成"
			p.desc = "基础配对已完成，现在可以拔下数据线走局域网连接，后续各项设置均可在主界面随时调整。"
			p.primary, p.primaryOK, p.onPrimary = "完成", true, a.finishOnboarding
			p.content = func() {}
		} else {
			p.title = "头显配对已完成"
			p.desc = "现在可以拔下数据线走局域网连接。前往 AVM 片匣 Web 设置扫描文件夹后，即可开始整理片匣。"
			p.secondary, p.onSecondary = "完成", a.finishOnboarding
			p.primary, p.primaryOK, p.onPrimary = "去设置 AVM 文件夹位置", v.avmOnline, a.openAvmWebSettings
			p.content = func() {
				detail := "扫描目录、最小体积与自动刮削均在 AVM 片匣 Web 端管理；无需在此等待扫描、刮削或 3D 模型下载，也可先点「完成」进入主界面。"
				if !v.avmOnline {
					detail = "AVM 片匣服务当前未在线，可先点「完成」进入主界面并在「AVM 片匣」页启动服务。"
				}
				checkRow(c, "ob-ready-avm-web", pal, checkDone, "在 AVM 片匣 Web 设置扫描文件夹", detail, nil)
			}
		}
	}
	return p
}

func (a *App) renderOnboardMirrorCard(c *ui.Context, pal Palette, cfg config.Settings) {
	save := func() {
		a.applyMirrorSettings(cfg.DownloadMirror, cfg.WheelMirror, cfg.PyPIMirror)
	}
	hint := "国内网络下载缓慢或失败时可开启，切换后自动重新下载"
	if cfg.DownloadMirror && !sysproxy.HasProxy() {
		hint = "未检测到代理，已自动开启国内镜像；下载慢或缺包时可切换源"
	}
	surfaceCard(c.Key("ob-prep-mirror"), pal, 14, 12, 14).FillWidth().Gap(8).Children(func() {
		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(10).Children(func() {
			if ui.Switch(c.Key("ob-mirror-switch"), &cfg.DownloadMirror).Label("下载镜像").Changed() {
				save()
			}
			ui.Column(c).Grow(1).Gap(2).Children(func() {
				ui.Text(c, "下载镜像").FontSize(13).FontWeight(600).TextColor(pal.TextPrimary)
				ui.Text(c, hint).FontSize(11.5).TextColor(pal.TextSecondary)
			})
		})
		if !cfg.DownloadMirror {
			return
		}
		picker := func(label string, sites bootstrap.MirrorSites, host *string) {
			current := sites.Selected(*host)
			ui.Row(c.Key("ob-mirror-" + label)).FillWidth().AlignItems(ui.Center).Gap(6).Children(func() {
				ui.Text(c, label).Width(64).FontSize(11.5).TextColor(pal.TextMuted)
				for _, site := range sites {
					if pillButton(c, "ob-"+label+"-"+site.Host, pal, nil, site.Label, site == current, false) && site != current {
						*host = site.Host
						save()
					}
				}
			})
		}
		picker("PyPI", bootstrap.PyPIMirrors, &cfg.PyPIMirror)
		picker("PyTorch", bootstrap.WheelMirrors, &cfg.WheelMirror)
	})
}

func (a *App) renderHeadsetAuthHelpCard(c *ui.Context, pal Palette, key string, busy bool, status string) {
	surfaceCard(c.Key(key), pal, 14, 12, 14).FillWidth().Gap(8).Children(func() {
		ui.Text(c, "头显没弹出「允许 USB 调试」？").FontSize(12.5).FontWeight(600).TextColor(pal.TextPrimary)
		ui.Column(c).FillWidth().Gap(4).Children(func() {
			ui.Text(c, "1. 「允许管理文件传输」不是调试弹窗，点了会断连重连——可先忽略，等 2–3 秒看主界面中央弹窗或底部通知铃铛。").FontSize(11.5).TextColor(pal.TextSecondary)
			ui.Text(c, "2. 请戴上头显保持亮屏解锁，并确认当前是主管理员账号（副账号不会弹出调试确认框）。").FontSize(11.5).TextColor(pal.TextSecondary)
			ui.Text(c, "3. 若仍不弹框，请确认开发者模式已开启，拔线重启一次头显后再插线。也可点击下方「重置密钥重连」。").FontSize(11.5).TextColor(pal.TextSecondary)
		})
		if status != "" {
			ui.Text(c, status).FontSize(11.5).TextColor(pal.StatusWarn)
		}
		ui.Row(c).FillWidth().AlignItems(ui.Center).Gap(8).Children(func() {
			if pillButton(c, key+"-retry", pal, iconRefresh, "重新请求授权", false, busy) {
				a.RetryQuestAuth(false)
			}
			if pillButton(c, key+"-reset", pal, iconZap, "重置密钥重连", false, busy) {
				a.RetryQuestAuth(true)
			}
		})
	})
}

// shortGPU trims vendor prefixes for the compact 3D status line.
func shortGPU(name string) string {
	name = strings.TrimSpace(name)
	for _, prefix := range []string{"NVIDIA ", "GeForce "} {
		name = strings.TrimPrefix(name, prefix)
	}
	return name
}
