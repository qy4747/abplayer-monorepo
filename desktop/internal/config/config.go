package config

import (
	"crypto/rand"
	"encoding/json"
	"fmt"
	"net"
	"net/netip"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"sync"

	"ab-player-desktop/internal/sysproxy"
)

const (
	DefaultSpatialPort = 8790
	DefaultAvmPort     = 8770
	DefaultGitHubRepo  = ""
)

// Overridden by scripts/build_desktop.ps1 from contracts/schema_version.json.
var DefaultAppID = "com.abplayer.vr"
var PairingScheme = "abplayer-dist"

var uuidPattern = regexp.MustCompile(`(?i)^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$`)

func ValidUUID(id string) bool {
	return uuidPattern.MatchString(id) && id != "00000000-0000-0000-0000-000000000000"
}

const ProtocolVersion = 2

func NewUUID() string {
	var b [16]byte
	rand.Read(b[:])
	b[6] = b[6]&15 | 0x40
	b[8] = b[8]&63 | 0x80
	return fmt.Sprintf("%x-%x-%x-%x-%x", b[:4], b[4:6], b[6:8], b[8:10], b[10:])
}

func portFromEnv(key string, fallback int) int {
	if port, err := strconv.Atoi(strings.TrimSpace(os.Getenv(key))); err == nil && port > 0 && port <= 65535 {
		return port
	}
	return fallback
}

type ExternalSourceConfig struct {
	Name     string `json:"name,omitempty"`
	Origin   string `json:"origin,omitempty"`
	Dialect  string `json:"dialect,omitempty"`
	AuthMode string `json:"auth_mode,omitempty"` // none | password | bearer
}

// CloudDriveConfig holds strictly non-sensitive metadata for one cloud drive.
type CloudDriveConfig struct {
	ID       string `json:"id"`
	Kind     string `json:"kind"` // webdav | openlist | 115_open
	Name     string `json:"name"`
	BaseURL  string `json:"base_url"`
	Username string `json:"username,omitempty"`
	ClientID string `json:"client_id,omitempty"`
	AuthMode string `json:"auth_mode"`
	RootPath string `json:"root_path,omitempty"`
}

// EmbyServerConfig holds strictly non-sensitive metadata for one Emby/Jellyfin server.
type EmbyServerConfig struct {
	ID       string `json:"id"`
	Kind     string `json:"kind"` // emby | jellyfin
	Name     string `json:"name"`
	BaseURL  string `json:"base_url"`
	AuthMode string `json:"auth_mode"` // api_key | token
	Username string `json:"username,omitempty"`
	UserID   string `json:"user_id,omitempty"`
}

func NormalizeExternalAuthMode(mode string) string {
	switch strings.ToLower(strings.TrimSpace(mode)) {
	case "password", "bearer", "none":
		return strings.ToLower(strings.TrimSpace(mode))
	default:
		return "password"
	}
}

func NormalizeExternalDialect(dialect string) string {
	d := strings.ToLower(strings.TrimSpace(dialect))
	if d == "" {
		return "tvcore-1"
	}
	return d
}

// PairedReceipt records strictly non-sensitive metadata from the last verified
// Quest pairing so the desktop UI preserves wireless-ready state across restarts.
// Credentials (Bilibili cookies, AVM tokens) are NEVER stored here.
type PairedReceipt struct {
	Serial        string `json:"serial,omitempty"`
	Model         string `json:"model,omitempty"`
	AvmOrigin     string `json:"avm_origin,omitempty"`
	SpatialOrigin string `json:"spatial_origin,omitempty"`
	LibraryID     string `json:"library_id,omitempty"`
	AvmEnabled    bool   `json:"avm_enabled,omitempty"`
	PushAvm       bool   `json:"push_avm,omitempty"`
	PushSpatial   bool   `json:"push_spatial,omitempty"`
	PushBilibili  bool   `json:"push_bilibili,omitempty"`
	PairedAt      int64  `json:"paired_at,omitempty"`
}

