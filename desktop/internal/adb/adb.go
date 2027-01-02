package adb

import (
	"bufio"
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"time"

	"ab-player-desktop/internal/apk"
	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/embedded"
)

// Device describes an Android ADB target. Only recognized headsets are eligible.
type Device struct {
	Serial         string
	State          string // "device", "unauthorized", "offline"
	Model          string
	Product        string
	Hardware       string
	Brand          string
	Wireless       bool
	AppVer         string
	AppCode        int
	Installed      bool
	PackageChecked bool // dumpsys returned a verified version or explicit absence
}

// Client wraps local adb CLI operations cleanly with zero console window flashes.
type Client struct {
	Binary string
}

var bundleFolder = embedded.ADBFolder()

func bundledDir() string {
	return filepath.Join(config.RuntimeDir(), bundleFolder)
}

func InstallBundled() error {
	return embedded.ExtractADB(bundledDir())
}

// Prefer an explicit override, then the shipped copy. Only dev builds need PATH.
func NewClient(binary string) *Client {
	return &Client{Binary: strings.TrimSpace(binary)}
}

func (c *Client) bin() string {
	if c != nil && c.Binary != "" {
		return c.Binary
	}
	if len(embedded.ADBZip) > 0 {
		return filepath.Join(bundledDir(), "adb.exe")
	}
	return "adb"
}

// Available reports whether adb is callable.
func (c *Client) Available(ctx context.Context) bool {
	_, err := c.run(ctx, 5*time.Second, "version")
	return err == nil
}

// IsWirelessSerial reports whether an ADB serial is a wireless TCP/IP or mDNS target.
func IsWirelessSerial(serial string) bool {
	return config.IsWirelessDeviceSerial(serial)
}

func (d Device) IsWireless() bool {
	return d.Wireless || IsWirelessSerial(d.Serial)
}

func (d Device) IsPico() bool {
	return d.PicoModel() != ""
}

// PicoModel returns a name that remains identifiable in a saved pairing after USB disconnects.
func (d Device) PicoModel() string {
	if strings.HasPrefix(d.Serial, "emulator-") {
		if config.AllowedEmulatorSerial(d.Serial) && strings.EqualFold(d.Product, "swan") &&
			strings.EqualFold(strings.ReplaceAll(d.Model, " ", "_"), "swan_x86_64") &&
			strings.EqualFold(d.Hardware, "pico_spaceos_emulator_x86_64") {
			return "PICO Space Pro"
		}
		return ""
	}
	if d.emulatedHardware() || d.questHardware() || (d.Brand != "" && !strings.EqualFold(d.Brand, "pico")) {
		return ""
	}
	switch modelNormalizer.Replace(strings.ToLower(d.Model)) {
	case "picospacepro":
		return "PICO Space Pro"
	case "pico4":
		return "PICO 4"
	case "pico4ultra", "pico4u":
		return "PICO 4 Ultra"
	}
	if d.Brand != "" {
		return d.picoCodeModel()
	}
	return ""
}

var modelNormalizer = strings.NewReplacer(" ", "", "_", "", "-", "")
var questModel = regexp.MustCompile(`^(meta|oculus)?quest([0-9]+s?|pro)?$`)

func (d Device) emulatedHardware() bool {
	return strings.Contains(strings.ToLower(d.Hardware), "emulator") || strings.Contains(strings.ToLower(d.Model), "x86")
}

func (d Device) questHardware() bool {
	return strings.EqualFold(d.Product, "eureka") || strings.EqualFold(d.Product, "panther") ||
		strings.EqualFold(d.Hardware, "eureka") || strings.EqualFold(d.Hardware, "panther")
}

func (d Device) picoCodeModel() string {
	switch strings.ToLower(d.Model) {
	case "b3110":
		if strings.EqualFold(d.Product, "swan") && strings.EqualFold(d.Hardware, "swan") {
			return "PICO Space Pro"
		}
	case "a8110", "picoa8110":
		if strings.EqualFold(d.Hardware, "PICOA8110") || strings.EqualFold(d.Hardware, "phoenix") {
			return "PICO 4"
		}
	case "a9210", "picoa9210":
		if strings.EqualFold(d.Hardware, "PICOA9210") || strings.EqualFold(d.Hardware, "sparrow") {
			return "PICO 4 Ultra"
		}
	}
	return ""
}

