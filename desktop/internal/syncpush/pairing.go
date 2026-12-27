package syncpush

import (
	"context"
	"crypto/rand"
	"crypto/subtle"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"time"

	"ab-player-desktop/internal/adb"
	"ab-player-desktop/internal/config"
)

// ConfigPayload is the ephemeral in-memory configuration packet pulled once by Quest 3 ABPlayer.
// It is NEVER persisted to disk in plaintext and NEVER placed on CLI arguments or DeepLink URLs.
type ConfigPayload struct {
	ProtocolVersion int    `json:"protocol_version"`
	SessionID       string `json:"session_id"`
	DesktopID       string `json:"desktop_id"`
	DesktopName     string `json:"desktop_name"`
	Version         int    `json:"version"`
	AvmOrigin       string `json:"avm_origin,omitempty"`
	AvmToken        string `json:"avm_token,omitempty"`
	AvmEnabled      *bool  `json:"avm_enabled,omitempty"`
	SpatialOrigin     string `json:"spatial_origin,omitempty"`
	BilibiliCookie    string `json:"bilibili_cookie,omitempty"`
	BilibiliAccessKey string `json:"bilibili_access_key,omitempty"`
	ExtSourceName     string `json:"ext_source_name,omitempty"`
	ExtSourceOrigin string `json:"ext_source_origin,omitempty"`
	ExtSourceDial   string `json:"ext_source_dialect,omitempty"`
	ExtSourceAuth   string `json:"ext_source_auth_mode,omitempty"`
	ExtSourceSecret   string              `json:"ext_source_secret,omitempty"`
	CloudDriveEnabled *bool               `json:"cloud_drive_enabled,omitempty"`
	EmbyEnabled       *bool               `json:"emby_enabled,omitempty"`
	CloudDrives       []CloudDrivePayload `json:"cloud_drives,omitempty"`
	EmbyServers       []EmbyServerPayload `json:"emby_servers,omitempty"`
	TrustedUSB        bool                `json:"trusted_usb,omitempty"`
}

type ItemResult struct {
	Requested bool   `json:"requested"`
	Saved     bool   `json:"saved"`
	Verified  bool   `json:"verified"`
	Message   string `json:"message"`
}

func (r ItemResult) Failed() bool { return r.Requested && !(r.Saved && r.Verified) }

type Results struct {
	Avm            ItemResult  `json:"avm"`
	Spatial        ItemResult  `json:"spatial"`
	Bilibili       ItemResult  `json:"bilibili"`
	ExternalSource *ItemResult `json:"external_source,omitempty"`
	CloudDrive     *ItemResult `json:"cloud_drive,omitempty"`
	Emby           *ItemResult `json:"emby,omitempty"`
}

func (r Results) ExternalFailed() bool {
	return r.ExternalSource != nil && r.ExternalSource.Failed()
}

func (r Results) CloudDriveFailed() bool {
	return r.CloudDrive != nil && r.CloudDrive.Failed()
}

func (r Results) EmbyFailed() bool {
	return r.Emby != nil && r.Emby.Failed()
}

// AckResult retains the v1 flags only for explicit legacy confirmations.
type AckResult struct {
	ProtocolVersion int     `json:"protocol_version"`
	SessionID       string  `json:"session_id"`
	DesktopID       string  `json:"desktop_id"`
	DesktopName     string  `json:"desktop_name"`
	Status          string  `json:"status"`
	Results         Results `json:"results"`
	OK              bool    `json:"ok"`
	Avm             bool    `json:"avm"`
	Spatial         bool    `json:"spatial"`
	Bilibili        bool    `json:"bilibili"`
	Message         string  `json:"message"`
}

// PairingSession holds a live single-use HTTP pairing listener.
type PairingSession struct {
	SessionID string
	desktopID    string
	requested      [3]bool
	requestedExt   bool
	requestedCloud bool
	requestedEmby  bool
	Port      int
	Code      string
	DeepLink  string
	ExpiresAt time.Time

	mu       sync.Mutex
	payload  *ConfigPayload
	consumed bool
	ack      AckResult
	server   *http.Server
	doneCh   chan struct{}
	closed   bool
}

