package spatial

import (
	"bufio"
	"context"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"

	"ab-player-desktop/internal/adb"
	"ab-player-desktop/internal/bootstrap"
	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/service"
)

// ModelID identifies a downloadable cloud model bundle for spatial-3d-server.
type ModelID string

const (
	ModelCore3D        ModelID = "core-3d"
	ModelPhotoV2       ModelID = "photo-v2"
	ModelPhotoV3       ModelID = "photo-v3"
	ModelWhisperTurbo  ModelID = "whisper-large-v3-turbo"
	ModelWhisperDistil ModelID = "whisper-distil-large-v3"
)

func (id ModelID) PhotoVersion() string {
	switch id {
	case ModelPhotoV2:
		return "v2"
	case ModelPhotoV3:
		return "v3"
	}
	return ""
}

// ModelInfo describes on-disk readiness and active cloud download progress.
type ModelInfo struct {
	ID          ModelID
	Name        string
	Tag         string
	Description string
	Installed   bool
	SizeBytes   int64
	Path        string
	Downloading bool
	Progress    float64 // 0..1
	Speed       string
	StatusText  string
	Error       string
}

// DiskCacheSummary aggregates local cache directories for the configured library.
type DiskCacheSummary struct {
	VideoCacheBytes    int64
	SubtitleCacheBytes int64
	ModelsTotalBytes   int64
}

// Manager supervises the spatial-3d-server child process and cloud model downloads.
type Manager struct {
	mu            sync.Mutex
	dir           string
	port          int
	gpuProfile    string
	storage       storagePaths
	scanMu        sync.Mutex
	child         service.Child
	closing       bool
	logs          []string
	maxLogs       int
	modelTasks    map[ModelID]context.CancelFunc
	modelWG       sync.WaitGroup
	modelState    map[ModelID]ModelInfo
	modelSnapshot []ModelInfo
	runtime       *bootstrap.RuntimeManager
	onChange      func()
}

// NewManager creates a spatial-3d-server manager.
func NewManager(cfg config.Settings, rt *bootstrap.RuntimeManager, onChange func()) *Manager {
	if cfg.SpatialPort <= 0 {
		cfg.SpatialPort = config.SpatialPort()
	}
	m := &Manager{
		dir:        strings.TrimSpace(cfg.SpatialDir),
		port:       cfg.SpatialPort,
		gpuProfile: config.NormalizeGpuProfile(cfg.GpuProfile),
		storage:    resolveStorage(cfg),
		maxLogs:    200,
		modelTasks: map[ModelID]context.CancelFunc{},
		modelState: map[ModelID]ModelInfo{},
		runtime:    rt,
		onChange:   onChange,
	}
	go m.RefreshModels()
	return m
}

// Configure updates directory, port, and GPU profile settings.
func (m *Manager) Configure(cfg config.Settings) {
	dir := strings.TrimSpace(cfg.SpatialDir)
	paths := resolveStorage(cfg)
	profile := config.NormalizeGpuProfile(cfg.GpuProfile)
	m.mu.Lock()
	changed := m.dir != dir || m.storage != paths
	profileChanged := m.gpuProfile != profile
	if changed || m.port != cfg.SpatialPort {
		m.child.Observe(false)
	}
	if m.storage != paths && len(m.modelTasks) == 0 {
		clear(m.modelState)
		m.modelSnapshot = nil
	}
	m.dir, m.storage, m.gpuProfile = dir, paths, profile
	if cfg.SpatialPort > 0 {
		m.port = cfg.SpatialPort
	}
	m.mu.Unlock()
	if changed || profileChanged {
		go m.RefreshModels()
	}
}

func (m *Manager) Observe(online bool) {
	m.mu.Lock()
	defer m.mu.Unlock()
	m.child.Observe(online && !config.IsPicoTest())
}

func (m *Manager) Ownership() service.Ownership {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.child.Ownership()
}

func (m *Manager) ManagedRunning() bool { return m.Ownership() == service.Managed }

// Logs returns a snapshot of recent stdout/stderr lines.
func (m *Manager) Logs() []string {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.logs[:len(m.logs):len(m.logs)]
}

