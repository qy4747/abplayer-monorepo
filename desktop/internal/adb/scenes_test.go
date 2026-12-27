package adb

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"ab-player-desktop/internal/config"
)

func sceneTestCatalog() sceneCatalog {
	return sceneCatalog{
		Protocol: config.ProtocolVersion, Version: sceneProtocol, Package: config.DefaultAppID,
		AppVersion: "1.2.5+34", Unity: "6000.0.85f2", Platform: "quest-android",
		Scenes: []Scene{
			{ID: "cloud-sea", Title: "云海"},
			{ID: "rain-crossing", Title: "对街巨幕", External: true, Bytes: 4,
				SHA256: "88d4266fd4e6338d13b845fcf289579d209c897823b9217da3e161936f031589"},
			{ID: "ink-frame", Title: "漫画格世界", External: true},
		},
	}
}

func TestSceneCatalogContract(t *testing.T) {
	data, err := os.ReadFile("../../../contracts/schema_version.json")
	if err != nil {
		t.Fatal(err)
	}
	var schema sceneCatalog
	if json.Unmarshal(data, &schema) != nil || schema.Version != sceneProtocol {
		t.Fatal("scene protocol drift")
	}
	for name, mutate := range map[string]func(*sceneCatalog){
		"protocol":  func(x *sceneCatalog) { x.Version++ },
		"apk":       func(x *sceneCatalog) { x.AppVersion = "other" },
		"unity":     func(x *sceneCatalog) { x.Unity = "" },
		"platform":  func(x *sceneCatalog) { x.Platform = "pico" },
		"package":   func(x *sceneCatalog) { x.Package = "com.abplayer.xr" },
		"id":        func(x *sceneCatalog) { x.Scenes[0].ID = "../other" },
		"shell":     func(x *sceneCatalog) { x.Scenes[0].ID = "a; echo" },
		"duplicate": func(x *sceneCatalog) { x.Scenes[0].ID = x.Scenes[1].ID },
		"reserved":  func(x *sceneCatalog) { x.Scenes[0].ID = "passthrough" },
		"digest":    func(x *sceneCatalog) { x.Scenes[1].SHA256 = "00" },
		"size":      func(x *sceneCatalog) { x.Scenes[1].Bytes = -1 },
	} {
		index := sceneTestCatalog()
		mutate(&index)
		b, _ := json.Marshal(index)
		if _, err := parseSceneCatalog(string(b), sceneTestCatalog().AppVersion); err == nil {
			t.Errorf("accepted %s", name)
		}
	}
	// External scenes without pinned APK bytes/sha256 remain valid.
	unpinned := sceneTestCatalog()
	unpinned.Scenes[1].Bytes = 0
	unpinned.Scenes[1].SHA256 = ""
	if b, _ := json.Marshal(unpinned); true {
		if _, err := parseSceneCatalog(string(b), unpinned.AppVersion); err != nil {
			t.Fatalf("rejected unpinned external scene: %v", err)
		}
	}
	for _, device := range []Device{{}, {State: "device", Model: "PICO Space Pro", Installed: true, Serial: "pico"}, {State: "device", Model: "Quest 3", Wireless: true, Installed: true, Serial: "wifi"}} {
		if _, err := NewClient("must-not-run").ManageScenes(context.Background(), device, SceneChange{}); err == nil ||
			!strings.Contains(err.Error(), "USB") {
			t.Fatal("unexpected ADB request", err)
		}
	}
}

