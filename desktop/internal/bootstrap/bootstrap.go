package bootstrap

import (
	"archive/zip"
	"bufio"
	"bytes"
	"context"
	"crypto/sha256"
	_ "embed"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"ab-player-desktop/internal/adb"
	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/embedded"
	"ab-player-desktop/internal/service"
)

const (
	stampFileName    = ".abp_runtime_stamp"
	managedPythonVer = "3.11"
)

// Progress reports silent runtime provisioning status to the UI.
type Progress struct {
	Active   bool
	Service  string // "runtime" | "spatial" | "avm" | "subtitles"
	Stage    string
	Fraction float64 // 0..1
	Error    string
}

// RuntimeManager automatically provisions a self-contained portable uv + Python 3.11 + venv
// runtime so end users never need to install Python or run pip manually.
type RuntimeManager struct {
	mu                 sync.Mutex
	probeMu            sync.Mutex
	status             Progress
	onChange           func()
	services           map[string]Progress
	mirror             bool
	mirrorManual       bool
	autoProbed         bool
	wheelHost          string
	indexHost          string
	wheelURL, indexURL string
	probeURL           func(ctx context.Context, rawURL string, direct bool) (time.Duration, bool)
	onAutoMirror       func(on bool, wheelHost, indexHost, summary string)
	mirrorChanged      chan struct{}
	ytdlpBusy          bool
	runCmd             func(ctx context.Context, cmd *exec.Cmd, onLine func(string)) (string, error)
	transfers          map[string]*Transfer
}

func NewRuntimeManager(onChange func()) *RuntimeManager {
	return &RuntimeManager{
		onChange:      onChange,
		services:      map[string]Progress{},
		mirrorChanged: make(chan struct{}),
		transfers:     make(map[string]*Transfer),
	}
}

func (r *RuntimeManager) Status() Progress {
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.status
}

// ServiceStatus keeps the two readiness checks independent of the global
// download indicator. An unchecked environment has a zero Progress value.
func (r *RuntimeManager) ServiceStatus(name string) Progress {
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.services[name]
}

func (r *RuntimeManager) setStatus(p Progress) {
	r.mu.Lock()
	r.status = p
	cb := r.onChange
	r.mu.Unlock()
	if cb != nil {
		cb()
	}
}

// setRuntimeSubstage updates the global progress text while preserving the
// active caller's Service ownership so defer cleanup never gets stranded.
func (r *RuntimeManager) setRuntimeSubstage(stage string, fraction float64) {
	r.mu.Lock()
	if !r.status.Active {
		r.status = Progress{Active: true, Service: "runtime", Stage: stage, Fraction: fraction}
	} else {
		r.status.Stage = stage
		if fraction > r.status.Fraction {
			r.status.Fraction = fraction
		}
	}
	cb := r.onChange
	r.mu.Unlock()
	if cb != nil {
		cb()
	}
}

// RuntimeRoot keeps the portable Python toolchain outside the source trees.
func RuntimeRoot() string {
	return config.RuntimeDir()
}

func mediaDir() string {
	return filepath.Join(RuntimeRoot(), "ffmpeg")
}

func MediaTool(name string) string {
	if len(embedded.FFmpegZip) == 0 {
		return name
	}
	return filepath.Join(mediaDir(), name+".exe")
}

func InstallMediaTools() error {
	if len(embedded.FFmpegZip) == 0 {
		return nil
	}
	if _, err := embedded.ExtractFFmpeg(mediaDir()); err != nil {
		return err
	}
	for _, name := range []string{"ffmpeg", "ffprobe"} {
		if !fileExists(MediaTool(name)) {
			return fmt.Errorf("缺少 %s", MediaTool(name))
		}
	}
	return nil
}

// ManagedUVPath returns the path to the portable uv.exe inside RuntimeRoot.
func ManagedUVPath() string {
	return filepath.Join(RuntimeRoot(), "uv", "uv.exe")
}

// BundledPythonDir holds the embedded standalone Python 3.11 runtime.
func BundledPythonDir() string {
	return filepath.Join(RuntimeRoot(), "bundled-python")
}

// AvmWheelsDir holds the embedded offline wheelhouse for AVM.
func AvmWheelsDir() string {
	return filepath.Join(RuntimeRoot(), "avm-wheels")
}