func (m *Manager) appendLog(line string) {
	line = strings.TrimSpace(line)
	if line == "" {
		return
	}
	m.mu.Lock()
	m.logs = append(m.logs, service.Redact(line))
	if len(m.logs) > m.maxLogs {
		m.logs = m.logs[len(m.logs)-m.maxLogs:]
	}
	cb := m.onChange
	m.mu.Unlock()
	if cb != nil {
		cb()
	}
}

// Downloads, disk accounting and the managed service must all use the same root.
type storagePaths struct {
	staging                          bool
	root, data, cache, models, nunif string
	cacheOverride, modelsOverride    bool
}

func storagePath(key, fallback string) string {
	if override := strings.TrimSpace(os.Getenv(key)); override != "" {
		if abs, err := filepath.Abs(override); err == nil {
			return abs
		}
	}
	return fallback
}

func resolveStorage(cfg config.Settings) storagePaths {
	root := cfg.DataRoot
	if root == "" {
		root = config.AppDataDir()
	}
	data := filepath.Join(root, "spatial")
	if cfg.Staging() {
		return storagePaths{
			root: root, data: data, models: filepath.Join(data, "models"), cache: filepath.Join(data, "cache"),
			nunif: filepath.Join(data, "vendor", "nunif"), staging: true, modelsOverride: true, cacheOverride: true,
		}
	}
	models, cache := cfg.SpatialModelsDir, cfg.SpatialCacheDir
	if !filepath.IsAbs(models) {
		models = filepath.Join(data, "models")
	}
	if !filepath.IsAbs(cache) {
		cache = filepath.Join(data, "cache")
	}
	if config.IsPicoTest() {
		// Keep explicit in-app choices, but ignore shell overrides that may
		// redirect the test version to a live cache or model directory.
		return storagePaths{root: root, data: data, cache: cache, models: models,
			nunif: filepath.Join(data, "vendor", "nunif")}
	}
	return storagePaths{
		root:           root,
		data:           data,
		cache:          storagePath("SPATIAL_CACHE_DIR", cache),
		models:         storagePath("SPATIAL_MODELS_DIR", models),
		cacheOverride:  strings.TrimSpace(os.Getenv("SPATIAL_CACHE_DIR")) != "",
		modelsOverride: strings.TrimSpace(os.Getenv("SPATIAL_MODELS_DIR")) != "",
		nunif:          storagePath("SPATIAL_NUNIF_DIR", filepath.Join(data, "vendor", "nunif")),
	}
}

// Storage reports the same effective paths used by downloads, accounting and
// the server. Don't redirect a running worker or an in-flight model transfer.
func (m *Manager) Storage() (models, cache string, modelsLocked, cacheLocked bool) {
	m.mu.Lock()
	defer m.mu.Unlock()
	busy := len(m.modelTasks) != 0 || m.child.Ownership() == service.Managed
	return m.storage.models, m.storage.cache, busy || m.storage.modelsOverride, busy || m.storage.cacheOverride
}

func spatialEnv(paths storagePaths, extra ...string) []string {
	base := []string{
		"ABPLAYER_DATA_DIR=" + paths.root,
		"SPATIAL_AVM_DB=" + filepath.Join(paths.root, "avm", "library.db"),
		"SPATIAL_DATA_DIR=" + paths.data,
		"SPATIAL_CACHE_DIR=" + paths.cache,
		"SPATIAL_MODELS_DIR=" + paths.models,
		"SPATIAL_NUNIF_DIR=" + paths.nunif,
		"NUNIF_HOME=" + paths.models,
		"TORCH_HOME=" + filepath.Join(paths.models, "torch"),
		"HF_HOME=" + filepath.Join(paths.models, "huggingface"),
	}
	if !paths.staging {
		base = append(base, "ABPLAYER_RUNTIME_HOME="+config.RuntimeHome())
	}
	if vendor := bootstrap.SpatialVendorDir(); fileExists(filepath.Join(vendor, ".abp_bundle_stamp")) {
		base = append(base, "ABPLAYER_VENDOR_DIR="+vendor)
	}
	return append(bootstrap.ServiceEnv(paths.staging, base...), extra...)
}

func installedModel(path string) bool {
	info, err := os.Stat(filepath.Join(path, "model.bin"))
	return err == nil && info.Mode().IsRegular() && info.Size() > 0
}

