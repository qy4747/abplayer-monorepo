package uiapp

import (
	"errors"
	"os"
	"path/filepath"
	"testing"
	"testing/synctest"
	"time"

	"github.com/egoist/mygo"
	"github.com/egoist/mygo/ui"

	"ab-player-desktop/internal/adb"
	"ab-player-desktop/internal/bootstrap"
	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/embedded"
	"ab-player-desktop/internal/service"
	"ab-player-desktop/internal/spatial"
)

func TestStartupOnlyProvisionsLibrary(t *testing.T) {
	a := newPairingTestApp(t)
	// Empty source directories fail before any network access.
	a.settings.AvmDir, a.settings.SpatialDir = t.TempDir(), t.TempDir()
	a.settings.PushSpatial = true // a saved pairing choice is not an install request
	synctest.Test(t, func(t *testing.T) { a.autoProvisionOnStartup() })
	if got := a.runtimeManager.ServiceStatus("avm"); got.Error == "" {
		t.Fatal("expected the library dependency check to run", got)
	}
	if got := a.runtimeManager.ServiceStatus("spatial"); got != (bootstrap.Progress{}) {
		t.Fatal("unexpected PC 3D setup at launch", got)
	}
}

func TestServiceSourcePickersOnlyInDevelopment(t *testing.T) {
	a := newPairingTestApp(t)
	a.settingsOpen, a.settingsAdvanced = true, true
	a.settings.AvmDir, a.settings.SpatialDir = "avm-source-test", "spatial-source-test"
	tester := ui.NewTester(a.View(), 960, 720)
	if !tester.HasText("APK 工程") {
		t.Fatal("advanced settings not rendered", tester.Texts())
	}
	for _, text := range []string{"AVM 源码", "3D 转换源码", a.settings.AvmDir, a.settings.SpatialDir} {
		if tester.HasText(text) == embedded.HasServices() {
			t.Fatalf("unexpected service source picker %q: %v", text, tester.Texts())
		}
	}
}

func TestRuntimeStorageShowsPendingLocationAndResets(t *testing.T) {
	a := newPairingTestApp(t)
	a.settingsOpen = true
	dest := t.TempDir()
	a.openDialog = func(mygo.OpenDialogOptions) ([]string, error) { return []string{dest}, nil }
	cfg := a.settings
	row := ui.NewTester(func(c *ui.Context) { a.renderRuntimeStorage(c, NewPalette(), cfg) }, 580, 120)
	if err := row.Click("选择位置"); err != nil {
		t.Fatal(err)
	}
	home := filepath.Join(dest, "ABPlayer-Environment")
	for deadline := time.Now().Add(3 * time.Second); ; time.Sleep(10 * time.Millisecond) {
		saved, err := config.LoadDesktop(true)
		if err == nil && saved.RuntimeHome == home {
			break
		}
		if time.Now().After(deadline) {
			t.Fatal("selection not saved", err, saved.RuntimeHome)
		}
	}
	tester := ui.NewTester(a.View(), 960, 650)
	if !tester.HasText("运行环境") || !tester.HasText("下次启动使用") || config.RuntimeHome() == home {
		t.Fatal("missing restart hint or changed running environment", tester.Texts())
	}
	if err := tester.Click("恢复默认"); err != nil {
		t.Fatal(err)
	}
	a.saves.Wait()
	if saved, err := config.LoadDesktop(true); err != nil || saved.RuntimeHome != "" || a.settings.RuntimeHome != "" {
		t.Fatal("failed to cancel pending switch", err)
	}
}

func TestBundledAlternateRuntimeOffline(t *testing.T) {
	if !embedded.HasServices() {
		t.Skip("requires embedded services")
	}
	root := t.TempDir()
	t.Setenv("ABPLAYER_DATA_DIR", root)
	t.Setenv("UV_OFFLINE", "1")
	t.Setenv("UV_NO_CONFIG", "1")
	cfg, err := config.LoadDesktop(true)
	if err != nil {
		t.Fatal(err)
	}
	cfg.RuntimeHome, err = cfg.PrepareRuntimeHome(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	if err := config.ActivateRuntime(cfg); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = config.ActivateRuntime(config.Settings{}) })
	if err := bootstrap.InstallMediaTools(); err != nil {
		t.Fatal(err)
	}
	if err := adb.InstallBundled(); err != nil {
		t.Fatal(err)
	}
	if _, err := unpackService(cfg, TabAvm); err != nil {
		t.Fatal(err)
	}
	rt := bootstrap.NewRuntimeManager(nil)
	py, err := rt.EnsureServiceVenv(t.Context(), cfg.AvmDir, "avm")
	if err != nil || py != filepath.Join(cfg.RuntimeHome, "venvs", "avm", "Scripts", "python.exe") {
		t.Fatal("failed to prepare library on selected drive", py, err)
	}
	for _, sub := range []string{"runtime", "venvs"} {
		if _, err := os.Stat(filepath.Join(root, sub)); !os.IsNotExist(err) {
			t.Fatal("unexpected write to default location", sub)
		}
	}
}

