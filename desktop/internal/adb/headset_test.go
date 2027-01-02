package adb

import (
	"bytes"
	"fmt"
	"net/netip"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"ab-player-desktop/internal/config"
	"ab-player-desktop/internal/testapk"
)

func TestPhysicalHeadsets(t *testing.T) {
	list := ParseDevices(`p device model:PICO_Space_Pro
q device model:Meta_Quest_3
Quest_3 device
PICO_Space_Pro device
phone device model:QuestPhone
android device product:panther model:Pixel_7 device:panther
unknown device product:panther device:panther
quest-phone device model:Phone device:eureka
other device product:eureka_sim
old device model:PICO_Neo_3
emu device model:Quest_3 device:ranchu
emulator-5554 device model:PICO_Space_Pro
emulator-5556 device model:Quest_3
s device product:swan model:swan_x86_64 device:pico_spaceos_emulator_x86_64
a device product:swan model:Quest_3 device:swan
b device product:eureka model:PICO_Space_Pro device:eureka
c device product:swan model:B3110 device:panther
d device product:swan model:B3110 device:swan
e unauthorized model:PICO_Space_Pro
f offline model:PICO_Space_Pro
192.0.2.1:5555 device model:PICO_Space_Pro
adb-p._adb-tls-connect._tcp.local. device model:PICO_Space_Pro`)
	if SelectHeadset(list, "") != nil || SelectHeadset(list, "p") != &list[0] ||
		SelectQuest(list, "") != &list[1] || SelectQuest(list, "p") != nil ||
		SelectHeadset(list[1:], "p") != nil || SelectHeadset(list[1:], "") != &list[1] {
		t.Fatal("ambiguous or disconnected target selected")
	}
	for _, d := range list[2:] {
		if d.OnlineHeadset() {
			t.Fatalf("accepted unsupported device: %+v", d)
		}
	}
}

// Run the test executable itself as a strict, serial-aware adb stub. No external
// adb daemon or device is used, even when a real headset is attached.
func TestMain(m *testing.M) {
	trace := os.Getenv("ABPLAYER_TEST_ADB_TRACE")
	if trace == "" {
		os.Exit(m.Run())
	}
	command := strings.Join(os.Args[1:], " ")
	f, err := os.OpenFile(trace, os.O_APPEND|os.O_CREATE|os.O_WRONLY, 0600)
	if err != nil {
		panic(err)
	}
	fmt.Fprintln(f, command)
	f.Close()
	mode := os.Getenv("ABPLAYER_TEST_ADB_MODE")
	switch command {
	case "devices -l":
		if mode != "unplug" {
			fmt.Println("p device product:swan model:B3110 device:swan transport_id:1")
		}
		fmt.Println("q device product:eureka model:Quest_3 device:eureka transport_id:2")
		fmt.Println("192.0.2.1:5555 device product:swan model:B3110 device:swan")
		fmt.Println("emulator-5554 device product:swan model:B3110 device:swan")
	case "-s p shell getprop ro.product.brand":
		if mode == "other-brand" {
			fmt.Println("other")
			return
		}
		fmt.Println("Pico")
		if mode == "failed-brand" {
			os.Exit(1)
		}
	case "-s q shell ip -4 addr show dev wlan0":
		if mode == "no-wifi" {
			os.Exit(1)
		}
		fmt.Println("7: wlan0: <UP> mtu 1500\n    inet 192.168.5.42/23 brd 192.168.5.255 scope global wlan0")
	case "-s p shell dumpsys package 'com.abplayer.vr'", "-s q shell dumpsys package 'com.abplayer.vr'":
		code := os.Getenv("ABPLAYER_TEST_ADB_CODE")
		if mode == "downgrade" {
			code = "2100000000"
		}
		fmt.Println("Package [com.abplayer.vr]\nversionName=" + os.Getenv("ABPLAYER_TEST_ADB_VERSION") + "\nversionCode=" + code)
	case "-s p install -r " + os.Getenv("ABPLAYER_TEST_ADB_FILE"), "-s q install -r " + os.Getenv("ABPLAYER_TEST_ADB_FILE"):
		if mode == "conflict" {
			fmt.Println("Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE]")
			os.Exit(1)
		}
		fmt.Println("Success")
	default:
		fmt.Fprintln(os.Stderr, "unexpected adb command:", command)
		os.Exit(1)
	}
}

