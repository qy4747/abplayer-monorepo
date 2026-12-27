package spatial

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync/atomic"
	"testing"
	"testing/synctest"

	"ab-player-desktop/internal/config"
)

func TestStagingIgnoresWorkstationPaths(t *testing.T) {
	root, other := t.TempDir(), t.TempDir()
	t.Setenv("ABPLAYER_DATA_DIR", root)
	t.Setenv("ABPLAYER_RUNTIME_HOME", other)
	for _, key := range []string{"AVM_DB_PATH", "SPATIAL_SUBTITLE_MODEL", "SPATIAL_NUNIF_DIR", "SPATIAL_CACHE_DIR", "SPATIAL_MODELS_DIR", "SPATIAL_AVM_DB", "NUNIF_HOME", "HF_HOME", "TORCH_HOME"} {
		t.Setenv(key, other)
	}
	if err := os.WriteFile(filepath.Join(other, "model.bin"), []byte("weights"), 0600); err != nil {
		t.Fatal(err)
	}
	paths := resolveStorage(config.Settings{DataRoot: root, StagingID: config.NewUUID()})
	if !paths.staging || !paths.cacheOverride || !paths.modelsOverride || subtitleModel(paths) != "" {
		t.Fatal("staging did not isolate storage")
	}
	for _, entry := range spatialEnv(paths) {
		if strings.Contains(entry, other) {
			t.Fatal("service inherited workstation path")
		}
	}
}

