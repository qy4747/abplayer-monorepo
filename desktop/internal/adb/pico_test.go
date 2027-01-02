package adb

import (
	"archive/zip"
	"context"
	"crypto/sha256"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/avast/apkverifier"

	"ab-player-desktop/internal/apk"
	"ab-player-desktop/internal/config"
)

// The child process acts as a strict stub. These installation tests never
// start the real adb client, even when a developer has a headset attached.
func TestMain(m *testing.M) {
	if os.Getenv("ABPLAYER_INSTALL_FIXTURE") == "" {
		os.Exit(m.Run())
	}
	if err := runInstallFixture(os.Args[1:]); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	os.Exit(0)
}

const fakeBase = "/data/app/~~fixture==/com.abplayer.vr-XYZ==/base.apk"

func runInstallFixture(args []string) error {
	scenario := os.Getenv("ABPLAYER_INSTALL_FIXTURE")
	if trace := os.Getenv("ABPLAYER_FIXTURE_TRACE"); trace != "" {
		f, err := os.OpenFile(trace, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0600)
		if err != nil {
			return err
		}
		if _, err := fmt.Fprintln(f, strings.Join(args, " ")); err != nil {
			f.Close()
			return err
		}
		if err := f.Close(); err != nil {
			return err
		}
	}
	if strings.Join(args, " ") == "devices -l" {
		fmt.Println("swan device product:swan model:B3110 device:swan")
		if scenario == "coexist" {
			fmt.Println("quest device product:eureka model:Quest_3 device:eureka")
			fmt.Println("192.0.2.1:5555 device product:swan model:B3110 device:swan")
			fmt.Println("[2001:db8::1]:5555 device product:eureka model:Quest_3 device:eureka")
			fmt.Println("adb-swan._adb-tls-connect._tcp.local. device product:swan model:B3110 device:swan")
			fmt.Println("adb-quest._adb._tcp.local. device product:panther model:Quest_3S device:panther")
			fmt.Println("emulator-5554 device product:swan model:swan_x86_64 device:pico_spaceos_emulator_x86_64")
		}
		return nil
	}
	if len(args) < 4 || args[0] != "-s" || args[1] != "swan" && !(scenario == "coexist" && args[1] == "quest") {
		return fmt.Errorf("missing exact fixture serial")
	}
	switch strings.Join(args[2:], " ") {
	case "shell getprop ro.product.brand":
		fmt.Println("Pico")
	case "shell dumpsys package 'com.abplayer.vr'":
		fmt.Println("Package [com.abplayer.vr]")
		fmt.Println("versionCode=" + os.Getenv("ABPLAYER_INSTALL_CODE"))
		fmt.Println("versionName=" + os.Getenv("ABPLAYER_INSTALL_VERSION"))
	case "shell pm path 'com.abplayer.vr'":
		fmt.Println("package:" + fakeBase)
		if scenario == "split" {
			fmt.Println("package:/data/app/fixture/split_config.arm64_v8a.apk")
		}
	case "shell sha256sum '" + fakeBase + "'":
		if scenario == "denied" {
			return fmt.Errorf("permission denied")
		}
		hash := os.Getenv("ABPLAYER_INSTALL_DIGEST")
		if scenario == "rewritten" {
			hash = strings.Repeat("0", 64)
		} else if scenario == "invalid" {
			hash = strings.Repeat("z", 64)
		}
		fmt.Println(hash + "  " + fakeBase)
	case "install -r " + os.Getenv("ABPLAYER_PICO_APK"), "install -r " + os.Getenv("ABPLAYER_QUEST_APK"):
		if scenario == "conflict" {
			return fmt.Errorf("Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE]")
		}
		if scenario == "downgrade" {
			return fmt.Errorf("unexpected downgrade")
		}
		fmt.Println("Success")
	default:
		return fmt.Errorf("unexpected fixture command")
	}
	return nil
}

func fakeInstallClient(t *testing.T, scenario string) *Client {
	t.Helper()
	bin, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	t.Setenv("GORACE", "atexit_sleep_ms=0")
	t.Setenv("ABPLAYER_INSTALL_FIXTURE", scenario)
	t.Setenv("ABPLAYER_FIXTURE_TRACE", filepath.Join(t.TempDir(), "commands.txt"))
	return NewClient(bin)
}

func fixtureTrace(t *testing.T) string {
	t.Helper()
	data, err := os.ReadFile(os.Getenv("ABPLAYER_FIXTURE_TRACE"))
	if err != nil {
		t.Fatal(err)
	}
	return string(data)
}

