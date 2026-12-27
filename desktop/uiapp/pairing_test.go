package uiapp

import (
	"context"
	"encoding/json"
	"fmt"
	"net"
	"net/http"
	"net/http/httptest"
	"net/netip"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"github.com/egoist/mygo/ui"

	"ab-player-desktop/internal/adb"
	"ab-player-desktop/internal/avm"
	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/service"
	"ab-player-desktop/internal/spatial"
	"ab-player-desktop/internal/syncpush"
)

func newPairingTestApp(t *testing.T) *App {
	t.Helper()
	t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
	t.Setenv("AVM_PORT", "18770")
	t.Setenv("SPATIAL_PORT", "18790")
	a := NewApp()
	t.Cleanup(a.Shutdown)
	a.settings.OnboardingDone = true
	// The library page also requests statistics, which most stubs omit.
	a.tab = TabSpatial
	a.lanAddrs = []config.LANAddress{{IP: "10.0.0.15"}}
	a.avmOnline = true
	a.spatialOnline = true
	a.avmInfoOrigin = a.localAvmOriginLocked()
	a.avmInfo = avm.ServerInfo{AccessToken: "local-only"}
	id := config.NewUUID()
	a.avmHealth = avm.HealthInfo{OK: true, LibraryID: id, DBPath: a.settings.AvmDbPath, BindScope: "lan"}
	a.spatialHealth = spatial.HealthResponse{OK: true, AvmLibraryID: id, AvmDBPath: a.settings.AvmDbPath, AvmLibraryMatch: true}
	return a
}

func TestFreshLibraryPairingWithoutSpatial(t *testing.T) {
	a := newPairingTestApp(t)
	a.spatialOnline, a.spatialHealth = false, spatial.HealthResponse{}
	p, err := a.checkedPayloadLocked("")
	if err != nil || p.AvmOrigin == "" || p.AvmToken == "" || p.SpatialOrigin != "" {
		t.Fatal("fresh pairing must work with only the library running", err)
	}
	a.settings.PushSpatial = true
	if err := config.Save(a.settings); err != nil {
		t.Fatal(err)
	}
	if saved, err := config.LoadDesktop(true); err != nil || !saved.PushSpatial {
		t.Fatal("explicit PC 3D opt-in lost", err)
	}
}

func TestStagingIsBoundToLoopbackAndSnapshotOnly(t *testing.T) {
	a := newPairingTestApp(t)
	a.settings.PushSpatial = true
	a.settings.StagingID = a.avmHealth.LibraryID
	a.settings.AvmPort, a.settings.SpatialPort = 28770, 28790
	a.avmHealth.BindScope = "loopback"
	a.avmInfoOrigin = a.localAvmOriginLocked()
	a.manualAvmURL, a.manualSpatial = "http://other:18770", "http://other:18790"
	a.manualAvmToken, a.manualTokenOrigin = "manual", a.avmInfoOrigin
	a.biliSession.LoggedIn, a.biliSession.CookieHeader = true, "fixture"
	p, err := a.checkedPayloadLocked("")
	if err != nil || p.AvmOrigin != "http://127.0.0.1:28770" || p.SpatialOrigin != "http://127.0.0.1:28790" ||
		p.AvmToken != a.avmInfo.AccessToken || p.BilibiliCookie != "" {
		t.Fatal("staging allowed an override or sent personal information", err)
	}
	a.PushConfigToQuest()
	if a.pushBusy {
		t.Fatal("started pairing without a wired USB headset")
	}
	a.avmHealth.BindScope = "lan"
	if _, err := a.checkedPayloadLocked(""); err == nil {
		t.Fatal("staging allowed LAN endpoints")
	}
	a.avmHealth.BindScope = "loopback"
	a.settings.StagingID = config.NewUUID()
	if _, err := a.checkedPayloadLocked(""); err == nil {
		t.Fatal("staging allowed a different library")
	}
}