func subtitleModel(paths storagePaths) string {
	requested := ""
	if !paths.staging && !config.IsPicoTest() {
		requested = strings.TrimSpace(os.Getenv("SPATIAL_SUBTITLE_MODEL"))
	}
	if filepath.IsAbs(requested) && installedModel(requested) {
		return requested
	}
	for _, name := range []string{requested, "large-v3-turbo", "distil-large-v3"} {
		if name != "" && name != "." && name != ".." && filepath.Base(name) == name && installedModel(filepath.Join(paths.models, "subtitles", name)) {
			return name
		}
	}
	return ""
}

// Start binds to the library actually reported by the AVM process.
func (m *Manager) Start(cfg config.Settings, libraryID string) error {
	if cfg.Staging() && (!config.ValidUUID(cfg.StagingID) || cfg.StagingID != libraryID) {
		return errors.New("隔离片库身份不匹配")
	}
	if libraryID == "" || !filepath.IsAbs(cfg.AvmDbPath) {
		return errors.New("请先连接 AVM 片匣并核对其位置")
	}
	m.mu.Lock()
	if m.child.Ownership() == service.Managed {
		m.mu.Unlock()
		return nil
	}
	dir := m.dir
	port := m.port
	rt := m.runtime
	m.mu.Unlock()

	if err := service.CheckTestPort(cfg, port); err != nil {
		return err
	}
	if dir == "" {
		return errors.New("未配置 PC 3D 转换目录")
	}
	if rt == nil {
		return errors.New("PC 3D 转换运行环境尚未初始化")
	}
	py, err := rt.EnsureServiceVenv(context.Background(), dir, "spatial")
	if err != nil {
		return err
	}
	if _, err := bootstrap.InstallSpatialVendor(); err != nil {
		return err
	}

	cmd := exec.Command(py, "-m", "uvicorn", "spatial_3d_server.app:app",
		"--host", cfg.BindHost(), "--no-access-log", "--no-proxy-headers",
		"--port", strconv.Itoa(port),
	)
	cmd.Dir = dir
	paths := resolveStorage(cfg)
	prewarm := "0"
	if verifiedWeightsForProfile(dir, paths, cfg.GpuProfile)[ModelCore3D] > 0 {
		prewarm = "1"
	}
	cmd.Env = spatialEnv(paths,
		"AVM_DATA_DIR="+filepath.Join(cfg.DataRoot, "avm"),
		"SPATIAL_AVM_DB="+cfg.AvmDbPath,
		"SPATIAL_AVM_LIBRARY_ID="+libraryID,
		"SPATIAL_SUBTITLE_MODEL="+subtitleModel(paths),
		"SPATIAL_HOST="+cfg.BindHost(),
		"SPATIAL_PREWARM_GPU="+prewarm,
		"SPATIAL_GPU_PROFILE="+config.NormalizeGpuProfile(cfg.GpuProfile),
		fmt.Sprintf("SPATIAL_PORT=%d", port),
	)
	if !paths.staging {
		cmd.Env = rt.ModelEnv(cmd.Env)
	}
	adb.HideWindow(cmd)

	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return err
	}
	cmd.Stderr = cmd.Stdout
	m.mu.Lock()
	if m.closing || m.dir != dir || m.port != port || m.storage != paths {
		m.mu.Unlock()
		stdout.Close()
		return errors.New("服务配置已变更或桌面已关闭")
	}
	if err = service.CheckTestPort(cfg, port); err == nil {
		err = m.child.Start(cmd)
	}
	m.mu.Unlock()
	if err != nil {
		stdout.Close()
		return err
	}
	m.appendLog(fmt.Sprintf("[desktop] 已启动 spatial-3d-server (:%d, pid=%d)", port, cmd.Process.Pid))

	go func() {
		sc := bufio.NewScanner(stdout)
		sc.Buffer(make([]byte, 0, 64*1024), 512*1024)
		for sc.Scan() {
			m.appendLog(sc.Text())
		}
		err := cmd.Wait()
		m.mu.Lock()
		m.child.Exited(cmd.Process)
		cb := m.onChange
		m.mu.Unlock()
		if err != nil {
			m.appendLog("[desktop] spatial-3d-server 已退出: " + err.Error())
		} else {
			m.appendLog("[desktop] spatial-3d-server 已停止")
		}
		if cb != nil {
			cb()
		}
	}()
	return nil
}