// StartPairing starts a single-use loopback HTTP pairing server for wired ADB reverse.
func StartPairing(bindHost, advertiseHost string, payload ConfigPayload, ttl time.Duration) (*PairingSession, error) {
	if bindHost != "127.0.0.1" || advertiseHost != "127.0.0.1" {
		return nil, errors.New("仅支持通过有线 ADB 回环地址 (127.0.0.1) 配对")
	}
	if ttl <= 0 {
		ttl = 60 * time.Second
	}
	payload.Version = 1
	payload.ProtocolVersion = config.ProtocolVersion
	payload.TrustedUSB = true
	if !config.ValidUUID(payload.DesktopID) || strings.TrimSpace(payload.DesktopName) == "" {
		return nil, errors.New("缺少电脑身份")
	}
	if payload.AvmOrigin == "" && payload.AvmToken != "" {
		return nil, errors.New("缺少令牌对应的 AVM 片匣地址")
	}
	if payload.BilibiliCookie == "" && payload.BilibiliAccessKey != "" {
		return nil, errors.New("缺少 B 站 Cookie 对应的授权凭据")
	}
	if payload.ExtSourceOrigin == "" && payload.ExtSourceSecret != "" {
		return nil, errors.New("缺少外部源地址")
	}
	if len(payload.CloudDrives) == 0 {
		payload.CloudDrives = nil
	} else if len(payload.CloudDrives) > MaxRemoteEntriesPerKind {
		return nil, fmt.Errorf("网盘同步数量超过上限（最多 %d 项）", MaxRemoteEntriesPerKind)
	} else {
		for i, d := range payload.CloudDrives {
			clean, err := ValidateCloudDrivePayload(d)
			if err != nil {
				return nil, fmt.Errorf("网盘条目 #%d 无效：%w", i+1, err)
			}
			payload.CloudDrives[i] = clean
		}
	}
	if len(payload.EmbyServers) == 0 {
		payload.EmbyServers = nil
	} else if len(payload.EmbyServers) > MaxRemoteEntriesPerKind {
		return nil, fmt.Errorf("Emby 服务器同步数量超过上限（最多 %d 项）", MaxRemoteEntriesPerKind)
	} else {
		for i, s := range payload.EmbyServers {
			clean, err := ValidateEmbyServerPayload(s)
			if err != nil {
				return nil, fmt.Errorf("Emby 条目 #%d 无效：%w", i+1, err)
			}
			payload.EmbyServers[i] = clean
		}
	}
	reqCloud := len(payload.CloudDrives) > 0 || payload.CloudDriveEnabled != nil
	reqEmby := len(payload.EmbyServers) > 0 || payload.EmbyEnabled != nil
	var id [16]byte
	rand.Read(id[:])
	payload.SessionID = hex.EncodeToString(id[:])
	if payload.AvmOrigin == "" && payload.SpatialOrigin == "" && payload.BilibiliCookie == "" && payload.ExtSourceOrigin == "" && !reqCloud && !reqEmby {
		return nil, errors.New("请至少勾选一项同步内容（B 站、电脑连接、PC 3D 转换、外部媒体源、网盘或 Emby）")
	}
	encoded, err := json.Marshal(payload)
	if err != nil {
		return nil, err
	}
	if !FitsPairingPayloadLimit(encoded) {
		return nil, errors.New("本次同步数据包超过 64 KB 上限，请减少勾选条目或分批同步")
	}

	tokBytes := make([]byte, 24)
	if _, err := rand.Read(tokBytes); err != nil {
		return nil, err
	}
	code := hex.EncodeToString(tokBytes)

	ln, err := net.Listen("tcp", bindHost+":0")
	if err != nil {
		return nil, fmt.Errorf("启动临时配对服务失败: %w", err)
	}
	port := ln.Addr().(*net.TCPAddr).Port

	pairURL := fmt.Sprintf("http://%s:%d/pair", advertiseHost, port)
	deepLink := fmt.Sprintf("%s://config?url=%s&code=%s", config.PairingScheme, url.QueryEscape(pairURL), url.QueryEscape(code))

	cp := payload
	s := &PairingSession{
		SessionID: payload.SessionID,
		desktopID: payload.DesktopID,
		requested:      [3]bool{payload.AvmOrigin != "", payload.SpatialOrigin != "", payload.BilibiliCookie != ""},
		requestedExt:   payload.ExtSourceOrigin != "",
		requestedCloud: reqCloud,
		requestedEmby:  reqEmby,
		Port:      port,
		Code:      code,
		DeepLink:  deepLink,
		ExpiresAt: time.Now().Add(ttl),
		payload:   &cp,
		doneCh:    make(chan struct{}),
	}

	mux := http.NewServeMux()
	mux.HandleFunc("/pair", s.handlePair)
	mux.HandleFunc("/ack", s.handleAck)

	s.server = &http.Server{
		Handler:           mux,
		ReadHeaderTimeout: 5 * time.Second,
		ReadTimeout:       10 * time.Second,
		WriteTimeout:      10 * time.Second,
		IdleTimeout:       5 * time.Second,
	}

	go func() {
		_ = s.server.Serve(ln)
	}()
	go func() {
		timer := time.NewTimer(ttl)
		defer timer.Stop()
		select {
		case <-timer.C:
			s.finish(s.failure("unconfirmed"))
		case <-s.doneCh:
		}
		// Shutdown drains a POST already writing its receipt before closing.
		s.Close()
	}()
	return s, nil
}

