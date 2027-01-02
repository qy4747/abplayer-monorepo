package uiapp

import (
	"context"
	"crypto/sha256"
	"errors"
	"fmt"
	"net/url"
	"strings"
	"time"

	"ab-player-desktop/internal/adb"
	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/syncpush"
)

// syncSelection identifies which items to include in a single incremental/overwrite push.
type syncSelection struct {
	avm      bool
	spatial  bool
	bilibili bool
}

func (s syncSelection) count() int {
	n := 0
	if s.avm {
		n++
	}
	if s.spatial {
		n++
	}
	if s.bilibili {
		n++
	}
	return n
}

func (s syncSelection) labels() []string {
	var out []string
	if s.avm {
		out = append(out, "电脑共享")
	}
	if s.spatial {
		out = append(out, "PC 3D 转换")
	}
	if s.bilibili {
		out = append(out, "B 站账号")
	}
	return out
}

type syncPickerState struct {
	open     bool
	avm      bool
	spatial  bool
	bilibili bool
}

// Retain only a fingerprint of sensitive payload fields while a receipt
// is displayed. A valid receipt belongs to the device and choices sent.
type pairSelection struct {
	target, avm, spatial, library string
	token, cookie                 [sha256.Size]byte
	account                       int64
	pico                          bool
	spatialBound                  bool
	avmEnabled                    bool
	custom                        bool
	pushAvm                       bool
	pushSpatial                   bool
	pushBili                      bool
}

func (a *App) pairSelectionLocked() pairSelection {
	return a.pairSelectionForLocked(a.settings.PushAvm, a.settings.PushSpatial, a.settings.PushBilibili, false)
}

func (a *App) pairSelectionForLocked(pushAvm, pushSpatial, pushBili, custom bool) pairSelection {
	s := pairSelection{
		custom:      custom,
		pushAvm:     pushAvm,
		pushSpatial: pushSpatial,
		pushBili:    pushBili,
	}
	if d := a.primaryDeviceLocked(); d != nil {
		s.target = d.Serial
		s.pico = d.IsPico()
	}
	if pushAvm {
		s.avm = a.resolvedAvmOriginLocked()
		s.library = a.avmHealth.LibraryID
		s.token = sha256.Sum256([]byte(a.resolvedAvmTokenLocked()))
		s.avmEnabled = a.settings.AvmEnabled
	}
	if pushSpatial {
		s.spatial = a.resolvedSpatialOriginLocked()
		s.spatialBound = a.sameLibraryLocked()
		s.library = a.avmHealth.LibraryID
	}
	if pushBili && a.biliSession.LoggedIn {
		s.account = a.biliSession.Mid
		if a.biliSession.AccessKey != "" {
			s.cookie = sha256.Sum256([]byte(a.biliSession.CookieHeader + "\x00" + a.biliSession.AccessKey))
		} else {
			s.cookie = sha256.Sum256([]byte(a.biliSession.CookieHeader))
		}
	}
	return s
}

func (a *App) currentSelectionForLocked(want pairSelection) pairSelection {
	if want.custom {
		return a.pairSelectionForLocked(want.pushAvm, want.pushSpatial, want.pushBili, true)
	}
	return a.pairSelectionLocked()
}

func (a *App) unplugPreservedLocked() bool {
	if !a.pushDone || a.pushBusy || a.pairSelection == nil || a.pairSelection.target == "" {
		return false
	}
	want := *a.pairSelection
	if a.onboardingActiveLocked() {
		if (a.onboard.step != obSync && a.onboard.step != obReady) || a.onboard.synced == nil || a.onboard.serial != want.target || want != *a.onboard.synced {
			return false
		}
	}
	// Connecting a different wired headset must invalidate the previous receipt.
	for _, d := range a.devices {
		if d.OnlineHeadset() && (d.Serial != want.target || d.IsPico() != want.pico) {
			return false
		}
	}
	cur := a.currentSelectionForLocked(want)
	if cur.target != "" {
		return false
	}
	// Simple USB unplug after verified pairing: validate all non-device choices.
	cur.target, cur.pico = want.target, want.pico
	return cur == want
}