func TestCoexistingUSBAndWireless(t *testing.T) {
	t.Setenv("ABPLAYER_INSTALL_CODE", "12")
	t.Setenv("ABPLAYER_INSTALL_VERSION", "1.2.1+12")
	t.Setenv("ABPLAYER_PICO_EMULATOR_SERIAL", "")
	client := fakeInstallClient(t, "coexist")
	devices, err := client.Devices(t.Context(), config.DefaultAppID)
	if err != nil || len(devices) != 7 || SelectHeadset(devices, "") != nil {
		t.Fatal("automatic selection must stop for two USB headsets", devices, err)
	}
	if SelectHeadset(devices, "swan") != &devices[0] || SelectHeadset(devices, "quest") != &devices[1] ||
		!devices[0].IsPico() || !devices[1].OnlineQuest() || !devices[0].Installed || !devices[1].Installed {
		t.Fatal(devices)
	}
	for _, d := range devices[2:] {
		if d.PackageChecked || SelectHeadset(devices, d.Serial) != nil {
			t.Fatal("wireless duplicate or emulator selected", d)
		}
	}
	if got := fixtureTrace(t); got != "devices -l\n-s swan shell getprop ro.product.brand\n-s swan shell dumpsys package 'com.abplayer.vr'\n-s quest shell dumpsys package 'com.abplayer.vr'\n" {
		t.Fatal("unexpected ADB target or command", got)
	}
}

func TestAmbiguousHeadsetIdentity(t *testing.T) {
	list := ParseDevices(`Quest_3 device
PICO_Space_Pro device
phone device model:QuestPhone
other device product:eureka_sim
a device product:swan model:Quest_3 device:swan
b device product:eureka model:PICO_Space_Pro device:eureka
c device product:swan model:B3110 device:panther
d device model:Quest_3 device:pico_spaceos_emulator_x86_64`)
	for _, d := range list {
		if d.OnlineHeadset() {
			t.Fatalf("insufficient or contradictory identity accepted: %+v", d)
		}
	}
}

func TestDualPlatformSignedInstall(t *testing.T) {
	pico, quest := os.Getenv("ABPLAYER_PICO_APK"), os.Getenv("ABPLAYER_QUEST_APK")
	if pico == "" || quest == "" {
		t.Skip("optional signed PICO and Quest builds")
	}
	// Fixture certificate pins are derived only inside this test binary.
	pin := func(path string) string {
		result, err := apkverifier.Verify(path, nil)
		if err != nil || len(result.SignerCerts) != 1 || len(result.SignerCerts[0]) == 0 {
			t.Fatal("bad fixture signer", err)
		}
		return fmt.Sprintf("%x", sha256.Sum256(result.SignerCerts[0][0].Raw))
	}
	picoPin, questPin := pin(pico), pin(quest)
	if picoPin == questPin {
		t.Fatal("choose two local test packages signed by different keys")
	}
	oldPico, oldQuest, oldProfile := apk.PicoCertSHA256, apk.ReleaseCertSHA256, config.DefaultOutputProfile
	t.Cleanup(func() {
		apk.PicoCertSHA256, apk.ReleaseCertSHA256, config.DefaultOutputProfile = oldPico, oldQuest, oldProfile
	})
	config.DefaultOutputProfile = "pico_space_pro"
	for _, tc := range []struct {
		name, target, path, want string
		wrongPin                 bool
	}{
		{"pico-on-quest", "quest", pico, "Quest 专用 APK", false},
		{"quest-on-pico", "swan", quest, "PICO 专用 APK", false},
		{"wrong-pico-key", "swan", pico, "APK 签名与当前平台不匹配", true},
		{"wrong-quest-key", "quest", quest, "APK 签名与当前平台不匹配", true},
		{"wireless", "192.0.2.1:5555", pico, "未连接或未授权", false},
		{"missing", "absent", quest, "未连接或未授权", false},
		{"ambiguous", "", pico, "未连接或未授权", false},
		{"pico", "swan", pico, "", false},
		{"quest", "quest", quest, "", false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			apk.PicoCertSHA256, apk.ReleaseCertSHA256 = picoPin, questPin
			if tc.wrongPin {
				apk.PicoCertSHA256, apk.ReleaseCertSHA256 = questPin, picoPin
			}
			meta, err := inspectAPK(tc.path)
			if err != nil {
				t.Fatal(err)
			}
			t.Log(meta.pkg, meta.name, meta.code)
			t.Setenv("ABPLAYER_INSTALL_CODE", fmt.Sprint(meta.code))
			t.Setenv("ABPLAYER_INSTALL_VERSION", meta.name)
			if tc.path == pico && tc.want == "" {
				digest, err := apkDigest(tc.path)
				if err != nil {
					t.Fatal(err)
				}
				t.Setenv("ABPLAYER_INSTALL_DIGEST", digest)
			}
			client := fakeInstallClient(t, "coexist")
			receipt, err := client.InstallAPK(t.Context(), tc.target, tc.path, nil)
			trace := fixtureTrace(t)
			if tc.want != "" {
				if err == nil || !strings.Contains(err.Error(), tc.want) || strings.Contains(trace, "install") || strings.Contains(trace, "dumpsys") {
					t.Fatal("should reject before package operations", err, trace)
				}
				return
			}
			if err != nil || receipt.VersionOnly || receipt.Message == "" || strings.Count(trace, " install -r ") != 1 ||
				!strings.Contains(trace, "-s "+tc.target+" install -r "+tc.path+"\n") || strings.Contains(trace, "uninstall") {
				t.Fatal(receipt, err, trace)
			}
		})
	}
}