// Stop never resolves a PID by port.
func (m *Manager) Stop() error {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.child.Stop()
}

// Shutdown cancels all model downloads and stops any managed server process.
func (m *Manager) Shutdown() {
	m.mu.Lock()
	m.closing = true
	for id, cancel := range m.modelTasks {
		cancel()
		delete(m.modelTasks, id)
	}
	m.mu.Unlock()
	m.modelWG.Wait()
	_ = m.Stop()
}

// Models returns the ordered snapshot of tracked cloud models.
func (m *Manager) Models() []ModelInfo {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.modelSnapshot
}

func (m *Manager) publishModelsLocked() {
	out := make([]ModelInfo, 0, len(m.modelState))
	for _, id := range [...]ModelID{ModelCore3D, ModelWhisperTurbo, ModelWhisperDistil, ModelPhotoV2, ModelPhotoV3} {
		if info, ok := m.modelState[id]; ok {
			out = append(out, info)
		}
	}
	m.modelSnapshot = out
}

// DiskCache computes local video cache, subtitle cache, and downloaded model disk footprint.
func (m *Manager) DiskCache() DiskCacheSummary {
	m.mu.Lock()
	dir, paths := m.dir, m.storage
	m.mu.Unlock()
	if dir == "" {
		return DiskCacheSummary{}
	}
	var summary DiskCacheSummary
	subPrefix := filepath.Join(paths.cache, "subtitles") + string(os.PathSeparator)
	_ = filepath.WalkDir(paths.cache, func(path string, d fs.DirEntry, err error) error {
		if err != nil || d.IsDir() {
			return nil
		}
		if info, err := d.Info(); err == nil {
			if len(path) > len(subPrefix) && strings.EqualFold(path[:len(subPrefix)], subPrefix) {
				summary.SubtitleCacheBytes += info.Size()
			} else {
				summary.VideoCacheBytes += info.Size()
			}
		}
		return nil
	})
	summary.ModelsTotalBytes = dirSize(paths.models) + dirSize(filepath.Join(paths.nunif, "tmp"))
	return summary
}

// Scan each checkpoint once. The AA and stereo weights are shared, but
// installing a photo estimator must not mark an uninstalled video bundle ready.
func verifiedWeights(serviceDir string, paths storagePaths) map[ModelID]int64 {
	return verifiedWeightsForProfile(serviceDir, paths, "auto")
}

func verifiedWeightsForProfile(serviceDir string, paths storagePaths, gpuProfile string) map[ModelID]int64 {
	if serviceDir == "" || !fileExists(filepath.Join(paths.nunif, "iw3", "__init__.py")) {
		return nil
	}
	var pins map[string]string
	data, err := os.ReadFile(filepath.Join(serviceDir, "checkpoints.json"))
	if err != nil || json.Unmarshal(data, &pins) != nil {
		return nil
	}
	hub := filepath.Join(paths.models, "iw3", "pretrained_models", "hub")
	dir := filepath.Join(hub, "checkpoints")
	files, err := os.ReadDir(dir)
	if err != nil {
		return nil
	}
	// Only the lowest VRAM video profile can share the photo V2 checkpoint.
	videoDepth, _ := os.ReadFile(filepath.Join(hub, "video-depth.txt"))
	sizes := make(map[ModelID]int64)
	var aa, mlbw, rowFlow int64
	for _, f := range files {
		name := f.Name()
		if pins[name] == "" {
			continue
		}
		st, err := f.Info()
		if err != nil || !st.Mode().IsRegular() || st.Size() == 0 {
			continue
		}
		stream, err := os.Open(filepath.Join(dir, name))
		if err != nil {
			continue
		}
		hash := sha256.New()
		_, err = io.Copy(hash, stream)
		stream.Close()
		if err != nil || fmt.Sprintf("%x", hash.Sum(nil)) != pins[name] {
			continue
		}
		switch name {
		case "depth_anything_v2_vits.pth":
			if fileExists(filepath.Join(hub, "nagadomi_Depth-Anything_iw3_main", "hubconf.py")) {
				sizes[ModelPhotoV2] = st.Size()
			}
		case "da3mono-large.safetensors":
			if fileExists(filepath.Join(hub, "nagadomi_Depth-Anything-3_iw3_main", "hubconf.py")) {
				sizes[ModelPhotoV3] = st.Size()
			}
		}
		switch {
		case strings.HasPrefix(name, "video_depth_anything_vit"),
			strings.HasPrefix(name, "depth_anything_v2_vit") && string(videoDepth) == name:
			sizes[ModelCore3D] += st.Size()
		case strings.HasPrefix(name, "iw3_depth_aa_"):
			aa += st.Size()
		case strings.HasPrefix(name, "iw3_mlbw_"):
			mlbw += st.Size()
		case strings.HasPrefix(name, "iw3_row_flow_"):
			rowFlow += st.Size()
		}
	}
	stereo := mlbw + rowFlow
	switch config.NormalizeGpuProfile(gpuProfile) {
	case "lite":
		if rowFlow == 0 {
			return nil
		}
	case "ultra", "balanced":
		if mlbw == 0 {
			return nil
		}
	default:
		if stereo == 0 {
			return nil
		}
	}
	if aa == 0 {
		return nil
	}
	if sizes[ModelCore3D] > 0 {
		sizes[ModelCore3D] += aa + stereo
	}
	return sizes
}