func TestBundledStartupRecoversAVMOffline(t *testing.T) {
	if !embedded.HasServices() {
		t.Skip("requires embedded services")
	}
	t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
	t.Setenv("AVM_PORT", "18770")
	t.Setenv("SPATIAL_PORT", "18790")
	t.Setenv("UV_OFFLINE", "1")
	t.Setenv("UV_NO_CONFIG", "1")
	cfg, err := config.LoadDesktop(true)
	if err != nil {
		t.Fatal(err)
	}
	for _, tab := range []NavTab{TabSpatial, TabAvm} {
		if ok, err := unpackService(cfg, tab); err != nil || !ok {
			t.Fatalf("first extraction: %v %v", ok, err)
		}
	}
	managed := cfg.AvmDir
	req := filepath.Join(managed, "requirements.txt")
	if err := os.Rename(req, req+".saved"); err != nil {
		t.Fatal(err)
	}
	// Simulate a prior release with the movie folder saved as the source.
	media := t.TempDir()
	cfg.AvmDir, cfg.LibraryFolder = media, media
	cfg.LibraryDisabled, cfg.DownloadMirrorManual = true, true
	if err := config.Save(cfg); err != nil {
		t.Fatal(err)
	}
	a := NewApp()
	t.Cleanup(a.Shutdown)
	a.autoProvisionOnStartup()
	<-a.prepDone
	if status := a.runtimeManager.ServiceStatus("avm"); status.Error != "" || status.Stage != "就绪" ||
		a.settings.AvmDir != managed || a.power[TabAvm].failure != "" {
		t.Fatalf("offline AVM preparation failed: %q %+v %+v", a.settings.AvmDir, status, a.power[TabAvm])
	}
	if files, err := os.ReadDir(media); err != nil || len(files) != 0 {
		t.Fatalf("wrote into the movie folder: %v %v", files, err)
	}
	// Re-enable without running the startup unpack again.
	if err := os.WriteFile(req, nil, 0o600); err != nil {
		t.Fatal(err)
	}
	if _, err := a.runtimeManager.EnsureServiceVenv(t.Context(), managed, "avm"); err != nil {
		t.Fatal(err)
	}
	if info, err := os.Stat(req); err != nil || info.Size() == 0 {
		t.Fatal("empty manifest not repaired on direct startup", err)
	}
	// A valid custom checkout must never receive files from the EXE.
	if err := os.Mkdir(filepath.Join(media, "app"), 0o700); err != nil {
		t.Fatal(err)
	}
	for _, name := range []string{"run.py", "app/cli.py", "requirements.txt"} {
		if err := os.WriteFile(filepath.Join(media, name), []byte("custom"), 0o600); err != nil {
			t.Fatal(err)
		}
	}
	if err := config.Save(cfg); err != nil {
		t.Fatal(err)
	}
	custom, err := config.LoadDesktop(true)
	if err != nil || custom.AvmDir != media {
		t.Fatalf("lost valid custom source: %q, %v", custom.AvmDir, err)
	}
	if changed, err := unpackService(custom, TabAvm); err != nil || changed {
		t.Fatalf("unpacked into custom source: %v, %v", changed, err)
	}
}

func TestQuestAndPackageStates(t *testing.T) {
	a := newPairingTestApp(t)
	a.tab = TabSync
	a.settings.TargetDeviceSerial = "chosen"
	a.adbAvailable, a.adbEnumerated = true, true
	for _, tc := range []struct {
		state              string
		checked, installed bool
		label              string
	}{
		{"offline", false, false, "未连接"},
		{"unauthorized", false, false, "未授权"},
		{"device", false, false, "未检测"},
		{"device", true, false, "未安装"},
		{"device", true, true, "已安装 1.2.3 (123)"},
	} {
		a.devices = []adb.Device{{Serial: "chosen", Model: "Quest 3", State: tc.state, PackageChecked: tc.checked, Installed: tc.installed, AppVer: "1.2.3", AppCode: 123}}
		tester := ui.NewTester(a.View(), 820, 540)
		if a.headsetStatusLocked() != tc.label || !tester.HasText("头显 "+tc.label) ||
			tester.HasText("头显 未安装") != (tc.label == "未安装") {
			t.Fatalf("state %+v: %v", tc, tester.Texts())
		}
	}
}

