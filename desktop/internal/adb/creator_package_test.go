package adb

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
)

func packTestScene(t *testing.T, id string) (packed, raw, body []byte) {
	t.Helper()
	body = append([]byte("UnityFS\x00"), bytes.Repeat([]byte("body"), 4096)...)
	raw, err := json.Marshal(creatorManifest{Schema: 1, Platform: "android-xr", Unity: sceneTestCatalog().Unity, ID: id,
		Title: "长廊", Bytes: int64(len(body)), SHA256: fmt.Sprintf("%x", sha256.Sum256(body))})
	if err != nil {
		t.Fatal(err)
	}
	digest := sha256.Sum256(raw)
	packed = binary.LittleEndian.AppendUint32([]byte("ABPSC001"), uint32(len(raw)))
	packed = append(packed, digest[:]...)
	packed = append(packed, raw...)
	return append(packed, body...), raw, body
}

func TestSingleFilePlanning(t *testing.T) {
	for _, bad := range []string{"../春草.abscene", "春草\\other.abscene", "春草\n.abscene", "春草.json", "user-room.abscene"} {
		if name := decodeSceneFilename(base64.StdEncoding.EncodeToString([]byte(bad))); name != "" {
			t.Fatal("unsafe device filename", name)
		}
	}
	idx := sceneTestCatalog()
	path := filepath.Join(t.TempDir(), "长廊 (2).abscene")
	data, _, _ := packTestScene(t, "gallery")
	plan := func(raw []byte) ([]importPlanItem, error) {
		if err := os.WriteFile(path, raw, 0600); err != nil {
			t.Fatal(err)
		}
		return planAutoImports(idx, idx.Scenes, []string{path}, nil)
	}
	for _, id := range []string{"../oops", "rain-crossing", "cloud-sea", "passthrough", "x;echo"} {
		bad, _, _ := packTestScene(t, id)
		if _, err := plan(bad); err == nil {
			t.Fatal("accepted id", id)
		}
	}
	for _, pos := range []int{0, 7, 11, 12, 44, len(data) - 1} {
		bad := bytes.Clone(data)
		bad[pos] ^= 1
		if _, err := plan(bad); err == nil {
			t.Fatal("accepted corruption at", pos)
		}
	}
	for _, bad := range [][]byte{data[:8], data[:44], data[:len(data)-1], append(bytes.Clone(data), 0)} {
		if _, err := plan(bad); err == nil {
			t.Fatal("accepted length", len(bad))
		}
	}
	items, err := plan(data)
	if err != nil || len(items) != 1 || items[0].target.ID != "gallery" || items[0].packed == nil || items[0].packed.fileDigest != fmt.Sprintf("%x", sha256.Sum256(data)) {
		t.Fatal(items, err)
	}
	if _, _, _, err = inspectScene(path, "different"); err == nil {
		t.Fatal("accepted wrong unity version")
	}
	second := filepath.Join(filepath.Dir(path), "copy.abscene")
	if err = os.WriteFile(second, data, 0600); err != nil {
		t.Fatal(err)
	}
	if _, err = planAutoImports(idx, idx.Scenes, []string{path, second}, nil); err == nil {
		t.Fatal("accepted duplicate target")
	}
	full := append([]Scene(nil), idx.Scenes...)
	for i := 0; i < maxCreatorScenes; i++ {
		full = append(full, Scene{ID: fmt.Sprintf("gallery-%d", i), Creator: true, Installed: true})
	}
	if _, err := planAutoImports(idx, full, []string{path}, nil); err == nil {
		t.Fatal("exceeded creator capacity")
	}
	full[len(full)-1].ID = "gallery"
	if _, err := planAutoImports(idx, full, []string{path}, nil); err != nil {
		t.Fatal("replacing at capacity", err)
	}
}