// Settings holds strictly non-sensitive user preferences.
// Credentials (Bilibili cookies, AVM tokens) are NEVER stored in this file.
type Settings struct {
	StagingID          string         `json:"-"` // read only from avm/.tier4a
	DataRoot           string         `json:"data_root"`
	AvmDbPath          string         `json:"avm_db_path"`
	DesktopID          string         `json:"desktop_id"`
	TargetDeviceSerial string         `json:"target_device_serial,omitempty"`
	LastPairing        *PairedReceipt `json:"last_pairing,omitempty"`
	SpatialDir         string `json:"spatial_dir,omitempty"`
	SpatialModelsDir   string `json:"spatial_models_dir,omitempty"`
	SpatialCacheDir    string `json:"spatial_cache_dir,omitempty"`
	RuntimeHome        string `json:"runtime_home,omitempty"`
	StorageConfirmed   bool   `json:"storage_confirmed,omitempty"`
	SpatialPort        int    `json:"spatial_port,omitempty"`
	AvmDir             string `json:"avm_dir,omitempty"`
	AvmPort            int    `json:"avm_port,omitempty"`
	ABPlayerDir        string `json:"abplayer_dir,omitempty"`
	GitHubRepo         string `json:"github_repo,omitempty"`
	DownloadMirror       bool   `json:"download_mirror"`
	DownloadMirrorManual bool   `json:"download_mirror_manual,omitempty"`
	WheelMirror          string `json:"wheel_mirror,omitempty"`
	PyPIMirror           string `json:"pypi_mirror,omitempty"`
	OnboardingDone     bool   `json:"onboarding_done,omitempty"`
	LibraryDisabled    bool   `json:"library_disabled,omitempty"` // skip auto-starting the library
	AvmEnabled         bool   `json:"avm_enabled"`                // show AVM 片匣 in headset (shares AVM origin & token)
	LibraryFolder      string `json:"library_folder,omitempty"`   // legacy import suggestion; AVM owns the list
	SpatialSyncPending bool   `json:"spatial_sync_pending,omitempty"`
	GpuProfile         string `json:"gpu_profile,omitempty"` // auto | ultra | balanced | lite
	PhotoModel         string `json:"photo_model,omitempty"`
	PreferredLAN       string `json:"preferred_lan,omitempty"`
	PreferredAdapter   string `json:"preferred_lan_adapter,omitempty"`
	PushBilibili       bool   `json:"push_bilibili"`
	PushAvm            bool                 `json:"push_avm"`
	PushSpatial        bool                 `json:"push_spatial"`
	PushExternal       bool                 `json:"push_external,omitempty"`
	ExternalSource     ExternalSourceConfig `json:"external_source,omitempty"`
	CloudDriveEnabled  bool                 `json:"cloud_drive_enabled"`
	EmbyEnabled        bool                 `json:"emby_enabled"`
	PushCloudDrives    bool                 `json:"push_cloud_drives,omitempty"`
	PushEmbyServers    bool                 `json:"push_emby_servers,omitempty"`
	CloudDrives        []CloudDriveConfig   `json:"cloud_drives,omitempty"`
	EmbyServers        []EmbyServerConfig   `json:"emby_servers,omitempty"`
	AdbPath            string `json:"adb_path,omitempty"`
	LastLocalAPK       string `json:"last_local_apk,omitempty"`
	LastUpdateCheck    int64  `json:"last_update_check,omitempty"`
	CloseToTray        bool   `json:"close_to_tray"`
}

// DefaultSettings returns clean, zero-sensitive defaults and probes sibling directories
// relative to the current executable or working directory.
func DefaultSettings() Settings {
	return defaults(false)
}

func defaults(bundled bool) Settings {
	s := Settings{
		DataRoot:     AppDataDir(),
		AvmDbPath:    AvmDB(),
		DesktopID:    NewUUID(),
		SpatialPort:  portFromEnv("SPATIAL_PORT", DefaultSpatialPort),
		AvmPort:      portFromEnv("AVM_PORT", DefaultAvmPort),
		GitHubRepo:     DefaultGitHubRepo,
		DownloadMirror: !sysproxy.HasProxy(),
		GpuProfile:     "auto",
		PhotoModel:     "v3",
		PushBilibili:      true,
		PushAvm:           true,
		CloudDriveEnabled: true,
		EmbyEnabled:       true,
		CloseToTray:       true,
	}
	if bundled {
		s.AvmDir = filepath.Join(s.DataRoot, "services", "avm")
		s.SpatialDir = filepath.Join(s.DataRoot, "services", "spatial")
	} else {
		s.AutoDiscoverSiblings()
	}
	return s
}

