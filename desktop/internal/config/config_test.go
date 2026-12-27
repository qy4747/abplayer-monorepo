package config

import (
	"encoding/json"
	"net"
	"net/netip"
	"os"
	"path/filepath"
	"testing"
)

func TestBindHostAlwaysLANAndMigratesLegacyLocalOnly(t *testing.T) {
	if (Settings{}).BindHost() != "0.0.0.0" {
		t.Fatal("normal mode must always bind 0.0.0.0")
	}
	if (Settings{StagingID: NewUUID()}).BindHost() != "127.0.0.1" {
		t.Fatal("staging snapshot must remain bound to 127.0.0.1")
	}
	tmp := t.TempDir()
	t.Setenv("ABPLAYER_DATA_DIR", tmp)
	if err := os.MkdirAll(ConfigDir(), 0o700); err != nil {
		t.Fatal(err)
	}
	legacy := `{"desktop_id":"550e8400-e29b-41d4-a716-446655440000","local_only":true,"onboarding_done":true}`
	if err := os.WriteFile(SettingsPath(), []byte(legacy), 0o600); err != nil {
		t.Fatal(err)
	}
	got, err := LoadDesktop(true)
	if err != nil || got.BindHost() != "0.0.0.0" || !got.OnboardingDone {
		t.Fatalf("legacy local_only config not migrated to LAN mode: %+v %v", got, err)
	}
	migrated, err := os.ReadFile(SettingsPath())
	if err != nil {
		t.Fatal(err)
	}
	var raw map[string]any
	if err := json.Unmarshal(migrated, &raw); err != nil {
		t.Fatal(err)
	}
	if _, exists := raw["local_only"]; exists {
		t.Fatalf("legacy local_only key survived migration: %s", string(migrated))
	}
	if !got.AvmEnabled {
		t.Fatalf("legacy onboarded config without avm_enabled should preserve AvmEnabled=true: %+v", got)
	}
}

func TestAvmEnabledLegacyUpgradeAndExplicitFalse(t *testing.T) {
	t.Run("legacy onboarded config defaults AvmEnabled true and persists", func(t *testing.T) {
		t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
		if err := os.MkdirAll(ConfigDir(), 0o700); err != nil {
			t.Fatal(err)
		}
		legacy := `{"desktop_id":"550e8400-e29b-41d4-a716-446655440000","onboarding_done":true,"library_disabled":false}`
		if err := os.WriteFile(SettingsPath(), []byte(legacy), 0o600); err != nil {
			t.Fatal(err)
		}
		got, err := LoadDesktop(true)
		if err != nil || !got.AvmEnabled {
			t.Fatalf("legacy onboarded user lost AvmEnabled: %+v %v", got, err)
		}
		rawBytes, err := os.ReadFile(SettingsPath())
		if err != nil {
			t.Fatal(err)
		}
		var raw map[string]any
		if err := json.Unmarshal(rawBytes, &raw); err != nil {
			t.Fatal(err)
		}
		if v, ok := raw["avm_enabled"]; !ok || v != true {
			t.Fatalf("migrated settings did not persist avm_enabled=true: %s", string(rawBytes))
		}
	})
	t.Run("legacy library-disabled config keeps AvmEnabled false", func(t *testing.T) {
		t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
		if err := os.MkdirAll(ConfigDir(), 0o700); err != nil {
			t.Fatal(err)
		}
		legacy := `{"desktop_id":"550e8400-e29b-41d4-a716-446655440000","onboarding_done":true,"library_disabled":true}`
		if err := os.WriteFile(SettingsPath(), []byte(legacy), 0o600); err != nil {
			t.Fatal(err)
		}
		got, err := LoadDesktop(true)
		if err != nil || got.AvmEnabled {
			t.Fatalf("legacy library_disabled user unexpectedly got AvmEnabled=true: %+v %v", got, err)
		}
	})
	t.Run("explicit false is serialized without omitempty and preserved on reload", func(t *testing.T) {
		t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
		cfg := DefaultSettings()
		cfg.OnboardingDone = true
		cfg.LibraryDisabled = false
		cfg.AvmEnabled = false
		if err := Save(cfg); err != nil {
			t.Fatal(err)
		}
		rawBytes, err := os.ReadFile(SettingsPath())
		if err != nil {
			t.Fatal(err)
		}
		var raw map[string]any
		if err := json.Unmarshal(rawBytes, &raw); err != nil {
			t.Fatal(err)
		}
		if v, ok := raw["avm_enabled"]; !ok || v != false {
			t.Fatalf("explicit AvmEnabled=false must be written to JSON: %s", string(rawBytes))
		}
		reloaded, err := LoadDesktop(true)
		if err != nil || reloaded.AvmEnabled {
			t.Fatalf("explicit AvmEnabled=false turned true on reload: %+v %v", reloaded, err)
		}
	})
}