// Exercise the real USB shell scripts against a private directory, without a device.
func TestSingleFileTransfer(t *testing.T) {
	sh, err := exec.LookPath("sh")
	if err != nil {
		t.Skip("POSIX shell unavailable")
	}
	packed, meta, body := packTestScene(t, "user-gallery")
	dir := t.TempDir()
	file := filepath.Join(t.TempDir(), "renamed.abscene")
	if err = os.WriteFile(file, packed, 0600); err != nil {
		t.Fatal(err)
	}
	idx := sceneTestCatalog()
	base := filepath.Join(dir, "Creators", "user-gallery")
	breakPush := ""
	store := sceneStore{version: idx.AppVersion,
		shell: func(script string) (string, error) {
			cmd := exec.Command(sh, "-c", script)
			cmd.Dir = dir
			out, err := cmd.CombinedOutput()
			if err != nil && breakPush == "" {
				t.Errorf("device script %q: %s, %v", script, out, err)
			}
			return string(out), err
		},
		push: func(path, name string) error {
			b, err := os.ReadFile(path)
			if err != nil {
				return err
			}
			if name == breakPush {
				b = b[:9]
			}
			return os.WriteFile(filepath.Join(dir, name), b, 0600)
		}}
	check := func(ext string, expected []byte) {
		t.Helper()
		b, err := os.ReadFile(base + ext)
		if err != nil || !bytes.Equal(b, expected) {
			t.Fatal(ext, err, len(b))
		}
	}
	change := SceneChange{Action: ImportScene, Files: []string{file}}
	for _, version := range []int{0, 1} {
		idx.CreatorPackageVersion = version
		cat, _ := json.Marshal(idx)
		if err = os.WriteFile(filepath.Join(dir, "catalog.json"), cat, 0600); err != nil {
			t.Fatal(err)
		}
		if version == 0 {
			breakPush = "Creators/user-gallery.json.part"
			if _, err = store.manage(change); err == nil {
				t.Fatal("truncated legacy manifest accepted")
			}
			breakPush = ""
			if _, err = os.Stat(base + ".abscene"); !os.IsNotExist(err) {
				t.Fatal("published an unmatched payload", err)
			}
		} else {
			breakPush = "Creators/user-gallery.part"
			if _, err = store.manage(change); err == nil {
				t.Fatal("truncated transfer accepted")
			}
			breakPush = ""
			check(".json", meta)
			check(".abscene", body)
		}
		after, err := store.manage(change)
		if err != nil || len(after) != 4 || !after[3].Installed || after[3].Title != "长廊" {
			t.Fatal(after, err)
		}
		if version == 0 {
			check(".json", meta)
			check(".abscene", body)
		} else {
			check(".abscene", packed)
			if _, err = os.Stat(base + ".json"); !os.IsNotExist(err) {
				t.Fatal("stale JSON", err)
			}
		}
	}
	// Simulate a direct copy retaining a display name. Listing, updates and
	// removal must use that file, even with whitespace and punctuation.
	named := filepath.Join(dir, "Creators", "长廊 · 夜色's（旧版）.abscene")
	if err = os.Rename(base+".abscene", named); err != nil {
		t.Fatal(err)
	}
	direct, err := store.manage(change)
	if err != nil || len(direct) != 4 || direct[3].ID != "user-gallery" || direct[3].deviceFile != filepath.Base(named) || !direct[3].Installed {
		t.Fatal("direct copy", direct, err)
	}
	if _, err = os.Stat(base + ".abscene"); !os.IsNotExist(err) {
		t.Fatal("duplicate created", err)
	}
	packed[len(packed)-1] ^= 1
	if err = os.WriteFile(named, packed, 0600); err != nil {
		t.Fatal(err)
	}
	broken, err := store.list()
	if err != nil || len(broken) != 4 || !broken[3].Damaged {
		t.Fatal(broken, err)
	}
	removed, err := store.manage(SceneChange{Action: RemoveScene, Expected: broken[3]})
	if err != nil || len(removed) != 3 {
		t.Fatal(removed, err)
	}

	// A new headset can also use a raw official venue and a packed creator
	// beside catalog.json. Updating either must not leave a duplicate behind.
	packed[len(packed)-1] ^= 1
	rootCreator := filepath.Join(dir, filepath.Base(named))
	rootOfficial := filepath.Join(dir, "漫画格世界.abscene")
	officialUpdate := filepath.Join(filepath.Dir(file), "ink-frame.abscene")
	for path, data := range map[string][]byte{
		rootCreator: packed, rootOfficial: body, officialUpdate: []byte("UnityFS\x00updated"),
	} {
		if err := os.WriteFile(path, data, 0600); err != nil {
			t.Fatal(err)
		}
	}
	if old, err := store.list(); err != nil || len(old) != 3 || old[2].Installed {
		t.Fatal("reported root copies to a legacy headset", old, err)
	}
	idx.RootScenePackages = true
	cat, _ := json.Marshal(idx)
	if err := os.WriteFile(filepath.Join(dir, "catalog.json"), cat, 0600); err != nil {
		t.Fatal(err)
	}
	direct, err = store.manage(SceneChange{Action: ImportScene, Files: []string{file, officialUpdate}})
	if err != nil || len(direct) != 4 || !direct[2].Installed || direct[2].deviceFile != filepath.Base(rootOfficial) ||
		!direct[3].Installed || !direct[3].rootCopy || direct[3].deviceFile != filepath.Base(rootCreator) {
		t.Fatal("root copy not updated in place", direct, err)
	}
	for _, duplicate := range []string{base + ".abscene", filepath.Join(dir, "ink-frame.abscene")} {
		if _, err := os.Stat(duplicate); !os.IsNotExist(err) {
			t.Fatal("duplicate", duplicate, err)
		}
	}
	for _, scene := range direct[2:] {
		if _, err := store.manage(SceneChange{Action: RemoveScene, Expected: scene}); err != nil {
			t.Fatal("remove direct copy", err)
		}
	}
	if refreshed, err := store.list(); err != nil || len(refreshed) != 3 || refreshed[2].Installed || refreshed[2].Damaged {
		t.Fatal("removed copies resurfaced", refreshed, err)
	}
	for _, file := range []string{rootCreator, rootOfficial} {
		if _, err := os.Stat(file); !os.IsNotExist(err) {
			t.Fatal("unexpected placeholder", file, err)
		}
	}

	// Zero-byte files left by a failed copy must not hide an intact package.
	// Removing that package must never silently remove other files for the ID.
	emptyOfficial := filepath.Join(dir, "ink-frame.abscene")
	for path, data := range map[string][]byte{
		emptyOfficial: nil, base + ".abscene": nil, base + ".json": meta,
		rootCreator: packed, rootOfficial: body,
	} {
		if err := os.WriteFile(path, data, 0600); err != nil {
			t.Fatal(err)
		}
	}
	direct, err = store.manage(SceneChange{Action: ImportScene, Files: []string{file, officialUpdate}})
	if err != nil || len(direct) != 4 || !direct[2].Installed || direct[2].deviceFile != filepath.Base(rootOfficial) ||
		!direct[3].Installed || !direct[3].rootCopy {
		t.Fatal("empty ID file masked the localized package", direct, err)
	}
	for _, scene := range direct[2:] {
		if _, err := store.manage(SceneChange{Action: RemoveScene, Expected: scene}); err == nil || !strings.Contains(err.Error(), "同一 ID") {
			t.Fatal("missing duplicate warning", err)
		}
	}
	for _, path := range []string{emptyOfficial, base + ".abscene"} {
		if info, err := os.Stat(path); err != nil || info.Size() != 0 {
			t.Fatal("modified a different file with the same ID", path, err)
		}
	}
	check(".json", meta)
}