func TestSceneStoreUSBChanges(t *testing.T) {
	index := sceneTestCatalog()
	data, _ := json.Marshal(index)
	payloadV1 := append([]byte("UnityFS\x00"), []byte("scene-pack-v1-updated")...)
	sumV1 := sha256.Sum256(payloadV1)
	hashV1 := hex.EncodeToString(sumV1[:])
	payloadV2 := append([]byte("UnityFS\x00"), []byte("scene-pack-v2-hot-replaced-bigger")...)
	sumV2 := sha256.Sum256(payloadV2)
	hashV2 := hex.EncodeToString(sumV2[:])
	state, external, inkExternal := "builtin", "missing", "missing"
	var pushed int
	var fail, loseReceipt bool
	expectedDigest := hashV1
	expectedSize := len(payloadV1)
	store := sceneStore{
		version: index.AppVersion,
		shell: func(script string) (string, error) {
			switch {
			case script == "head -c 65537 catalog.json":
				return string(data), nil
			case script == listCreatorsScript(false):
				return "", nil
			case strings.HasPrefix(script, "if [ -f cloud-sea.hidden"):
				if !strings.Contains(script, "sha256sum rain-crossing.abscene") || !strings.Contains(script, "head -c 8 rain-crossing.abscene") {
					t.Fatal(script)
				}
				return state + "\r\n" + external + "\r\n" + inkExternal + "\r\n", nil
			case script == "touch cloud-sea.hidden":
				if !loseReceipt {
					state = "hidden"
				}
			case script == "rm -f cloud-sea.hidden":
				state = "builtin"
			case strings.HasPrefix(script, "sum=$(sha256sum rain-crossing.part)"):
				if !strings.Contains(script, expectedDigest) || !strings.HasSuffix(script, "&& mv -f rain-crossing.part rain-crossing.abscene") {
					t.Fatal(script)
				}
				if fail {
					return "", errors.New("transfer interrupted")
				}
				external = fmt.Sprintf("bundle %s %s %d", unityFSHeaderSHA256, expectedDigest, expectedSize)
			case script == "rm -f rain-crossing.part":
			case script == "rm -f rain-crossing.abscene rain-crossing.part":
				external = "missing"
			default:
				t.Fatalf("unexpected command %q", script)
			}
			return "", nil
		},
		push: func(file, name string) error {
			if name != "rain-crossing.part" || !filepath.IsAbs(file) {
				t.Fatalf("unsafe USB target %q", name)
			}
			pushed++
			return nil
		},
	}
	initial, err := store.manage(SceneChange{})
	if err != nil || !initial[0].Installed || initial[1].Installed {
		t.Fatal(initial, err)
	}
	remove := SceneChange{Action: RemoveScene, Expected: initial[0]}
	loseReceipt = true
	if _, err := store.manage(remove); err == nil {
		t.Fatal("accepted unconfirmed removal")
	}
	loseReceipt = false
	hidden, err := store.manage(remove)
	if err != nil || hidden[0].Installed {
		t.Fatal(hidden, err)
	}
	if _, err := store.manage(remove); err == nil {
		t.Fatal("accepted stale row")
	}
	restored, err := store.manage(SceneChange{Action: RestoreScene, Expected: hidden[0]})
	if err != nil || !restored[0].Installed {
		t.Fatal(restored, err)
	}
	path := filepath.Join(t.TempDir(), "对街 场景.abscene")
	change := SceneChange{Action: ImportScene, Expected: initial[1], File: path}
	for _, bad := range []string{"", "abcd", "UnityFSx123456"} {
		if err := os.WriteFile(path, []byte(bad), 0600); err != nil {
			t.Fatal(err)
		}
		if _, err := store.manage(change); err == nil || pushed != 0 {
			t.Fatal("sent bad payload", bad)
		}
	}
	// A valid UnityFS bundle with a different size/SHA256 than the APK catalog must succeed.
	if err := os.WriteFile(path, payloadV1, 0600); err != nil {
		t.Fatal(err)
	}
	fail = true
	if _, err := store.manage(change); err == nil || external != "missing" {
		t.Fatal("published incomplete copy")
	}
	fail = false
	installed, err := store.manage(change)
	if err != nil || !installed[1].Installed || installed[1].SHA256 != hashV1 || installed[1].Bytes != int64(len(payloadV1)) || pushed != 2 {
		t.Fatal(installed, err)
	}
	// Already-installed external scenes can be replaced directly with a newer bundle.
	expectedDigest = hashV2
	expectedSize = len(payloadV2)
	if err := os.WriteFile(path, payloadV2, 0600); err != nil {
		t.Fatal(err)
	}
	replaced, err := store.manage(SceneChange{Action: ImportScene, Expected: installed[1], File: path})
	if err != nil || !replaced[1].Installed || replaced[1].SHA256 != hashV2 || replaced[1].Bytes != int64(len(payloadV2)) || pushed != 3 {
		t.Fatal(replaced, err)
	}
	// Corrupt header on headset is reported as damaged and can be removed.
	external = fmt.Sprintf("bundle %s %s 16", strings.Repeat("0", 64), strings.Repeat("1", 64))
	broken, err := store.manage(SceneChange{})
	if err != nil || !broken[1].Damaged || broken[1].Installed {
		t.Fatal(broken, err)
	}
	removed, err := store.manage(SceneChange{Action: RemoveScene, Expected: broken[1]})
	if err != nil || removed[1].Damaged || removed[1].Installed {
		t.Fatal(removed, err)
	}
	external = "partial"
	stalled, err := store.list()
	if err != nil || !stalled[1].Damaged || stalled[1].Installed {
		t.Fatal("interrupted transfer must be removable", stalled, err)
	}
}