func TestPowerTransitionsPreventAccidentalStop(t *testing.T) {
	for _, tc := range []struct {
		rt          bootstrap.Progress
		owner       service.Ownership
		online      bool
		state, want string
		locked      bool
	}{
		{bootstrap.Progress{Active: true}, service.None, false, "", "准备环境", true},
		{bootstrap.Progress{}, service.Managed, false, "", "启动中", true},
		{bootstrap.Progress{}, service.Managed, true, "warming", "GPU 预热", true},
		{bootstrap.Progress{}, service.External, true, "warming", "GPU 预热", true},
		{bootstrap.Progress{}, service.Managed, true, "ready", "就绪", false},
		{bootstrap.Progress{}, service.Managed, false, "error", "失败", false},
		{bootstrap.Progress{Error: "failed"}, service.None, false, "", "失败", false},
	} {
		v := powerState(powerAction{}, tc.rt, tc.owner, tc.online, spatial.HealthResponse{WorkerAlive: true, EngineState: tc.state})
		if v.stage != tc.want || v.locked != tc.locked || v.locked && v.button == "停止" {
			t.Fatalf("%+v: %+v", tc, v)
		}
	}
	a := newPairingTestApp(t)
	a.spatialHealth.EngineState, a.spatialHealth.WorkerAlive = "warming", true
	a.tab = TabSpatial
	tester := ui.NewTester(a.View(), 960, 650)
	if !tester.HasText("GPU 预热") || tester.HasText("停止") {
		t.Fatal(tester.Texts())
	}
	a.toggleService(TabSpatial, powerView{running: true})
	if a.power[TabSpatial].pending != "" {
		t.Fatal("warm-up accepted a stale command")
	}
}

func TestMirrorPromptOpensOptInSetting(t *testing.T) {
	t.Setenv("HTTPS_PROXY", "http://127.0.0.1:7897")
	a := newPairingTestApp(t)
	a.runtimeManager.BeginDownload("spatial").Finish(errors.New("network timeout"))
	tester := ui.NewTester(a.View(), 960, 650)
	if a.settings.DownloadMirror || !tester.HasText("去设置") {
		t.Fatal(tester.Texts())
	}
	if err := tester.Click("去设置"); err != nil {
		t.Fatal(err)
	}
	tester.Frame()
	if !a.settingsOpen || a.settings.DownloadMirror {
		t.Fatal("opening settings should not enable mirrors")
	}
	if err := tester.Click("下载镜像"); err != nil {
		t.Fatal(err)
	}
	tester.Key(0, ui.KeyEscape)
	tester.Frame()
	a.saves.Wait()
	stored, err := config.Load()
	if err != nil || !stored.DownloadMirror || !a.settings.DownloadMirror || tester.HasText("去设置") {
		t.Fatal("switch not saved or hint still visible", err, tester.Texts())
	}
}

func TestMirrorAutoEnabledWithoutProxy(t *testing.T) {
	for _, k := range []string{"HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"} {
		t.Setenv(k, "")
	}
	a := newPairingTestApp(t)
	if !a.settings.DownloadMirror {
		t.Fatal("mirror should auto-enable when no proxy is configured")
	}
	a.settingsOpen = true
	tester := ui.NewTester(a.View(), 960, 650)
	if err := tester.Click("下载镜像"); err != nil {
		t.Fatal(err)
	}
	tester.Frame()
	a.saves.Wait()
	stored, err := config.Load()
	if err != nil || stored.DownloadMirror || a.settings.DownloadMirror {
		t.Fatalf("manual disable should persist: err=%v stored=%v live=%v", err, stored.DownloadMirror, a.settings.DownloadMirror)
	}
}