func TestOriginAndLibraryBoundary(t *testing.T) {
	a := newPairingTestApp(t)
	a.settings.PushSpatial = true
	origin := a.localAvmOriginLocked()
	if p, err := a.checkedPayloadLocked(""); err != nil || p.AvmToken != "local-only" {
		t.Fatal("local token missing", err)
	}
	for _, bad := range []string{"http://10.0.0.151:18770", "https://10.0.0.15:18770", "http://10.0.0.15:18771", origin + "@other", origin + "/x", origin + "?proxy=x"} {
		a.manualAvmURL = bad
		if a.resolvedAvmTokenLocked() != "" {
			t.Fatal("leaked to", bad)
		}
	}
	a.manualAvmURL = "http://other:18770"
	a.manualTokenOrigin = a.manualAvmURL
	a.manualAvmToken = "remote"
	if a.resolvedAvmTokenLocked() != "remote" {
		t.Fatal("manual token lost")
	}
	a.manualAvmURL = origin
	if a.resolvedAvmTokenLocked() != "local-only" {
		t.Fatal("reused manual token")
	}
	a.avmHealth.BindScope = "loopback"
	if _, e := a.checkedPayloadLocked(""); e == nil {
		t.Fatal("loopback accepted")
	}
	a.avmHealth.BindScope = "lan"
	a.spatialHealth.AvmLibraryMatch = false
	if _, e := a.checkedPayloadLocked(""); e == nil {
		t.Fatal("unvalidated library accepted")
	}
	a.spatialHealth.AvmLibraryMatch = true
	a.spatialHealth.AvmLibraryID = config.NewUUID()
	if _, e := a.checkedPayloadLocked(""); e == nil {
		t.Fatal("different library accepted")
	}
	a.spatialHealth.AvmLibraryID = a.avmHealth.LibraryID
	a.spatialHealth.AvmDBPath = filepath.Join(t.TempDir(), "other.db")
	if _, e := a.checkedPayloadLocked(""); e == nil {
		t.Fatal("different DB accepted")
	}
	a.avmOnline = false
	if a.resolvedAvmTokenLocked() != "" {
		t.Fatal("stale token")
	}
}

func TestStaleSessionAndLegacyNeverTurnGreen(t *testing.T) {
	a := newPairingTestApp(t)
	a.activePairingGen = 12
	a.activeSessionID = "current"
	a.pushStatus = "pending"
	a.notice = "pending"
	a.pushBusy = true
	ack := syncpush.AckResult{SessionID: "old", Status: "applied", OK: true, ProtocolVersion: 2}
	a.finishPairing(12, ack, nil)
	ack.SessionID = "current"
	a.finishPairing(11, ack, nil)
	if a.pushDone || !a.pushBusy || a.pushStatus != "pending" || a.notice != "pending" {
		t.Fatal("late receipt overwrote active result")
	}
	ack.Status = "legacy"
	ack.ProtocolVersion = 1
	a.finishPairing(12, ack, nil)
	if a.pushDone || a.noticeKind == "ok" || !strings.Contains(a.pushStatus, "旧版") {
		t.Fatal("legacy receipt presented as verified")
	}
	a.activeSessionID = "next"
	ack = syncpush.AckResult{SessionID: "next", ProtocolVersion: 2, Status: "partial", Results: syncpush.Results{Bilibili: syncpush.ItemResult{Requested: true}}}
	a.finishPairing(12, ack, nil)
	if a.pushDone || a.noticeKind == "ok" || !strings.Contains(a.pushStatus, "B 站") {
		t.Fatal("missing partial failure")
	}
	a.biliSession = syncpush.BiliSession{LoggedIn: true, CookieHeader: "synthetic"}
	if p, err := a.checkedPayloadLocked("bilibili"); err != nil || p.AvmOrigin != "" || p.AvmToken != "" || p.SpatialOrigin != "" || p.BilibiliCookie == "" {
		t.Fatal("retry not isolated")
	}
}

