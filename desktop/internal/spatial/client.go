package spatial

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"strings"
	"time"
)

// HealthResponse mirrors GET /api/spatial/health.
type HealthResponse struct {
	AvmDBPath       string `json:"avm_db_path"`
	AvmLibraryID    string `json:"avm_library_id"`
	AvmLibraryMatch bool   `json:"avm_library_match"`
	Capabilities    struct {
		SubtitleModels      []string `json:"subtitle_models"`
		ActiveSubtitleModel string   `json:"active_subtitle_model"`
		BilingualTranslate  bool     `json:"bilingual_translate"`
		TranslatorReason    string   `json:"translator_reason"`
	} `json:"capabilities"`
	OK              bool   `json:"ok"`
	EngineState     string `json:"engine_state"`
	WorkerAlive     bool   `json:"worker_alive"`
	GPU             string `json:"gpu"`
	GPUProfile      string `json:"gpu_profile"`
	ConversionError string `json:"conversion_error"`
	Version         string `json:"version"`
	Pipeline        string `json:"pipeline"`
	LANPeerIP       string `json:"lan_peer_ip,omitempty"`
	LANPeerActive   bool   `json:"lan_peer_active,omitempty"`
	LANPeerSeen     bool   `json:"lan_peer_seen,omitempty"`
}

// Item mirrors SpatialItem in spatial-3d-server/spatial_3d_server/models.py.
type Item struct {
	ID                    string     `json:"id"`
	Title                 string     `json:"title"`
	Source                string     `json:"source"`
	Status                string     `json:"status"` // queued | buffering | ready_partial | ready_full | error
	Progress              float64    `json:"progress"`
	BufferedSeconds       float64    `json:"buffered_seconds"`
	DurationSeconds       float64    `json:"duration_seconds"`
	Seekable              bool       `json:"seekable"`
	StereoMode            string     `json:"stereo_mode"`
	Width                 int        `json:"width"`
	Height                int        `json:"height"`
	FPS                   float64    `json:"fps"`
	CoverURL              string     `json:"cover_url"`
	HLSURL                string     `json:"hls_url"`
	Error                 string     `json:"error"`
	CreatedAt             string     `json:"created_at"`
	Stage                 string     `json:"stage"` // queued | downloading | converting | ready | error
	DownloadProgress      float64    `json:"download_progress"`
	IngestMode            string     `json:"ingest_mode"`
	QualityPreset         string     `json:"quality_preset"`
	Creator               string     `json:"creator"`
	SourceURI             string     `json:"source_uri"`
	Focused               bool       `json:"focused"`
	Retained              bool       `json:"retained"`
	AutoConvergence       bool       `json:"auto_convergence"`
	LibraryID             string     `json:"library_id"`
	Mode                  JobMode    `json:"mode"`
	RenderProfile         string     `json:"render_profile"`
	OutputProfile         string     `json:"output_profile"`
	RequestedPreset       string     `json:"requested_preset"`
	EffectiveStereoMethod string     `json:"effective_stereo_method"`
	Metrics               JobMetrics `json:"metrics"`
}

type JobMode string

const (
	Auto     JobMode = "" // Omit mode to keep the service's long-video policy.
	Prewarm  JobMode = "prewarm"
	Full     JobMode = "full"
	Priority JobMode = "priority"
)

// CacheUsage mirrors CacheUsage from GET /api/spatial/items.
type CacheUsage struct {
	UsedBytes            int64  `json:"used_bytes"`
	LimitBytes           int64  `json:"limit_bytes"`
	ConfiguredLimitBytes *int64 `json:"configured_limit_bytes,omitempty"`
	DiskFreeBytes        *int64 `json:"disk_free_bytes,omitempty"`
	DiskConstrained      bool   `json:"disk_constrained,omitempty"`
}

// ItemsResponse mirrors GET /api/spatial/items.
type ItemsResponse struct {
	Items []Item     `json:"items"`
	Cache CacheUsage `json:"cache"`
}

// JobMetrics is part of the item snapshot. Null rates are treated as unknown.
type JobMetrics struct {
	RealtimeFactor float64 `json:"realtime_factor"`
	SourceFPS      float64 `json:"source_fps"`
	OutputFPS      float64 `json:"output_fps"`
	EncodeFPS      float64 `json:"encode_fps"`
	DiskBytes      int64   `json:"disk_bytes"`
	Stage          string  `json:"stage"`
	UpdatedAt      float64 `json:"updated_at"`
}

// AuthStatus summarizes GET /api/spatial/auth/status.
type AuthStatus struct {
	Bilibili struct {
		LoggedIn bool   `json:"logged_in"`
		Username string `json:"username"`
		Source   string `json:"source"`
	} `json:"bilibili"`
}

// Client communicates with a local or remote spatial-3d-server instance.
type Client struct {
	BaseURL string
	HTTP    *http.Client
}

// NewClient constructs a spatial-3d-server HTTP client.
func NewClient(baseURL string) *Client {
	return &Client{
		BaseURL: strings.TrimRight(baseURL, "/"),
		HTTP: &http.Client{
			Timeout:       6 * time.Second,
			CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
		},
	}
}

func (c *Client) Health(ctx context.Context) (HealthResponse, error) {
	var out HealthResponse
	err := c.doJSON(ctx, http.MethodGet, "/api/spatial/health", nil, &out)
	return out, err
}

func (c *Client) Items(ctx context.Context) (ItemsResponse, error) {
	var out ItemsResponse
	err := c.doJSON(ctx, http.MethodGet, "/api/spatial/items?output_profile=all", nil, &out)
	return out, err
}