func fakeADB(t *testing.T, mode string, version packageVersion) *Client {
	t.Helper()
	bin, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	t.Setenv("GORACE", "atexit_sleep_ms=0")
	t.Setenv("ABPLAYER_TEST_ADB_TRACE", filepath.Join(t.TempDir(), "adb.log"))
	t.Setenv("ABPLAYER_TEST_ADB_MODE", mode)
	t.Setenv("ABPLAYER_TEST_ADB_CODE", fmt.Sprint(version.code))
	t.Setenv("ABPLAYER_TEST_ADB_VERSION", version.name)
	return NewClient(bin)
}

func adbTrace(t *testing.T) string {
	t.Helper()
	trace, err := os.ReadFile(os.Getenv("ABPLAYER_TEST_ADB_TRACE"))
	if err != nil {
		t.Fatal(err)
	}
	return string(trace)
}

func TestWiFiPrefixUsesOnlyAuthorizedUSBHeadset(t *testing.T) {
	client := fakeADB(t, "normal", packageVersion{})
	for _, d := range ParseDevices("q offline model:Quest_3\np unauthorized model:Quest_3\n192.0.2.3:5555 device model:Quest_3\nphone device model:Phone") {
		if client.WiFiPrefix(t.Context(), d).IsValid() {
			t.Fatal("unexpected network for", d.Serial)
		}
	}
	d := Device{Serial: "q", Model: "Quest 3", State: "device"}
	if got := client.WiFiPrefix(t.Context(), d); got != netip.MustParsePrefix("192.168.5.42/23") ||
		adbTrace(t) != "-s q shell ip -4 addr show dev wlan0\n" {
		t.Fatal(got, adbTrace(t))
	}
	t.Setenv("ABPLAYER_TEST_ADB_MODE", "no-wifi")
	if client.WiFiPrefix(t.Context(), d).IsValid() {
		t.Fatal("failed Wi-Fi query returned a network")
	}
}