func TestLANFailureDistinguishesVerificationFromSave(t *testing.T) {
	a := newPairingTestApp(t)
	ack := syncpush.AckResult{SessionID: "lan", ProtocolVersion: 2, Status: "partial"}
	ack.Results.Avm.Requested = true
	a.activeSessionID = ack.SessionID
	a.finishPairing(a.activePairingGen, ack, nil)
	if !strings.Contains(a.pushStatus, "10.0.0.15") || !strings.Contains(a.pushStatus, "同步网卡") {
		t.Fatal(a.pushStatus)
	}
	ack.Results.Avm.Verified = true
	a.activeSessionID = ack.SessionID
	a.finishPairing(a.activePairingGen, ack, nil)
	if !strings.Contains(a.pushStatus, "保存失败") || strings.Contains(a.pushStatus, "网卡") {
		t.Fatal(a.pushStatus)
	}
}

func TestExternalShutdownAndOfflineCredentials(t *testing.T) {
	a := newPairingTestApp(t)
	var infoCalls atomic.Int32
	var offline atomic.Bool
	health := a.avmHealth
	sh := a.spatialHealth
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/api/health":
			if offline.Load() {
				w.WriteHeader(503)
				return
			}
			_ = json.NewEncoder(w).Encode(health)
		case "/api/server/info":
			infoCalls.Add(1)
			fmt.Fprintf(w, `{"port":%s,"access_token":"synthetic"}`, strings.Split(r.Host, ":")[1])
		case "/api/spatial/health":
			_ = json.NewEncoder(w).Encode(sh)
		default:
			t.Errorf("unexpected external write %s", r.URL.Path)
		}
	}))
	defer srv.Close()
	port := srv.Listener.Addr().(*net.TCPAddr).Port
	a.settings.AvmPort = port
	a.avmManager.Configure("", port)
	a.spatialClient = spatial.NewClient(srv.URL)
	a.refreshBindings(context.Background(), false)
	a.refreshBindings(context.Background(), false)
	if infoCalls.Load() != 1 || a.resolvedAvmTokenLocked() != "synthetic" {
		t.Fatal("credential poll or missed initial request")
	}
	if a.avmManager.Ownership() != service.External || a.spatialManager.Ownership() != service.External || a.writableSpatial() != nil {
		t.Fatal("wrong external ownership")
	}
	offline.Store(true)
	a.refreshBindings(context.Background(), false)
	if a.avmInfo.AccessToken != "" || a.avmOnline {
		t.Fatal("offline credential retained")
	}
	offline.Store(false)
	a.refreshBindings(context.Background(), false)
	a.Shutdown()
	ctx, cancel := context.WithTimeout(context.Background(), time.Second)
	defer cancel()
	if _, err := a.avmManager.Probe(ctx); err != nil {
		t.Fatal("external AVM stopped", err)
	}
	if _, err := a.spatialClient.Health(ctx); err != nil {
		t.Fatal("external Spatial stopped", err)
	}
}

func TestAvmEnabledPayloadSemanticsAndReceiptInvalidation(t *testing.T) {
	a := newPairingTestApp(t)
	a.settings.PushAvm = true
	a.settings.AvmEnabled = false
	a.settings.PushSpatial = true
	a.settings.PushBilibili = true
	a.biliSession = syncpush.BiliSession{LoggedIn: true, Mid: 7, CookieHeader: "synthetic"}

	// 1) Skipped AVM with PC folders / 3D enabled: shares single token + avm_enabled=false.
	p, err := a.checkedPayloadLocked("")
	if err != nil || p.AvmOrigin == "" || p.AvmToken != "local-only" || p.AvmEnabled == nil || *p.AvmEnabled {
		t.Fatalf("skipped AVM must send avm_enabled=false alongside shared token: %+v %v", p, err)
	}

	// 2) Enabled AVM: shares same token + avm_enabled=true.
	a.settings.AvmEnabled = true
	p, err = a.checkedPayloadLocked("")
	if err != nil || p.AvmOrigin == "" || p.AvmToken != "local-only" || p.AvmEnabled == nil || !*p.AvmEnabled {
		t.Fatalf("enabled AVM must send avm_enabled=true alongside shared token: %+v %v", p, err)
	}

	// 3) Dedicated avm-sync sends only AVM connection + avm_enabled (no Bilibili/Spatial).
	p, err = a.checkedPayloadLocked("avm-sync")
	if err != nil || p.AvmOrigin == "" || p.AvmToken != "local-only" || p.AvmEnabled == nil || !*p.AvmEnabled || p.SpatialOrigin != "" || p.BilibiliCookie != "" {
		t.Fatalf("avm-sync must isolate AVM payload: %+v %v", p, err)
	}

	// 4) Bilibili-only / spatial-only retries omit avm_enabled (nil).
	for _, item := range []string{"bilibili", "spatial"} {
		p, err = a.checkedPayloadLocked(item)
		if err != nil || p.AvmEnabled != nil || p.AvmOrigin != "" || p.AvmToken != "" {
			t.Fatalf("item %q must omit avm_enabled: %+v %v", item, p, err)
		}
	}

	// 5) Unrelated Bilibili-only full sync omits avm_enabled (nil).
	a.settings.PushAvm = false
	a.settings.PushSpatial = false
	p, err = a.checkedPayloadLocked("")
	if err != nil || p.AvmEnabled != nil || p.BilibiliCookie == "" {
		t.Fatalf("bilibili-only sync must omit avm_enabled: %+v %v", p, err)
	}

	// 6) Toggling AvmEnabled invalidates an existing receipt.
	a.settings.PushAvm = true
	a.settings.AvmEnabled = false
	sel := a.pairSelectionLocked()
	a.pairSelection = &sel
	a.pushDone = true
	a.settings.AvmEnabled = true
	a.invalidateChangedPairingLocked()
	if a.pushDone || a.pairSelection != nil {
		t.Fatal("toggling AvmEnabled must invalidate previous pairing receipt")
	}
}

