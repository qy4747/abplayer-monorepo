package config

import (
	"os"
	"path/filepath"
	"testing"
)

func TestRuntimeHomeChangesOnlyAtStartup(t *testing.T) {
	root, dest := t.TempDir(), t.TempDir()
	t.Setenv("ABPLAYER_DATA_DIR", root)
	t.Cleanup(func() { activeRuntimeHome = "" })
	cfg := defaults(true)
	cfg.SpatialModelsDir, cfg.SpatialCacheDir = t.TempDir(), t.TempDir()
	home, err := cfg.PrepareRuntimeHome(dest)
	if err != nil {
		t.Fatal(err)
	}
	cfg.RuntimeHome = home
	if err := Save(cfg); err != nil {
		t.Fatal(err)
	}
	next, err := LoadDesktop(true)
	if err != nil || next.RuntimeHome != home || RuntimeHome() != root {
		t.Fatal("unexpected pending location", next.RuntimeHome, RuntimeHome(), err)
	}
	if err := ActivateRuntime(next); err != nil {
		t.Fatal(err)
	}
	if RuntimeDir() != filepath.Join(home, "runtime") || VenvDir("spatial") != filepath.Join(home, "venvs", "spatial") ||
		SettingsPath() != filepath.Join(root, "config", "settings.json") || next.AvmDbPath != filepath.Join(root, "avm", "library.db") ||
		next.DesktopID != cfg.DesktopID || next.SpatialModelsDir != cfg.SpatialModelsDir || next.SpatialCacheDir != cfg.SpatialCacheDir {
		t.Fatal("environment selection changed the wrong paths")
	}
	next.RuntimeHome = ""
	if err := ActivateRuntime(next); err != nil || RuntimeHome() != root {
		t.Fatal("failed to restore original environment", err)
	}
	if again, err := next.PrepareRuntimeHome(home); err != nil || again != home {
		t.Fatal("could not reuse this installation's environment", err)
	}
}

func TestRuntimeHomeRejectsUnrelatedAndMissingDirectories(t *testing.T) {
	t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
	t.Cleanup(func() { activeRuntimeHome = "" })
	cfg := defaults(true)
	other := t.TempDir()
	if err := os.Mkdir(filepath.Join(other, runtimeFolder), 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.MkdirAll(VenvDir("avm"), 0700); err != nil {
		t.Fatal(err)
	}
	for _, parent := range []string{"relative", other, VenvDir("avm")} {
		if _, err := cfg.PrepareRuntimeHome(parent); err == nil {
			t.Fatal("accepted unsafe parent", parent)
		}
	}
	dest := t.TempDir()
	home, err := cfg.PrepareRuntimeHome(dest)
	if err != nil {
		t.Fatal(err)
	}
	foreign := defaults(true)
	foreign.RuntimeHome = home
	if err := ActivateRuntime(foreign); err == nil {
		t.Fatal("accepted another installation's executables")
	}
	if err := os.Rename(home, home+".offline"); err != nil {
		t.Fatal(err)
	}
	cfg.RuntimeHome = home
	if err := ActivateRuntime(cfg); err == nil {
		t.Fatal("missing drive must require explicit recovery")
	}
	if _, err := os.Stat(home); !os.IsNotExist(err) {
		t.Fatal("startup recreated the missing directory")
	}
}