func TestSwanRequiresBrand(t *testing.T) {
	for _, mode := range []string{"normal", "other-brand", "failed-brand"} {
		t.Run(mode, func(t *testing.T) {
			client := fakeADB(t, mode, packageVersion{config.DefaultAppID, "1.2.3", 24})
			devs, err := client.Devices(t.Context(), config.DefaultAppID)
			if err != nil || len(devs) != 4 {
				t.Fatal(devs, err)
			}
			good := mode == "normal"
			if d := devs[0]; d.IsPico() != good || d.Installed != good || d.Model != "B3110" ||
				(d.DisplayModel() == "PICO Space Pro") != good || d.OnlineQuest() {
				t.Fatal(d)
			}
			if !devs[1].Installed || devs[1].DisplayModel() != "Quest 3" || devs[2].PackageChecked || devs[3].PackageChecked {
				t.Fatal(devs)
			}
			want := "devices -l\n-s p shell getprop ro.product.brand\n"
			if good {
				want += "-s p shell dumpsys package 'com.abplayer.vr'\n"
			}
			if trace := adbTrace(t); trace != want+"-s q shell dumpsys package 'com.abplayer.vr'\n" {
				t.Fatal(trace)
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
		if !d.OnlineHeadset() || d.OnlineQuest() || d.PicoModel() != tc.want || d.DisplayModel() != tc.want || !(Device{Model: tc.want}).IsPico() {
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

func apkFixture(t *testing.T, libs ...string) string {
	t.Helper()
	path := filepath.Join(t.TempDir(), "renamed Quest.apk")
	testapk.Write(t, path, config.DefaultAppID, 24, libs...)
	return path
}

func TestHeadsetInstall(t *testing.T) {
	const pxr, ovr = "lib/arm64-v8a/libPxrPlatform.so", "lib/arm64-v8a/libOVRPlugin.so"
	for _, libs := range [][]string{nil, {pxr, ovr}, {pxr, pxr}, {ovr, ovr}, {"assets/libPxrPlatform.so"}} {
		path := apkFixture(t, libs...)
		if CheckAPKPlatform(path, true) == nil || CheckAPKPlatform(path, false) == nil {
			t.Fatal("ambiguous platform accepted", libs)
		}
	}
	pico, quest := os.Getenv("ABPLAYER_PICO_APK"), os.Getenv("ABPLAYER_QUEST_APK")
	if pico == "" {
		pico = apkFixture(t, pxr)
	}
	if quest == "" {
		quest = apkFixture(t, ovr)
	}
	for _, tc := range []struct{ mode, serial, path, want string }{
		{"pico", "p", pico, ""}, {"quest", "q", quest, ""},
		{"wrong-pico", "p", quest, "PICO 专用"}, {"wrong-quest", "q", pico, "Quest 专用"},
		{"unplug", "p", pico, "未连接"}, {"ambiguous", "", pico, "未连接"},
		{"downgrade", "p", pico, "拒绝降级"}, {"conflict", "p", pico, "同签名"},
	} {
		t.Run(tc.mode, func(t *testing.T) {
			info, err := inspectAPK(tc.path)
			if err != nil || info.pkg != config.DefaultAppID || CheckAPKPlatform(tc.path, tc.path == pico) != nil {
				t.Fatal(info, err)
			}
			client := fakeADB(t, tc.mode, info.packageVersion)
			t.Setenv("ABPLAYER_TEST_ADB_FILE", tc.path)
			err = client.InstallAPK(t.Context(), tc.serial, tc.path, nil)
			trace := adbTrace(t)
			if (tc.want == "" && err != nil) || (tc.want != "" && (err == nil || !strings.Contains(err.Error(), tc.want))) {
				t.Fatal(err, trace)
			}
			install := tc.want == "" || tc.mode == "conflict"
			if strings.Contains(trace, "uninstall") || strings.Contains(trace, " install ") != install ||
				(install && !strings.Contains(trace, "-s "+tc.serial+" install -r "+tc.path+"\n")) ||
				(tc.want == "" && strings.Count(trace, "-s "+tc.serial+" shell dumpsys package") != 2) {
				t.Fatal(trace)
			}
		})
	}
}

func TestADBInstallerKeepsOriginalDownload(t *testing.T) {
	for _, name := range []string{"中文.apk.1", "release.1", "PICO.APK.2", "file.APK", "Quest.1.apk"} {
		t.Run(name, func(t *testing.T) {
			path := filepath.Join(t.TempDir(), name)
			testapk.Write(t, path, config.DefaultAppID, 31, "lib/arm64-v8a/libOVRPlugin.so")
			original, err := os.ReadFile(path)
			if err != nil {
				t.Fatal(err)
			}
			alias, cleanup, err := adbInstallPath(path)
			if err != nil {
				t.Fatal(err)
			}
			got, err := os.ReadFile(alias)
			cleanup()
			if err != nil || !bytes.Equal(original, got) || filepath.Ext(alias) != ".apk" {
				t.Fatal("ADB must receive the same APK under a compatible name", alias, err)
			}
			if alias != path {
				if _, err := os.Stat(alias); !os.IsNotExist(err) {
					t.Fatal("staging file leaked", err)
				}
			}
			if got, err := os.ReadFile(path); err != nil || !bytes.Equal(got, original) {
				t.Fatal("source file changed", err)
			}
		})
	}
}
