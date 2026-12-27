package config

import (
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
)

const runtimeFolder = "ABPlayer-Environment"

// Set once at startup. Saving a new selection must not redirect running services.
var activeRuntimeHome string

func RuntimeHome() string {
	if activeRuntimeHome != "" {
		return activeRuntimeHome
	}
	return AppDataDir()
}

func ActivateRuntime(s Settings) error {
	if s.Staging() || s.RuntimeHome == "" {
		activeRuntimeHome = ""
		return nil
	}
	if err := s.checkRuntimeHome(s.RuntimeHome, false); err != nil {
		return err
	}
	activeRuntimeHome = s.RuntimeHome
	return nil
}

func (s Settings) PrepareRuntimeHome(parent string) (string, error) {
	home := filepath.Join(parent, runtimeFolder)
	if strings.EqualFold(filepath.Base(parent), runtimeFolder) {
		home = filepath.Clean(parent)
	}
	if err := s.checkRuntimeHome(home, true); err != nil {
		return "", err
	}
	return home, nil
}

func (s Settings) checkRuntimeHome(home string, create bool) error {
	if s.Staging() || !ValidUUID(s.DesktopID) || !filepath.IsAbs(home) ||
		!strings.EqualFold(filepath.Base(home), runtimeFolder) || !localRuntimeVolume(home) {
		return errors.New("请选择本机磁盘上的个人文件夹")
	}
	parent, err := filepath.EvalSymlinks(filepath.Dir(home))
	if err != nil {
		return err
	}
	if !strings.EqualFold(filepath.Join(parent, runtimeFolder), home) {
		return errors.New("请直接选择实际目录，不要使用链接")
	}
	for _, root := range []string{AppDataDir(), RuntimeHome()} {
		for _, sub := range []string{"runtime", "venvs"} {
			if rel, err := filepath.Rel(filepath.Join(root, sub), home); err == nil && filepath.IsLocal(rel) {
				return errors.New("请勿把新环境放在旧的 runtime 或 venvs 内")
			}
		}
	}
	// Never adopt executables from an unrelated folder or a replacement drive.
	marker := filepath.Join(home, ".abplayer-runtime")
	if create {
		if err := os.Mkdir(home, 0700); err == nil {
			return os.WriteFile(marker, []byte(s.DesktopID), 0600)
		} else if !os.IsExist(err) {
			return err
		}
	}
	for _, path := range []string{home, filepath.Join(home, "runtime"), filepath.Join(home, "venvs")} {
		info, err := os.Lstat(path)
		if path != home && os.IsNotExist(err) {
			continue
		}
		if err != nil {
			return err
		}
		if !info.IsDir() {
			return fmt.Errorf("需要独立的运行环境目录：%s", path)
		}
	}
	if info, err := os.Lstat(marker); err != nil || !info.Mode().IsRegular() || info.Size() != int64(len(s.DesktopID)) {
		return fmt.Errorf("缺少有效的运行环境标记，请检查 %s 或选择其他位置", home)
	}
	if id, err := os.ReadFile(marker); err != nil || string(id) != s.DesktopID {
		return fmt.Errorf("无法确认 %s 属于本次安装，请选择其他位置", home)
	}
	probe, err := os.CreateTemp(home, ".write-check-*")
	if err != nil {
		return err
	}
	if err := probe.Close(); err != nil {
		return err
	}
	return os.Remove(probe.Name())
}