func TestMainTabSyncSurvivesUSBUnplugAndInvalidatesOnChange(t *testing.T) {
	a := newPairingTestApp(t)
	a.settings.OnboardingDone = true
	a.tab = TabSync
	a.settings.PushAvm = true
	a.settings.PushSpatial = false
	a.settings.PushBilibili = false
	a.settings.AvmEnabled = false
	a.devices = []adb.Device{{Model: "Meta Quest 3", Serial: "usb-paired", State: "device", Installed: true}}
	a.settings.TargetDeviceSerial = "usb-paired"

	sel := a.pairSelectionLocked()
	a.pairSelection = &sel
	a.pushDone = true
	a.pushStatus = "已同步至 Meta Quest 3"

	// Unplugging USB after verified pairing must keep wireless-ready state without bogus warning.
	a.devices = nil
	a.invalidateChangedPairingLocked()
	if !a.pushDone || a.pairSelection == nil || strings.Contains(a.pushStatus, "已变化") {
		t.Fatalf("USB unplug after pairing must preserve pushDone: done=%v status=%q", a.pushDone, a.pushStatus)
	}
	screen := ui.NewTester(a.View(), 960, 650)
	if !screen.HasText("已配对 · 局域网无线连接") || !screen.HasText("Wi-Fi 无线连接") || screen.HasText("同步内容或头显已变化") {
		t.Fatalf("unplugged paired sync tab should render wireless ready state: %v", screen.Texts())
	}

	// Changing a synced toggle while unplugged must invalidate receipt.
	a.settings.AvmEnabled = true
	a.invalidateChangedPairingLocked()
	if a.pushDone || a.pairSelection != nil || !strings.Contains(a.pushStatus, "同步内容或头显已变化") {
		t.Fatalf("config change while unplugged must invalidate pairing: done=%v status=%q", a.pushDone, a.pushStatus)
	}

	// Re-establish paired receipt, then plug in a different headset -> must invalidate.
	a.settings.AvmEnabled = false
	a.devices = []adb.Device{{Model: "Meta Quest 3", Serial: "usb-paired", State: "device", Installed: true}}
	sel = a.pairSelectionLocked()
	a.pairSelection = &sel
	a.pushDone = true
	a.pushStatus = "已同步至 Meta Quest 3"
	a.devices = []adb.Device{{Model: "Meta Quest 3", Serial: "usb-other", State: "device", Installed: true}}
	a.invalidateChangedPairingLocked()
	if a.pushDone || a.pairSelection != nil || !strings.Contains(a.pushStatus, "同步内容或头显已变化") {
		t.Fatalf("switching to a different headset must invalidate pairing: done=%v status=%q", a.pushDone, a.pushStatus)
	}
}