func TestLastPairingPersistsAcrossReload(t *testing.T) {
	t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
	cfg := DefaultSettings()
	cfg.OnboardingDone = true
	cfg.TargetDeviceSerial = "2G0YC1ZF800001"
	cfg.LastPairing = &PairedReceipt{
		Serial:        "2G0YC1ZF800001",
		Model:         "Meta Quest 3",
		AvmOrigin:     "http://10.0.0.25:8770",
		SpatialOrigin: "http://10.0.0.25:8790",
		LibraryID:     "lib-1",
		AvmEnabled:    true,
		PushAvm:       true,
		PushSpatial:   true,
		PairedAt:      1700000000,
	}
	if err := Save(cfg); err != nil {
		t.Fatal(err)
	}
	reloaded, err := LoadDesktop(true)
	if err != nil {
		t.Fatal(err)
	}
	if reloaded.LastPairing == nil || *reloaded.LastPairing != *cfg.LastPairing {
		t.Fatalf("LastPairing lost on LoadDesktop reload: got=%+v want=%+v", reloaded.LastPairing, cfg.LastPairing)
	}
	// Reject wireless ADB serials if ever injected into disk JSON.
	cfg.LastPairing.Serial = "192.168.1.40:5555"
	if err := Save(cfg); err != nil {
		t.Fatal(err)
	}
	reloaded, err = LoadDesktop(true)
	if err != nil || reloaded.LastPairing != nil {
		t.Fatalf("wireless serial LastPairing must be rejected on load: %+v %v", reloaded.LastPairing, err)
	}
}

func TestBundledServicePathsRecoverOnlyInvalidOverrides(t *testing.T) {
	root := t.TempDir()
	t.Setenv("ABPLAYER_DATA_DIR", root)
	cfg, err := LoadDesktop(true)
	if err != nil {
		t.Fatal(err)
	}
	defaultAVM, defaultSpatial := cfg.AvmDir, cfg.SpatialDir
	media, custom := t.TempDir(), t.TempDir()
	cfg.AvmDir, cfg.SpatialDir = media, custom
	cfg.LibraryFolder = media
	cfg.AvmDbPath = filepath.Join(root, "avm", "existing.db")
	cfg.SpatialCacheDir = filepath.Join(root, "cache")
	cfg.SpatialModelsDir = filepath.Join(root, "models")
	cfg.LibraryDisabled = true
	if err := os.Mkdir(filepath.Join(custom, "spatial_3d_server"), 0o700); err != nil {
		t.Fatal(err)
	}
	for _, name := range []string{"spatial_3d_server/app.py", "requirements.txt"} {
		if err := os.WriteFile(filepath.Join(custom, name), []byte("custom"), 0o600); err != nil {
			t.Fatal(err)
		}
	}
	if err := Save(cfg); err != nil {
		t.Fatal(err)
	}
	if dev, err := LoadDesktop(false); err != nil || dev.AvmDir != media {
		t.Fatalf("development override lost: %q, %v", dev.AvmDir, err)
	}
	got, err := LoadDesktop(true)
	if err != nil || got.AvmDir != defaultAVM || got.SpatialDir != custom {
		t.Fatalf("wrong service selection: %q %q, %v", got.AvmDir, got.SpatialDir, err)
	}
	var saved Settings
	raw, err := os.ReadFile(SettingsPath())
	if err != nil || json.Unmarshal(raw, &saved) != nil || saved.AvmDir != defaultAVM ||
		saved.SpatialDir != custom || saved.AvmDbPath != cfg.AvmDbPath || saved.LibraryFolder != media ||
		saved.SpatialCacheDir != cfg.SpatialCacheDir || saved.SpatialModelsDir != cfg.SpatialModelsDir ||
		saved.DesktopID != cfg.DesktopID || !saved.LibraryDisabled {
		t.Fatalf("migration did not preserve unrelated settings: %v", err)
	}
	// A dependency list on its own is not an AVM or Spatial checkout.
	cfg.AvmDir, cfg.SpatialDir = custom, custom
	if err := os.Rename(filepath.Join(custom, "spatial_3d_server"), filepath.Join(custom, "offline")); err != nil {
		t.Fatal(err)
	}
	if err := Save(cfg); err != nil {
		t.Fatal(err)
	}
	if got, err := LoadDesktop(true); err != nil || got.AvmDir != defaultAVM || got.SpatialDir != defaultSpatial {
		t.Fatalf("accepted an unrelated directory: %q %q, %v", got.AvmDir, got.SpatialDir, err)
	}
}