func pairedDeviceMatches(lp *config.PairedReceipt, d adb.Device) bool {
	return lp != nil && lp.Serial == d.Serial && (lp.Model == "" || (adb.Device{Model: lp.Model}).IsPico() == d.IsPico())
}

func (a *App) persistedPairingValidLocked() *config.PairedReceipt {
	lp := a.settings.LastPairing
	if lp == nil || lp.Serial == "" || a.settings.Staging() || a.onboardingActiveLocked() || a.pushBusy || a.lastAck.Status != "" {
		return nil
	}
	if (a.settings.TargetDeviceSerial != "" && a.settings.TargetDeviceSerial != lp.Serial) || (!lp.PushAvm && !lp.PushSpatial) {
		return nil
	}
	for _, d := range a.devices {
		if d.OnlineHeadset() && !pairedDeviceMatches(lp, d) {
			return nil
		}
	}
	if lp.PushAvm && a.settings.AvmEnabled != lp.AvmEnabled {
		return nil
	}
	if strings.TrimSpace(a.manualAvmToken) != "" {
		return nil
	}
	if lp.PushAvm {
		if origin := a.resolvedAvmOriginLocked(); origin != "" && lp.AvmOrigin != "" && origin != lp.AvmOrigin {
			return nil
		}
		if a.avmOnline && lp.LibraryID != "" && a.avmHealth.LibraryID != "" && a.avmHealth.LibraryID != lp.LibraryID {
			return nil
		}
	}
	if lp.PushSpatial {
		if origin := a.resolvedSpatialOriginLocked(); origin != "" && lp.SpatialOrigin != "" && origin != lp.SpatialOrigin {
			return nil
		}
		if a.spatialOnline && lp.LibraryID != "" && a.spatialHealth.AvmLibraryID != "" && a.spatialHealth.AvmLibraryID != lp.LibraryID {
			return nil
		}
	}
	return lp
}

type wirelessState struct {
	ready  bool
	live   bool
	active bool
	peerIP string
	model  string
}

func (a *App) wirelessStateLocked() wirelessState {
	if a.primaryDeviceLocked() != nil || a.pushBusy || a.onboardingActiveLocked() {
		return wirelessState{}
	}
	model := a.pairedModelLocked()
	if !a.settings.Staging() {
		avmLive := a.avmOnline && matchesLibrary(a.settings, a.avmHealth) &&
			a.avmHealth.LANPeerSeen && strings.TrimSpace(a.avmHealth.LANPeerIP) != ""
		spatialLive := a.spatialOnline && a.sameLibraryLocked() &&
			a.spatialHealth.LANPeerSeen && strings.TrimSpace(a.spatialHealth.LANPeerIP) != ""
		if avmLive || spatialLive {
			peerIP := strings.TrimSpace(a.avmHealth.LANPeerIP)
			active := avmLive && a.avmHealth.LANPeerActive
			if spatialLive && (!avmLive || (!active && a.spatialHealth.LANPeerActive)) {
				peerIP = strings.TrimSpace(a.spatialHealth.LANPeerIP)
				active = a.spatialHealth.LANPeerActive
			}
			return wirelessState{
				ready:  true,
				live:   true,
				active: active,
				peerIP: peerIP,
				model:  model,
			}
		}
	}
	if a.pushDone || a.persistedPairingValidLocked() != nil {
		return wirelessState{
			ready: true,
			model: model,
		}
	}
	return wirelessState{}
}

func (a *App) wirelessReadyLocked() bool {
	return a.wirelessStateLocked().ready
}