// RefreshModels scans disk locations for installed VDA/MLBW and Whisper model weights.
func (m *Manager) RefreshModels() {
	m.scanMu.Lock()
	defer m.scanMu.Unlock()
	m.mu.Lock()
	dir, paths, gpuProfile := m.dir, m.storage, m.gpuProfile
	m.mu.Unlock()

	corePath := paths.nunif
	weights := verifiedWeightsForProfile(dir, paths, gpuProfile)
	checkpoints := filepath.Join(paths.models, "iw3", "pretrained_models", "hub", "checkpoints")

	turboDir := filepath.Join(paths.models, "subtitles", "large-v3-turbo")
	turboSize := dirSize(turboDir)
	turboInstalled := dir != "" && installedModel(turboDir)

	distilDir := filepath.Join(paths.models, "subtitles", "distil-large-v3")
	distilSize := dirSize(distilDir)
	distilInstalled := dir != "" && installedModel(distilDir)

	defs := []ModelInfo{
		{
			ID:          ModelCore3D,
			Name:        "VDA + MLBW",
			Tag:         "视频模型",
			Description: "Video-Depth-Anything + 多层立体合成权重",
			Installed:   weights[ModelCore3D] > 0,
			SizeBytes:   weights[ModelCore3D],
			Path:        corePath,
		},
		{
			ID:          ModelPhotoV2,
			Name:        "Depth Anything V2 Small",
			Tag:         "标准 V2 · 轻量",
			Description: "约 99 MB · 体积小下载快，适合磁盘紧张或快速翻图",
			Installed:   weights[ModelPhotoV2] > 0,
			SizeBytes:   weights[ModelPhotoV2],
			Path:        filepath.Join(checkpoints, "depth_anything_v2_vits.pth"),
		},
		{
			ID:          ModelPhotoV3,
			Name:        "DA3Mono-Large",
			Tag:         "精细 V3 · 推荐",
			Description: "约 1.34 GB · 立体细节更精细，普通显卡单张亦可运行（按需下载）",
			Installed:   weights[ModelPhotoV3] > 0,
			SizeBytes:   weights[ModelPhotoV3],
			Path:        filepath.Join(checkpoints, "da3mono-large.safetensors"),
		},
		{
			ID:          ModelWhisperTurbo,
			Name:        "Whisper large-v3-turbo",
			Tag:         "多语字幕",
			Description: "电脑端多语字幕转写（推荐）",
			Installed:   turboInstalled,
			SizeBytes:   turboSize,
			Path:        turboDir,
		},
		{
			ID:          ModelWhisperDistil,
			Name:        "Whisper distil-large-v3",
			Tag:         "轻量英语",
			Description: "更低显存占用的英语快速转写权重",
			Installed:   distilInstalled,
			SizeBytes:   distilSize,
			Path:        distilDir,
		},
	}

	m.mu.Lock()
	if m.closing || m.dir != dir || m.storage != paths {
		m.mu.Unlock()
		return
	}
	changed := false
	for _, d := range defs {
		if old := m.modelState[d.ID]; old.Downloading || old.Error != "" && !d.Installed && old.Path == d.Path {
			d.Downloading = old.Downloading
			d.Progress = old.Progress
			d.Speed = old.Speed
			d.StatusText = old.StatusText
			d.Error = old.Error
		} else if d.Installed {
			d.Progress = 1
			d.StatusText = "已就绪"
		} else {
			d.StatusText = "未下载"
		}
		if m.modelState[d.ID] != d {
			m.modelState[d.ID] = d
			changed = true
		}
	}
	if changed {
		m.publishModelsLocked()
	}
	m.mu.Unlock()
	if changed && m.onChange != nil {
		m.onChange()
	}
}