func TestSettingsDismissAndKeyboardNavigation(t *testing.T) {
	a := newPairingTestApp(t)
	a.tab = TabSpatial
	tester := ui.NewTester(a.View(), 960, 650)
	for _, text := range []string{"AVM 片匣", "头显", "3D 转换", "缓存管理", "存储位置", "实时 3D 效果"} {
		if !tester.HasText(text) {
			t.Fatalf("missing %s", text)
		}
	}
	focus := func(label string) {
		t.Helper()
		for range 30 {
			tester.Key(0, ui.KeyTab)
			if tester.Focused(label) {
				return
			}
		}
		t.Fatalf("cannot reach %q by Tab", label)
	}
	focus("缓存管理")
	tester.Key(0, ui.KeyEnter)
	if a.tab != TabCache {
		t.Fatal("Enter did not activate tab")
	}
	focus("设置")
	tester.Key(0, ui.KeySpace)
	tester.Frame()
	if !a.settingsOpen || !tester.HasText("存储位置") || !tester.HasText("下载镜像") || tester.HasText("APK 工程") || tester.HasText("仅本机访问") {
		t.Fatal("advanced settings should be collapsed and local-only mode removed", tester.Texts())
	}
	tester.Key(0, ui.KeyEscape)
	tester.Frame()
	if a.settingsOpen {
		t.Fatal("Escape did not dismiss settings")
	}
	if err := tester.Click("设置"); err != nil {
		t.Fatal(err)
	}
	tester.Frame()
	if !a.settingsOpen {
		t.Fatal("settings did not reopen")
	}
	tester.Advance(time.Second)
	tester.ClickAt(30, 200)
	if a.settingsOpen {
		t.Fatal("scrim click did not dismiss settings")
	}
}

func TestFirstRunStorageAndIndependentToolWarnings(t *testing.T) {
	t.Setenv("SPATIAL_MODELS_DIR", "")
	t.Setenv("SPATIAL_CACHE_DIR", "")
	a := newPairingTestApp(t)
	a.tools = toolChecks{checked: true, ffmpeg: true}
	a.tab = TabSpatial
	tester := ui.NewTester(a.View(), 960, 650)
	if !tester.HasText("缺少 FFprobe") || !tester.HasText("ADB 不可用") ||
		tester.HasText("缺少 Git") || tester.HasText("缺少 FFmpeg") {
		t.Fatal(tester.Texts())
	}
	root := t.TempDir()
	a.setStorage("models", root, true)
	a.setStorage("cache", root, true)
	models, cache, _, _ := a.spatialManager.Storage()
	if models != filepath.Join(root, "ABPlayer", "models") || cache != filepath.Join(root, "ABPlayer", "cache") {
		t.Fatal("storage location not applied")
	}
	if err := tester.Click("使用这些位置"); err != nil {
		t.Fatal(err)
	}
	if !a.settings.StorageConfirmed || tester.HasText("使用这些位置") {
		t.Fatal("first-run prompt persisted")
	}
}

func TestSettingsSaveButtonCommitsDraftAndCloses(t *testing.T) {
	a := newPairingTestApp(t)
	a.settingsOpen = true
	tester := ui.NewTester(a.View(), 960, 650)
	if !tester.HasText("保存") {
		t.Fatalf("settings modal missing 保存 button: %v", tester.Texts())
	}
	// Stage an uncommitted draft right before clicking 保存 (simulating live edit before blur).
	a.mu.Lock()
	a.draft = settingsDraft{field: "set-repo", value: "example/custom-repo", saveAt: time.Now().Add(time.Minute)}
	a.mu.Unlock()
	if err := tester.Click("保存"); err != nil {
		t.Fatal(err)
	}
	tester.Frame()
	a.saves.Wait()
	if a.settingsOpen {
		t.Fatal("save button did not close settings modal")
	}
	if a.settings.GitHubRepo != "example/custom-repo" {
		t.Fatalf("draft repo not committed on save: %q", a.settings.GitHubRepo)
	}
	if a.notice != "设置已保存" || a.noticeKind != "ok" {
		t.Fatalf("unexpected notice after save: kind=%q msg=%q", a.noticeKind, a.notice)
	}
	stored, err := config.Load()
	if err != nil || stored.GitHubRepo != "example/custom-repo" {
		t.Fatalf("persisted repo mismatch: err=%v stored=%q", err, stored.GitHubRepo)
	}
}