func (a *App) pairedModelLocked() string {
	if lp := a.settings.LastPairing; lp != nil && strings.TrimSpace(lp.Model) != "" &&
		(a.settings.TargetDeviceSerial == "" || a.settings.TargetDeviceSerial == lp.Serial) {
		if d := a.primaryDeviceLocked(); d != nil && !pairedDeviceMatches(lp, *d) {
			return "头显"
		}
		return strings.TrimSpace(lp.Model)
	}
	return "头显"
}

func (a *App) invalidateChangedPairingLocked() {
	if a.pairSelection == nil {
		if a.settings.LastPairing != nil && !a.onboardingActiveLocked() && !a.pushBusy && !a.settings.Staging() && a.lastAck.Status == "" {
			if a.persistedPairingValidLocked() == nil {
				a.settings.LastPairing = nil
				a.saveAsyncLocked()
				a.pushStatus = "同步内容或头显已变化，请重新同步"
			}
		}
		return
	}
	if *a.pairSelection == a.currentSelectionForLocked(*a.pairSelection) {
		return
	}
	if a.unplugPreservedLocked() {
		return
	}
	a.cancelPairingLocked()
	a.pushStatus = "同步内容或头显已变化，请重新同步"
}

type syncItemStatus struct {
	ready  bool
	badge  string
	detail string
	warn   bool
}

func (a *App) avmSyncStatusLocked() syncItemStatus {
	origin := a.resolvedAvmOriginLocked()
	local := a.localAvmOriginLocked()
	if !a.settings.Staging() && !a.validLANLocked() {
		return syncItemStatus{badge: "未联网", detail: "请先连接局域网", warn: true}
	}
	if origin == "" || !validOrigin(origin) {
		return syncItemStatus{badge: "地址无效", detail: "电脑连接地址格式不正确", warn: true}
	}
	if origin == local {
		if a.avmOnline && !matchesLibrary(a.settings, a.avmHealth) {
			return syncItemStatus{badge: "片库不匹配", detail: "电脑共享服务片库与当前设置不一致", warn: true}
		}
		if a.avmOnline && !a.settings.Staging() && a.avmHealth.BindScope != "lan" {
			return syncItemStatus{badge: "仅本机", detail: "电脑共享服务未监听局域网，请重启服务", warn: true}
		}
		if !a.avmOnline || a.resolvedAvmTokenLocked() == "" {
			return syncItemStatus{badge: "未启动", detail: "请先在「PC 文件夹」页启动电脑共享服务"}
		}
	}
	mode := "仅 PC 文件夹"
	if a.settings.AvmEnabled {
		mode = "PC 文件夹 + AVM 片匣"
	}
	return syncItemStatus{ready: true, badge: "已就绪", detail: origin + " · " + mode}
}

func (a *App) spatialSyncStatusLocked() syncItemStatus {
	origin := a.resolvedSpatialOriginLocked()
	local := fmt.Sprintf("http://%s:%d", a.activeLANIPLocked(), a.settings.SpatialPort)
	if !a.settings.Staging() && !a.validLANLocked() {
		return syncItemStatus{badge: "未联网", detail: "请先连接局域网", warn: true}
	}
	if origin == "" || !validOrigin(origin) {
		return syncItemStatus{badge: "地址无效", detail: "PC 3D 转换地址格式不正确", warn: true}
	}
	if origin == local {
		if !a.spatialOnline {
			return syncItemStatus{badge: "未启动", detail: "未启用 PC 3D 时自动跳过，保留头显原有配置"}
		}
		if !a.sameLibraryLocked() {
			return syncItemStatus{badge: "片库不匹配", detail: "PC 3D 转换与电脑共享服务未绑定同一数据库", warn: true}
		}
		return syncItemStatus{ready: true, badge: "已就绪", detail: origin + " · 运行中"}
	}
	return syncItemStatus{ready: true, badge: "自定义", detail: origin + " · 手动地址"}
}