func TestIsolatedStorage(t *testing.T) {
	root := t.TempDir()
	t.Setenv("ABPLAYER_DATA_DIR", root)
	t.Setenv("SPATIAL_MODELS_DIR", "")
	t.Setenv("SPATIAL_NUNIF_DIR", "")
	t.Setenv("SPATIAL_CACHE_DIR", filepath.Join(root, "separate-cache"))
	paths := resolveStorage(config.Settings{})
	if paths.models != filepath.Join(root, "spatial", "models") || paths.nunif != filepath.Join(root, "spatial", "vendor", "nunif") {
		t.Fatal("unexpected model paths")
	}
	for name, content := range map[string]string{
		"sample": "ABC", "subtitles/en/clip.vtt": "12345678",
		"subtitles-alt/clip.m3u8": "ab", "nested/subtitles/clip.mp4": "cd",
	} {
		path := filepath.Join(root, "separate-cache", name)
		if err := os.MkdirAll(filepath.Dir(path), 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(path, []byte(content), 0600); err != nil {
			t.Fatal(err)
		}
	}
	m := NewManager(config.Settings{SpatialDir: t.TempDir(), SpatialPort: 18790}, nil, nil)
	t.Cleanup(m.Shutdown)
	if got := m.DiskCache(); got.VideoCacheBytes != 7 || got.SubtitleCacheBytes != 8 {
		t.Fatalf("cache accounting mismatch: %+v", got)
	}
}

func TestPicoStorageIgnoresOtherInstallations(t *testing.T) {
	old := config.DefaultOutputProfile
	t.Cleanup(func() { config.DefaultOutputProfile = old })
	config.DefaultOutputProfile = "pico_space_pro"
	root, foreign := t.TempDir(), t.TempDir()
	for _, key := range []string{"SPATIAL_CACHE_DIR", "SPATIAL_MODELS_DIR", "SPATIAL_NUNIF_DIR", "SPATIAL_SUBTITLE_MODEL"} {
		t.Setenv(key, foreign)
	}
	if err := os.WriteFile(filepath.Join(foreign, "model.bin"), []byte("weights"), 0600); err != nil {
		t.Fatal(err)
	}
	paths := resolveStorage(config.Settings{DataRoot: root})
	if paths.models != filepath.Join(root, "spatial", "models") || paths.cache != filepath.Join(root, "spatial", "cache") ||
		paths.nunif != filepath.Join(root, "spatial", "vendor", "nunif") || subtitleModel(paths) != "" {
		t.Fatal("stale shell overrides moved PICO storage")
	}
}

func TestManagedPathsFollowConfiguredRoot(t *testing.T) {
	t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
	settings := config.DefaultSettings()
	home, err := settings.PrepareRuntimeHome(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	settings.RuntimeHome = home
	if err := config.ActivateRuntime(settings); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = config.ActivateRuntime(config.Settings{}) })
	t.Setenv("SPATIAL_CACHE_DIR", "")
	t.Setenv("SPATIAL_MODELS_DIR", "")
	t.Setenv("SPATIAL_NUNIF_DIR", "")
	t.Setenv("SPATIAL_SUBTITLE_MODEL", "")
	cfg := config.Settings{DataRoot: t.TempDir(), SpatialDir: t.TempDir(), SpatialPort: 18790}
	data := filepath.Join(cfg.DataRoot, "spatial")
	for _, override := range []bool{false, true} {
		cache, models := filepath.Join(data, "cache"), filepath.Join(data, "models")
		if override {
			cache, models = t.TempDir(), t.TempDir()
			t.Setenv("SPATIAL_CACHE_DIR", cache)
			t.Setenv("SPATIAL_MODELS_DIR", models)
		}
		turbo := filepath.Join(models, "subtitles", "large-v3-turbo")
		if err := os.MkdirAll(turbo, 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(turbo, "model.bin"), []byte("weights"), 0600); err != nil {
			t.Fatal(err)
		}
		paths := resolveStorage(cfg)
		env := map[string]string{}
		for _, entry := range spatialEnv(paths) {
			key, value, _ := strings.Cut(entry, "=")
			env[key] = value
		}
		want := map[string]string{
			"ABPLAYER_RUNTIME_HOME": home,
			"ABPLAYER_DATA_DIR":     cfg.DataRoot, "SPATIAL_DATA_DIR": data,
			"SPATIAL_CACHE_DIR": cache, "SPATIAL_MODELS_DIR": models,
			"SPATIAL_NUNIF_DIR": filepath.Join(data, "vendor", "nunif"), "NUNIF_HOME": models,
			"TORCH_HOME": filepath.Join(models, "torch"), "HF_HOME": filepath.Join(models, "huggingface"),
		}
		for key, value := range want {
			if env[key] != value {
				t.Fatalf("%s = %q, want %q", key, env[key], value)
			}
		}
		m := NewManager(cfg, nil, nil)
		t.Cleanup(m.Shutdown)
		m.RefreshModels()
		if got := m.Models(); len(got) != 5 || !got[1].Installed || got[1].Path != turbo || subtitleModel(paths) != "large-v3-turbo" || m.DiskCache().ModelsTotalBytes != 7 {
			t.Fatalf("download, detection and accounting disagree: %+v", got)
		}
	}
}

func TestConfigureScansModelsOnlyWhenPathChanges(t *testing.T) {
	t.Setenv("SPATIAL_MODELS_DIR", "")
	cfg := config.Settings{DataRoot: t.TempDir(), SpatialDir: t.TempDir(), SpatialPort: 18790}
	newDir := t.TempDir()
	synctest.Test(t, func(t *testing.T) {
		m := NewManager(cfg, nil, nil)
		t.Cleanup(m.Shutdown)
		synctest.Wait()
		turbo := m.Models()[1]
		if err := os.MkdirAll(turbo.Path, 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(turbo.Path, "model.bin"), []byte("weights"), 0600); err != nil {
			t.Fatal(err)
		}
		cfg.SpatialPort++
		m.Configure(cfg)
		synctest.Wait()
		if m.Models()[1].Installed {
			t.Fatal("unrelated configuration change rescanned weights")
		}
		cfg.SpatialDir = newDir
		m.Configure(cfg)
		synctest.Wait()
		if !m.Models()[1].Installed {
			t.Fatal("service path change failed to refresh weights")
		}
	})
}