func TestPicoInstalledBytes(t *testing.T) {
	digest := strings.Repeat("ab", 32)
	t.Setenv("ABPLAYER_INSTALL_DIGEST", digest)
	for _, tc := range []struct{ scenario, want string }{
		{"same", "SHA-256 一致"}, {"rewritten", "无法确认内容一致"},
		{"split", "分包"}, {"denied", "无法读取"}, {"invalid", "无法读取"},
	} {
		t.Run(tc.scenario, func(t *testing.T) {
			client := fakeInstallClient(t, tc.scenario)
			got := client.picoReceipt(context.Background(), "swan", digest)
			if got.VersionOnly != (tc.scenario != "same") || !strings.Contains(got.Message, tc.want) {
				t.Fatal(got)
			}
		})
	}
}

func TestPicoSignedInstall(t *testing.T) {
	path := os.Getenv("ABPLAYER_PICO_APK")
	if path == "" {
		t.Skip("optional signed PICO APK")
	}
	meta, err := inspectAPK(path)
	if err != nil {
		t.Fatal(err)
	}
	digest, err := apkDigest(path)
	if err != nil {
		t.Fatal(err)
	}
	t.Setenv("ABPLAYER_INSTALL_DIGEST", digest)
	t.Setenv("ABPLAYER_INSTALL_VERSION", meta.name)
	for _, scenario := range []string{"same", "rewritten", "conflict", "downgrade"} {
		t.Run(scenario, func(t *testing.T) {
			code := meta.code
			if scenario == "downgrade" {
				code++
			}
			t.Setenv("ABPLAYER_INSTALL_CODE", fmt.Sprint(code))
			got, err := fakeInstallClient(t, scenario).InstallAPK(context.Background(), "swan", path, nil)
			switch scenario {
			case "conflict":
				if err == nil || !strings.Contains(err.Error(), "同签名") || !strings.Contains(err.Error(), "卸载会丢失") ||
					strings.Contains(fixtureTrace(t), "uninstall") || strings.Count(fixtureTrace(t), " install -r ") != 1 {
					t.Fatal("missing signature guidance", err)
				}
			case "downgrade":
				if err == nil || !strings.Contains(err.Error(), "拒绝降级") {
					t.Fatal(err)
				}
			default:
				if err != nil || got.VersionOnly != (scenario == "rewritten") || !strings.Contains(got.Message, "SHA-256") {
					t.Fatal(got, err)
				}
			}
		})
	}
}

func TestPico4Selection(t *testing.T) {
	for _, tc := range []struct{ line, want string }{
		{"product:Phoenix_ovs model:A8110 device:PICOA8110", "PICO 4"},
		{"product:sparrow model:A9210 device:sparrow", "PICO 4 Ultra"},
		{"model:A9210 device:PICOA9210", "PICO 4 Ultra"},
	} {
		d := ParseDevices("usb device " + tc.line)[0]
		if d.OnlineHeadset() {
			t.Fatal("unconfirmed numeric headset model accepted", d)
		}
		d.Brand = "Pico"
		if !d.OnlineHeadset() || d.OnlineQuest() || d.PicoModel() != tc.want || !(Device{Model: tc.want}).IsPico() {
			t.Fatal("headset or saved identity mismatch", d)
		}
	}
	for _, d := range ParseDevices("usb device model:PICO_4\nother device model:PICO_4_Ultra") {
		if !d.OnlineHeadset() || !d.IsPico() {
			t.Fatal(d)
		}
	}
	for _, d := range ParseDevices("bad device model:A9210 device:panther\nphone device model:A8110 device:other\n192.0.2.1:5555 device model:PICO_4\nemulator-5554 device model:PICO_4_Ultra") {
		d.Brand = "Pico"
		if d.OnlineHeadset() {
			t.Fatal(d)
		}
	}
}