func TestBundledStagingKeepsSeparateIdentityAndStorage(t *testing.T) {
	root := t.TempDir()
	t.Setenv("ABPLAYER_DATA_DIR", root)
	t.Setenv("AVM_PORT", "18770")
	t.Setenv("SPATIAL_PORT", "18790")
	cfg, err := LoadDesktop(true)
	if err != nil || cfg.AvmDir != filepath.Join(root, "services", "avm") || cfg.SpatialDir != filepath.Join(root, "services", "spatial") {
		t.Fatal("bundled executable inherited a source checkout", err)
	}
	id, desktopID := NewUUID(), cfg.DesktopID
	cfg.RuntimeHome = t.TempDir()
	cfg.AvmDir, cfg.SpatialDir, cfg.AvmDbPath, cfg.SpatialModelsDir = t.TempDir(), t.TempDir(), filepath.Join(t.TempDir(), "other.db"), t.TempDir()
	if err := Save(cfg); err != nil {
		t.Fatal(err)
	}
	if err := os.MkdirAll(AvmDir(), 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(AvmDir(), ".tier4a"), []byte(id), 0600); err != nil {
		t.Fatal(err)
	}
	before, err := os.ReadFile(SettingsPath())
	if err != nil {
		t.Fatal(err)
	}
	stage, err := LoadDesktop(true)
	if err != nil || stage.StagingID != id || stage.DesktopID != desktopID || stage.RuntimeHome != "" ||
		stage.AvmPort != 28770 || stage.SpatialPort != 28790 || stage.BindHost() != "127.0.0.1" ||
		stage.AvmDir != filepath.Join(root, "services", "avm") || stage.SpatialDir != filepath.Join(root, "services", "spatial") ||
		stage.AvmDbPath != AvmDB() || stage.SpatialModelsDir != filepath.Join(SpatialDir(), "models") ||
		stage.PushBilibili || !stage.PushAvm || !stage.AvmEnabled || !stage.PushSpatial {
		t.Fatalf("invalid staging configuration %+v %v", stage, err)
	}
	stage.TargetDeviceSerial = "temporary"
	if err := Save(stage); err != nil {
		t.Fatal(err)
	}
	if after, err := os.ReadFile(SettingsPath()); err != nil || string(after) != string(before) {
		t.Fatal("staging settings were modified", err)
	}
}