var (
	rePct   = regexp.MustCompile(`(\d{1,3}(?:\.\d+)?)%`)
	reSpeed = regexp.MustCompile(`(\d+(?:\.\d+)?\s*[KMGkmg]?[iI]?B/s)`)
)

// DownloadModel triggers a real cloud download for the requested model bundle.
func (m *Manager) DownloadModel(id ModelID) error {
	m.mu.Lock()
	if m.closing {
		m.mu.Unlock()
		return errors.New("桌面端正在退出，无法开始下载")
	}
	if _, busy := m.modelTasks[id]; busy {
		m.mu.Unlock()
		return nil
	}
	if id == ModelCore3D || id.PhotoVersion() != "" {
		for active := range m.modelTasks {
			if active == ModelCore3D || active.PhotoVersion() != "" {
				m.mu.Unlock()
				return errors.New("正在准备共享立体组件，请等待当前 3D 模型下载完成")
			}
		}
	}
	dir, paths, gpuProfile := m.dir, m.storage, m.gpuProfile
	if dir == "" {
		m.mu.Unlock()
		return errors.New("未配置 spatial-3d-server 目录")
	}

	ctx, cancel := context.WithCancel(context.Background())
	m.modelTasks[id] = cancel
	st := m.modelState[id]
	st.Downloading = true
	st.Progress = 0.02
	st.Speed = ""
	st.Error = ""
	st.StatusText = "连接云端…"
	m.modelState[id] = st
	m.publishModelsLocked()
	cb := m.onChange
	m.modelWG.Add(1)
	m.mu.Unlock()
	if cb != nil {
		cb()
	}

	go func() {
		defer m.modelWG.Done()
		defer func() {
			m.mu.Lock()
			delete(m.modelTasks, id)
			m.mu.Unlock()
			m.RefreshModels()
			// The final scan may publish identical metadata; storage pickers
			// must still unlock when the last transfer exits.
			if cb != nil {
				cb()
			}
		}()

		var cmd *exec.Cmd
		switch id {
		case ModelCore3D, ModelPhotoV2, ModelPhotoV3:
			if m.runtime == nil {
				m.failModel(id, "PC 3D 转换运行环境尚未初始化")
				return
			}
			py, err := m.runtime.EnsureServiceVenv(ctx, dir, "spatial")
			if err != nil {
				if ctx.Err() != nil {
					m.failModel(id, "已取消下载")
				} else {
					m.failModel(id, err.Error())
				}
				return
			}
			if _, err := bootstrap.InstallSpatialVendor(); err != nil {
				m.failModel(id, err.Error())
				return
			}
			if m.runtime != nil {
				m.runtime.AutoProbeMirror(ctx)
			}
			args := []string{filepath.Join("scripts", "bootstrap_nunif.py")}
			if version := id.PhotoVersion(); version != "" {
				args = append(args, "--photo", version)
			}
			cmd = exec.Command(py, args...)
		case ModelWhisperTurbo, ModelWhisperDistil:
			var py string
			if m.runtime != nil {
				var err error
				py, err = m.runtime.EnsurePackages(ctx, "字幕引擎", dir, "subtitles",
					[]string{"faster_whisper"},
					[]string{"faster-whisper>=1.2,<2", "ctranslate2>=4.6.3,<5"},
				)
				if err != nil {
					if ctx.Err() != nil {
						m.failModel(id, "已取消下载")
					} else {
						m.failModel(id, err.Error())
					}
					return
				}
			} else {
				py = bootstrap.VenvPython("subtitles")
				if py == "" {
					py = bootstrap.VenvPython("spatial")
				}
			}
			if py == "" {
				m.failModel(id, "未找到可用的字幕运行环境")
				return
			}
			if m.runtime != nil {
				m.runtime.AutoProbeMirror(ctx)
			}
			modelName := "large-v3-turbo"
			if id == ModelWhisperDistil {
				modelName = "distil-large-v3"
			}
			outDir := filepath.Join(paths.models, "subtitles", modelName)
			script := fmt.Sprintf(
				`import sys; from faster_whisper.utils import download_model; print("DOWNLOAD_START %s", flush=True); p = download_model(%q, output_dir=%q); print("DOWNLOAD_DONE " + str(p), flush=True)`,
				modelName, modelName, outDir,
			)
			cmd = exec.Command(py, "-c", script)
		default:
			m.failModel(id, "未知模型标识")
			return
		}

		cmd.Dir = dir
		cmd.Env = spatialEnv(paths,
			"HF_HUB_ENABLE_HF_TRANSFER=0",
			"SPATIAL_GPU_PROFILE="+config.NormalizeGpuProfile(gpuProfile),
		)
		if !paths.staging {
			cmd.Env = m.runtime.ModelEnv(cmd.Env)
		}
		adb.HideWindow(cmd)

		pipe, err := cmd.StdoutPipe()
		if err != nil {
			m.failModel(id, err.Error())
			return
		}
		cmd.Stderr = cmd.Stdout

		// Start inside a Job Object so canceling or closing the desktop kills
		// the venv Python launcher, real Python child, and curl.exe together.
		var procMu sync.Mutex
		var proc service.Child
		procMu.Lock()
		if ctx.Err() != nil {
			procMu.Unlock()
			pipe.Close()
			m.failModel(id, "已取消下载")
			return
		}
		err = proc.Start(cmd)
		procMu.Unlock()
		if err != nil {
			pipe.Close()
			m.failModel(id, err.Error())
			return
		}
		watchDone := make(chan struct{})
		go func() {
			select {
			case <-ctx.Done():
				procMu.Lock()
				_ = proc.Stop()
				procMu.Unlock()
			case <-watchDone:
			}
		}()

		transfer := m.runtime.BeginDownload("model:" + string(id))
		sc := bufio.NewScanner(pipe)
		sc.Split(scanLinesOrCR)
		var lastErrLine string
		for sc.Scan() {
			line := strings.TrimSpace(sc.Text())
			if line == "" {
				continue
			}
			m.appendLog("[model:" + string(id) + "] " + line)
			lastErrLine = service.Redact(line)
			if hasActiveTransferProgress(line) {
				transfer.Progress(0)
			}
			m.updateModelProgressFromLine(id, line)
		}
		waitErr := cmd.Wait()
		close(watchDone)
		procMu.Lock()
		proc.Exited(cmd.Process)
		procMu.Unlock()
		if waitErr != nil {
			if ctx.Err() != nil {
				transfer.Finish(ctx.Err())
				m.failModel(id, "已取消下载")
			} else {
				msg := waitErr.Error()
				if lastErrLine != "" {
					msg = lastErrLine
				}
				transfer.Finish(errors.New(msg))
				m.failModel(id, msg)
			}
			return
		}

		transfer.Finish(nil)
		verified := false
		switch id {
		case ModelCore3D, ModelPhotoV2, ModelPhotoV3:
			verified = verifiedWeightsForProfile(dir, paths, gpuProfile)[id] > 0
		case ModelWhisperTurbo:
			verified = installedModel(filepath.Join(paths.models, "subtitles", "large-v3-turbo"))
		case ModelWhisperDistil:
			verified = installedModel(filepath.Join(paths.models, "subtitles", "distil-large-v3"))
		}
		if !verified {
			m.failModel(id, "模型文件缺失、为空或下载不完整，请重新下载")
			return
		}
		m.mu.Lock()
		info := m.modelState[id]
		info.Downloading = false
		info.Installed = true
		info.Progress = 1
		info.Speed = ""
		info.Error = ""
		info.StatusText = "下载完成"
		m.modelState[id] = info
		m.publishModelsLocked()
		m.mu.Unlock()
	}()
	return nil
}