// SpatialVendorDir holds the embedded Spatial sources (nunif/VDA/DA) and iw3 checkpoints.
func SpatialVendorDir() string {
	return filepath.Join(RuntimeRoot(), "spatial-vendor")
}

var (
	pythonMu        sync.Mutex
	avmWheelsMu     sync.Mutex
	spatialVendorMu sync.Mutex
)

// EnsurePython unpacks the embedded standalone Python 3.11 runtime if bundled.
func (r *RuntimeManager) EnsurePython() (string, error) {
	if !embedded.HasPython() {
		return "", nil
	}
	pythonMu.Lock()
	defer pythonMu.Unlock()
	dir := BundledPythonDir()
	pyExe := filepath.Join(dir, "python.exe")
	if !fileExists(pyExe) {
		r.setStatus(Progress{Active: true, Service: "runtime", Stage: "正在释放内置 Python 3.11…", Fraction: 0.22})
	}
	if _, err := embedded.ExtractPython(dir); err != nil {
		return "", fmt.Errorf("释放内置 Python 3.11 失败: %w", err)
	}
	if !fileExists(pyExe) {
		return "", fmt.Errorf("内置 Python 3.11 缺少 %s", pyExe)
	}
	return pyExe, nil
}

// EnsureAvmWheels unpacks the embedded offline AVM wheelhouse if bundled.
func (r *RuntimeManager) EnsureAvmWheels() (string, error) {
	if !embedded.HasAvmWheels() {
		return "", nil
	}
	avmWheelsMu.Lock()
	defer avmWheelsMu.Unlock()
	dir := AvmWheelsDir()
	if _, err := embedded.ExtractAvmWheels(dir); err != nil {
		return "", fmt.Errorf("释放内置 AVM 片匣离线包失败: %w", err)
	}
	return dir, nil
}

// sharedWheelsDir returns the local AVM wheelhouse directory when bundled or
// already extracted on disk so Spatial installs reuse shared wheels offline.
func (r *RuntimeManager) sharedWheelsDir() string {
	if dir, err := r.EnsureAvmWheels(); err == nil && dir != "" {
		return dir
	}
	dir := AvmWheelsDir()
	entries, err := os.ReadDir(dir)
	if err != nil {
		return ""
	}
	for _, e := range entries {
		if !e.IsDir() && strings.HasSuffix(strings.ToLower(e.Name()), ".whl") {
			return dir
		}
	}
	return ""
}

// InstallSpatialVendor unpacks the embedded Spatial vendor sources and small iw3 weights.
func InstallSpatialVendor() (string, error) {
	if !embedded.HasSpatialVendor() {
		return "", nil
	}
	spatialVendorMu.Lock()
	defer spatialVendorMu.Unlock()
	dir := SpatialVendorDir()
	if _, err := embedded.ExtractSpatialVendor(dir); err != nil {
		return "", fmt.Errorf("释放内置 3D 依赖源码与权重失败: %w", err)
	}
	return dir, nil
}

// EnvWithManagedRuntime appends UV_PYTHON_INSTALL_DIR / UV_CACHE_DIR so Python stays portable.
func EnvWithManagedRuntime(extra ...string) []string {
	return ServiceEnv(false, extra...)
}

func ServiceEnv(staging bool, extra ...string) []string {
	env := os.Environ()
	if staging {
		keep := env[:0]
		for _, entry := range env {
			key, _, _ := strings.Cut(strings.ToUpper(entry), "=")
			private := false
			for _, prefix := range [...]string{"AVM_", "SPATIAL_", "ABPLAYER_", "NUNIF_", "HF_", "TORCH_", "BILI_", "PYTHON", "VIRTUAL_ENV"} {
				if strings.HasPrefix(key, prefix) {
					private = true
					break
				}
			}
			if !private {
				keep = append(keep, entry)
			}
		}
		env = keep
	}
	env = append(env,
		"UV_PYTHON_INSTALL_DIR="+filepath.Join(RuntimeRoot(), "python"),
		"UV_CACHE_DIR="+filepath.Join(RuntimeRoot(), "cache"),
		"UV_LINK_MODE=copy",
		"PYTHONUNBUFFERED=1",
		"ABPLAYER_DATA_DIR="+config.AppDataDir(),
	)
	if len(embedded.FFmpegZip) != 0 {
		env = append(env, "ABPLAYER_FFMPEG_DIR="+mediaDir(),
			"PATH="+mediaDir()+string(os.PathListSeparator)+os.Getenv("PATH"))
	}
	return append(env, extra...)
}

