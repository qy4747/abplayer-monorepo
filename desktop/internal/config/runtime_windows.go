package config

import (
	"path/filepath"

	"golang.org/x/sys/windows"
)

func localRuntimeVolume(path string) bool {
	drive := filepath.VolumeName(path)
	if len(drive) != 2 {
		return false
	}
	root, err := windows.UTF16PtrFromString(drive + `\`)
	return err == nil && windows.GetDriveType(root) == windows.DRIVE_FIXED
}