func TestPhotoBundlesDoNotEnableVideo(t *testing.T) {
	dir := t.TempDir()
	paths := storagePaths{models: t.TempDir(), nunif: t.TempDir()}
	hub := filepath.Join(paths.models, "iw3", "pretrained_models", "hub")
	write := func(path string, data []byte) {
		t.Helper()
		if err := os.MkdirAll(filepath.Dir(path), 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(path, data, 0600); err != nil {
			t.Fatal(err)
		}
	}
	write(filepath.Join(paths.nunif, "iw3", "__init__.py"), nil)
	for _, repo := range []string{"Depth-Anything_iw3", "Depth-Anything-3_iw3"} {
		write(filepath.Join(hub, "nagadomi_"+repo+"_main", "hubconf.py"), nil)
	}
	const v2, v3 = "depth_anything_v2_vits.pth", "da3mono-large.safetensors"
	pins := map[string]string{}
	for _, name := range []string{v2, v3, "iw3_depth_aa_20250530.pth", "iw3_mlbw_l2_d1_20250627.pth"} {
		pins[name] = fmt.Sprintf("%x", sha256.Sum256([]byte(name)))
		write(filepath.Join(hub, "checkpoints", name), []byte(name))
	}
	raw, _ := json.Marshal(pins)
	write(filepath.Join(dir, "checkpoints.json"), raw)
	got := verifiedWeights(dir, paths)
	if got[ModelPhotoV2] == 0 || got[ModelPhotoV3] == 0 || got[ModelCore3D] != 0 {
		t.Fatal("photo-only installation", got)
	}
	write(filepath.Join(hub, "checkpoints", v3), []byte("damaged"))
	write(filepath.Join(hub, "video-depth.txt"), []byte(v2))
	got = verifiedWeights(dir, paths)
	if got[ModelPhotoV2] == 0 || got[ModelPhotoV3] != 0 || got[ModelCore3D] == 0 {
		t.Fatal("low memory video bundle or damaged V3 detection", got)
	}
	// Profile-specific stereo verification: only mlbw is installed, so lite must not appear ready.
	if gotLite := verifiedWeightsForProfile(dir, paths, "lite"); gotLite[ModelPhotoV2] != 0 {
		t.Fatalf("lite profile falsely marked ready without row_flow weight: %+v", gotLite)
	}
	if gotBal := verifiedWeightsForProfile(dir, paths, "balanced"); gotBal[ModelPhotoV2] == 0 {
		t.Fatalf("balanced profile missing ready state with mlbw weight: %+v", gotBal)
	}
	const rowFlow = "iw3_row_flow_v3_sym_20250628.pth"
	pins[rowFlow] = fmt.Sprintf("%x", sha256.Sum256([]byte(rowFlow)))
	write(filepath.Join(hub, "checkpoints", rowFlow), []byte(rowFlow))
	raw, _ = json.Marshal(pins)
	write(filepath.Join(dir, "checkpoints.json"), raw)
	if gotLite := verifiedWeightsForProfile(dir, paths, "lite"); gotLite[ModelPhotoV2] == 0 {
		t.Fatalf("lite profile should be ready once row_flow weight is installed: %+v", gotLite)
	}
}

func TestZeroByteWeightsStorageAndDistilFallback(t *testing.T) {
	for _, key := range []string{"SPATIAL_MODELS_DIR", "SPATIAL_CACHE_DIR", "SPATIAL_NUNIF_DIR", "SPATIAL_SUBTITLE_MODEL"} {
		t.Setenv(key, "")
	}
	cfg := config.Settings{DataRoot: t.TempDir(), SpatialModelsDir: t.TempDir(), SpatialCacheDir: t.TempDir(), SpatialDir: t.TempDir(), SpatialPort: 18790}
	m := NewManager(cfg, nil, nil)
	t.Cleanup(m.Shutdown)
	models, cache, ml, cl := m.Storage()
	if ml || cl || models != cfg.SpatialModelsDir || cache != cfg.SpatialCacheDir {
		t.Fatal("incorrect storage")
	}
	write := func(name string, size int64) {
		t.Helper()
		if err := os.MkdirAll(filepath.Dir(name), 0700); err != nil {
			t.Fatal(err)
		}
		f, err := os.Create(name)
		if err != nil {
			t.Fatal(err)
		}
		defer f.Close()
		if err := f.Truncate(size); err != nil {
			t.Fatal(err)
		}
	}
	distil := filepath.Join(models, "subtitles", "distil-large-v3")
	turbo := filepath.Join(models, "subtitles", "large-v3-turbo")
	write(filepath.Join(turbo, "model.bin"), 0)
	write(filepath.Join(turbo, "auxiliary"), 1024)
	write(filepath.Join(distil, "model.bin"), 1)
	paths := resolveStorage(cfg)
	write(filepath.Join(paths.nunif, "iw3", "__init__.py"), 0)
	weights := filepath.Join(models, "iw3", "pretrained_models", "hub", "checkpoints")
	write(filepath.Join(weights, "video_depth_anything_vits.pth"), (10<<20)+1)
	write(filepath.Join(weights, "iw3_depth_aa_20250530.pth"), 1)
	stereo := filepath.Join(weights, "iw3_mlbw_l2_d1_20250627.pth")
	one := fmt.Sprintf("%x", sha256.Sum256([]byte{0}))
	pins, _ := json.Marshal(map[string]string{"video_depth_anything_vits.pth": fmt.Sprintf("%x", sha256.Sum256(make([]byte, (10<<20)+1))), "iw3_depth_aa_20250530.pth": one, filepath.Base(stereo): one})
	if err := os.WriteFile(filepath.Join(cfg.SpatialDir, "checkpoints.json"), pins, 0600); err != nil {
		t.Fatal(err)
	}
	write(stereo, 0)
	m.RefreshModels()
	first := m.Models()
	if first[0].Installed || first[1].Installed || !first[2].Installed || subtitleModel(resolveStorage(cfg)) != "distil-large-v3" {
		t.Fatalf("empty weight reached UI or no Distil fallback: %v", first)
	}
	if err := os.WriteFile(stereo, []byte{1}, 0600); err != nil {
		t.Fatal(err)
	}
	m.RefreshModels()
	if m.Models()[0].Installed {
		t.Fatal("wrong hash with expected size was accepted")
	}
	write(stereo, 1)
	write(filepath.Join(turbo, "model.bin"), 1)
	m.RefreshModels()
	if first[0].Installed || first[1].Installed || !m.Models()[0].Installed || !m.Models()[1].Installed || subtitleModel(resolveStorage(cfg)) != "large-v3-turbo" {
		t.Fatal("snapshot mutated or repaired files not detected")
	}
	t.Setenv("SPATIAL_SUBTITLE_MODEL", distil)
	if subtitleModel(resolveStorage(cfg)) != distil {
		t.Fatal("explicit model was ignored")
	}
	t.Setenv("SPATIAL_MODELS_DIR", t.TempDir())
	m.Configure(cfg)
	if path, _, locked, _ := m.Storage(); !locked || path == models {
		t.Fatal("environment override ignored")
	}
}

func TestSpatialClientCacheAndProgress(t *testing.T) {
	var retainedCalled, clearedCalled, focusedCalled atomic.Bool
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch {
		case r.Method == http.MethodGet && r.URL.Path == "/api/spatial/health":
			_ = json.NewEncoder(w).Encode(HealthResponse{OK: true, GPU: "Test GPU", Version: "0.1.0"})
		case r.Method == http.MethodGet && r.URL.Path == "/api/spatial/items":
			if r.URL.Query().Get("output_profile") != "all" {
				t.Error("desktop queue must display both platforms")
			}
			_, _ = w.Write([]byte(`{"items":[{"id":"id1","status":"buffering","metrics":{"realtime_factor":1.05,"source_fps":30,"output_fps":30,"encode_fps":31.5,"disk_bytes":1024,"stage":"rendering","updated_at":1765500000}}],"cache":{"used_bytes":1024,"limit_bytes":4096}}`))
		case r.Method == http.MethodPost && r.URL.Path == "/api/spatial/items/id1/retain":
			retainedCalled.Store(true)
			_ = json.NewEncoder(w).Encode(Item{ID: "id1", Retained: true})
		case r.Method == http.MethodPost && r.URL.Path == "/api/spatial/items/id1/focus":
			focusedCalled.Store(true)
			_ = json.NewEncoder(w).Encode(Item{ID: "id1", Focused: true})
		case r.Method == http.MethodPost && r.URL.Path == "/api/spatial/cache/clear-unretained":
			if r.URL.Query().Get("output_profile") != "all" {
				t.Error("clear scope must match the desktop queue")
			}
			clearedCalled.Store(true)
			_, _ = w.Write([]byte(`{"ok":true,"removed":["id1","id2"],"removed_count":2,"failed":[],"freed_bytes":5368709120,"removed_preview2d":["preview"]}`))
		default:
			http.NotFound(w, r)
		}
	}))
	defer srv.Close()

	cli := NewClient(srv.URL)
	ctx := context.Background()

	h, err := cli.Health(ctx)
	if err != nil || !h.OK || h.GPU != "Test GPU" {
		t.Fatalf("Health mismatch: %+v, %v", h, err)
	}
	res, err := cli.Items(ctx)
	if err != nil || len(res.Items) != 1 || res.Cache.UsedBytes != 1024 {
		t.Fatalf("Items mismatch: %+v, %v", res, err)
	}
	if m := res.Items[0].Metrics; m.EncodeFPS != 31.5 || m.DiskBytes != 1024 || m.RealtimeFactor != 1.05 || m.Stage != "rendering" || m.SourceFPS != 30 || m.OutputFPS != 30 || m.UpdatedAt != 1765500000 {
		t.Fatalf("Metrics mismatch: %+v", m)
	}
	if _, err := cli.SetRetain(ctx, "id1", true); err != nil || !retainedCalled.Load() {
		t.Fatalf("SetRetain failed: %v", err)
	}
	if _, err := cli.Focus(ctx, "id1"); err != nil || !focusedCalled.Load() {
		t.Fatalf("Focus failed: %v", err)
	}
	out, err := cli.ClearUnretained(ctx)
	if err != nil || !clearedCalled.Load() || !out.OK || out.RemovedCount != 2 || !slices.Equal(out.Removed, []string{"id1", "id2"}) || len(out.Failed) != 0 || out.FreedBytes != 5368709120 {
		t.Fatalf("ClearUnretained mismatch: %+v err=%v", out, err)
	}
}