//go:embed uv.json
var uvLock []byte

var uvMu sync.Mutex

func checkDigest(path, expected string) error {
	f, err := os.Open(path)
	if err != nil {
		return err
	}
	defer f.Close()
	h := sha256.New()
	if _, err = io.Copy(h, f); err != nil {
		return err
	}
	if hex.EncodeToString(h.Sum(nil)) != expected {
		return fmt.Errorf("%s SHA256 不匹配", filepath.Base(path))
	}
	return nil
}

// EnsureUV checks every executable before running it, even with a valid extraction stamp.
func (r *RuntimeManager) EnsureUV(ctx context.Context) (string, error) {
	uvMu.Lock()
	defer uvMu.Unlock()
	var pin struct{ Version, Archive, Executable string }
	if err := json.Unmarshal(uvLock, &pin); err != nil {
		return "", err
	}
	dst := ManagedUVPath()
	if fileExists(dst) && checkDigest(dst, pin.Executable) == nil {
		return dst, nil
	}
	if embedded.HasUV() {
		r.setRuntimeSubstage("正在释放内置 Python 管理器…", 0.14)
		if _, err := embedded.ExtractUV(dst); err != nil {
			return "", err
		}
		if err := checkDigest(dst, pin.Executable); err != nil {
			return "", err
		}
		return dst, nil
	}

	r.setRuntimeSubstage("正在下载便携 Python 管理器…", 0.12)
	uvDir := filepath.Dir(ManagedUVPath())
	if err := os.MkdirAll(uvDir, 0o755); err != nil {
		return "", err
	}

	tmpZip := filepath.Join(uvDir, "uv-download.zip.part")
	defer func() { _ = os.Remove(tmpZip) }()

	uvDownloadURL := "https://github.com/astral-sh/uv/releases/download/" + pin.Version + "/uv-x86_64-pc-windows-msvc.zip"
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, uvDownloadURL, nil)
	if err != nil {
		return "", err
	}
	req.Header.Set("User-Agent", "ABPlayer-Desktop")
	client := &http.Client{Timeout: 3 * time.Minute}
	resp, err := client.Do(req)
	if err != nil {
		return "", fmt.Errorf("下载便携环境失败: %w", err)
	}
	defer resp.Body.Close()
	if resp.StatusCode >= 300 {
		return "", fmt.Errorf("下载便携环境失败: HTTP %d", resp.StatusCode)
	}

	out, err := os.Create(tmpZip)
	if err != nil {
		return "", err
	}
	if _, err := io.Copy(out, io.LimitReader(resp.Body, 128<<20)); err != nil {
		_ = out.Close()
		return "", err
	}
	if err := out.Close(); err != nil {
		return "", err
	}
	if err := checkDigest(tmpZip, pin.Archive); err != nil {
		return "", err
	}
	if err := extractSingleFileFromZip(tmpZip, "uv.exe", dst); err != nil {
		return "", fmt.Errorf("解压 uv.exe 失败: %w", err)
	}
	if err := checkDigest(dst, pin.Executable); err != nil {
		return "", err
	}
	return dst, nil
}

func serviceRequirements(name string) (string, []string) {
	switch name {
	case "spatial":
		return "PC 3D 转换", []string{"fastapi", "uvicorn", "torch", "cv2", "timm", "yt_dlp", "win32crypt", "win32security"}
	case "avm":
		return "AVM 片匣", []string{"fastapi", "uvicorn", "PIL", "bs4", "send2trash.win.modern", "win32com.shell", "pywin32_bootstrap", "win32file"}
	}
	return "", nil
}

// EnsureServiceFiles confines bundle repair to the app-owned source directory.
// Never unpack over a custom checkout, a library or a user-selected folder.
func EnsureServiceFiles(serviceDir, name string) (bool, error) {
	if !embedded.HasServices() {
		return false, nil
	}
	var data []byte
	switch name {
	case "avm":
		data = embedded.AvmZip
	case "spatial":
		data = embedded.SpatialZip
	default:
		return false, errors.New("未知服务")
	}
	dir := filepath.Join(config.AppDataDir(), "services", name)
	if !strings.EqualFold(filepath.Clean(serviceDir), dir) {
		return false, nil
	}
	changed, err := embedded.ExtractService(data, dir)
	if err != nil {
		return false, fmt.Errorf("无法准备内置服务，请检查目录权限或文件占用后重试（%s）：%w", dir, err)
	}
	return changed, nil
}