func TestStandaloneOfficialScenes(t *testing.T) {
	idx := sceneTestCatalog()
	ink := []byte("UnityFS\x00ink-frame")
	idx.Scenes[2].SHA256 = fmt.Sprintf("%x", sha256.Sum256(ink))
	current := append([]Scene(nil), idx.Scenes...)
	current[2].Installed = true
	current[2].SHA256 = fmt.Sprintf("%x", sha256.Sum256([]byte("installed revision")))
	dir := t.TempDir()
	write := func(name string, body []byte) string {
		t.Helper()
		file := filepath.Join(dir, name+".abscene")
		if err := os.WriteFile(file, body, 0600); err != nil {
			t.Fatal(err)
		}
		return file
	}
	oldInk := write("漫画格世界", []byte("UnityFS\x00ink-frame-v1"))
	copiedInk := write("拷贝", ink)
	creator, _, _ := packTestScene(t, "gallery")
	plan, err := planAutoImports(idx, current, []string{oldInk, write("长廊", creator)}, nil)
	if err != nil || len(plan) != 2 || plan[0].target.ID != "ink-frame" || !plan[0].replacing ||
		plan[0].target.Creator || plan[1].packed == nil {
		t.Fatal(plan, err)
	}
	plan, err = planAutoImports(idx, current, []string{copiedInk}, nil)
	if err != nil || len(plan) != 1 || plan[0].target.ID != "ink-frame" {
		t.Fatal(plan, err)
	}
	// PICO ships one of the Quest external venues as a built-in. Its runtime
	// catalog has no bundle digests, and hidden built-ins must remain hidden.
	pico := sceneTestCatalog()
	pico.Platform = "android-xr"
	pico.Scenes[1] = Scene{ID: "rain-crossing", Title: "对街巨幕"}
	for _, name := range []string{"对街巨幕", "rain-crossing"} {
		rain := write(name, []byte("UnityFS\x00rain-crossing"))
		var skipped []string
		plan, err := planAutoImports(pico, pico.Scenes, []string{rain, oldInk}, func(title string) {
			skipped = append(skipped, title)
		})
		if err != nil || len(plan) != 1 || plan[0].target.ID != "ink-frame" ||
			len(skipped) != 1 || skipped[0] != "对街巨幕" {
			t.Fatal(plan, skipped, err)
		}
		if _, err := planAutoImports(pico, pico.Scenes, []string{rain}, nil); err == nil {
			t.Fatal("accepted a built-in as a standalone import")
		}
	}
	for _, files := range [][]string{
		{write("对街巨幕", ink)},
		{write("云海", []byte("UnityFS\x00builtin"))},
		{oldInk, copiedInk},
	} {
		if _, err := planAutoImports(idx, current, files, nil); err == nil {
			t.Fatal("accepted conflicting or invalid target", files)
		}
	}
	idx.Scenes[1].Title = idx.Scenes[2].Title
	if _, err := planAutoImports(idx, idx.Scenes, []string{oldInk}, nil); err == nil {
		t.Fatal("accepted ambiguous official title")
	}
}

