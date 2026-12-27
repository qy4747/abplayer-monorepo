package uiapp

import (
	"testing"
	"time"

	"ab-player-desktop/internal/adb"
	"github.com/egoist/mygo"
	"github.com/egoist/mygo/ui"
)

func TestScenePanelGridHidesMissingExternalAndFoldsHiddenBuiltins(t *testing.T) {
	a := newPairingTestApp(t)
	a.tab = TabSync
	quest := adb.Device{Serial: "quest", State: "device", Model: "Quest 3", Installed: true, AppVer: "1.2.6+35", AppCode: 35}
	a.devices = []adb.Device{quest, swanDevice()}
	a.settings.TargetDeviceSerial = quest.Serial
	items := []adb.Scene{
		{ID: "cloud-sea", Title: "云海", Installed: true},
		{ID: "emberlake", Title: "篝火"},
		{ID: "rain-crossing", Title: "对街巨幕", External: true, Bytes: 14569511},
		{ID: "ink-frame", Title: "漫画格世界", External: true, Installed: true, Bytes: 98872},
		{ID: "user-loft", Title: "阁楼影院", External: true, Creator: true, Installed: true, Bytes: 2048000},
	}
	a.scenes = scenePanel{target: quest, expanded: true, items: items}
	screen := ui.NewTester(a.View(), 960, 1280)

	// Existing scenes (installed built-ins, installed externals, creators) + single import button are shown.
	for _, label := range []string{"场景管理", "导入场景包", "3 个现有场景", "漫画格世界", "阁楼影院", "云海", "已隐藏 1 个内置场景"} {
		if !screen.HasText(label) {
			t.Fatalf("missing expected label %q in %v", label, screen.Texts())
		}
	}
	// Missing external slots and per-row replace/import clutter must NOT appear.
	for _, absent := range []string{"对街巨幕", "替换", "篝火", "恢复"} {
		if screen.HasText(absent) {
			t.Fatalf("unexpected label %q in %v", absent, screen.Texts())
		}
	}
	if err := screen.Click("替换"); err == nil {
		t.Fatal("unexpected per-row replace button")
	}

	// Expanding the folded hidden built-in section reveals restore controls.
	if err := screen.Click("查看已隐藏"); err != nil {
		t.Fatal(err)
	}
	screen.Frame()
	if !screen.HasText("篝火") || !screen.HasText("恢复") {
		t.Fatalf("hidden built-in restore section did not expand: %v", screen.Texts())
	}

	// Inline delete confirmation bound to the first present tile (漫画格世界) and safe cancel.
	if err := screen.Click("删除"); err != nil {
		t.Fatal(err)
	}
	screen.Frame()
	if !screen.HasText("确认删除") || a.scenes.confirm != "ink-frame" || a.scenes.busy {
		t.Fatalf("expected confirmation bound to ink-frame, got confirm=%q texts=%v", a.scenes.confirm, screen.Texts())
	}
	if err := screen.Click("取消"); err != nil {
		t.Fatal(err)
	}
	screen.Frame()
	if a.scenes.confirm != "" || a.scenes.busy {
		t.Fatal("cancel triggered write")
	}
	if err := screen.Click("隐藏"); err != nil {
		t.Fatal(err)
	}
	screen.Frame()
	if !screen.HasText("确认隐藏") || screen.HasText("确认删除") || a.scenes.confirm != "cloud-sea" || a.scenes.busy {
		t.Fatalf("a built-in can only be hidden: %v", screen.Texts())
	}

	// Switching to PICO collapses Quest's stale panel, enables PICO scene management, and guards stale operations.
	a.settings.TargetDeviceSerial = "swan"
	screen.Frame()
	if screen.HasText("漫画格世界") || !screen.HasText("管理场景") || screen.HasText("暂不支持导入到 PICO") {
		t.Fatal(screen.Texts())
	}
	a.updateScenes(quest, adb.SceneChange{Action: adb.ImportScene, Files: []string{"delayed-choice.abscene"}})
	if a.scenes.busy || a.scenes.expanded {
		t.Fatal("stale picker targeted a different device")
	}
	a.settings.TargetDeviceSerial = quest.Serial
	a.scenes.busy = true
	if !a.headsetBusyLocked() {
		t.Fatal("scene transfer allowed a concurrent USB install")
	}
}

func TestScenePanelSingleImportButtonOpensMultiSelectDialogAndShowsDamaged(t *testing.T) {
	a := newPairingTestApp(t)
	a.tab = TabSync
	quest := adb.Device{Serial: "quest", State: "device", Model: "Quest 3", Installed: true, AppVer: "1.2.6+35", AppCode: 35}
	a.devices = []adb.Device{quest}
	a.settings.TargetDeviceSerial = quest.Serial

	picker := make(chan mygo.OpenDialogOptions, 1)
	a.openDialog = func(opts mygo.OpenDialogOptions) ([]string, error) {
		picker <- opts
		return nil, nil
	}
	a.scenes = scenePanel{
		target:   quest,
		expanded: true,
		items: []adb.Scene{
			{ID: "rain-crossing", Title: "对街巨幕", External: true, Damaged: true},
			{ID: "cloud-sea", Title: "云海", Installed: true},
		},
	}
	screen := ui.NewTester(a.View(), 960, 1280)
	for _, label := range []string{"对街巨幕", "已损坏 · 请删除重导", "云海", "导入场景包"} {
		if !screen.HasText(label) {
			t.Fatalf("missing %q in %v", label, screen.Texts())
		}
	}
	if err := screen.Click("导入场景包"); err != nil {
		t.Fatal(err)
	}
	select {
	case opts := <-picker:
		if !opts.Multiple || len(opts.Filters) != 1 || len(opts.Filters[0].Extensions) != 1 || opts.Filters[0].Extensions[0] != "abscene" {
			t.Fatalf("unexpected dialog options: %+v", opts)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("import button did not open multi-select file dialog")
	}

	// Remembering last selected scene folder on subsequent opens.
	dir := t.TempDir()
	a.lastSceneDir = dir
	a.pickScenes(quest)
	select {
	case opts := <-picker:
		if opts.DefaultPath != dir {
			t.Fatalf("expected remembered scene dir %q, got %q", dir, opts.DefaultPath)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("second import call did not open dialog")
	}
}