func TestPersistedPairingRestoresWirelessStateAcrossRestart(t *testing.T) {
	a := newPairingTestApp(t)
	a.settings.OnboardingDone = true
	a.tab = TabSync
	a.settings.PushAvm = true
	a.settings.PushSpatial = false
	a.settings.PushBilibili = false
	a.settings.AvmEnabled = false
	a.settings.LastPairing = &config.PairedReceipt{
		Serial:      "usb-paired",
		Model:       "Meta Quest 3",
		AvmOrigin:   a.resolvedAvmOriginLocked(),
		LibraryID:   a.avmHealth.LibraryID,
		AvmEnabled:  false,
		PushAvm:     true,
		PushSpatial: false,
	}
	a.devices = nil
	a.pushDone = false
	a.pairSelection = nil

	// Cold launch with persisted LastPairing and USB unplugged enters wireless-ready state.
	screen := ui.NewTester(a.View(), 960, 650)
	if !screen.HasText("Meta Quest 3 · 已配对 · 局域网无线连接") || !screen.HasText("Wi-Fi 无线连接") || !screen.HasText("无线待命") {
		t.Fatalf("cold restart with persisted pairing should show wireless-ready UI: %v", screen.Texts())
	}

	// Changing LAN IP invalidates persisted pairing cleanly.
	a.lanAddrs = []config.LANAddress{{IP: "10.0.0.99", Interface: "Wi-Fi", Priority: 150}}
	screen.Frame()
	if a.settings.LastPairing != nil || !screen.HasText("同步内容或头显已变化，请重新同步") {
		t.Fatalf("LAN IP change must invalidate persisted pairing: lp=%+v texts=%v", a.settings.LastPairing, screen.Texts())
	}
}

func TestMultiLANPairingSurvivesUnplugAndRestart(t *testing.T) {
	a := newPairingTestApp(t)
	a.lanAddrs = []config.LANAddress{
		{IP: "192.168.200.1", Prefix: netip.MustParsePrefix("192.168.200.1/24")},
		{IP: "192.168.5.36", Prefix: netip.MustParsePrefix("192.168.5.36/24")},
		{IP: "192.168.221.1", Prefix: netip.MustParsePrefix("192.168.221.1/24"), Virtual: true},
	}
	a.devices = []adb.Device{{Model: "Quest 3", Serial: "q", State: "device"}, {Model: "Quest 3", Serial: "other", State: "device"}}
	a.wifiSerial, a.wifiPrefix = "q", netip.MustParsePrefix("192.168.5.82/24")
	a.settings.TargetDeviceSerial = "other"
	if got := a.activeLANIPLocked(); got != "192.168.200.1" {
		t.Fatal("used another headset's Wi-Fi:", got)
	}
	a.settings.TargetDeviceSerial = "q"
	a.settings.PushSpatial = true
	a.settings.PushBilibili = false
	if a.resolvedAvmTokenLocked() != "" {
		t.Fatal("reused token before the new origin was refreshed")
	}
	a.avmInfoOrigin = a.localAvmOriginLocked()
	p, err := a.checkedPayloadLocked("")
	if err != nil || p.AvmOrigin != "http://192.168.5.36:18770" || p.SpatialOrigin != "http://192.168.5.36:18790" || p.AvmToken == "" {
		t.Fatal("wrong connection sent", p.AvmOrigin, p.SpatialOrigin, err)
	}
	sel := a.pairSelectionLocked()
	a.pairSelection, a.pushBusy, a.activeSessionID = &sel, true, "multi"
	a.finishPairing(a.activePairingGen, syncpush.AckResult{SessionID: "multi", ProtocolVersion: config.ProtocolVersion, OK: true, Status: "applied"}, nil)
	a.saves.Wait()
	a.devices = nil
	a.invalidateChangedPairingLocked()
	if !a.pushDone || !a.wirelessReadyLocked() || a.localAvmOriginLocked() != p.AvmOrigin {
		t.Fatal("unplug changed the verified LAN")
	}
	a.settings, err = config.Load()
	a.pairSelection, a.pushDone, a.lastAck = nil, false, syncpush.AckResult{}
	if err != nil || a.persistedPairingValidLocked() == nil || a.localAvmOriginLocked() != p.AvmOrigin {
		t.Fatal("restart changed the verified LAN", err)
	}
}