func TestClearUnretainedRejectsInvalidAndPreservesPartial(t *testing.T) {
	for _, body := range []string{
		`{"ok":true,"cleared":2}`,
		`{"ok":true,"removed":1,"removed_count":1,"failed":[],"freed_bytes":500}`,
		`{"ok":true,"removed":["one"],"removed_count":2,"failed":[],"freed_bytes":500}`,
		`{"ok":true,"removed":[],"removed_count":0,"failed":[]}`,
		`{"ok":false,"removed":["one"],"removed_count":1,"failed":["two"],"freed_bytes":500}`,
	} {
		srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			_, _ = w.Write([]byte(body))
		}))
		out, err := NewClient(srv.URL).ClearUnretained(t.Context())
		srv.Close()
		if strings.Contains(body, "two") {
			if err != nil || out.OK || out.RemovedCount != 1 || !slices.Equal(out.Failed, []string{"two"}) || out.FreedBytes != 500 {
				t.Fatalf("lost partial cleanup details: %+v %v", out, err)
			}
		} else if err == nil {
			t.Fatalf("accepted invalid response: %s", body)
		}
	}
}

func TestSubmitLocalJobModes(t *testing.T) {
	for _, mode := range []JobMode{Auto, Prewarm, Full, Priority} {
		srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			var body map[string]any
			if r.Method != http.MethodPost || r.URL.Path != "/api/spatial/jobs" || json.NewDecoder(r.Body).Decode(&body) != nil {
				t.Errorf("unexpected request to %s", r.URL.Path)
				return
			}
			wantOffline := mode == Full || mode == Priority
			gotProfile := body["render_profile"]
			if body["library_id"] != "library" || body["source"] != "local" || body["quality_preset"] != "fast" || body["focus"] != nil || body["retained"] != nil ||
				body["output_profile"] != "pico_space_pro" || mode == Auto && body["mode"] != nil || mode != Auto && body["mode"] != string(mode) ||
				wantOffline && gotProfile != "offline" || !wantOffline && gotProfile != nil {
				t.Errorf("unexpected submit body: %+v", body)
			}
			_, _ = w.Write([]byte(`{"id":"clip","mode":"prewarm","render_profile":"offline","width":5120,"height":1440,"metrics":{"stage":"prewarmed_idle","encode_fps":null,"realtime_factor":null}}`))
		}))
		out, err := NewClient(srv.URL).SubmitLocalJob(t.Context(), "clip.mp4", "clip", "", "library", mode, "pico_space_pro")
		srv.Close()
		if err != nil || out.Metrics.Stage != "prewarmed_idle" || out.Metrics.EncodeFPS != 0 || out.Mode != Prewarm ||
			out.RenderProfile != "offline" || out.Width != 5120 || out.Height != 1440 {
			t.Fatalf("submit response: %+v, %v", out, err)
		}
	}
}