func TestSceneStoreAutoBatchAndCreatorImport(t *testing.T) {
	index := sceneTestCatalog()
	catData, _ := json.Marshal(index)

	rainPayload := append([]byte("UnityFS\x00"), []byte("rain-crossing-bundle-body")...)
	rainSum := sha256.Sum256(rainPayload)
	rainHash := hex.EncodeToString(rainSum[:])

	inkPayload := append([]byte("UnityFS\x00"), []byte("ink-frame-bundle-body")...)
	inkSum := sha256.Sum256(inkPayload)
	inkHash := hex.EncodeToString(inkSum[:])

	creatorPayload := append([]byte("UnityFS\x00"), []byte("creator-room-bundle-body")...)
	creatorSum := sha256.Sum256(creatorPayload)
	creatorHash := hex.EncodeToString(creatorSum[:])

	unknownPayload := append([]byte("UnityFS\x00"), []byte("unknown-unmatched-bundle")...)

	dir := t.TempDir()
	rainPath := filepath.Join(dir, "rain-crossing.abscene")
	renamedInkPath := filepath.Join(dir, "漫画格世界.abscene")
	wrongNamePath := filepath.Join(dir, "ink-frame.abscene")
	builtinNamePath := filepath.Join(dir, "cloud-sea.abscene")
	unknownPath := filepath.Join(dir, "mystery.abscene")
	creatorPath := filepath.Join(dir, "user-loft.abscene")
	creatorJSONPath := filepath.Join(dir, "user-loft.json")

	for _, f := range []struct {
		p string
		b []byte
	}{
		{rainPath, rainPayload},
		{renamedInkPath, inkPayload},
		{builtinNamePath, rainPayload},
		{unknownPath, unknownPayload},
		{creatorPath, creatorPayload},
	} {
		if err := os.WriteFile(f.p, f.b, 0600); err != nil {
			t.Fatal(err)
		}
	}
	localCatalog := index
	localCatalog.Scenes[1].SHA256 = rainHash
	localCatalog.Scenes[1].Bytes = int64(len(rainPayload))
	localCatalog.Scenes[2].SHA256 = inkHash
	localCatalog.Scenes[2].Bytes = int64(len(inkPayload))
	localCatBytes, _ := json.Marshal(localCatalog)
	if err := os.WriteFile(filepath.Join(dir, "catalog.json"), localCatBytes, 0600); err != nil {
		t.Fatal(err)
	}
	creatorMeta := creatorManifest{
		Schema: sceneProtocol, Platform: "quest-android", Unity: index.Unity,
		ID: "user-loft", Title: "阁楼影院", SHA256: creatorHash, Bytes: int64(len(creatorPayload)),
	}
	creatorMetaBytes, _ := json.Marshal(creatorMeta)
	if err := os.WriteFile(creatorJSONPath, creatorMetaBytes, 0600); err != nil {
		t.Fatal(err)
	}

	officialStatus := map[string]string{
		"cloud-sea":     "builtin",
		"rain-crossing": "missing",
		"ink-frame":     "missing",
	}
	creatorBundles := map[string]string{}
	creatorJSONs := map[string]string{}
	staged := map[string][]byte{}
	var progressLog []string

	store := sceneStore{
		version: index.AppVersion,
		shell: func(script string) (string, error) {
			switch {
			case script == "head -c 65537 catalog.json":
				return string(catData), nil
			case strings.HasPrefix(script, "if [ -f cloud-sea.hidden"):
				return strings.Join([]string{officialStatus["cloud-sea"], officialStatus["rain-crossing"], officialStatus["ink-frame"]}, "\n") + "\n", nil
			case script == listCreatorsScript(false):
				var lines []string
				for id := range creatorJSONs {
					if status, ok := creatorBundles[id]; ok {
						lines = append(lines, "creator "+id+" "+status)
					} else {
						lines = append(lines, "creator "+id+" missing")
					}
				}
				return strings.Join(lines, "\n"), nil
			case strings.HasPrefix(script, "head -c 8193 Creators/"):
				id := strings.TrimSuffix(strings.TrimPrefix(script, "head -c 8193 Creators/"), ".json")
				return creatorJSONs[id], nil
			case script == "mkdir -p Creators":
				return "", nil
			case script == "mv -f Creators/user-loft.part Creators/user-loft.abscene && mv -f Creators/user-loft.json.part Creators/user-loft.json":
				body, raw := staged["Creators/user-loft.part"], staged["Creators/user-loft.json.part"]
				if len(body) == 0 || len(raw) == 0 {
					t.Fatal("published before both files arrived")
				}
				creatorBundles["user-loft"] = fmt.Sprintf("%s %x %d", unityFSHeaderSHA256, sha256.Sum256(body), len(body))
				creatorJSONs["user-loft"] = string(raw)
				delete(staged, "Creators/user-loft.part")
				delete(staged, "Creators/user-loft.json.part")
				return "", nil
			case strings.HasPrefix(script, "sum=$(sha256sum "):
				for part, content := range staged {
					if strings.HasPrefix(script, "sum=$(sha256sum "+part+")") {
						sum := sha256.Sum256(content)
						d := hex.EncodeToString(sum[:])
						if !strings.Contains(script, d) {
							return "", errors.New("digest mismatch")
						}
						if strings.HasPrefix(part, "Creators/") {
							return "", nil
						}
						id := strings.TrimSuffix(part, ".part")
						officialStatus[id] = fmt.Sprintf("bundle %s %s %d", unityFSHeaderSHA256, d, len(content))
						delete(staged, part)
						return "", nil
					}
				}
				return "", errors.New("missing staged file")
			case strings.HasPrefix(script, "rm -f Creators/user-loft.json "):
				delete(creatorJSONs, "user-loft")
				delete(creatorBundles, "user-loft")
				return "", nil
			default:
				t.Fatalf("unexpected command %q", script)
			}
			return "", nil
		},
		push: func(file, name string) error {
			b, err := os.ReadFile(file)
			if err != nil {
				return err
			}
			staged[name] = b
			return nil
		},
	}

	// Reject importing a built-in scene name, unknown bundle, or cross-renamed official bundle before pushing anything.
	if err := os.WriteFile(wrongNamePath, rainPayload, 0600); err != nil {
		t.Fatal(err)
	}
	for _, bad := range []string{builtinNamePath, unknownPath, wrongNamePath} {
		if _, err := store.manage(SceneChange{Action: ImportScene, Files: []string{bad}}); err == nil {
			t.Fatalf("accepted invalid auto-import target %s", bad)
		}
	}

	// Batch import: official by filename + renamed official matched via sibling catalog.json + creator bundle+json.
	updated, err := store.manage(SceneChange{
		Action: ImportScene,
		Files:  []string{rainPath, renamedInkPath, creatorPath},
		OnProgress: func(done, total int, title string, replacing bool) {
			progressLog = append(progressLog, fmt.Sprintf("%d/%d:%s:%v", done, total, title, replacing))
		},
	})
	if err != nil {
		t.Fatal(err)
	}
	if len(updated) != 4 || !updated[1].Installed || !updated[2].Installed || !updated[3].Creator || !updated[3].Installed || updated[3].Title != "阁楼影院" {
		t.Fatalf("unexpected scenes after batch import: %+v", updated)
	}
	if strings.Join(progressLog, ",") != "1/3:对街巨幕:false,2/3:漫画格世界:false,3/3:阁楼影院:false" {
		t.Fatalf("unexpected progress sequence: %v", progressLog)
	}

	// Re-importing the same official bundle detects replacing=true.
	progressLog = nil
	if _, err := store.manage(SceneChange{
		Action: ImportScene,
		Files:  []string{rainPath},
		OnProgress: func(done, total int, title string, replacing bool) {
			progressLog = append(progressLog, fmt.Sprintf("%d/%d:%s:%v", done, total, title, replacing))
		},
	}); err != nil {
		t.Fatal(err)
	}
	if len(progressLog) != 1 || progressLog[0] != "1/1:对街巨幕:true" {
		t.Fatalf("expected hot-replace progress, got %v", progressLog)
	}

	// Creator scene can be removed cleanly.
	afterRemove, err := store.manage(SceneChange{Action: RemoveScene, Expected: updated[3]})
	if err != nil || len(afterRemove) != 3 {
		t.Fatalf("creator scene removal failed: %+v %v", afterRemove, err)
	}
}