func TestSaveLoadSettingsClean(t *testing.T) {
	tmp := t.TempDir()
	t.Setenv("ABPLAYER_DATA_DIR", tmp)
	t.Setenv("AVM_PORT", "")
	t.Setenv("SPATIAL_PORT", "")

	in := DefaultSettings()
	in.TargetDeviceSerial = "test-device"
	in.GitHubRepo = "example/ab-player"
	in.SpatialPort = 8792
	in.AvmPort = 8772
	in.OnboardingDone = true
	in.LibraryDisabled = true
	in.AvmEnabled = true
	in.SpatialSyncPending = true
	in.LibraryFolder = filepath.Join(tmp, "videos")
	in.GpuProfile = "lite"
	in.PhotoModel = "v2"
	in.StorageConfirmed = true
	in.SpatialModelsDir = filepath.Join(tmp, "other", "models")
	in.SpatialCacheDir = filepath.Join(tmp, "other", "cache")
	in.LastUpdateCheck = 1797120000

	if err := Save(in); err != nil {
		t.Fatalf("Save failed: %v", err)
	}
	raw, err := os.ReadFile(SettingsPath())
	if err != nil {
		t.Fatalf("ReadFile failed: %v", err)
	}
	if len(raw) == 0 {
		t.Fatal("expected non-empty settings.json")
	}

	got, err := Load()
	if got.DesktopID != in.DesktopID || !ValidUUID(got.DesktopID) || got.TargetDeviceSerial != "test-device" || got.DataRoot != tmp || got.AvmDbPath != AvmDB() {
		t.Fatal("lost desktop, device or library identity")
	}
	if err != nil {
		t.Fatalf("Load failed: %v", err)
	}
	if got.GitHubRepo != "example/ab-player" || got.SpatialPort != 8792 || got.AvmPort != 8772 ||
		!got.OnboardingDone || !got.LibraryDisabled || !got.AvmEnabled || !got.SpatialSyncPending || got.LibraryFolder != in.LibraryFolder || got.GpuProfile != "lite" {
		t.Fatalf("roundtrip mismatch: %+v", got)
	}
	if got.PhotoModel != "v2" || NormalizePhotoModel("") != "v3" || NormalizePhotoModel("unknown") != "v3" {
		t.Fatal("photo model persistence or fallback")
	}
	if !got.StorageConfirmed || got.SpatialCacheDir != in.SpatialCacheDir || got.SpatialModelsDir != in.SpatialModelsDir || got.LastUpdateCheck != in.LastUpdateCheck {
		t.Fatal("separate storage paths or update check timestamp were not preserved")
	}
	t.Setenv("AVM_PORT", "18770")
	t.Setenv("SPATIAL_PORT", "18790")
	if got, err := Load(); err != nil || got.AvmPort != 18770 || got.SpatialPort != 18790 {
		t.Fatalf("explicit port overrides lost: %+v %v", got, err)
	}
	in.DataRoot = t.TempDir()
	if err := Save(in); err != nil {
		t.Fatal(err)
	}
	if got, err := Load(); err != nil || got.StorageConfirmed || got.SpatialCacheDir != "" || got.SpatialModelsDir != "" || got.LibraryFolder != "" {
		t.Fatalf("isolated root inherited other distribution storage %v %v", got, err)
	}
}

func TestLoadDesktopDropsLegacyWirelessTargetSerial(t *testing.T) {
	for _, legacy := range []string{
		"192.168.1.50:5555",
		"adb-2G0YC1ZF86-abc._adb-tls-connect._tcp",
		"adb-2G0YC1ZF86._adb._tcp.",
	} {
		root := t.TempDir()
		t.Setenv("ABPLAYER_DATA_DIR", root)
		cfg := DefaultSettings()
		cfg.TargetDeviceSerial = legacy
		if err := Save(cfg); err != nil {
			t.Fatal(err)
		}
		got, err := LoadDesktop(false)
		if err != nil {
			t.Fatal(err)
		}
		if got.TargetDeviceSerial != "" {
			t.Fatalf("wireless serial %q survived LoadDesktop as %q", legacy, got.TargetDeviceSerial)
		}
	}
}