// Every entry (startup, manual start and model setup) checks the same
// dependencies. A matching manifest alone cannot detect a broken venv.
func (r *RuntimeManager) EnsureServiceVenv(ctx context.Context, serviceDir, venvName string) (exe string, resultErr error) {
	serviceLabel, probeImports := serviceRequirements(venvName)
	if serviceLabel == "" {
		return "", errors.New("未知服务")
	}
	serviceDir = strings.TrimSpace(serviceDir)
	r.mu.Lock()
	if r.services[venvName].Active || (venvName == "spatial" && r.ytdlpBusy) {
		r.mu.Unlock()
		return "", fmt.Errorf("%s 运行环境正在自动配置中…", serviceLabel)
	}
	check := Progress{Active: true, Service: venvName, Stage: serviceLabel + " · 正在检查依赖", Fraction: 0.05}
	r.services[venvName] = check
	r.mu.Unlock()
	r.setStatus(check)
	defer func() {
		final := Progress{Service: venvName, Stage: "就绪", Fraction: 1}
		if resultErr != nil {
			final.Stage, final.Error, final.Fraction = "失败", resultErr.Error(), 0
		}
		r.mu.Lock()
		r.services[venvName] = final
		r.mu.Unlock()
		r.setStatus(final)
	}()
	if serviceDir == "" {
		return "", fmt.Errorf("%s 目录未配置", serviceLabel)
	}
	venvDir := config.VenvDir(venvName)
	pyExe := filepath.Join(venvDir, "Scripts", "python.exe")
	reqPath := filepath.Join(serviceDir, "requirements.txt")
	wantStamp := requirementsStamp(reqPath)
	if wantStamp == "" {
		// Re-enabling the library or requesting a model can bypass the UI's
		// initial unpack, even if the Python environment is already installed.
		if _, err := EnsureServiceFiles(serviceDir, venvName); err != nil {
			return "", err
		}
		wantStamp = requirementsStamp(reqPath)
		if wantStamp == "" {
			return "", fmt.Errorf("%s 无法读取服务文件，请检查目录和读取权限（%s）", serviceLabel, reqPath)
		}
	}
	if fileExists(pyExe) && readStamp(venvDir) == wantStamp && checkPythonImports(ctx, pyExe, probeImports) {
		return pyExe, nil
	}
	if err := ctx.Err(); err != nil {
		return "", err
	}

	uvBin, err := r.EnsureUV(ctx)
	if err != nil {
		return "", err
	}

	if !fileExists(pyExe) {
		r.setStatus(Progress{Active: true, Service: serviceLabel, Stage: fmt.Sprintf("正在为 %s 准备独立 Python 3.11…", serviceLabel), Fraction: 0.35})
		if err := r.createManagedVenv(ctx, uvBin, serviceDir, venvDir, managedPythonVer); err != nil {
			return "", fmt.Errorf("创建 %s 虚拟环境失败: %w", serviceLabel, err)
		}
	}

	r.setStatus(Progress{Active: true, Service: venvName, Stage: fmt.Sprintf("正在自动安装 %s 依赖包…", serviceLabel), Fraction: 0.65})
	installedOffline := false
	if venvName == "avm" {
		if wheelsDir, werr := r.EnsureAvmWheels(); werr == nil && wheelsDir != "" {
			if err := r.uvPipInstallOffline(ctx, uvBin, serviceDir, pyExe, wheelsDir, reqPath, false); err == nil {
				installedOffline = true
			} else if ctx.Err() != nil {
				return "", ctx.Err()
			}
		}
	}
	if !installedOffline {
		r.AutoProbeMirror(ctx)
		installArgs := []string{"-r", reqPath}
		if venvName == "spatial" {
			if wheelsDir := r.sharedWheelsDir(); wheelsDir != "" {
				installArgs = []string{"--find-links", wheelsDir, "-r", reqPath}
			}
		}
		if err := r.uvPipInstallWithOwner(ctx, uvBin, serviceDir, pyExe, venvName, installArgs...); err != nil {
			return "", err
		}
	}
	finish := func() error {
		if err := ctx.Err(); err != nil {
			return err
		}
		if requirementsStamp(reqPath) != wantStamp {
			return errors.New("安装期间 requirements.txt 已更新，请重试")
		}
		return writeStamp(venvDir, wantStamp)
	}
	if err := probePython(ctx, pyExe, probeImports); err != nil {
		if ctx.Err() != nil {
			return "", ctx.Err()
		}
		if venvName != "avm" || !canRepairAVM(serviceDir, venvDir, wantStamp) {
			return "", fmt.Errorf("%s 依赖校验失败：%w", serviceLabel, err)
		}
		if err := r.repairAVM(ctx, uvBin, serviceDir, venvDir, probeImports, finish); err != nil {
			return "", fmt.Errorf("%s 依赖自动修复失败：%w", serviceLabel, err)
		}
	} else if err := finish(); err != nil {
		return "", err
	}
	return pyExe, nil
}