func TestLANPickerIncludesAllAdaptersAndAutomaticMode(t *testing.T) {
	a := newPairingTestApp(t)
	a.settingsOpen = true
	a.lanAddrs = []config.LANAddress{
		{IP: "192.168.200.1", AdapterID: "other", Interface: "LAN"},
		{IP: "192.168.5.36", AdapterID: "wired", Interface: "以太网", Prefix: netip.MustParsePrefix("192.168.5.36/24")},
		{IP: "192.168.221.1", Virtual: true},
		{IP: "10.0.0.20", AdapterID: "fourth", Interface: "Wi-Fi"},
	}
	a.devices = []adb.Device{{Model: "Quest 3", Serial: "q", State: "device"}}
	a.wifiSerial, a.wifiPrefix = "q", netip.MustParsePrefix("192.168.5.42/24")
	screen := ui.NewTester(a.View(), 960, 650)
	click(t, screen, "自动选择 · 192.168.5.36")
	click(t, screen, "10.0.0.20 · Wi-Fi")
	a.saves.Wait()
	saved, err := config.Load()
	if err != nil || saved.PreferredAdapter != "fourth" || saved.PreferredLAN != "10.0.0.20" || a.activeLANIPLocked() != saved.PreferredLAN {
		t.Fatal("manual selection was not retained", err)
	}
	click(t, screen, "10.0.0.20 · Wi-Fi")
	click(t, screen, "自动选择")
	a.saves.Wait()
	saved, err = config.Load()
	if err != nil || saved.PreferredAdapter != "" || saved.PreferredLAN != "" || a.activeLANIPLocked() != "192.168.5.36" {
		t.Fatal("automatic selection was not restored", err)
	}
}

func TestLiveLANPeerTriggersWirelessStateWithoutResync(t *testing.T) {
	a := newPairingTestApp(t)
	a.settings.OnboardingDone = true
	a.tab = TabSync
	a.devices = nil
	a.pushDone = false
	a.pairSelection = nil
	a.settings.LastPairing = nil

	// Even with no LastPairing saved (e.g. upgraded EXE on external PC), a verified
	// LAN client seen by AVM immediately triggers live Wi-Fi online state.
	a.avmHealth.LANPeerIP = "192.168.1.42"
	a.avmHealth.LANPeerActive = true
	a.avmHealth.LANPeerSeen = true

	screen := ui.NewTester(a.View(), 960, 650)
	if !screen.HasText("Wi-Fi 在线") || !screen.HasText("192.168.1.42") || !screen.HasText("Wi-Fi 无线连接") || !screen.HasText("局域网在线") {
		t.Fatalf("live LAN peer did not trigger wireless online UI: %v", screen.Texts())
	}

	// Dynamic Quest DHCP IP change updates live display immediately without dropping state.
	a.avmHealth.LANPeerIP = "192.168.1.88"
	screen.Frame()
	if !screen.HasText("192.168.1.88") || !screen.HasText("Wi-Fi 在线") {
		t.Fatalf("dynamic Quest IP change failed to update live wireless UI: %v", screen.Texts())
	}

	// Spatial-only live LAN peer (e.g. Quest 15s /api/spatial/items heartbeat) also triggers Wi-Fi online.
	a.avmHealth.LANPeerIP = ""
	a.avmHealth.LANPeerActive = false
	a.avmHealth.LANPeerSeen = false
	a.spatialOnline = true
	a.spatialHealth.AvmLibraryID = a.avmHealth.LibraryID
	a.spatialHealth.AvmDBPath = a.avmHealth.DBPath
	a.spatialHealth.AvmLibraryMatch = true
	a.spatialHealth.LANPeerIP = "192.168.1.66"
	a.spatialHealth.LANPeerActive = true
	a.spatialHealth.LANPeerSeen = true
	screen.Frame()
	if !screen.HasText("192.168.1.66") || !screen.HasText("Wi-Fi 在线") {
		t.Fatalf("spatial live LAN peer did not trigger wireless online UI: %v", screen.Texts())
	}
}