func (a *App) biliSyncStatusLocked() syncItemStatus {
	if !a.biliSession.LoggedIn {
		return syncItemStatus{badge: "未登录", detail: "未登录 · 留空不覆盖头显现有 B 站账号"}
	}
	name := strings.TrimSpace(a.biliSession.Username)
	if name == "" {
		name = fmt.Sprintf("UID %d", a.biliSession.Mid)
	} else {
		name = fmt.Sprintf("%s (UID %d)", name, a.biliSession.Mid)
	}
	return syncItemStatus{ready: true, badge: "已登录", detail: name}
}

func (a *App) openSyncPicker() {
	a.mu.Lock()
	if a.pushBusy || a.apkBusy {
		a.mu.Unlock()
		return
	}
	avmSt := a.avmSyncStatusLocked()
	spatialSt := a.spatialSyncStatusLocked()
	biliSt := a.biliSyncStatusLocked()
	pick := syncPickerState{
		open:     true,
		avm:      avmSt.ready && a.settings.PushAvm,
		spatial:  spatialSt.ready && (a.settings.PushSpatial || a.settings.SpatialSyncPending),
		bilibili: biliSt.ready && a.settings.PushBilibili,
	}
	// If saved switches don't select any currently-ready item, pre-select available ones so the modal is immediately actionable.
	if !pick.avm && !pick.spatial && !pick.bilibili {
		if avmSt.ready {
			pick.avm = true
		} else if spatialSt.ready {
			pick.spatial = true
		} else if biliSt.ready {
			pick.bilibili = true
		}
	}
	a.syncPicker = pick
	a.mu.Unlock()
	a.invalidate()
}

func (a *App) closeSyncPicker() {
	a.mu.Lock()
	a.syncPicker.open = false
	a.mu.Unlock()
	a.invalidate()
}

func (a *App) confirmSyncPicker(sel syncSelection) {
	a.mu.Lock()
	a.syncPicker.open = false
	a.mu.Unlock()
	a.invalidate()
	a.beginPairingCore("", &sel)
}

func (a *App) PushConfigToQuest() {
	a.beginPairing("")
}

func (a *App) retryPairing(item string) {
	a.beginPairing(item)
}

func (a *App) stopPairing() {
	a.mu.Lock()
	a.cancelPairingLocked()
	a.mu.Unlock()
	a.invalidate()
}

func (a *App) cancelPairingLocked() {
	if a.notice == a.pushStatus {
		a.notice = ""
	}
	a.activePairingGen++
	if a.pairCancel != nil {
		a.pairCancel()
		a.pushStatus = "已取消同步"
	}
	a.activeSessionID = ""
	a.pairSelection = nil
	a.pairCancel = nil
	a.pushBusy = false
	a.pushDone = false
	a.lastAck = syncpush.AckResult{}
	a.onboard.synced = nil
	if a.settings.LastPairing != nil {
		a.settings.LastPairing = nil
		a.saveAsyncLocked()
	}
}

func validOrigin(s string) bool {
	u, err := url.Parse(s)
	return err == nil && (u.Scheme == "http" || u.Scheme == "https") && u.User == nil &&
		u.Hostname() != "" && u.Host != "" && u.Scheme+"://"+u.Host == s
}

func (a *App) checkedPayloadLocked(item string) (syncpush.ConfigPayload, error) {
	return a.checkedPayloadWithSelectionLocked(item, nil)
}