// EnsurePackages installs specific packages (e.g. pyinstaller, faster-whisper) into a service venv on demand.
func (r *RuntimeManager) EnsurePackages(ctx context.Context, serviceLabel, serviceDir, venvName string, probeImports, packages []string) (string, error) {
	venvDir := config.VenvDir(venvName)
	pyExe := filepath.Join(venvDir, "Scripts", "python.exe")

	if fileExists(pyExe) && len(probeImports) > 0 && checkPythonImports(ctx, pyExe, probeImports) {
		return pyExe, nil
	}

	uvBin, err := r.EnsureUV(ctx)
	if err != nil {
		return "", err
	}
	if !fileExists(pyExe) {
		r.setStatus(Progress{Active: true, Service: serviceLabel, Stage: fmt.Sprintf("正在创建 %s 环境…", serviceLabel), Fraction: 0.25})
		pyArg := managedPythonVer
		if basePy := VenvPython("spatial"); venvName == "subtitles" && basePy != "" {
			pyArg = basePy
		}
		if err := r.createManagedVenv(ctx, uvBin, serviceDir, venvDir, pyArg); err != nil {
			r.setStatus(Progress{Active: false, Service: serviceLabel, Error: err.Error()})
			return "", fmt.Errorf("创建 %s 环境失败: %w", serviceLabel, err)
		}
	}

	r.setStatus(Progress{Active: true, Service: serviceLabel, Stage: fmt.Sprintf("正在自动补齐 %s 依赖…", serviceLabel), Fraction: 0.65})
	defer r.setStatus(Progress{Active: false})
	r.AutoProbeMirror(ctx)
	if err := r.uvPipInstallWithOwner(ctx, uvBin, serviceDir, pyExe, serviceLabel, packages...); err != nil {
		return "", err
	}
	if err := probePython(ctx, pyExe, probeImports); err != nil {
		return "", fmt.Errorf("%s 依赖校验失败：%w", serviceLabel, err)
	}
	return pyExe, nil
}

func (r *RuntimeManager) createManagedVenv(ctx context.Context, uvBin, serviceDir, venvDir, pySpec string) (resultErr error) {
	args := []string{"venv", venvDir, "--python", pySpec}
	offline := false
	if pySpec == managedPythonVer {
		bundledPy, err := r.EnsurePython()
		if err != nil {
			return err
		}
		if bundledPy != "" {
			args = []string{"venv", venvDir, "--python", bundledPy, "--no-python-downloads"}
			offline = true
		}
	} else if filepath.IsAbs(pySpec) && fileExists(pySpec) {
		args = append(args, "--no-python-downloads")
		offline = true
	}
	if !offline {
		transfer := r.BeginDownload("python:" + venvDir)
		defer func() { transfer.Finish(resultErr) }()
	}
	cmd := exec.CommandContext(ctx, uvBin, args...)
	cmd.Dir = serviceDir
	cmd.Env = r.pipEnv()
	adb.HideWindow(cmd)
	if out, err := cmd.CombinedOutput(); err != nil {
		msg := strings.TrimSpace(string(out))
		if msg == "" {
			msg = err.Error()
		}
		return errors.New(msg)
	}
	return nil
}