func (d Device) OnlineQuest() bool {
	if d.IsWireless() || strings.HasPrefix(d.Serial, "emulator-") || d.State != "device" || d.Serial == "" || d.emulatedHardware() {
		return false
	}
	model := modelNormalizer.Replace(strings.ToLower(d.Model))
	if strings.HasPrefix(model, "pico") || model == "b3110" || model == "a8110" || model == "a9210" || strings.EqualFold(d.Brand, "pico") ||
		strings.EqualFold(d.Product, "swan") || strings.EqualFold(d.Hardware, "swan") {
		return false
	}
	return questModel.MatchString(model) || d.questHardware()
}

func (d Device) OnlineHeadset() bool {
	return d.OnlineQuest() || (!d.IsWireless() && d.State == "device" && d.Serial != "" && d.IsPico())
}

// Never silently substitute another headset when the chosen one goes offline.
func SelectHeadset(devices []Device, serial string) *Device {
	var selected *Device
	for i := range devices {
		if !devices[i].OnlineHeadset() || (serial != "" && devices[i].Serial != serial) {
			continue
		}
		if selected != nil {
			return nil
		}
		selected = &devices[i]
	}
	return selected
}

// Devices lists ADB targets but only probes packages on online headsets.
func (c *Client) Devices(ctx context.Context, packageID string) ([]Device, error) {
	// Starting a cold Windows adb daemon can take longer than five seconds.
	out, err := c.run(ctx, 10*time.Second, "devices", "-l")
	if err != nil {
		return nil, err
	}
	devices := ParseDevices(out)
	for i := range devices {
		d := &devices[i]
		if d.State == "device" && !d.IsWireless() && !strings.HasPrefix(d.Serial, "emulator-") && d.picoCodeModel() != "" {
			brand, _ := c.run(ctx, 3*time.Second, c.targetArgs(d.Serial, "shell", "getprop", "ro.product.brand")...)
			d.Brand = strings.TrimSpace(brand)
		}
	}
	if packageID != "" {
		for i := range devices {
			if !devices[i].OnlineHeadset() {
				continue
			}
			p, err := c.packageInfo(ctx, devices[i].Serial, packageID)
			devices[i].AppVer, devices[i].AppCode = p.name, p.code
			devices[i].PackageChecked = err == nil
			devices[i].Installed = err == nil && p.code > 0
		}
	}
	return devices, nil
}

// ParseDevices parses `adb devices -l` stdout into Device structs.
func ParseDevices(out string) []Device {
	var list []Device
	sc := bufio.NewScanner(strings.NewReader(out))
	for sc.Scan() {
		line := strings.TrimSpace(sc.Text())
		if line == "" || strings.HasPrefix(line, "List of devices") || strings.HasPrefix(line, "*") {
			continue
		}
		fields := strings.Fields(line)
		if len(fields) < 2 {
			continue
		}
		d := Device{
			Serial:   fields[0],
			State:    fields[1],
			Wireless: IsWirelessSerial(fields[0]),
		}
		for _, tok := range fields[2:] {
			if k, v, ok := strings.Cut(tok, ":"); ok {
				switch k {
				case "model":
					d.Model = strings.ReplaceAll(v, "_", " ")
				case "product":
					d.Product = v
				case "device":
					d.Hardware = v
				}
			}
		}
		if d.Model == "" {
			// A serial or a partial product match is not proof of headset identity.
			if strings.EqualFold(d.Product, "eureka") || strings.EqualFold(d.Hardware, "eureka") {
				d.Model = "Meta Quest 3"
			} else if strings.EqualFold(d.Product, "panther") || strings.EqualFold(d.Hardware, "panther") {
				d.Model = "Meta Quest 3S"
			} else {
				d.Model = "Android"
			}
		}
		list = append(list, d)
	}
	return list
}

var (
	reVersionName = regexp.MustCompile(`versionName=([^\s]+)`)
	reVersionCode = regexp.MustCompile(`versionCode=(\d+)`)
)

// InstalledPackage queries versionName and versionCode of a package on a device.
func (c *Client) InstalledPackage(ctx context.Context, serial, packageID string) (string, int, bool) {
	p, err := c.packageInfo(ctx, serial, packageID)
	return p.name, p.code, err == nil && p.code > 0
}