func TestParseCreatorManifestToleratesTrailingCommas(t *testing.T) {
	raw := []byte(`{
		"schema": 1,
		"platform": "quest-android",
		"unity": "6000.0.85f2",
		"id": "user-spring-reel",
		"title": "春草放映室",
		"subtitle": "保留逗号, 在字符串里",
		"sha256": "de3c3439b46f3919f1f8c58fac9ee5731bfe62dccaf07a4d818caa63fd166f37",
		"bytes": 25113148,
		"mirror": false,
	}`)
	m, err := parseCreatorManifest(raw, "user-spring-reel", "6000.0.85f2")
	if err != nil {
		t.Fatalf("expected trailing-comma manifest to parse, got: %v", err)
	}
	if m.Title != "春草放映室" || m.Subtitle != "保留逗号, 在字符串里" {
		t.Fatalf("unexpected manifest fields: %+v", m)
	}
}

func TestDynamicSceneWithoutUserPrefixAndAndroidXRPlatform(t *testing.T) {
	cat := sceneCatalog{
		Protocol: config.ProtocolVersion, Version: sceneProtocol, Package: config.DefaultAppID,
		AppVersion: "1.2.6+42", Unity: "6000.0.85f2", Platform: "android-xr",
		Scenes: []Scene{{ID: "cloud-sea", Title: "云海"}},
	}
	catRaw, _ := json.Marshal(cat)
	parsedCat, err := parseSceneCatalogFull(string(catRaw), "1.2.6+42")
	if err != nil || parsedCat.Platform != "android-xr" {
		t.Fatalf("expected android-xr catalog to parse, got %+v %v", parsedCat, err)
	}

	payload := append([]byte("UnityFS\x00"), []byte("custom-garden-bundle")...)
	sum := sha256.Sum256(payload)
	digest := hex.EncodeToString(sum[:])

	dir := t.TempDir()
	bundlePath := filepath.Join(dir, "zen-garden.abscene")
	manifestPath := filepath.Join(dir, "zen-garden.json")
	if err := os.WriteFile(bundlePath, payload, 0600); err != nil {
		t.Fatal(err)
	}
	meta := creatorManifest{
		Schema: sceneProtocol, Platform: "android-xr", Unity: "6000.0.85f2",
		ID: "zen-garden", Title: "禅意庭院", SHA256: digest, Bytes: int64(len(payload)),
	}
	metaRaw, _ := json.Marshal(meta)
	if err := os.WriteFile(manifestPath, metaRaw, 0600); err != nil {
		t.Fatal(err)
	}

	plan, err := planAutoImports(parsedCat, parsedCat.Scenes, []string{bundlePath}, nil)
	if err != nil {
		t.Fatalf("expected arbitrary dynamic scene ID without user- prefix to plan cleanly: %v", err)
	}
	if len(plan) != 1 || !plan[0].target.Creator || plan[0].target.ID != "zen-garden" || plan[0].target.Title != "禅意庭院" {
		t.Fatalf("unexpected dynamic scene plan: %+v", plan)
	}
}