func (r *RuntimeManager) uvPipInstallOffline(ctx context.Context, uvBin, dir, pyExe, wheelsDir, reqPath string, repair bool) error {
	args := []string{"pip", "install", "--python", pyExe, "--no-index", "--find-links", wheelsDir, "-r", reqPath}
	if repair {
		args = append(args, "--offline", "--no-config", "--no-cache", "--reinstall")
	}
	cmd := exec.CommandContext(ctx, uvBin, args...)
	cmd.Dir = dir
	if repair {
		cmd.Env = avmRepairEnv()
	} else {
		cmd.Env = r.pipEnv()
	}
	adb.HideWindow(cmd)
	out, err := cmd.CombinedOutput()
	if err != nil {
		return fmt.Errorf("离线依赖安装失败: %w %s", err, strings.TrimSpace(string(out)))
	}
	return nil
}

const (
	maxMirrorRestarts  = 8
	mirrorRestartDelay = 150 * time.Millisecond
)

// UpgradeYtDlp upgrades only yt-dlp in the managed spatial venv (--upgrade --no-deps)
// without touching PyTorch or other core dependencies.
func (r *RuntimeManager) UpgradeYtDlp(ctx context.Context, serviceDir string) (beforeVer, afterVer string, resultErr error) {
	pyExe := VenvPython("spatial")
	if pyExe == "" {
		return "", "", errors.New("尚未准备 PC 3D 转换环境，请先启动一次 3D 转换服务")
	}
	r.mu.Lock()
	if r.services["spatial"].Active {
		r.mu.Unlock()
		return "", "", errors.New("PC 3D 转换环境正在配置中，请稍后再试")
	}
	if r.ytdlpBusy {
		r.mu.Unlock()
		return "", "", errors.New("取流组件正在更新中，请稍候")
	}
	r.ytdlpBusy = true
	claimedGlobal := !r.status.Active || r.status.Service == "yt-dlp"
	r.mu.Unlock()
	defer func() {
		r.mu.Lock()
		r.ytdlpBusy = false
		clearGlobal := r.status.Service == "yt-dlp" || (claimedGlobal && r.status.Service == "runtime")
		if clearGlobal {
			r.status = Progress{}
		}
		cb := r.onChange
		r.mu.Unlock()
		if clearGlobal && cb != nil {
			cb()
		}
	}()

	setStage := func(stage string, frac float64) {
		r.mu.Lock()
		if !r.status.Active || r.status.Service == "yt-dlp" || (claimedGlobal && r.status.Service == "runtime") {
			claimedGlobal = true
			r.status = Progress{Active: true, Service: "yt-dlp", Stage: stage, Fraction: frac}
		}
		cb := r.onChange
		r.mu.Unlock()
		if cb != nil {
			cb()
		}
	}

	setStage("正在检查取流组件（yt-dlp）…", 0.15)
	uvBin, err := r.EnsureUV(ctx)
	if err != nil {
		return "", "", err
	}
	beforeVer = probePackageVersion(ctx, pyExe, "yt-dlp")

	setStage("正在更新取流组件（yt-dlp）…", 0.45)
	r.AutoProbeMirror(ctx)
	workDir := strings.TrimSpace(serviceDir)
	if workDir == "" {
		workDir = RuntimeRoot()
	} else if info, statErr := os.Stat(workDir); statErr != nil || !info.IsDir() {
		workDir = RuntimeRoot()
	}
	statusOwner := ""
	if claimedGlobal {
		statusOwner = "yt-dlp"
	}
	if err := r.uvPipInstallWithOwner(ctx, uvBin, workDir, pyExe, statusOwner, "--upgrade", "--no-deps", "yt-dlp"); err != nil {
		return beforeVer, "", err
	}
	afterVer = probePackageVersion(ctx, pyExe, "yt-dlp")
	if err := probePython(ctx, pyExe, []string{"yt_dlp"}); err != nil {
		return beforeVer, afterVer, fmt.Errorf("yt-dlp 更新后校验失败：%w", err)
	}
	return beforeVer, afterVer, nil
}

func probePackageVersion(ctx context.Context, pyExe, distName string) string {
	ctx, cancel := context.WithTimeout(ctx, 10*time.Second)
	defer cancel()
	const script = "import importlib.metadata, sys\nprint(importlib.metadata.version(sys.argv[1]))"
	cmd := exec.CommandContext(ctx, pyExe, "-I", "-c", script, distName)
	adb.HideWindow(cmd)
	out, err := cmd.Output()
	if err != nil {
		return ""
	}
	return strings.TrimSpace(string(out))
}