func TestModelDownloadProgressAdvancesPastInitialStage(t *testing.T) {
	cfg := config.Settings{DataRoot: t.TempDir(), SpatialDir: t.TempDir(), SpatialPort: 18790}
	m := NewManager(cfg, nil, nil)
	t.Cleanup(m.Shutdown)
	m.mu.Lock()
	m.modelState[ModelCore3D] = ModelInfo{ID: ModelCore3D, Downloading: true, Progress: 0.02}
	m.mu.Unlock()

	if hasActiveTransferProgress("Downloading video_depth_anything_vits.pth 0.0%") {
		t.Fatal("0.0% banner must not reset slow-download timer")
	}
	if !hasActiveTransferProgress("Downloading video_depth_anything_vits.pth 14.5% (18.2 MB/s)") {
		t.Fatal("active percentage + speed must count as transfer progress")
	}
	m.updateModelProgressFromLine(ModelCore3D, "Downloading and verifying nunif at 45abf5 ...")
	m.updateModelProgressFromLine(ModelCore3D, "Downloading video_depth_anything_vits.pth 0.0%")
	m.updateModelProgressFromLine(ModelCore3D, "Downloading video_depth_anything_vits.pth 25.0% (18.2 MB/s)")
	m.mu.Lock()
	got := m.modelState[ModelCore3D]
	m.mu.Unlock()
	if got.Progress <= 0.12 || got.Speed != "18.2 MB/s" || !strings.Contains(got.StatusText, "25%") {
		t.Fatalf("progress did not advance past 12%%: %+v", got)
	}
}

func TestDownloadModelRejectsAfterShutdown(t *testing.T) {
	cfg := config.Settings{DataRoot: t.TempDir(), SpatialDir: t.TempDir(), SpatialPort: 18790}
	m := NewManager(cfg, nil, nil)
	m.Shutdown()
	if err := m.DownloadModel(ModelCore3D); err == nil {
		t.Fatal("DownloadModel must fail after Shutdown")
	}
}