func (s Settings) Staging() bool { return s.StagingID != "" }

func NormalizePhotoModel(value string) string {
	if strings.EqualFold(strings.TrimSpace(value), "v2") {
		return "v2"
	}
	return "v3"
}

// GpuProfiles are the SPATIAL_GPU_PROFILE values the 3D service accepts.
var GpuProfiles = []string{"auto", "ultra", "balanced", "lite"}

func NormalizeGpuProfile(mode string) string {
	mode = strings.ToLower(strings.TrimSpace(mode))
	for _, p := range GpuProfiles {
		if p == mode {
			return p
		}
	}
	return "auto"
}

// DefaultLibraryFolder is the user's Videos folder.
func DefaultLibraryFolder() string {
	home, err := os.UserHomeDir()
	if err != nil || home == "" {
		return ""
	}
	return filepath.Join(home, "Videos")
}

func (s Settings) BindHost() string {
	if s.Staging() {
		return "127.0.0.1"
	}
	return "0.0.0.0"
}

// AppDataDir is shared by the desktop and both Python services.
func AppDataDir() string {
	if override := strings.TrimSpace(os.Getenv("ABPLAYER_DATA_DIR")); override != "" {
		if abs, err := filepath.Abs(override); err == nil {
			return abs
		}
	}
	base := strings.TrimSpace(os.Getenv("LOCALAPPDATA"))
	if base == "" {
		home, _ := os.UserHomeDir()
		base = filepath.Join(home, ".local", "share")
	}
	return filepath.Join(base, "ABPlayer")
}

func ConfigDir() string          { return filepath.Join(AppDataDir(), "config") }
func AvmDir() string             { return filepath.Join(AppDataDir(), "avm") }
func AvmDB() string              { return filepath.Join(AvmDir(), "library.db") }
func SpatialDir() string         { return filepath.Join(AppDataDir(), "spatial") }
func RuntimeDir() string         { return filepath.Join(RuntimeHome(), "runtime") }
func VenvDir(name string) string { return filepath.Join(RuntimeHome(), "venvs", name) }

// SettingsPath returns the full path of the non-sensitive JSON settings file.
func SettingsPath() string {
	return filepath.Join(ConfigDir(), "settings.json")
}

// Load reads persisted non-sensitive settings, falling back to clean defaults.
func Load() (Settings, error) {
	return LoadDesktop(false)
}

// Older releases let users pick a media folder as the service source. Only
// keep an explicit checkout if both its entry point and dependency list work.
func usableServiceSource(dir string, files ...string) bool {
	if !filepath.IsAbs(dir) {
		return false
	}
	for _, name := range files {
		path := filepath.Join(dir, name)
		if info, err := os.Stat(path); err != nil || !info.Mode().IsRegular() || info.Size() == 0 {
			return false
		}
		f, err := os.Open(path)
		if err != nil {
			return false
		}
		f.Close()
	}
	return true
}