func (r *RuntimeManager) uvPipInstall(ctx context.Context, uvBin, dir, pyExe string, extraArgs ...string) error {
	return r.uvPipInstallWithOwner(ctx, uvBin, dir, pyExe, "", extraArgs...)
}

func (r *RuntimeManager) uvPipInstallWithOwner(ctx context.Context, uvBin, dir, pyExe, statusOwner string, extraArgs ...string) (result error) {
	transfer := r.BeginDownload("pip:" + pyExe)
	defer func() { transfer.Finish(result) }()

	reqIdx := -1
	for i := 0; i+1 < len(extraArgs); i++ {
		if extraArgs[i] == "-r" && extraArgs[i+1] != "-" {
			reqIdx = i
			break
		}
	}

	runner := r.runCmd
	if runner == nil {
		runner = runWithProgress
	}

	var rawTemplate string
	var torchLocal bool
	for restart := 0; ; restart++ {
		args := append([]string{"pip", "install", "--python", pyExe}, extraArgs...)
		if reqIdx >= 0 && !torchLocal {
			var err error
			rawTemplate, torchLocal, err = r.localRequirementsTemplate(ctx, extraArgs[reqIdx+1], transfer)
			if err != nil {
				return err
			}
		}

		// Subscribe AFTER PyTorch range downloads (which handle mirror changes
		// per-range) and BEFORE snapshotting wheelSource/pipEnv for uv.
		mirrorCh := r.mirrorWatch()
		var input string
		if reqIdx >= 0 && rawTemplate != "" {
			input = r.wheelSource(rawTemplate)
			args[4+reqIdx+1] = "-"
		}

		cmdCtx, cmdCancel := context.WithCancel(ctx)
		var mirrorSwitched atomic.Bool
		watchDone := make(chan struct{})
		go func() {
			defer close(watchDone)
			select {
			case <-cmdCtx.Done():
			case <-mirrorCh:
				mirrorSwitched.Store(true)
				cmdCancel()
			}
		}()

		cmd := exec.Command(uvBin, args...)
		if input != "" {
			cmd.Stdin = strings.NewReader(input)
		}
		cmd.Dir = dir
		cmd.Env = r.pipEnv()
		adb.HideWindow(cmd)

		transfer.Progress(0)
		out, err := runner(cmdCtx, cmd, func(line string) {
			if strings.Contains(line, "Downloaded") || strings.Contains(line, "Downloading") {
				transfer.Progress(0)
			}
			if statusOwner != "" && (strings.Contains(line, "Downloading") || strings.Contains(line, "Installed") || strings.Contains(line, "Resolved")) {
				r.mu.Lock()
				st := r.status
				if st.Active && st.Service == statusOwner && st.Fraction < 0.92 {
					st.Fraction += 0.04
					r.status = st
					cb := r.onChange
					r.mu.Unlock()
					if cb != nil {
						cb()
					}
					return
				}
				r.mu.Unlock()
			}
		})
		cmdCancel()
		<-watchDone

		if err == nil {
			return nil
		}
		if ctx.Err() == nil && mirrorSwitched.Load() {
			if restart >= maxMirrorRestarts {
				return errors.New("下载源频繁切换，已停止自动重试，请确认镜像设置后重试")
			}
			if statusOwner != "" {
				r.mu.Lock()
				st := r.status
				if st.Active && st.Service == statusOwner {
					st.Stage = "已切换下载源，正在重新连接…"
					r.status = st
					cb := r.onChange
					r.mu.Unlock()
					if cb != nil {
						cb()
					}
				} else {
					r.mu.Unlock()
				}
			}
			timer := time.NewTimer(mirrorRestartDelay)
			select {
			case <-ctx.Done():
				timer.Stop()
				return ctx.Err()
			case <-timer.C:
			}
			continue
		}
		if ctx.Err() != nil {
			return ctx.Err()
		}
		return fmt.Errorf("依赖安装失败: %w %s", err, strings.TrimSpace(out))
	}
}