func (a *App) checkedPayloadWithSelectionLocked(item string, customSel *syncSelection) (syncpush.ConfigPayload, error) {
	var p syncpush.ConfigPayload
	if customSel != nil {
		p = a.buildPushPayloadForLocked(customSel.avm, customSel.spatial, customSel.bilibili)
	} else {
		p = a.buildPushPayloadLocked()
	}
	switch item {
	case "avm", "avm-sync":
		p.SpatialOrigin = ""
		p.BilibiliCookie = ""
		p.BilibiliAccessKey = ""
	case "spatial":
		p.AvmOrigin = ""
		p.AvmToken = ""
		p.AvmEnabled = nil
		p.BilibiliCookie = ""
		p.BilibiliAccessKey = ""
	case "bilibili":
		p.AvmOrigin = ""
		p.AvmToken = ""
		p.AvmEnabled = nil
		p.SpatialOrigin = ""
	case "pending-spatial":
		// A new headset or LAN scan cannot be assumed to have received the
		// shared AVM token. Send both endpoints, never the user's cookies.
		p.BilibiliCookie = ""
		p.BilibiliAccessKey = ""
		if !a.settings.SpatialSyncPending || !a.sameLibraryLocked() || p.AvmOrigin != a.localAvmOriginLocked() ||
			p.SpatialOrigin != fmt.Sprintf("http://%s:%d", a.activeLANIPLocked(), a.settings.SpatialPort) {
			return p, errors.New("请先启动匹配的电脑播放和 PC 3D 转换服务，并使用自动地址")
		}
	case "":
	default:
		return p, errors.New("同步项无效")
	}
	if p.AvmOrigin == "" && p.SpatialOrigin == "" && p.BilibiliCookie == "" {
		return p, errors.New("请勾选有效配置或先登录 B 站")
	}
	if p.AvmOrigin != "" || p.SpatialOrigin != "" {
		if warn := a.serviceWarningLocked(); warn != "" {
			return p, errors.New(warn)
		}
		if !a.settings.Staging() && !a.validLANLocked() {
			return p, errors.New("请先连接局域网")
		}
	}
	if p.AvmOrigin != "" {
		if !validOrigin(p.AvmOrigin) {
			return p, errors.New("电脑连接地址只能包含协议、主机和端口")
		}
		if p.AvmOrigin == a.localAvmOriginLocked() && (!a.avmOnline || p.AvmToken == "") {
			return p, errors.New("请先启动电脑播放服务并获取有效令牌")
		}
	}
	if p.SpatialOrigin != "" {
		if !validOrigin(p.SpatialOrigin) {
			return p, errors.New("PC 3D 转换地址无效")
		}
		if p.SpatialOrigin == fmt.Sprintf("http://%s:%d", a.activeLANIPLocked(), a.settings.SpatialPort) && !a.sameLibraryLocked() {
			return p, errors.New("请先启动与电脑播放服务匹配的 PC 3D 转换服务")
		}
	}
	return p, nil
}

func (a *App) beginPairing(item string) {
	a.beginPairingCore(item, nil)
}