// CancelModelDownload aborts an active model download task.
func (m *Manager) CancelModelDownload(id ModelID) {
	m.mu.Lock()
	cancel, ok := m.modelTasks[id]
	m.mu.Unlock()
	if ok && cancel != nil {
		cancel()
	}
}

func (m *Manager) failModel(id ModelID, msg string) {
	m.mu.Lock()
	info := m.modelState[id]
	info.Downloading = false
	info.Speed = ""
	info.Error = msg
	info.StatusText = "失败"
	m.modelState[id] = info
	m.publishModelsLocked()
	cb := m.onChange
	m.mu.Unlock()
	if cb != nil {
		cb()
	}
}

func hasActiveTransferProgress(line string) bool {
	if reSpeed.MatchString(line) || strings.Contains(line, "DOWNLOAD_START") {
		return true
	}
	if pm := rePct.FindStringSubmatch(line); len(pm) == 2 {
		if v, err := strconv.ParseFloat(pm[1], 64); err == nil && v > 0 {
			return true
		}
	}
	return false
}

func (m *Manager) updateModelProgressFromLine(id ModelID, line string) {
	m.mu.Lock()
	info := m.modelState[id]
	changed := false
	low := strings.ToLower(line)
	if pm := rePct.FindStringSubmatch(line); len(pm) == 2 {
		if v, err := strconv.ParseFloat(pm[1], 64); err == nil {
			p := v / 100.0
			if p > 1 {
				p = 1
			}
			if v == 0 && strings.Contains(low, "downloading") {
				info.Progress = max(info.Progress, 0.12)
				info.StatusText = "拉取权重…"
				changed = true
			} else if id == ModelCore3D && strings.Contains(low, "downloading") {
				scaled := 0.12 + 0.86*p
				if scaled > 0.98 {
					scaled = 0.98
				}
				info.Progress = scaled
				info.StatusText = fmt.Sprintf("下载 %.0f%%", v)
				changed = true
			} else if p >= info.Progress || p == 0 {
				info.Progress = p
				info.StatusText = fmt.Sprintf("下载 %.0f%%", v)
				changed = true
			}
		}
	} else if strings.Contains(line, "DOWNLOAD_START photo") {
		info.Progress = 0
		info.StatusText = "正在下载并校验图片模型…"
		changed = true
	} else if strings.Contains(low, "verifying nunif") {
		info.Progress = max(info.Progress, 0.12)
		info.StatusText = "下载并校验 nunif 源码…"
		changed = true
	} else if strings.Contains(low, "downloading") {
		info.Progress = max(info.Progress, 0.20)
		info.StatusText = "拉取权重…"
		changed = true
	} else if strings.Contains(line, "Bootstrap complete") || strings.Contains(line, "DOWNLOAD_DONE") {
		info.Progress = 1.0
		info.StatusText = "校验完成"
		changed = true
	}
	if sm := reSpeed.FindStringSubmatch(line); len(sm) == 2 {
		info.Speed = sm[1]
		changed = true
	}
	if changed {
		m.modelState[id] = info
		m.publishModelsLocked()
	}
	cb := m.onChange
	m.mu.Unlock()
	if changed && cb != nil {
		cb()
	}
}

func fileExists(p string) bool {
	info, err := os.Stat(p)
	return err == nil && !info.IsDir()
}

func dirSize(root string) int64 {
	var total int64
	_ = filepath.WalkDir(root, func(_ string, d fs.DirEntry, err error) error {
		if err != nil || d.IsDir() {
			return nil
		}
		if info, err := d.Info(); err == nil {
			total += info.Size()
		}
		return nil
	})
	return total
}

func scanLinesOrCR(data []byte, atEOF bool) (advance int, token []byte, err error) {
	if atEOF && len(data) == 0 {
		return 0, nil, nil
	}
	for i, b := range data {
		if b == '\n' || b == '\r' {
			return i + 1, data[:i], nil
		}
	}
	if atEOF {
		return len(data), data, nil
	}
	return 0, nil, nil
}