func TestExportedSingleFiles(t *testing.T) {
	dir := os.Getenv("ABPLAYER_TEST_SCENES")
	if dir == "" {
		t.Skip("set ABPLAYER_TEST_SCENES to check exported scene files")
	}
	idx := sceneTestCatalog()
	if catalog := os.Getenv("ABPLAYER_TEST_CATALOG"); catalog != "" {
		raw, err := os.ReadFile(catalog)
		if err != nil {
			t.Fatal(err)
		}
		var device sceneCatalog
		if err := json.Unmarshal(raw, &device); err != nil {
			t.Fatal(err)
		}
		idx, err = parseSceneCatalogFull(string(raw), device.AppVersion)
		if err != nil {
			t.Fatal(err)
		}
	}
	files, err := filepath.Glob(filepath.Join(dir, "*.abscene"))
	if err != nil || len(files) == 0 {
		t.Fatal("no packages", dir, err)
	}
	var skipped []string
	plan, err := planAutoImports(idx, idx.Scenes, files, func(title string) {
		skipped = append(skipped, title)
	})
	if err != nil || len(plan)+len(skipped) != len(files) {
		t.Fatal(len(plan), skipped, err)
	}
	t.Log("imports", len(plan), "built-in", skipped)
	for _, i := range plan {
		if i.target.Creator != (i.packed != nil) || i.manifestPath != "" {
			t.Fatal("unexpected package format", i.bundlePath)
		}
		if !i.target.Creator && filepath.Base(i.bundlePath) != i.target.Title+".abscene" {
			t.Fatal("unexpected official scene title", i.bundlePath, i.target.Title)
		}
		t.Log(filepath.Base(i.bundlePath), i.target.ID, i.target.Title)
	}
}