func (c *Client) SetRetain(ctx context.Context, itemID string, retained bool) (Item, error) {
	var out Item
	body := map[string]any{"retained": retained}
	err := c.doJSON(ctx, http.MethodPost, "/api/spatial/items/"+url.PathEscape(itemID)+"/retain", body, &out)
	return out, err
}

func (c *Client) Focus(ctx context.Context, itemID string) (Item, error) {
	var out Item
	err := c.doJSON(ctx, http.MethodPost, "/api/spatial/items/"+url.PathEscape(itemID)+"/focus", map[string]any{}, &out)
	return out, err
}

func (c *Client) Cancel(ctx context.Context, itemID string) error {
	return c.doJSON(ctx, http.MethodPost, "/api/spatial/items/"+url.PathEscape(itemID)+"/cancel", map[string]any{}, nil)
}

func (c *Client) Delete(ctx context.Context, itemID string) error {
	return c.doJSON(ctx, http.MethodDelete, "/api/spatial/items/"+url.PathEscape(itemID), nil, nil)
}

type ClearResult struct {
	OK           bool     `json:"ok"`
	Removed      []string `json:"removed"`
	RemovedCount int      `json:"removed_count"`
	Failed       []string `json:"failed"`
	FreedBytes   int64    `json:"freed_bytes"`
}

func (c *Client) ClearUnretained(ctx context.Context) (ClearResult, error) {
	out := ClearResult{RemovedCount: -1, FreedBytes: -1}
	if err := c.doJSON(ctx, http.MethodPost, "/api/spatial/cache/clear-unretained?output_profile=all", map[string]any{}, &out); err != nil {
		return ClearResult{}, err
	}
	if out.Removed == nil || out.Failed == nil || out.RemovedCount != len(out.Removed) || out.FreedBytes < 0 {
		return ClearResult{}, fmt.Errorf("PC 3D 转换返回的清理明细不完整或数量不符")
	}
	if !out.OK && len(out.Failed) == 0 {
		return out, fmt.Errorf("PC 3D 转换未确认清理成功")
	}
	return out, nil
}

func (c *Client) SubmitLocalJob(ctx context.Context, filePath, title, qualityPreset, libraryID string, mode JobMode) (Item, error) {
	var out Item
	if mode != Auto && mode != Prewarm && mode != Full && mode != Priority {
		return out, fmt.Errorf("未知转换模式 %q", mode)
	}
	if qualityPreset == "" {
		qualityPreset = "fast"
	}
	body := map[string]any{
		"source":         "local",
		"uri":            filePath,
		"quality_preset": qualityPreset,
		"library_id":     libraryID,
	}
	if mode != Auto {
		body["mode"] = mode
	}
	if mode == Full || mode == Priority {
		body["render_profile"] = "offline"
	}
	if strings.TrimSpace(title) != "" {
		body["title"] = strings.TrimSpace(title)
	}
	err := c.doJSON(ctx, http.MethodPost, "/api/spatial/jobs", body, &out)
	return out, err
}

func (c *Client) AuthStatus(ctx context.Context) (AuthStatus, error) {
	var out AuthStatus
	err := c.doJSON(ctx, http.MethodGet, "/api/spatial/auth/status", nil, &out)
	return out, err
}

func (c *Client) ClearAuth(ctx context.Context) error {
	var out struct {
		OK bool `json:"ok"`
	}
	if err := c.doJSON(ctx, http.MethodPost, "/api/spatial/auth/clear", nil, &out); err != nil {
		return err
	}
	if !out.OK {
		return fmt.Errorf("PC 3D 转换服务未确认注销")
	}
	return nil
}

func (c *Client) SyncBilibiliCookies(ctx context.Context, netscapeTxt string) error {
	body := map[string]any{
		"source":        "bilibili",
		"cookies_txt":   netscapeTxt,
		"verify_online": true,
	}
	var status AuthStatus
	if err := c.doJSON(ctx, http.MethodPost, "/api/spatial/auth/cookies", body, &status); err != nil {
		return err
	}
	if !status.Bilibili.LoggedIn {
		return fmt.Errorf("PC 3D 转换服务未确认登录")
	}
	return nil
}

func (c *Client) doJSON(ctx context.Context, method, path string, reqBody any, dst any) error {
	var reader io.Reader
	if reqBody != nil {
		raw, err := json.Marshal(reqBody)
		if err != nil {
			return err
		}
		reader = bytes.NewReader(raw)
	}
	req, err := http.NewRequestWithContext(ctx, method, c.BaseURL+path, reader)
	if err != nil {
		return err
	}
	if reqBody != nil {
		req.Header.Set("Content-Type", "application/json")
	}
	resp, err := c.HTTP.Do(req)
	if err != nil {
		return err
	}
	defer resp.Body.Close()
	body, err := io.ReadAll(io.LimitReader(resp.Body, 4<<20))
	if err != nil {
		return err
	}
	if resp.StatusCode >= 300 {
		if strings.HasPrefix(path, "/api/spatial/auth/") {
			return fmt.Errorf("账号操作失败 (HTTP %d)", resp.StatusCode)
		}
		msg := strings.TrimSpace(string(body))
		if len(msg) > 200 {
			msg = msg[:200]
		}
		return fmt.Errorf("HTTP %d: %s", resp.StatusCode, msg)
	}
	if dst != nil && len(body) > 0 {
		return json.Unmarshal(body, dst)
	}
	return nil
}