func TestDistributionDefaults(t *testing.T) {
	root, err := filepath.Abs("../../..")
	if err != nil {
		t.Fatal(err)
	}
	contract, err := os.ReadFile(filepath.Join(root, "contracts", "schema_version.json"))
	if err != nil {
		t.Fatal(err)
	}
	var schema struct {
		AndroidPackage  string `json:"android_package"`
		PairingScheme   string `json:"pairing_scheme"`
		ProtocolVersion int    `json:"protocol_version"`
	}
	if err := json.Unmarshal(contract, &schema); err != nil || schema.AndroidPackage != DefaultAppID || DefaultAppID == "" || schema.PairingScheme != PairingScheme || schema.ProtocolVersion != ProtocolVersion {
		t.Fatalf("unexpected distribution identity %q: %v", DefaultAppID, err)
	}
	tmp := t.TempDir()
	t.Setenv("LOCALAPPDATA", tmp)
	t.Setenv("ABPLAYER_DATA_DIR", "  ")
	if AppDataDir() != filepath.Join(tmp, "ABPlayer") {
		t.Fatalf("unexpected distribution data dir %q", AppDataDir())
	}
	t.Setenv("ABPLAYER_DATA_DIR", tmp)
	if SettingsPath() != filepath.Join(tmp, "config", "settings.json") ||
		AvmDB() != filepath.Join(tmp, "avm", "library.db") ||
		SpatialDir() != filepath.Join(tmp, "spatial") ||
		VenvDir("avm") != filepath.Join(tmp, "venvs", "avm") {
		t.Fatal("runtime paths escaped the overridden data directory")
	}
	s := DefaultSettings()
	if s.AvmDir != filepath.Join(root, "services", "avm") ||
		s.SpatialDir != filepath.Join(root, "services", "spatial") ||
		s.ABPlayerDir != filepath.Join(root, "quest-apk") || s.GitHubRepo != "" {
		t.Fatalf("unexpected module paths or release source: %+v", s)
	}
}

func TestVirtualInterfaceFiltering(t *testing.T) {
	if !isVirtualInterface("Meta TUN", net.ParseIP("198.18.0.1").To4()) {
		t.Fatal("expected 198.18.0.1 TUN to be marked virtual")
	}
	if !isVirtualInterface("vEthernet (WSL)", net.ParseIP("172.20.10.1").To4()) {
		t.Fatal("expected WSL vEthernet to be marked virtual")
	}
	if isVirtualInterface("Wi-Fi", net.ParseIP("192.168.10.22").To4()) {
		t.Fatal("expected physical Wi-Fi LAN IP to be non-virtual")
	}
	physScore := scoreLANIP(net.ParseIP("192.168.10.22").To4(), "Wi-Fi", false)
	virtScore := scoreLANIP(net.ParseIP("198.18.0.1").To4(), "Clash", true)
	if physScore <= virtScore {
		t.Fatalf("expected physical score (%d) > virtual score (%d)", physScore, virtScore)
	}
}

func TestSyncLANUsesActualPrefixesAndOnlyLocalAddresses(t *testing.T) {
	lans := []LANAddress{
		{IP: "192.168.200.1", Prefix: netip.MustParsePrefix("192.168.200.1/24")},
		{IP: "192.168.5.36", Prefix: netip.MustParsePrefix("192.168.5.36/23")},
		{IP: "192.168.221.1", Prefix: netip.MustParsePrefix("192.168.221.1/24"), Virtual: true},
	}
	cfg := Settings{TargetDeviceSerial: "q", LastPairing: &PairedReceipt{
		Serial: "q", PushAvm: true, AvmOrigin: "http://192.168.200.1:18770",
	}}
	if got := cfg.SyncLANIP(lans, netip.MustParsePrefix("192.168.4.22/23")); got != "192.168.5.36" {
		t.Fatal("headset moved to a new /23 network:", got)
	}
	if got := cfg.SyncLANIP(lans, netip.MustParsePrefix("192.168.4.22/24")); got != "192.168.200.1" {
		t.Fatal("ignored the headset's narrower mask:", got)
	}
	if got := cfg.SyncLANIP(lans[1:], netip.Prefix{}); got != "192.168.5.36" {
		t.Fatal("reused a nonlocal receipt host:", got)
	}
	if got := cfg.SyncLANIP(nil, netip.Prefix{}); got != "127.0.0.1" {
		t.Fatal("expected offline fallback:", got)
	}
}

