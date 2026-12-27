//go:build !windows

package config

func localRuntimeVolume(path string) bool { return true }