func TestSpaceProSelection(t *testing.T) {
	t.Setenv("ABPLAYER_PICO_EMULATOR_SERIAL", "")
	devs := ParseDevices("space device model:PICO_Space_Pro\nquest device model:Quest_3\nphone device model:Android\nold device model:PICO_Neo_3\n192.168.2.2:5555 device model:PICO_Space_Pro\noff offline model:PICO_Space_Pro\nun unauthorized model:PICO_Space_Pro\nemulator-5582 device model:PICO_Space_Pro\nemulator-5584 device model:Quest_3\n")
	if SelectHeadset(devs, "") != nil || SelectHeadset(devs, "space") != &devs[0] ||
		!devs[0].IsPico() || SelectHeadset(devs, "quest") != &devs[1] || devs[1].IsPico() {
		t.Fatal("selection or platform mismatch")
	}
	if SelectHeadset(devs[2:], "") != nil || SelectHeadset(devs[1:], "space") != nil {
		t.Fatal("selected an unauthorized, unsupported or wireless device")
	}
	t.Setenv("ABPLAYER_PICO_EMULATOR_SERIAL", "emulator-5582")
	if SelectHeadset(devs[2:], "") != nil || SelectHeadset(devs, "emulator-5584") != nil {
		t.Fatal("a serial match alone must not enroll an ordinary emulator")
	}
	swan := ParseDevices("usb device product:swan model:B3110 device:swan transport_id:1")[0]
	if swan.OnlineHeadset() {
		t.Fatal("unconfirmed product")
	}
	swan.Brand = "Pico"
	if !swan.OnlineHeadset() || !swan.IsPico() {
		t.Fatal("branded Swan not recognized")
	}
	emu := ParseDevices("emulator-5584 device product:swan model:swan_x86_64 device:pico_spaceos_emulator_x86_64")[0]
	emu.Brand = "Pico"
	if emu.IsPico() || emu.OnlineHeadset() {
		t.Fatal("emulator inherited physical headset eligibility")
	}
	t.Setenv("ABPLAYER_PICO_EMULATOR_SERIAL", emu.Serial)
	if !emu.IsPico() || !emu.OnlineHeadset() {
		t.Fatal("opted-in SpaceOS emulator unavailable")
	}
	emu.Serial = "usb"
	if emu.OnlineHeadset() {
		t.Fatal("emulator selected with unrecognized serial")
	}
}

// This validates an optional real build without opening an ADB connection.
func TestSpaceProBuiltAPK(t *testing.T) {
	path := os.Getenv("ABPLAYER_PICO_APK")
	if path == "" {
		t.Skip("optional Space Pro APK")
	}
	meta, err := inspectAPK(path)
	if err != nil || meta.pkg != "com.abplayer.vr" || meta.code <= 0 {
		t.Fatal("bad APK identity", meta, err)
	}
	t.Logf("%s · %s (%d)", meta.pkg, meta.name, meta.code)
	if err := checkAPKPlatform(path, true); err != nil {
		t.Fatal(err)
	}
	if checkAPKPlatform(path, false) == nil {
		t.Fatal("Space Pro APK allowed on Quest")
	}
}

func TestAPKPlatformGuard(t *testing.T) {
	const pico = "lib/arm64-v8a/libPxrPlatform.so"
	const quest = "lib/arm64-v8a/libOVRPlugin.so"
	for _, tc := range []struct {
		files       []string
		pico, quest bool
	}{
		{[]string{pico}, true, false},
		{[]string{quest}, false, true},
		{[]string{pico, quest}, false, false},
		{[]string{pico, pico}, false, false},
		{[]string{"assets/libPxrPlatform.so"}, false, false},
	} {
		path := filepath.Join(t.TempDir(), "ABPlayer-PICO.apk")
		f, err := os.Create(path)
		if err != nil {
			t.Fatal(err)
		}
		z := zip.NewWriter(f)
		for _, lib := range tc.files {
			w, err := z.Create(lib)
			if err != nil {
				t.Fatal(err)
			}
			if _, err := w.Write([]byte{1}); err != nil {
				t.Fatal(err)
			}
		}
		if err := z.Close(); err != nil {
			t.Fatal(err)
		}
		if err := f.Close(); err != nil {
			t.Fatal(err)
		}
		if (checkAPKPlatform(path, true) == nil) != tc.pico || (checkAPKPlatform(path, false) == nil) != tc.quest {
			t.Fatal("wrong platform result", tc.files)
		}
	}
}