func (c *Client) packageInfo(ctx context.Context, serial, packageID string) (packageVersion, error) {
	if serial == "" || packageID != config.DefaultAppID {
		return packageVersion{}, errors.New("未选择分发包或设备")
	}
	out, err := c.run(ctx, 5*time.Second, c.targetArgs(serial, "shell", "dumpsys", "package", shellQuote(packageID))...)
	if err != nil {
		return packageVersion{}, err
	}
	return parsePackage(out, packageID)
}

func parsePackage(out, packageID string) (packageVersion, error) {
	_, section, found := strings.Cut(out, "Package ["+packageID+"]")
	if !found {
		if strings.Contains(out, "Unable to find package: "+packageID) {
			return packageVersion{}, nil
		}
		return packageVersion{}, errors.New("无法核对头显已安装包名")
	}
	out, _, _ = strings.Cut(section, "Package [")
	var ver string
	var code int
	if m := reVersionName.FindStringSubmatch(out); len(m) == 2 {
		ver = strings.TrimSpace(m[1])
	}
	if m := reVersionCode.FindStringSubmatch(out); len(m) == 2 {
		code, _ = strconv.Atoi(m[1])
	}
	if ver == "" || code <= 0 {
		return packageVersion{}, errors.New("头显未返回有效版本号")
	}
	return packageVersion{packageID, ver, code}, nil
}

type InstallReceipt struct {
	Message     string
	VersionOnly bool
}

func installError(msg string) error {
	upper := strings.ToUpper(msg)
	if strings.Contains(upper, "INSTALL_FAILED_UPDATE_INCOMPATIBLE") ||
		strings.Contains(upper, "SIGNATURES DO NOT MATCH") ||
		strings.Contains(upper, "INSTALL_PARSE_FAILED_INCONSISTENT_CERTIFICATES") {
		return errors.New("头显已装应用签名不兼容。请换用同签名 APK，已保留原应用和数据。卸载会丢失应用数据。")
	}
	return fmt.Errorf("ADB 安装失败: %s", msg)
}

// Only compare a single, independently addressable APK. A split install or a
// system-rewritten package cannot be verified against the monolithic input.
func (c *Client) picoReceipt(ctx context.Context, serial string, localHash string) InstallReceipt {
	partial := func(reason string) InstallReceipt {
		return InstallReceipt{"已安装，仅核验包名和版本。" + reason, true}
	}
	out, err := c.run(ctx, 5*time.Second, c.targetArgs(serial, "shell", "pm", "path", shellQuote(config.DefaultAppID))...)
	if err != nil {
		return partial("头显未返回 APK 路径")
	}
	var path string
	for _, line := range strings.Split(out, "\n") {
		line = strings.TrimSpace(line)
		if !strings.HasPrefix(line, "package:") {
			continue
		}
		if path != "" {
			return partial("分包安装无法逐字节比对")
		}
		path = strings.TrimPrefix(line, "package:")
		if !strings.HasPrefix(path, "/") || !strings.HasSuffix(path, ".apk") || strings.ContainsAny(path, "\x00\r") {
			return partial("无法识别头显 APK 路径")
		}
	}
	if path == "" {
		return partial("头显未返回 APK 路径")
	}
	out, err = c.run(ctx, 30*time.Second, c.targetArgs(serial, "shell", "sha256sum", shellQuote(path))...)
	sum, file, ok := strings.Cut(strings.TrimSpace(out), " ")
	digest, parseErr := hex.DecodeString(sum)
	if err != nil || !ok || strings.TrimSpace(file) != path || parseErr != nil || len(digest) != sha256.Size {
		return partial("无法读取头显 APK 的 SHA-256")
	}
	if !strings.EqualFold(localHash, sum) {
		return partial("SHA-256 不同，系统可能改写了安装包，无法确认内容一致")
	}
	return InstallReceipt{Message: "PICO 安装完成，已核验包名、版本及 SHA-256 一致"}
}

func apkDigest(path string) (string, error) {
	file, err := os.Open(path)
	if err != nil {
		return "", err
	}
	defer file.Close()
	hash := sha256.New()
	if _, err := io.Copy(hash, file); err != nil {
		return "", err
	}
	return fmt.Sprintf("%x", hash.Sum(nil)), nil
}