// A release launched from inside a checkout must still extract and use
// its embedded services unless a working source directory was saved.
func LoadDesktop(bundled bool) (Settings, error) {
	s := defaults(bundled)
	marker, markerErr := os.ReadFile(filepath.Join(AvmDir(), ".tier4a"))
	if !os.IsNotExist(markerErr) {
		// A marked snapshot never inherits the workstation's development
		// ports, code paths, model/cache overrides or account preferences.
		s.StagingID = strings.TrimSpace(string(marker))
		if !ValidUUID(s.StagingID) {
			s.StagingID = "invalid"
		}
		s.AvmPort, s.SpatialPort = 28770, 28790
		s.SpatialCacheDir = filepath.Join(SpatialDir(), "cache")
		s.SpatialModelsDir = filepath.Join(SpatialDir(), "models")
		s.StorageConfirmed, s.PushBilibili = true, false
		s.AvmEnabled = true
		s.PushSpatial = true
		s.OnboardingDone = true
		s.CloseToTray = false
	}
	data, err := os.ReadFile(SettingsPath())
	if err != nil {
		if os.IsNotExist(err) {
			return s, nil
		}
		return s, err
	}
	var disk struct {
		Settings
		DownloadMirror *bool `json:"download_mirror"`
		AvmEnabled        *bool `json:"avm_enabled"`
		CloudDriveEnabled *bool `json:"cloud_drive_enabled"`
		EmbyEnabled       *bool `json:"emby_enabled"`
		CloseToTray       *bool `json:"close_to_tray"`
		LocalOnly      bool  `json:"local_only"`
	}
	if err := json.Unmarshal(data, &disk); err != nil {
		return s, err
	}
	if s.Staging() {
		if ValidUUID(disk.DesktopID) {
			s.DesktopID = disk.DesktopID
		}
		return s, nil
	}
	// An explicit development root must not inherit another installation's DB.
	if strings.TrimSpace(os.Getenv("ABPLAYER_DATA_DIR")) == "" && filepath.IsAbs(disk.DataRoot) {
		s.DataRoot = filepath.Clean(disk.DataRoot)
		s.AvmDbPath = filepath.Join(s.DataRoot, "avm", "library.db")
	}
	if strings.EqualFold(filepath.Clean(disk.DataRoot), s.DataRoot) {
		if filepath.IsAbs(disk.AvmDbPath) {
			s.AvmDbPath = filepath.Clean(disk.AvmDbPath)
		}
		if filepath.IsAbs(disk.SpatialModelsDir) {
			s.SpatialModelsDir = filepath.Clean(disk.SpatialModelsDir)
		}
		if filepath.IsAbs(disk.SpatialCacheDir) {
			s.SpatialCacheDir = filepath.Clean(disk.SpatialCacheDir)
		}
		s.RuntimeHome = disk.RuntimeHome
		s.StorageConfirmed = disk.StorageConfirmed
		// The old guide wrote Videos even when the user never chose a folder.
		if filepath.IsAbs(disk.LibraryFolder) && !strings.EqualFold(filepath.Clean(disk.LibraryFolder), DefaultLibraryFolder()) {
			s.LibraryFolder = filepath.Clean(disk.LibraryFolder)
		}
	}
	if ValidUUID(disk.DesktopID) {
		s.DesktopID = disk.DesktopID
	}
	if serial := strings.TrimSpace(disk.TargetDeviceSerial); !IsWirelessDeviceSerial(serial) {
		s.TargetDeviceSerial = serial
	}
	if lp := disk.LastPairing; lp != nil {
		if serial := strings.TrimSpace(lp.Serial); serial != "" && !IsWirelessDeviceSerial(serial) {
			cp := *lp
			cp.Serial = serial
			cp.Model = strings.TrimSpace(cp.Model)
			cp.AvmOrigin = strings.TrimSpace(cp.AvmOrigin)
			cp.SpatialOrigin = strings.TrimSpace(cp.SpatialOrigin)
			cp.LibraryID = strings.TrimSpace(cp.LibraryID)
			s.LastPairing = &cp
		}
	}
	if disk.SpatialPort > 0 {
		s.SpatialPort = portFromEnv("SPATIAL_PORT", disk.SpatialPort)
	}
	if disk.AvmPort > 0 {
		s.AvmPort = portFromEnv("AVM_PORT", disk.AvmPort)
	}
	migrated := disk.LocalOnly
	serviceDir := func(saved, fallback string, files ...string) string {
		saved = strings.TrimSpace(saved)
		if saved == "" || strings.EqualFold(filepath.Clean(saved), fallback) {
			return fallback
		}
		if bundled && !usableServiceSource(saved, files...) {
			migrated = true
			return fallback
		}
		return saved
	}
	s.SpatialDir = serviceDir(disk.SpatialDir, s.SpatialDir, "spatial_3d_server/app.py", "requirements.txt")
	s.AvmDir = serviceDir(disk.AvmDir, s.AvmDir, "run.py", "app/cli.py", "requirements.txt")
	if strings.TrimSpace(disk.ABPlayerDir) != "" {
		s.ABPlayerDir = disk.ABPlayerDir
	}
	if strings.TrimSpace(disk.GitHubRepo) != "" {
		s.GitHubRepo = disk.GitHubRepo
	}
	if disk.DownloadMirror != nil {
		s.DownloadMirror = *disk.DownloadMirror
	}
	s.DownloadMirrorManual = disk.DownloadMirrorManual
	s.WheelMirror, s.PyPIMirror = disk.WheelMirror, disk.PyPIMirror
	s.OnboardingDone = disk.OnboardingDone
	s.LibraryDisabled = disk.LibraryDisabled
	if disk.AvmEnabled != nil {
		s.AvmEnabled = *disk.AvmEnabled
	} else if disk.OnboardingDone && !disk.LibraryDisabled {
		// Legacy settings.json predates avm_enabled; keep AVM enabled for existing onboarded users.
		s.AvmEnabled = true
		migrated = true
	}
	s.SpatialSyncPending = disk.SpatialSyncPending
	s.GpuProfile = NormalizeGpuProfile(disk.GpuProfile)
	s.PhotoModel = NormalizePhotoModel(disk.PhotoModel)
	s.PreferredLAN = strings.TrimSpace(disk.PreferredLAN)
	s.PreferredAdapter = strings.TrimSpace(disk.PreferredAdapter)
	s.PushBilibili = disk.PushBilibili
	s.PushAvm = disk.PushAvm
	s.PushSpatial = disk.PushSpatial
	s.PushExternal = disk.PushExternal
	ext := disk.ExternalSource
	ext.Name = strings.TrimSpace(ext.Name)
	ext.Origin = strings.TrimRight(strings.TrimSpace(ext.Origin), "/")
	if ext.Origin != "" || ext.Name != "" || ext.Dialect != "" || ext.AuthMode != "" {
		ext.Dialect = NormalizeExternalDialect(ext.Dialect)
		ext.AuthMode = NormalizeExternalAuthMode(ext.AuthMode)
		s.ExternalSource = ext
	}
	if disk.CloudDriveEnabled != nil {
		s.CloudDriveEnabled = *disk.CloudDriveEnabled
	}
	if disk.EmbyEnabled != nil {
		s.EmbyEnabled = *disk.EmbyEnabled
	}
	s.PushCloudDrives = disk.PushCloudDrives
	s.PushEmbyServers = disk.PushEmbyServers
	if len(disk.CloudDrives) > 0 {
		s.CloudDrives = append([]CloudDriveConfig(nil), disk.CloudDrives...)
	}
	if len(disk.EmbyServers) > 0 {
		s.EmbyServers = append([]EmbyServerConfig(nil), disk.EmbyServers...)
	}
	s.AdbPath = strings.TrimSpace(disk.AdbPath)
	s.LastLocalAPK = strings.TrimSpace(disk.LastLocalAPK)
	if disk.LastUpdateCheck > 0 {
		s.LastUpdateCheck = disk.LastUpdateCheck
	}
	if disk.CloseToTray != nil {
		s.CloseToTray = *disk.CloseToTray
	}
	if !bundled {
		s.AutoDiscoverSiblings()
	}
	if migrated {
		// Persist legacy setting upgrades and repaired service paths together.
		_ = Save(s)
	}
	return s, nil
}