func (a *App) beginPairingCore(item string, customSel *syncSelection) {
	a.mu.Lock()
	select {
	case <-a.stopCh:
		a.mu.Unlock()
		return
	default:
	}
	d := a.primaryDeviceLocked()
	if a.onboardingActiveLocked() && a.onboard.step == obSync && (d == nil || d.Serial != a.onboard.serial) {
		a.pushStatus = "头显已断开或变化，请重新插好数据线或返回上一步确认设备"
		a.mu.Unlock()
		a.invalidate()
		return
	}
	if d == nil {
		a.mu.Unlock()
		a.setNotice("warn", "请先通过数据线连接头显")
		return
	}
	if item != "" && item != "pending-spatial" && item != "avm-sync" && a.lastPairSerial != d.Serial {
		a.mu.Unlock()
		a.setNotice("warn", "请先选中原来配对的头显")
		return
	}
	serial := d.Serial
	pico := d.IsPico()
	a.settings.TargetDeviceSerial = serial
	if item == "pending-spatial" {
		if !a.settings.SpatialSyncPending || !a.sameLibraryLocked() || a.pushBusy || a.apkBusy {
			a.mu.Unlock()
			return
		}
		a.settings.PushAvm, a.settings.PushSpatial = true, true
	} else if item == "avm-sync" {
		if a.pushBusy || a.apkBusy {
			a.mu.Unlock()
			return
		}
		a.settings.PushAvm = true
	} else if item != "" {
		a.invalidateChangedPairingLocked()
		r := a.lastAck.Results
		if a.lastAck.Status != "partial" || !(item == "avm" && r.Avm.Failed() || item == "spatial" && r.Spatial.Failed() || item == "bilibili" && r.Bilibili.Failed()) {
			a.mu.Unlock()
			return
		}
	}
	var preservedReceipt *config.PairedReceipt
	if customSel != nil && pairedDeviceMatches(a.settings.LastPairing, *d) {
		cp := *a.settings.LastPairing
		preservedReceipt = &cp
	}
	a.cancelPairingLocked()
	if preservedReceipt != nil {
		a.settings.LastPairing = preservedReceipt
	}
	gen := a.activePairingGen
	ctx, cancel := context.WithCancel(context.Background())
	a.pairCancel = cancel
	a.pushBusy = true
	a.pushStatus = "正在核对连接设置…"
	a.lastPairSerial = serial
	client := a.adbClient
	a.mu.Unlock()
	a.invalidate()

	go func() {
		defer cancel()
		a.refreshBindings(ctx, true)
		saveErr := a.persistSettings()
		a.mu.Lock()
		if a.activePairingGen != gen {
			a.mu.Unlock()
			return
		}
		payload, err := a.checkedPayloadWithSelectionLocked(item, customSel)
		if err == nil && saveErr != nil {
			err = errors.New("无法持久化电脑身份，配对已取消")
		}
		if err == nil {
			var selection pairSelection
			if customSel != nil {
				selection = a.pairSelectionForLocked(customSel.avm, customSel.spatial, customSel.bilibili, true)
			} else {
				selection = a.pairSelectionLocked()
			}
			if selection.target != serial || selection.pico != pico {
				err = errors.New("头显已断开或变化，请重新同步")
			} else {
				a.pairSelection = &selection
			}
		}
		a.mu.Unlock()
		if err != nil {
			a.finishPairing(gen, syncpush.AckResult{}, err)
			return
		}
		sess, err := syncpush.StartPairing("127.0.0.1", "127.0.0.1", payload, 120*time.Second)
		if err != nil {
			a.finishPairing(gen, syncpush.AckResult{}, err)
			return
		}
		defer sess.Close()
		a.mu.Lock()
		if a.activePairingGen != gen {
			a.mu.Unlock()
			return
		}
		a.activeSessionID = sess.SessionID
		a.pushStatus = "正在同步到头显，若头显已息屏，请按一下电源键点亮（无需佩戴）"
		a.mu.Unlock()
		a.invalidate()
		ack, err := sess.PushViaADB(ctx, client, serial, config.DefaultAppID, pico)
		a.finishPairing(gen, ack, err)
	}()
}