func TestFlexibleScenePathsTransfer(t *testing.T) {
	for _, good := range []string{
		"Creators/3期/春草放映室.abscene",
		"MyCinema (1).abscene",
		"user-room.abscene",
		"ABPlayer-Official-Scenes/Last-Bell.ABSCENE",
	} {
		if got := decodeRelativeScenePath(base64.StdEncoding.EncodeToString([]byte(good))); got != good {
			t.Fatalf("rejected valid relative path %q: got %q", good, got)
		}
	}
	for _, bad := range []string{
		"../春草.abscene",
		"/abs/path.abscene",
		"Creators\\春草.abscene",
		"__MACOSX/._春草.abscene",
		"Creators/.hidden.abscene",
		"Creators/春草\n.abscene",
		"Creators/春草.json",
		"a:b.abscene",
		"a/b/c/d/e/f/g/too-deep.abscene",
	} {
		if got := decodeRelativeScenePath(base64.StdEncoding.EncodeToString([]byte(bad))); got != "" {
			t.Fatalf("accepted unsafe relative path %q -> %q", bad, got)
		}
	}

	sh, err := exec.LookPath("sh")
	if err != nil {
		t.Skip("POSIX shell unavailable")
	}

	dir := t.TempDir()
	writeRel := func(rel string, content []byte) {
		t.Helper()
		full := filepath.Join(dir, filepath.FromSlash(rel))
		if err := os.MkdirAll(filepath.Dir(full), 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(full, content, 0600); err != nil {
			t.Fatal(err)
		}
	}

	rainPayload := append([]byte("UnityFS\x00"), []byte("rain-renamed-by-hash")...)
	rainDigest := fmt.Sprintf("%x", sha256.Sum256(rainPayload))
	inkPayload := append([]byte("UnityFS\x00"), []byte("ink-chinese-in-creators")...)
	creator1, _, _ := packTestScene(t, "user-gallery")
	creator2, _, _ := packTestScene(t, "user-night-hall")

	idx := sceneTestCatalog()
	idx.CreatorPackageVersion = 1
	idx.RootScenePackages = true
	idx.FlexibleScenePaths = true
	idx.Scenes[1].Bytes = int64(len(rainPayload))
	idx.Scenes[1].SHA256 = rainDigest
	catBytes, _ := json.Marshal(idx)
	writeRel("catalog.json", catBytes)

	// Place scenes in nested subfolders with mixed English/Chinese names plus junk that must be ignored.
	writeRel("Creators/官方/漫画格世界.abscene", inkPayload)
	writeRel("外置场景包/随便改的名.abscene", rainPayload)
	writeRel("Creators/3期/MyNightHall (1).abscene", creator2)
	writeRel("gallery-alias.abscene", creator1)
	writeRel("__MACOSX/._ghost.abscene", creator1)
	writeRel(".hidden.abscene", creator1)
	writeRel("Creators/empty.abscene", nil)

	store := sceneStore{
		version: idx.AppVersion,
		shell: func(script string) (string, error) {
			cmd := exec.Command(sh, "-c", script)
			cmd.Dir = dir
			out, err := cmd.CombinedOutput()
			if err != nil {
				t.Errorf("device script %q: %s, %v", script, out, err)
			}
			return string(out), err
		},
		push: func(path, name string) error {
			b, err := os.ReadFile(path)
			if err != nil {
				return err
			}
			full := filepath.Join(dir, filepath.FromSlash(name))
			if err := os.MkdirAll(filepath.Dir(full), 0700); err != nil {
				return err
			}
			return os.WriteFile(full, b, 0600)
		},
	}

	listed, err := store.list()
	if err != nil {
		t.Fatal(err)
	}
	byID := map[string]Scene{}
	for _, s := range listed {
		byID[s.ID] = s
	}
	if len(listed) != 5 {
		t.Fatalf("expected 5 scenes (1 builtin + 2 official + 2 creators), got %d: %+v", len(listed), listed)
	}
	if !byID["ink-frame"].Installed || byID["ink-frame"].devicePath != "Creators/官方/漫画格世界.abscene" {
		t.Fatalf("ink-frame mismatch: %+v", byID["ink-frame"])
	}
	if !byID["rain-crossing"].Installed || byID["rain-crossing"].devicePath != "外置场景包/随便改的名.abscene" {
		t.Fatalf("rain-crossing mismatch: %+v", byID["rain-crossing"])
	}
	if !byID["user-night-hall"].Installed || byID["user-night-hall"].devicePath != "Creators/3期/MyNightHall (1).abscene" {
		t.Fatalf("user-night-hall mismatch: %+v", byID["user-night-hall"])
	}
	if !byID["user-gallery"].Installed || byID["user-gallery"].devicePath != "gallery-alias.abscene" {
		t.Fatalf("user-gallery mismatch: %+v", byID["user-gallery"])
	}

	// Updating an official scene (via copy-suffix filename) and a nested creator scene replaces them in place without duplicates.
	srcDir := t.TempDir()
	inkUpdate := filepath.Join(srcDir, "漫画格世界 (1).abscene")
	if err := os.WriteFile(inkUpdate, append([]byte("UnityFS\x00"), []byte("ink-v2")...), 0600); err != nil {
		t.Fatal(err)
	}
	creator2Update := filepath.Join(srcDir, "RenamedExport.abscene")
	creator2New, _, _ := packTestScene(t, "user-night-hall")
	if err := os.WriteFile(creator2Update, creator2New, 0600); err != nil {
		t.Fatal(err)
	}
	updated, err := store.manage(SceneChange{Action: ImportScene, Files: []string{inkUpdate, creator2Update}})
	if err != nil {
		t.Fatal(err)
	}
	updByID := map[string]Scene{}
	for _, s := range updated {
		updByID[s.ID] = s
	}
	if updByID["ink-frame"].devicePath != "Creators/官方/漫画格世界.abscene" ||
		updByID["user-night-hall"].devicePath != "Creators/3期/MyNightHall (1).abscene" {
		t.Fatalf("expected in-place update, got %+v", updated)
	}
	for _, dup := range []string{"ink-frame.abscene", "Creators/user-night-hall.abscene"} {
		if _, err := os.Stat(filepath.Join(dir, filepath.FromSlash(dup))); !os.IsNotExist(err) {
			t.Fatalf("unexpected duplicate created at %s", dup)
		}
	}

	// Removing both nested scenes removes the exact files cleanly.
	after1, err := store.manage(SceneChange{Action: RemoveScene, Expected: updByID["user-night-hall"]})
	if err != nil || len(after1) != 4 {
		t.Fatalf("remove nested creator failed: %+v %v", after1, err)
	}
	after2, err := store.manage(SceneChange{Action: RemoveScene, Expected: updByID["ink-frame"]})
	if err != nil || len(after2) != 4 || after2[2].Installed || after2[2].Damaged {
		t.Fatalf("remove nested official failed: %+v %v", after2, err)
	}
}