func TestOnboardAgeConfirmationCannotLeakOrBypass(t *testing.T) {
	a := newPairingTestApp(t)
	a.settings.AvmEnabled = false
	a.avmAgeConfirmed = false
	a.settings.OnboardingDone = false
	a.onboard = onboardState{step: obAvm}
	// Checking then unchecking 18+ in onboarding must not leak into main UI.
	a.setOnboardAvmAgeConfirmed(true)
	if a.avmAgeConfirmed {
		t.Fatal("checking 18+ inside onboarding must not pre-unlock main UI before leaving obAvm")
	}
	a.setOnboardAvmAgeConfirmed(false)
	a.leaveOnboardAvm()
	if a.settings.AvmEnabled || a.avmAgeConfirmed {
		t.Fatalf("unchecked 18+ must keep AvmEnabled=false and avmAgeConfirmed=false")
	}
	// startOnboardSync must also enforce avmAgeConfirmed.
	a.onboard.skipAvm = false
	a.onboard.avmAgeConfirmed = false
	a.startOnboardSync()
	if a.settings.AvmEnabled || a.avmAgeConfirmed {
		t.Fatalf("startOnboardSync bypassed 18+ gate")
	}
}

func TestModelsPageYtDlpMaintenanceButtonGuardsActiveJobs(t *testing.T) {
	a := newPairingTestApp(t)
	a.tab = TabSpatial
	a.spatialOnline = true
	a.spatialManaged = func() bool { return true }
	tester := ui.NewTester(a.View(), 960, 900)
	if !tester.HasText("更新取流组件") || !tester.HasText("仅当 PC 3D 转换 B 站视频取流异常时尝试更新（yt-dlp），无需重启 3D 服务") {
		t.Fatalf("missing yt-dlp maintenance controls: %v", tester.Texts())
	}
	// While a conversion job is active, clicking the button must not start an update.
	a.mu.Lock()
	a.queue = snapshotQueue([]spatial.Item{{ID: "job1", Status: "buffering", Stage: "converting"}})
	a.mu.Unlock()
	tester.Frame()
	if !tester.HasText("当前有活跃转换任务，请待任务结束后再更新（yt-dlp）") {
		t.Fatalf("missing active-job warning text: %v", tester.Texts())
	}
	a.UpgradeYtDlp()
	if a.ytdlpBusy || a.noticeKind != "warn" {
		t.Fatalf("active job guard failed: busy=%v kind=%q notice=%q", a.ytdlpBusy, a.noticeKind, a.notice)
	}
}

func TestModelsPageSubtitleAndFullPageScroll(t *testing.T) {
	a := newPairingTestApp(t)
	a.tab = TabSpatial
	a.avmOnline = true
	a.spatialOnline = false
	tester := ui.NewTester(a.View(), 960, 650)
	if tester.HasText("请先启动 AVM 片匣") || !tester.HasText("电脑共享服务已就绪，点击右侧「启动」开启 PC 3D 转换") {
		t.Fatalf("misleading AVM-offline subtitle when AVM is online: %v", tester.Texts())
	}
	// Verify wheel scrolling works even when pointer is over the top engine card.
	tester.Scroll(480, 120, 0, 260)
	tester.Frame()
	if !tester.HasText("取流组件维护") {
		t.Fatalf("models page did not reveal bottom maintenance section on scroll: %v", tester.Texts())
	}
}

func TestHardwarePollToleratesTransientADBMiss(t *testing.T) {
	a := newPairingTestApp(t)
	a.adbClient = adb.NewClient(filepath.Join(t.TempDir(), "missing-adb.exe"))
	a.adbAvailable = true
	a.adbEnumerated = true
	a.tools = toolChecks{checked: true, adb: true}
	a.devices = []adb.Device{{Serial: "2G0YC-USB", State: "device", Model: "Meta Quest 3"}}
	// First two transient failures keep existing device to avoid flickering on heavy I/O spikes.
	a.pollHardwareOnce()
	if len(a.devices) != 1 || !a.adbAvailable {
		t.Fatalf("first transient ADB timeout should preserve device: avail=%v devs=%+v", a.adbAvailable, a.devices)
	}
	a.pollHardwareOnce()
	if len(a.devices) != 1 || !a.adbAvailable {
		t.Fatalf("second transient ADB timeout should preserve device: avail=%v devs=%+v", a.adbAvailable, a.devices)
	}
	// Third consecutive failure clears stale state.
	a.pollHardwareOnce()
	if len(a.devices) != 0 || a.adbAvailable {
		t.Fatalf("third consecutive ADB failure should clear device: avail=%v devs=%+v", a.adbAvailable, a.devices)
	}
}