func (s *PairingSession) checkToken(r *http.Request) bool {
	got := strings.TrimSpace(r.Header.Get("X-Pair-Token"))
	return subtle.ConstantTimeCompare([]byte(got), []byte(s.Code)) == 1
}

func (s *PairingSession) handlePair(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet && r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	if !s.checkToken(r) {
		http.Error(w, "invalid token", http.StatusForbidden)
		return
	}
	s.mu.Lock()
	if s.consumed || s.payload == nil || time.Now().After(s.ExpiresAt) {
		s.mu.Unlock()
		http.Error(w, "expired or already consumed", http.StatusGone)
		return
	}
	pkt := *s.payload
	// Single-use burn: zero out in-memory secrets immediately after reading.
	s.payload = nil
	s.consumed = true
	s.mu.Unlock()

	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.Header().Set("Cache-Control", "no-store")
	_ = json.NewEncoder(w).Encode(pkt)
}

func (s *PairingSession) handleAck(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	if !s.checkToken(r) {
		http.Error(w, "invalid token", http.StatusForbidden)
		return
	}
	s.mu.Lock()
	consumed := s.consumed
	s.mu.Unlock()
	if !consumed {
		http.Error(w, "not paired", http.StatusConflict)
		return
	}
	raw, err := io.ReadAll(http.MaxBytesReader(w, r.Body, 16<<10))
	ack := s.failure("invalid_ack")
	if err == nil {
		ack = s.validate(raw)
	}
	if !s.finish(ack) {
		http.Error(w, "expired or already acknowledged", http.StatusGone)
		return
	}
	if ack.Status == "invalid_ack" {
		http.Error(w, "invalid_ack", http.StatusBadRequest)
		return
	}
	w.Header().Set("Content-Type", "application/json")
	_, _ = w.Write([]byte(`{"ok":true}`))
}

func (s *PairingSession) failure(status string) AckResult {
	return AckResult{ProtocolVersion: config.ProtocolVersion, SessionID: s.SessionID, DesktopID: s.desktopID, Status: status}
}

func (s *PairingSession) validate(raw []byte) AckResult {
	var a AckResult
	bad := s.failure("invalid_ack")
	if json.Unmarshal(raw, &a) != nil || (a.SessionID != "" && a.SessionID != s.SessionID) ||
		(a.DesktopID != "" && a.DesktopID != s.desktopID) {
		return bad
	}
	if a.ProtocolVersion < config.ProtocolVersion {
		var fields map[string]json.RawMessage
		if a.ProtocolVersion < 0 || !a.OK || json.Unmarshal(raw, &fields) != nil || string(fields["ok"]) != "true" ||
			fields["results"] != nil || fields["status"] != nil || string(fields["protocol_version"]) == "null" {
			return bad
		}
		a.Status = "legacy"
		a.SessionID = s.SessionID
		return a
	}
	if a.ProtocolVersion != config.ProtocolVersion || a.SessionID != s.SessionID || a.DesktopID != s.desktopID {
		return bad
	}
	if a.Status == "rejected" || a.Status == "cancelled" {
		a.OK = false
		return a
	}
	if a.Status != "applied" && a.Status != "partial" {
		return bad
	}
	failed := false
	for i, r := range [...]ItemResult{a.Results.Avm, a.Results.Spatial, a.Results.Bilibili} {
		if r.Requested != s.requested[i] {
			return bad
		}
		failed = failed || r.Failed()
	}
	if s.requestedExt {
		if a.Results.ExternalSource == nil || !a.Results.ExternalSource.Requested {
			return bad
		}
		failed = failed || a.Results.ExternalSource.Failed()
	} else if a.Results.ExternalSource != nil && a.Results.ExternalSource.Requested {
		return bad
	}
	if s.requestedCloud {
		if a.Results.CloudDrive == nil || !a.Results.CloudDrive.Requested {
			a.Results.CloudDrive = &ItemResult{Requested: true, Message: "头显版本过旧，未返回网盘回执，请升级头显 APK"}
			failed = true
		} else {
			failed = failed || a.Results.CloudDrive.Failed()
		}
	} else if a.Results.CloudDrive != nil && a.Results.CloudDrive.Requested {
		return bad
	}
	if s.requestedEmby {
		if a.Results.Emby == nil || !a.Results.Emby.Requested {
			a.Results.Emby = &ItemResult{Requested: true, Message: "头显版本过旧，未返回 Emby 回执，请升级头显 APK"}
			failed = true
		} else {
			failed = failed || a.Results.Emby.Failed()
		}
	} else if a.Results.Emby != nil && a.Results.Emby.Requested {
		return bad
	}
	if failed {
		a.Status = "partial"
		a.OK = false
	} else if a.Status != "applied" || !a.OK {
		return bad
	}
	return a
}