// InstallAPK allows explicit same-version replacement but never downgrades or uninstalls.
func (c *Client) InstallAPK(ctx context.Context, serial, apkPath string, onLine func(string)) (InstallReceipt, error) {
	if strings.TrimSpace(apkPath) == "" {
		return InstallReceipt{}, errors.New("APK 路径为空")
	}
	want, err := inspectAPK(apkPath)
	if err != nil {
		return InstallReceipt{}, err
	}
	if want.pkg != config.DefaultAppID {
		return InstallReceipt{}, fmt.Errorf("仅可安装 %s，已拒绝其他包", config.DefaultAppID)
	}
	devices, err := c.Devices(ctx, "")
	if err != nil {
		return InstallReceipt{}, err
	}
	device := SelectHeadset(devices, serial)
	if serial == "" || device == nil {
		return InstallReceipt{}, errors.New("所选头显未连接或未授权")
	}
	if err := checkAPKPlatform(apkPath, device.IsPico()); err != nil {
		return InstallReceipt{}, err
	}
	if err := apk.VerifyLocalSignature(apkPath, device.IsPico()); err != nil {
		return InstallReceipt{}, err
	}
	old, err := c.packageInfo(ctx, serial, config.DefaultAppID)
	if err != nil {
		return InstallReceipt{}, err
	}
	if old.code > want.code {
		return InstallReceipt{}, fmt.Errorf("拒绝降级 (%d → %d)", old.code, want.code)
	}
	var localHash string
	if device.IsPico() {
		localHash, err = apkDigest(apkPath)
		if err != nil {
			return InstallReceipt{}, fmt.Errorf("无法读取本地 APK 的 SHA-256: %w", err)
		}
	}
	if onLine != nil {
		onLine(fmt.Sprintf("%s · %s (%d) → %s (%d)", want.pkg, old.name, old.code, want.name, want.code))
	}
	args := c.targetArgs(serial, "install", "-r", apkPath)
	ctx, cancel := context.WithTimeout(ctx, 3*time.Minute)
	defer cancel()

	cmd := exec.CommandContext(ctx, c.bin(), args...)
	HideWindow(cmd)
	var combined bytes.Buffer
	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return InstallReceipt{}, err
	}
	cmd.Stderr = cmd.Stdout
	if err := cmd.Start(); err != nil {
		return InstallReceipt{}, err
	}
	sc := bufio.NewScanner(stdout)
	confirmed := false
	for sc.Scan() {
		line := strings.TrimSpace(sc.Text())
		if line == "" {
			continue
		}
		if line == "Success" {
			confirmed = true
		}
		combined.WriteString(line + "\n")
		if onLine != nil {
			onLine(line)
		}
	}
	if err := cmd.Wait(); err != nil {
		msg := strings.TrimSpace(combined.String())
		if msg == "" {
			msg = err.Error()
		}
		return InstallReceipt{}, installError(msg)
	}
	if !confirmed || strings.Contains(combined.String(), "Failure [") {
		return InstallReceipt{}, installError(strings.TrimSpace(combined.String()))
	}
	got, err := c.packageInfo(ctx, serial, config.DefaultAppID)
	if err != nil {
		return InstallReceipt{}, err
	}
	if got != want {
		return InstallReceipt{}, fmt.Errorf("安装后版本不匹配，预期 %s (%d)，实测 %s (%d)", want.name, want.code, got.name, got.code)
	}
	if device.IsPico() {
		if onLine != nil {
			onLine("正在核验头显 APK 的 SHA-256…")
		}
		return c.picoReceipt(ctx, serial, localHash), nil
	}
	return InstallReceipt{Message: fmt.Sprintf("已核验 %s %s (%d)", got.pkg, got.name, got.code)}, nil
}

// Reverse sets up `adb reverse tcp:<remotePort> tcp:<localPort>` for loopback config pairing.
func (c *Client) Reverse(ctx context.Context, serial string, port int) error {
	if serial == "" {
		return errors.New("未选择头显")
	}
	spec := fmt.Sprintf("tcp:%d", port)
	_, err := c.run(ctx, 6*time.Second, c.targetArgs(serial, "reverse", "--no-rebind", spec, spec)...)
	return err
}

// ReverseRemove tears down a previously configured `adb reverse` port forward.
func (c *Client) ReverseRemove(ctx context.Context, serial string, port int) error {
	spec := fmt.Sprintf("tcp:%d", port)
	_, err := c.run(ctx, 4*time.Second, c.targetArgs(serial, "reverse", "--remove", spec)...)
	return err
}

func shellQuote(s string) string { return "'" + strings.ReplaceAll(s, "'", `'\''`) + "'" }