var saveMu sync.Mutex

// Save atomically persists non-sensitive settings to AppDataDir.
func Save(s Settings) error {
	// Preserve the snapshot creator's sanitized launch settings.
	if s.Staging() {
		return nil
	}
	saveMu.Lock()
	defer saveMu.Unlock()
	dir := ConfigDir()
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return err
	}
	raw, err := json.MarshalIndent(s, "", "  ")
	if err != nil {
		return err
	}
	tmp := SettingsPath() + ".tmp"
	if err := os.WriteFile(tmp, raw, 0o600); err != nil {
		return err
	}
	return os.Rename(tmp, SettingsPath())
}

// AutoDiscoverSiblings probes only the distribution checkout's module paths.
func (s *Settings) AutoDiscoverSiblings() {
	roots := candidateWorkspaceRoots()
	if s.SpatialDir == "" || !dirExists(s.SpatialDir) {
		s.SpatialDir = findSibling(roots, filepath.Join("services", "spatial"), "pyproject.toml")
	}
	if s.AvmDir == "" || !dirExists(s.AvmDir) {
		s.AvmDir = findSibling(roots, filepath.Join("services", "avm"), "run.py")
	}
	if s.ABPlayerDir == "" || !dirExists(s.ABPlayerDir) {
		s.ABPlayerDir = findSibling(roots, "quest-apk", "ProjectSettings")
	}
}