func TestPinnedLANFollowsAdapterAcrossDHCP(t *testing.T) {
	lans := []LANAddress{{IP: "192.168.200.1", AdapterID: "other"}, {IP: "192.168.5.36", AdapterID: "wired"}}
	cfg := Settings{PreferredLAN: "192.168.5.36"}
	pin := cfg.PinnedLAN(lans)
	if pin.AdapterID != "wired" {
		t.Fatal("lost legacy IP preference")
	}
	cfg.PreferredAdapter = pin.AdapterID
	lans[0].IP, lans[1].IP = pin.IP, "192.168.5.50"
	if got := cfg.SyncLANIP(lans, netip.Prefix{}); got != "192.168.5.50" {
		t.Fatal("another adapter acquired the old address:", got)
	}
	if cfg.PinnedLAN(lans[:1]).IP != "" {
		t.Fatal("adopted another adapter on disconnect")
	}
}

func TestDownloadMirrorDefaultsByProxyAndPersistsManualOff(t *testing.T) {
	clearProxy := func(t *testing.T) {
		for _, k := range []string{"HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"} {
			t.Setenv(k, "")
		}
	}
	t.Run("no-proxy defaults on and respects explicit off", func(t *testing.T) {
		tmp := t.TempDir()
		t.Setenv("ABPLAYER_DATA_DIR", tmp)
		clearProxy(t)
		cfg, err := LoadDesktop(true)
		if err != nil || !cfg.DownloadMirror {
			t.Fatalf("expected DownloadMirror default true without proxy: %+v %v", cfg, err)
		}
		// Legacy settings.json without download_mirror key should still auto-enable.
		if err := os.MkdirAll(ConfigDir(), 0o700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(SettingsPath(), []byte(`{"desktop_id":"`+cfg.DesktopID+`"}`), 0o600); err != nil {
			t.Fatal(err)
		}
		if legacy, err := LoadDesktop(true); err != nil || !legacy.DownloadMirror {
			t.Fatalf("legacy settings without key should auto-enable mirror: %+v %v", legacy, err)
		}
		// Explicitly turning it off must persist across reloads.
		cfg.DownloadMirror = false
		if err := Save(cfg); err != nil {
			t.Fatal(err)
		}
		reloaded, err := LoadDesktop(true)
		if err != nil || reloaded.DownloadMirror {
			t.Fatalf("explicit false was not preserved: %+v %v", reloaded, err)
		}
	})
	t.Run("with-proxy defaults off", func(t *testing.T) {
		t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
		clearProxy(t)
		t.Setenv("HTTPS_PROXY", "http://127.0.0.1:7897")
		cfg, err := LoadDesktop(true)
		if err != nil || cfg.DownloadMirror {
			t.Fatalf("expected DownloadMirror default false with proxy: %+v %v", cfg, err)
		}
	})
}

func TestCloseToTrayDefaultsTrueAndPersistsFalse(t *testing.T) {
	t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
	cfg, err := LoadDesktop(true)
	if err != nil || !cfg.CloseToTray {
		t.Fatalf("expected CloseToTray default true: %+v %v", cfg, err)
	}
	// Legacy settings.json without close_to_tray defaults to true.
	if err := os.MkdirAll(ConfigDir(), 0o700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(SettingsPath(), []byte(`{"desktop_id":"`+cfg.DesktopID+`"}`), 0o600); err != nil {
		t.Fatal(err)
	}
	if legacy, err := LoadDesktop(true); err != nil || !legacy.CloseToTray {
		t.Fatalf("legacy settings without close_to_tray should default true: %+v %v", legacy, err)
	}
	// Explicitly disabling close-to-tray must persist.
	cfg.CloseToTray = false
	if err := Save(cfg); err != nil {
		t.Fatal(err)
	}
	reloaded, err := LoadDesktop(true)
	if err != nil || reloaded.CloseToTray {
		t.Fatalf("explicit CloseToTray=false was not preserved: %+v %v", reloaded, err)
	}
}