// Exactly one of ack, timeout or cancellation wins. A consumed payload is
// not an acknowledgement. Drop the remaining credentials on every outcome.
func (s *PairingSession) finish(a AckResult) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.ack.Status != "" {
		return false
	}
	expired := !time.Now().Before(s.ExpiresAt)
	if expired {
		a = s.failure("unconfirmed")
	}
	if a.Status == "unconfirmed" && s.consumed && (s.requestedCloud || s.requestedEmby) &&
		!s.requested[0] && !s.requested[1] && !s.requested[2] && !s.requestedExt {
		a.Message = "头显已拉取配置但未返回回执，可能为旧版 APK 未识别网盘/Emby 同步，请升级头显 APK"
	}
	s.ack = a
	s.payload = nil
	close(s.doneCh)
	return !expired
}

func (s *PairingSession) Wait(ctx context.Context) (AckResult, error) {
	select {
	case <-s.doneCh:
	case <-ctx.Done():
		if ctx.Err() == context.DeadlineExceeded {
			s.finish(s.failure("unconfirmed"))
		} else {
			s.finish(s.failure("cancelled"))
		}
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.ack, nil
}

// Consumed reports whether Quest 3 has already fetched the single-use payload.
func (s *PairingSession) Consumed() bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.consumed
}

// Close destroys any remaining in-memory secrets and shuts down the listener.
func (s *PairingSession) Close() {
	s.finish(s.failure("cancelled"))
	s.mu.Lock()
	if s.closed {
		s.mu.Unlock()
		return
	}
	s.closed = true
	s.payload = nil
	srv := s.server
	s.mu.Unlock()
	if srv != nil {
		ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
		defer cancel()
		_ = srv.Shutdown(ctx)
	}
}

// PushViaADB establishes an adb reverse tunnel, wakes the headset, and waits for ack.
func (sess *PairingSession) PushViaADB(ctx context.Context, client *adb.Client, serial, packageID string, pico bool) (AckResult, error) {
	defer sess.Close()
	if client == nil {
		return sess.failure("unconfirmed"), errors.New("ADB 客户端未初始化")
	}
	devs, err := client.Devices(ctx, "")
	device := adb.SelectHeadset(devs, serial)
	if err != nil || serial == "" || device == nil || device.IsPico() != pico {
		return sess.failure("unconfirmed"), errors.New("请连接所选头显")
	}
	if _, _, ok := client.InstalledPackage(ctx, serial, packageID); !ok {
		return sess.failure("unconfirmed"), errors.New("请先在所选头显安装分发版 APK")
	}

	if err := client.Reverse(ctx, serial, sess.Port); err != nil {
		return sess.failure("unconfirmed"), fmt.Errorf("建立 ADB 反向隧道失败: %w", err)
	}
	defer func() {
		cleanCtx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
		defer cancel()
		_ = client.ReverseRemove(cleanCtx, serial, sess.Port)
	}()

	_ = client.WakeScreen(ctx, serial)
	if err := client.StartDeepLink(ctx, serial, packageID, sess.DeepLink); err != nil {
		return sess.failure("unconfirmed"), err
	}

	return sess.Wait(ctx)
}