// Publish notice, result and controls together under both identity checks.
func (a *App) finishPairing(gen uint64, ack syncpush.AckResult, err error) {
	a.mu.Lock()
	if gen != a.activePairingGen || ack.SessionID != a.activeSessionID || (ack.SessionID == "" && err == nil) {
		a.mu.Unlock()
		return
	}
	a.invalidateChangedPairingLocked()
	if gen != a.activePairingGen {
		a.mu.Unlock()
		a.invalidate()
		return
	}
	a.pairCancel = nil
	a.pushBusy = false
	a.activeSessionID = ""
	a.lastAck = ack
	a.pushDone = err == nil && ack.OK && ack.Status == "applied" && ack.ProtocolVersion == config.ProtocolVersion
	if a.pushDone && !a.settings.Staging() && a.pairSelection != nil && a.pairSelection.target != "" {
		sel := *a.pairSelection
		model := ""
		for _, d := range a.devices {
			if d.Serial == sel.target {
				model = strings.TrimSpace(d.Model)
				if pico := d.PicoModel(); pico != "" {
					model = pico
				}
				break
			}
		}
		var receipt config.PairedReceipt
		if sel.custom && a.settings.LastPairing != nil && a.settings.LastPairing.Serial == sel.target {
			receipt = *a.settings.LastPairing
			if model != "" {
				receipt.Model = model
			}
			if sel.pushAvm {
				receipt.AvmOrigin = sel.avm
				receipt.LibraryID = sel.library
				receipt.AvmEnabled = sel.avmEnabled
				receipt.PushAvm = true
			}
			if sel.pushSpatial {
				receipt.SpatialOrigin = sel.spatial
				if sel.library != "" {
					receipt.LibraryID = sel.library
				}
				receipt.PushSpatial = true
			}
			if sel.pushBili {
				receipt.PushBilibili = true
			}
			receipt.PairedAt = time.Now().Unix()
		} else {
			receipt = config.PairedReceipt{
				Serial:        sel.target,
				Model:         model,
				AvmOrigin:     sel.avm,
				SpatialOrigin: sel.spatial,
				LibraryID:     sel.library,
				AvmEnabled:    sel.avmEnabled,
				PushAvm:       sel.pushAvm,
				PushSpatial:   sel.pushSpatial,
				PushBilibili:  sel.pushBili,
				PairedAt:      time.Now().Unix(),
			}
		}
		a.settings.LastPairing = &receipt
		a.saveAsyncLocked()
	}
	if a.pushDone && a.onboardingActiveLocked() && a.onboard.step == obSync && a.pairSelection != nil && a.pairSelection.target == a.onboard.serial {
		sel := *a.pairSelection
		a.onboard.synced = &sel
	} else {
		a.onboard.synced = nil
	}
	if a.settings.SpatialSyncPending && a.sameLibraryLocked() && err == nil && ack.ProtocolVersion == config.ProtocolVersion &&
		(a.pushDone || ack.Status == "partial") && ack.Results.Spatial.Requested && !ack.Results.Spatial.Failed() {
		a.settings.SpatialSyncPending = false
		a.pendingSpatialModal = false
		a.saveAsyncLocked()
	}
	kind, msg := "err", "头显回执无效，未确认同步"
	switch {
	case err != nil:
		msg = err.Error()
	case a.pushDone:
		kind, msg = "ok", "头显已保存并验证所选配置"
		if a.pairSelection != nil && a.pairSelection.custom {
			pushed := syncSelection{
				avm:      a.pairSelection.pushAvm,
				spatial:  a.pairSelection.pushSpatial,
				bilibili: a.pairSelection.pushBili,
			}.labels()
			if len(pushed) > 0 {
				msg = "已覆盖同步：" + strings.Join(pushed, "、")
			}
		}
		if a.settings.SpatialSyncPending {
			msg = "头显已验证当前配置，PC 3D 转换仍待同步"
		}
	case ack.Status == "partial":
		var failed []string
		if ack.Results.Avm.Failed() {
			failed = append(failed, "电脑连接")
		}
		if ack.Results.Spatial.Failed() {
			failed = append(failed, "PC 3D 转换")
		}
		if ack.Results.Bilibili.Failed() {
			failed = append(failed, "B 站登录态")
		}
		kind, msg = "warn", "部分失败（partial）· "+strings.Join(failed, "、")+"未保存或未通过验证"
	case ack.OK && ack.Status == "legacy":
		kind, msg = "warn", "已下发（旧版头显未逐项校验，建议升级 APK）"
	case ack.Status == "rejected":
		kind, msg = "warn", "头显已拒绝同步"
	case ack.Status == "cancelled":
		kind, msg = "info", "本次同步已取消"
	case ack.Status == "unconfirmed":
		kind, msg = "warn", "等待超时，未收到头显确认"
	}
	a.pushStatus = msg
	a.noticeKind, a.notice, a.noticeUntil = kind, msg, time.Now().Add(5*time.Second)
	a.mu.Unlock()
	a.invalidate()
}