func TestSyncPickerIncrementalOverwriteSkipsOfflineSpatialAndMergesReceipt(t *testing.T) {
	a := newPairingTestApp(t)
	a.settings.OnboardingDone = true
	a.tab = TabSync
	a.settings.PushAvm = true
	a.settings.PushSpatial = true
	a.settings.PushBilibili = false
	a.settings.AvmEnabled = true
	a.avmOnline = true
	a.spatialOnline, a.spatialHealth = false, spatial.HealthResponse{}
	a.devices = []adb.Device{{Model: "Meta Quest 3", Serial: "usb-inc", State: "device", Installed: true}}
	a.settings.TargetDeviceSerial = "usb-inc"

	// Clicking "同步到头显" opens the overwrite/incremental sync picker modal instead of
	// hard-blocking on an unstarted PC 3D conversion service.
	screen := ui.NewTester(a.View(), 960, 650)
	click(t, screen, "同步到头显")
	screen.Frame()
	if !a.syncPicker.open || !screen.HasText("选择要同步的项目") || !screen.HasText("仅覆盖勾选的项目，未勾选项保留头显原有配置") ||
		!screen.HasText("覆盖同步（1 项）") || !screen.HasText("未启动") {
		t.Fatalf("sync picker did not open with offline 3D auto-skipped: open=%v pick=%+v texts=%v", a.syncPicker.open, a.syncPicker, screen.Texts())
	}
	if !a.syncPicker.avm || a.syncPicker.spatial || a.syncPicker.bilibili {
		t.Fatalf("expected only ready AVM pre-checked, got %+v", a.syncPicker)
	}

	// Custom payload built from picker selection includes AVM only and omits offline Spatial.
	sel := syncSelection{avm: a.syncPicker.avm, spatial: a.syncPicker.spatial, bilibili: a.syncPicker.bilibili}
	p, err := a.checkedPayloadWithSelectionLocked("", &sel)
	if err != nil || p.AvmOrigin == "" || p.AvmToken != "local-only" || p.SpatialOrigin != "" || p.BilibiliCookie != "" {
		t.Fatalf("incremental AVM-only payload failed: %+v err=%v", p, err)
	}

	// Simulate verified custom AVM-only push -> receipt preserves wireless state on unplug and restart
	// even though settings.PushSpatial was left enabled while PC 3D is offline.
	a.activePairingGen = 20
	a.activeSessionID = "sess-avm"
	ps := a.pairSelectionForLocked(true, false, false, true)
	a.pairSelection = &ps
	a.pushBusy = true
	a.finishPairing(20, syncpush.AckResult{
		SessionID:       "sess-avm",
		ProtocolVersion: config.ProtocolVersion,
		OK:              true,
		Status:          "applied",
		Results:         syncpush.Results{Avm: syncpush.ItemResult{Requested: true, Verified: true, Saved: true}},
	}, nil)
	a.saves.Wait()
	if !a.pushDone || !strings.Contains(a.pushStatus, "电脑共享") {
		t.Fatalf("custom AVM push did not succeed cleanly: done=%v status=%q", a.pushDone, a.pushStatus)
	}
	a.devices = nil
	a.invalidateChangedPairingLocked()
	if !a.pushDone || !a.wirelessReadyLocked() {
		t.Fatalf("incremental AVM receipt must survive unplug: done=%v lp=%+v", a.pushDone, a.settings.LastPairing)
	}
	// Simulate cold restart (no in-memory pushDone/lastAck) while settings.PushSpatial is still on and 3D is offline.
	a.pushDone = false
	a.pairSelection = nil
	a.lastAck = syncpush.AckResult{}
	if a.persistedPairingValidLocked() == nil || !a.wirelessReadyLocked() {
		t.Fatalf("persisted incremental AVM receipt must stay valid across restart with offline PushSpatial toggle: lp=%+v", a.settings.LastPairing)
	}

	// Incremental Bilibili-only overwrite merges into existing LastPairing without erasing AvmOrigin.
	a.devices = []adb.Device{{Model: "Meta Quest 3", Serial: "usb-inc", State: "device", Installed: true}}
	a.biliSession = syncpush.BiliSession{LoggedIn: true, Mid: 99, Username: "tester", CookieHeader: "synthetic"}
	biliSel := syncSelection{bilibili: true}
	bp, err := a.checkedPayloadWithSelectionLocked("", &biliSel)
	if err != nil || bp.BilibiliCookie == "" || bp.AvmOrigin != "" || bp.SpatialOrigin != "" || bp.AvmEnabled != nil {
		t.Fatalf("incremental Bilibili-only payload invalid: %+v err=%v", bp, err)
	}
	a.activePairingGen = 21
	a.activeSessionID = "sess-bili"
	bps := a.pairSelectionForLocked(false, false, true, true)
	a.pairSelection = &bps
	a.pushBusy = true
	a.finishPairing(21, syncpush.AckResult{
		SessionID:       "sess-bili",
		ProtocolVersion: config.ProtocolVersion,
		OK:              true,
		Status:          "applied",
		Results:         syncpush.Results{Bilibili: syncpush.ItemResult{Requested: true, Verified: true, Saved: true}},
	}, nil)
	a.saves.Wait()
	if a.settings.LastPairing == nil || !a.settings.LastPairing.PushAvm || a.settings.LastPairing.AvmOrigin == "" || !a.settings.LastPairing.PushBilibili {
		t.Fatalf("incremental Bilibili push must merge into existing LastPairing: %+v", a.settings.LastPairing)
	}
}