func runWithProgress(ctx context.Context, cmd *exec.Cmd, onLine func(string)) (string, error) {
	if err := ctx.Err(); err != nil {
		return "", err
	}
	pipe, err := cmd.StdoutPipe()
	if err != nil {
		return "", err
	}
	cmd.Stderr = cmd.Stdout
	var child service.Child
	if err := child.Start(cmd); err != nil {
		return "", err
	}
	proc := cmd.Process
	var childMu sync.Mutex
	exited := false
	stopWatch := make(chan struct{})
	watchDone := make(chan struct{})
	go func() {
		defer close(watchDone)
		select {
		case <-ctx.Done():
			childMu.Lock()
			if !exited {
				_ = child.Stop()
			}
			childMu.Unlock()
		case <-stopWatch:
		}
	}()

	var buf bytes.Buffer
	sc := bufio.NewScanner(pipe)
	sc.Buffer(make([]byte, 0, 32*1024), 256*1024)
	for sc.Scan() {
		line := sc.Text()
		buf.WriteString(line + "\n")
		if onLine != nil {
			onLine(line)
		}
	}
	waitErr := cmd.Wait()
	childMu.Lock()
	exited = true
	childMu.Unlock()
	close(stopWatch)
	<-watchDone
	child.Exited(proc)
	if waitErr != nil && ctx.Err() != nil {
		return buf.String(), ctx.Err()
	}
	return buf.String(), waitErr
}

func checkPythonImports(ctx context.Context, pyExe string, modules []string) bool {
	return probePython(ctx, pyExe, modules) == nil
}

func probePython(ctx context.Context, pyExe string, modules []string) error {
	// Torch's first import may initialize DLLs and take seconds on a cold disk.
	ctx, cancel := context.WithTimeout(ctx, time.Minute)
	defer cancel()
	const script = "import importlib, sys\nif sys.version_info[:2] != (3, 11): sys.exit('Python 3.11 required')\nfor m in sys.argv[1:]:\n try: importlib.import_module(m)\n except Exception as e: sys.exit(m + ': ' + str(e))"
	cmd := exec.CommandContext(ctx, pyExe, append([]string{"-I", "-c", script}, modules...)...)
	adb.HideWindow(cmd)
	out, err := cmd.CombinedOutput()
	if ctx.Err() != nil {
		return ctx.Err()
	}
	if err != nil && len(out) > 0 {
		return errors.New(strings.TrimSpace(string(out)))
	}
	return err
}

func requirementsStamp(reqPath string) string {
	raw, err := os.ReadFile(reqPath)
	if err != nil || len(raw) == 0 {
		return ""
	}
	sum := sha256.Sum256(raw)
	return hex.EncodeToString(sum[:])
}

func readStamp(venvDir string) string {
	raw, err := os.ReadFile(filepath.Join(venvDir, stampFileName))
	if err != nil {
		return ""
	}
	return strings.TrimSpace(string(raw))
}

func writeStamp(venvDir, stamp string) error {
	return os.WriteFile(filepath.Join(venvDir, stampFileName), []byte(stamp), 0o644)
}

func extractSingleFileFromZip(zipPath, targetBase, destPath string) error {
	zr, err := zip.OpenReader(zipPath)
	if err != nil {
		return err
	}
	defer zr.Close()
	for _, f := range zr.File {
		if strings.EqualFold(filepath.Base(f.Name), targetBase) {
			rc, err := f.Open()
			if err != nil {
				return err
			}
			defer rc.Close()
			tmp := destPath + ".part"
			out, err := os.OpenFile(tmp, os.O_CREATE|os.O_TRUNC|os.O_WRONLY, 0o755)
			if err != nil {
				return err
			}
			_, copyErr := io.Copy(out, rc)
			closeErr := out.Close()
			if copyErr != nil {
				_ = os.Remove(tmp)
				return copyErr
			}
			if closeErr != nil {
				_ = os.Remove(tmp)
				return closeErr
			}
			return os.Rename(tmp, destPath)
		}
	}
	return errors.New("压缩包中未找到 " + targetBase)
}

func VenvPython(name string) string {
	dir := config.VenvDir(name)
	for _, py := range []string{filepath.Join(dir, "Scripts", "python.exe"), filepath.Join(dir, "bin", "python")} {
		if fileExists(py) {
			return py
		}
	}
	return ""
}

func fileExists(p string) bool {
	info, err := os.Stat(p)
	return err == nil && !info.IsDir()
}