// WakeScreen sends a standard Android wakeup keyevent so a sleeping headset can receive the pairing intent.
func (c *Client) WakeScreen(ctx context.Context, serial string) error {
	if serial == "" {
		return nil
	}
	_, err := c.run(ctx, 4*time.Second, c.targetArgs(serial, "shell", "input", "keyevent", "KEYCODE_WAKEUP")...)
	return err
}

// StartDeepLink sends an ACTION_VIEW DeepLink to the target Quest package.
// IMPORTANT: Never pass plaintext secrets (cookies/tokens) inside uri; only pass ephemeral pairing URLs.
func (c *Client) StartDeepLink(ctx context.Context, serial, packageID, uri string) error {
	if serial == "" || packageID != config.DefaultAppID || !strings.HasPrefix(uri, config.PairingScheme+"://config?") {
		return errors.New("头显或分发版配对地址无效")
	}
	args := c.targetArgs(serial, "shell", "am", "start",
		"-a", "android.intent.action.VIEW",
		"-d", shellQuote(uri), "-p", shellQuote(packageID),
	)
	out, err := c.run(ctx, 8*time.Second, args...)
	if err != nil || strings.Contains(out, "Error:") || strings.Contains(out, "Exception") {
		return errors.New("无法打开头显配对入口，请检查分发版 APK")
	}
	return nil
}

// ReconnectOffline asks the adb server to reset unauthorized/offline transports
// so the headset re-initiates RSA authorization without changing local keys.
func (c *Client) ReconnectOffline(ctx context.Context) error {
	_, err := c.run(ctx, 8*time.Second, "reconnect", "offline")
	return err
}

// ResetAuthKeys stops adb, renames existing ~/.android/adbkey* to timestamped
// backups (never deleting them), and restarts adb so a fresh RSA key is sent.
func (c *Client) ResetAuthKeys(ctx context.Context) (bool, error) {
	_, _ = c.run(ctx, 8*time.Second, "kill-server")
	home, err := os.UserHomeDir()
	if err != nil || strings.TrimSpace(home) == "" {
		return false, errors.New("无法定位用户目录以备份 ADB 密钥")
	}
	backedUp, err := backupAuthKeys(filepath.Join(home, ".android"), time.Now())
	if err != nil {
		return backedUp, err
	}
	if _, err := c.run(ctx, 12*time.Second, "start-server"); err != nil {
		return backedUp, fmt.Errorf("重启 ADB 服务失败: %w", err)
	}
	return backedUp, nil
}

func backupAuthKeys(androidDir string, now time.Time) (bool, error) {
	stamp := now.Format("20060102-150405")
	backedUp := false
	for _, name := range []string{"adbkey", "adbkey.pub"} {
		src := filepath.Join(androidDir, name)
		if _, err := os.Stat(src); err != nil {
			if os.IsNotExist(err) {
				continue
			}
			return backedUp, err
		}
		dst := filepath.Join(androidDir, name+".bak-"+stamp)
		for suffix := 1; suffix <= 9; suffix++ {
			if _, err := os.Stat(dst); os.IsNotExist(err) {
				break
			}
			dst = filepath.Join(androidDir, fmt.Sprintf("%s.bak-%s-%d", name, stamp, suffix))
		}
		var renameErr error
		for attempt := 0; attempt < 4; attempt++ {
			if attempt > 0 {
				time.Sleep(150 * time.Millisecond)
			}
			renameErr = os.Rename(src, dst)
			if renameErr == nil {
				break
			}
		}
		if renameErr != nil {
			return backedUp, fmt.Errorf("备份旧 %s 失败: %w", name, renameErr)
		}
		backedUp = true
	}
	return backedUp, nil
}

func (c *Client) targetArgs(serial string, rest ...string) []string {
	if strings.TrimSpace(serial) == "" {
		return rest
	}
	out := make([]string, 0, len(rest)+2)
	out = append(out, "-s", serial)
	out = append(out, rest...)
	return out
}

func (c *Client) run(ctx context.Context, timeout time.Duration, args ...string) (string, error) {
	ctx, cancel := context.WithTimeout(ctx, timeout)
	defer cancel()
	cmd := exec.CommandContext(ctx, c.bin(), args...)
	HideWindow(cmd)
	var out bytes.Buffer
	cmd.Stdout = &out
	cmd.Stderr = &out
	if err := cmd.Run(); err != nil {
		msg := strings.TrimSpace(out.String())
		if msg == "" {
			msg = err.Error()
		}
		return out.String(), errors.New(msg)
	}
	return out.String(), nil
}