func candidateWorkspaceRoots() []string {
	seen := map[string]bool{}
	var roots []string
	add := func(p string) {
		if p == "" {
			return
		}
		abs, err := filepath.Abs(p)
		if err != nil {
			return
		}
		for cur := abs; ; cur = filepath.Dir(cur) {
			if !seen[cur] {
				seen[cur] = true
				roots = append(roots, cur)
			}
			parent := filepath.Dir(cur)
			if parent == cur || len(roots) >= 8 {
				break
			}
		}
	}
	if cwd, err := os.Getwd(); err == nil {
		add(cwd)
	}
	if exe, err := os.Executable(); err == nil {
		add(filepath.Dir(exe))
	}
	return roots
}

func findSibling(roots []string, name, marker string) string {
	for _, root := range roots {
		candidate := filepath.Join(root, name)
		if marker == "" {
			if dirExists(candidate) {
				return candidate
			}
			continue
		}
		if _, err := os.Stat(filepath.Join(candidate, marker)); err == nil {
			return candidate
		}
	}
	return ""
}

const DefaultReleaseRepo = "qy4747/abplayer-monorepo"

func ReleaseRepo(s string) string {
	if repo := strings.TrimSpace(s); repo != "" {
		return repo
	}
	return DefaultReleaseRepo
}

func dirExists(p string) bool {
	info, err := os.Stat(p)
	return err == nil && info.IsDir()
}

// LANAddress describes a local IPv4 interface suitable for Quest 3 LAN communication.
type LANAddress struct {
	IP        string
	Interface string
	AdapterID string
	Prefix    netip.Prefix
	Virtual   bool
	Priority  int
}

type lanAdapter struct {
	id, description string
	gateway         bool
}

// DetectLANAddresses discovers local IPv4 addresses, ranking real Ethernet/Wi-Fi LAN adapters
// ahead of virtual proxy/TUN/WSL adapters (e.g. 198.18.0.0/15, vEthernet, Clash/mihomo).
func DetectLANAddresses() []LANAddress {
	ifaces, err := net.Interfaces()
	if err != nil {
		return nil
	}
	adapters := lanAdapters()
	var out []LANAddress
	for _, iface := range ifaces {
		if iface.Flags&net.FlagUp == 0 || iface.Flags&net.FlagLoopback != 0 {
			continue
		}
		adapter := adapters[iface.Index]
		if adapter.id == "" {
			adapter.id = iface.Name
		}
		addrs, err := iface.Addrs()
		if err != nil {
			continue
		}
		for _, a := range addrs {
			ipNet, ok := a.(*net.IPNet)
			if !ok || ipNet.IP == nil {
				continue
			}
			ip4 := ipNet.IP.To4()
			if ip4 == nil || !ip4.IsGlobalUnicast() {
				continue
			}
			virt := isVirtualInterface(iface.Name+" "+adapter.description, ip4)
			prio := scoreLANIP(ip4, iface.Name, virt)
			if adapter.gateway && !virt {
				prio += 60
			}
			bits, _ := ipNet.Mask.Size()
			out = append(out, LANAddress{
				IP:        ip4.String(),
				Interface: iface.Name,
				AdapterID: adapter.id,
				Prefix:    netip.PrefixFrom(netip.AddrFrom4([4]byte(ip4)), bits),
				Virtual:   virt,
				Priority:  prio,
			})
		}
	}
	sort.SliceStable(out, func(i, j int) bool {
		if out[i].Priority != out[j].Priority {
			return out[i].Priority > out[j].Priority
		}
		return out[i].Prefix.Addr().Less(out[j].Prefix.Addr())
	})
	return out
}

