package main

import (
	"os"
	"path/filepath"
	"testing"

	"github.com/egoist/mygo"

	"ab-player-desktop/internal/config"
)

func TestUnavailableRuntimeRequiresConsentToFallBack(t *testing.T) {
	t.Setenv("ABPLAYER_DATA_DIR", t.TempDir())
	cfg, err := config.LoadDesktop(true)
	if err != nil {
		t.Fatal(err)
	}
	missing := filepath.Join(t.TempDir(), "ABPlayer-Environment")
	cfg.RuntimeHome = missing
	if err := config.Save(cfg); err != nil {
		t.Fatal(err)
	}
	for _, choice := range []int{0, 1} {
		prompted := false
		start := prepareRuntime(&cfg, func(opts mygo.MessageOptions) (mygo.MessageResult, error) {
			prompted = true
			if opts.DefaultButton != 0 || opts.CancelButton != 0 || opts.Message != missing {
				t.Fatal("unexpected recovery prompt", opts)
			}
			return mygo.MessageResult{Button: choice}, nil
		})
		saved, err := config.LoadDesktop(true)
		if err != nil || !prompted || start != (choice == 1) || saved.DesktopID != cfg.DesktopID {
			t.Fatal("unexpected startup result", choice, start, err)
		}
		if choice == 0 {
			if _, err := os.Stat(config.RuntimeDir()); !os.IsNotExist(err) || saved.RuntimeHome != missing {
				t.Fatal("cancel changed the location or populated the default drive")
			}
		} else if saved.RuntimeHome != "" || config.RuntimeHome() != config.AppDataDir() {
			t.Fatal("explicit recovery did not restore default location")
		}
	}
}