func TestBilibiliAccessKeyForwardedStrippedAndInvalidatesDigest(t *testing.T) {
	a := newPairingTestApp(t)
	a.devices = []adb.Device{{Model: "Meta Quest 3", Serial: "usb-bili-ak", State: "device", Installed: true}}
	a.settings.PushAvm = true
	a.settings.PushSpatial = false
	a.settings.PushBilibili = true
	a.biliSession = syncpush.BiliSession{
		LoggedIn:     true,
		Mid:          9527001,
		Username:     "tester",
		CookieHeader: "SESSDATA=web_tok; DedeUserID=9527001",
		AccessKey:    "",
	}
	webSel := a.pairSelectionLocked()

	a.biliSession.AccessKey = "app_access_key_v1"
	appSel := a.pairSelectionLocked()
	if webSel.cookie == appSel.cookie {
		t.Fatalf("adding AccessKey must change Bilibili pairing digest so desktop prompts re-sync")
	}

	biliPayload, err := a.checkedPayloadWithSelectionLocked("bilibili", nil)
	if err != nil {
		t.Fatalf("bilibili payload failed: %v", err)
	}
	if biliPayload.BilibiliCookie != a.biliSession.CookieHeader || biliPayload.BilibiliAccessKey != "app_access_key_v1" {
		t.Fatalf("expected BilibiliAccessKey forwarded on bilibili push, got %+v", biliPayload)
	}

	avmPayload, err := a.checkedPayloadWithSelectionLocked("avm", nil)
	if err != nil {
		t.Fatalf("avm payload failed: %v", err)
	}
	if avmPayload.BilibiliCookie != "" || avmPayload.BilibiliAccessKey != "" {
		t.Fatalf("avm-only payload must strip both cookie and access_key, got %+v", avmPayload)
	}

	customNoBili := syncSelection{avm: true, bilibili: false}
	customPayload, err := a.checkedPayloadWithSelectionLocked("", &customNoBili)
	if err != nil {
		t.Fatalf("custom non-bilibili payload failed: %v", err)
	}
	if customPayload.BilibiliCookie != "" || customPayload.BilibiliAccessKey != "" {
		t.Fatalf("custom non-bilibili payload must omit cookie and access_key, got %+v", customPayload)
	}

	a.settings.PushSpatial = true
	spatialPayload, err := a.checkedPayloadWithSelectionLocked("spatial", nil)
	if err != nil {
		t.Fatalf("spatial payload failed: %v", err)
	}
	if spatialPayload.BilibiliCookie != "" || spatialPayload.BilibiliAccessKey != "" {
		t.Fatalf("spatial-only payload must strip both cookie and access_key, got %+v", spatialPayload)
	}
}