// A saved IP alone is a legacy preference. Once bound, follow the adapter across DHCP changes.
func (s Settings) PinnedLAN(addrs []LANAddress) LANAddress {
	var pinned LANAddress
	for _, a := range addrs {
		if s.PreferredAdapter != "" && a.AdapterID != s.PreferredAdapter {
			continue
		}
		if a.IP == s.PreferredLAN {
			return a
		}
		if s.PreferredAdapter != "" && pinned.IP == "" {
			pinned = a
		}
	}
	return pinned
}

func (s Settings) SyncLANIP(addrs []LANAddress, wifi netip.Prefix) string {
	if pinned := s.PinnedLAN(addrs); pinned.IP != "" {
		return pinned.IP
	}
	// Keep the verified endpoint when USB disappears, only while it is still local.
	var verified string
	if lp := s.LastPairing; lp != nil && (s.TargetDeviceSerial == "" || lp.Serial == s.TargetDeviceSerial) {
		origin := lp.AvmOrigin
		if !lp.PushAvm {
			origin = lp.SpatialOrigin
		}
		if u, err := url.Parse(origin); err == nil {
			verified = u.Hostname()
		}
	}
	var sameNetwork, previous string
	for _, a := range addrs {
		if a.IP == verified {
			previous = a.IP
		}
		if wifi.Contains(a.Prefix.Addr()) && a.Prefix.Contains(wifi.Addr()) && a.Prefix.Addr() != wifi.Addr() {
			if a.IP == verified {
				return a.IP
			}
			if sameNetwork == "" {
				sameNetwork = a.IP
			}
		}
	}
	if sameNetwork != "" {
		return sameNetwork
	}
	if previous != "" {
		return previous
	}
	if len(addrs) > 0 {
		return addrs[0].IP
	}
	return "127.0.0.1"
}

func isVirtualInterface(name string, ip4 net.IP) bool {
	lower := strings.ToLower(name)
	for _, kw := range []string{
		"vethernet", "wsl", "hyper-v", "vmware", "virtualbox", "vbox",
		"utun", "tun", "tap", "wintun", "clash", "mihomo", "sing-box",
		"tailscale", "zerotier", "wireguard", "docker", "loopback", "meta",
	} {
		if strings.Contains(lower, kw) {
			return true
		}
	}
	// RFC 2544 benchmark / common proxy TUN range 198.18.0.0/15
	if ip4[0] == 198 && (ip4[1] == 18 || ip4[1] == 19) {
		return true
	}
	// Carrier-grade NAT 100.64.0.0/10 (Tailscale, VPNs)
	if ip4[0] == 100 && ip4[1] >= 64 && ip4[1] <= 127 {
		return true
	}
	return false
}

func scoreLANIP(ip4 net.IP, name string, virtual bool) int {
	score := 0
	if !virtual {
		score += 100
	}
	// Typical home/office LAN ranges
	if ip4[0] == 192 && ip4[1] == 168 {
		score += 40
	} else if ip4[0] == 10 {
		score += 30
	} else if ip4[0] == 172 && ip4[1] >= 16 && ip4[1] <= 31 {
		score += 20
	}
	lower := strings.ToLower(name)
	if strings.Contains(lower, "wi-fi") || strings.Contains(lower, "wlan") || strings.Contains(lower, "ethernet") || strings.Contains(lower, "以太网") {
		score += 15
	}
	return score
}

// IsWirelessDeviceSerial reports whether an ADB device serial represents a TCP/IP or mDNS wireless endpoint.
func IsWirelessDeviceSerial(serial string) bool {
	s := strings.ToLower(strings.TrimSuffix(strings.TrimSpace(serial), "."))
	return strings.Contains(s, ":") || strings.HasSuffix(s, "._tcp") || strings.Contains(s, "._adb-tls-") || strings.Contains(s, "._adb._tcp")
}
