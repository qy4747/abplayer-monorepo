package adb

import (
	"archive/zip"
	"encoding/binary"
	"errors"
	"io"
	"unicode/utf16"
)

type packageVersion struct {
	pkg, name string
	code      int
}

var badManifest = errors.New("无法核实 APK 包名和版本，请选择有效的分发包")

// Both platforms share the distribution ID and may have identical versions.
// Check native XR payloads from the APK itself even when it has been renamed.
func checkAPKPlatform(path string, pico bool) error {
	z, err := zip.OpenReader(path)
	if err != nil {
		return err
	}
	defer z.Close()
	var pxr, ovr int
	for _, f := range z.File {
		switch f.Name {
		case "lib/arm64-v8a/libPxrPlatform.so", "lib/arm64-v8a/libOVRPlugin.so":
			if f.UncompressedSize64 == 0 {
				return badManifest
			}
			if f.Name == "lib/arm64-v8a/libPxrPlatform.so" {
				pxr++
			} else {
				ovr++
			}
		}
	}
	if pico && (pxr != 1 || ovr != 0) {
		return errors.New("请选择 PICO 专用 APK，已拦截不匹配的安装包")
	}
	if !pico && (ovr != 1 || pxr != 0) {
		return errors.New("请选择 Quest 专用 APK，已拦截不匹配的安装包")
	}
	return nil
}

func inspectAPK(path string) (packageVersion, error) {
	z, err := zip.OpenReader(path)
	if err != nil {
		return packageVersion{}, err
	}
	defer z.Close()
	var manifest *zip.File
	for _, file := range z.File {
		if file.Name == "AndroidManifest.xml" {
			if manifest != nil || file.UncompressedSize64 > 4<<20 {
				return packageVersion{}, badManifest
			}
			manifest = file
		}
	}
	if manifest == nil {
		return packageVersion{}, badManifest
	}
	r, err := manifest.Open()
	if err != nil {
		return packageVersion{}, err
	}
	defer r.Close()
	data, err := io.ReadAll(io.LimitReader(r, (4<<20)+1))
	if err != nil || len(data) > 4<<20 {
		return packageVersion{}, badManifest
	}
	return readManifest(data)
}

func u16(b []byte) int { return int(binary.LittleEndian.Uint16(b)) }
func u32(b []byte) int { return int(binary.LittleEndian.Uint32(b)) }

// Decode only the root attributes of Android binary XML. Lookup is lazy so
// the amount of work never depends on a declared string count alone.
func readManifest(data []byte) (packageVersion, error) {
	if len(data) < 8 || u16(data) != 3 || u16(data[2:]) != 8 || u32(data[4:]) != len(data) {
		return packageVersion{}, badManifest
	}
	var pool []byte
	for data = data[8:]; len(data) >= 8; {
		header, size := u16(data[2:]), u32(data[4:])
		if header < 8 || size < header || size > len(data) {
			break
		}
		chunk := data[:size]
		data = data[size:]
		switch u16(chunk) {
		case 1:
			if pool != nil || header < 28 {
				return packageVersion{}, badManifest
			}
			pool = chunk
		case 0x102:
			if header != 16 || size < 36 || pool == nil || poolString(pool, u32(chunk[20:])) != "manifest" {
				return packageVersion{}, badManifest
			}
			off, stride, count := 16+u16(chunk[24:]), u16(chunk[26:]), u16(chunk[28:])
			if off < 36 || stride < 20 || count > 128 || off+stride*count > size {
				return packageVersion{}, badManifest
			}
			var v packageVersion
			for i := 0; i < count; i++ {
				a := chunk[off+i*stride:]
				key, kind, value := poolString(pool, u32(a[4:])), a[15], u32(a[16:])
				switch key {
				case "package", "versionName":
					if kind != 3 {
						return packageVersion{}, badManifest
					}
					s := poolString(pool, value)
					if s == "" || (u32(a[8:]) != 0xffffffff && u32(a[8:]) != value) {
						return packageVersion{}, badManifest
					}
					if key == "package" {
						if v.pkg != "" || u32(a) != 0xffffffff {
							return packageVersion{}, badManifest
						}
						v.pkg = s
					} else {
						if v.name != "" {
							return packageVersion{}, badManifest
						}
						v.name = s
					}
				case "versionCode":
					if v.code != 0 || kind != 0x10 || value <= 0 || value > 2100000000 {
						return packageVersion{}, badManifest
					}
					v.code = value
				}
			}
			if v.pkg == "" || v.name == "" || v.code == 0 {
				return packageVersion{}, badManifest
			}
			return v, nil
		}
	}
	return packageVersion{}, badManifest
}

func poolString(pool []byte, index int) string {
	if index < 0 || index >= u32(pool[8:]) || index > (len(pool)-4)/4 {
		return ""
	}
	pos := u16(pool[2:]) + 4*index
	if pos+4 > len(pool) {
		return ""
	}
	base, offset := u32(pool[20:]), u32(pool[pos:])
	if base < 0 || offset < 0 || base > len(pool) || offset > len(pool)-base {
		return ""
	}
	p := pool[base+offset:]
	if len(p) < 2 {
		return ""
	}
	if u32(pool[16:])&256 != 0 {
		// The first length is in UTF-16 units, the second in UTF-8 bytes.
		p = p[1+int(p[0]>>7):]
		if len(p) < 2 {
			return ""
		}
		n := int(p[0])
		p = p[1:]
		if n >= 128 {
			n = (n&127)<<8 | int(p[0])
			p = p[1:]
		}
		if n > 1024 || n >= len(p) || p[n] != 0 {
			return ""
		}
		return string(p[:n])
	}
	n := u16(p)
	if n > 1024 || 4+2*n > len(p) || u16(p[2+n*2:]) != 0 {
		return ""
	}
	chars := make([]uint16, n)
	for i := range chars {
		chars[i] = uint16(u16(p[2+i*2:]))
	}
	return string(utf16.Decode(chars))
}
