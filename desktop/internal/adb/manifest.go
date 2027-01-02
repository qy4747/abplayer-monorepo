package adb

import (
	"archive/zip"
	"encoding/binary"
	"errors"
	"io"
	"strings"
	"unicode/utf16"

	"ab-player-desktop/internal/config"
)

const (
	MediaProviderAction         = "com.abplayer.action.MEDIA_PROVIDER"
	MediaProviderAuthAction     = "com.abplayer.action.MEDIA_PROVIDER_AUTH"
	ProviderAuthAutoRelayExtra  = "com.abplayer.extra.AUTO_RELAY"
	ProviderAuthRelayNonceExtra = "com.abplayer.extra.RELAY_NONCE"
	ProviderRelayLogTag         = "ABPProviderRelay"
	ProviderRelayHeader         = "X-ABP-Relay"
	ProviderRelayDefaultPort    = 38412
	ProviderMetaLabel           = "com.abplayer.provider.label"
	ProviderMetaDialect         = "com.abplayer.provider.dialect"
	androidManifestNS           = "http://schemas.android.com/apk/res/android"
)

type packageVersion struct {
	pkg, name string
	code      int
}

// ProviderAPKInfo describes a validated standalone media-source provider APK.
type ProviderAPKInfo struct {
	Package     string
	VersionName string
	VersionCode int
	ServiceName string
	Label       string
	Dialect     string
}

var (
	badManifest     = errors.New("无法核实 APK 包名和版本，请选择有效的分发包")
	missingProvider = errors.New("该 APK 未声明导出的 ABPlayer 媒体源服务（com.abplayer.action.MEDIA_PROVIDER）")
	ErrProviderAPK  = errors.New("选中的是媒体源插件。请先安装 ABPlayer 主程序，再到「头显」点「装插件包」。")
)

type apkInfo struct {
	packageVersion
	pxr, ovr int
}

// PlayerAPK identifies the headset app without relying on the filename or a device.
type PlayerAPK struct {
	Pico        bool
	Version     string
	VersionCode int
}

func InspectPlayerAPK(path string) (PlayerAPK, error) {
	info, err := inspectAPK(path)
	if err != nil {
		return PlayerAPK{}, err
	}
	return PlayerAPK{Pico: info.pxr == 1, Version: info.name, VersionCode: info.code}, nil
}

// Quest and PICO share a package ID and can have matching versions. Only the
// ARM64 XR libraries identify the target, regardless of the download name.
func (a apkInfo) checkPlatform(pico bool) error {
	if pico && (a.pxr != 1 || a.ovr != 0) {
		return errors.New("请选择 PICO 专用 APK，当前安装包与头显不匹配")
	}
	if !pico && (a.ovr != 1 || a.pxr != 0) {
		return errors.New("请选择 Quest 专用 APK，当前安装包与头显不匹配")
	}
	return nil
}

// CheckAPKPlatform allows the UI to check a local package without contacting a headset.
func CheckAPKPlatform(path string, pico bool) error {
	info, err := inspectAPK(path)
	if err != nil {
		return err
	}
	return info.checkPlatform(pico)
}

func readManifestEntry(manifest *zip.File) ([]byte, error) {
	if manifest == nil || manifest.UncompressedSize64 > 4<<20 {
		return nil, badManifest
	}
	r, err := manifest.Open()
	if err != nil {
		return nil, err
	}
	defer r.Close()
	data, err := io.ReadAll(io.LimitReader(r, (4<<20)+1))
	if err != nil || len(data) > 4<<20 {
		return nil, badManifest
	}
	return data, nil
}

func inspectAPK(path string) (apkInfo, error) {
	z, err := zip.OpenReader(path)
	if err != nil {
		return apkInfo{}, err
	}
	defer z.Close()
	var info apkInfo
	var manifest *zip.File
	for _, file := range z.File {
		switch file.Name {
		case "AndroidManifest.xml":
			if manifest != nil || file.UncompressedSize64 > 4<<20 {
				return apkInfo{}, badManifest
			}
			manifest = file
		case "lib/arm64-v8a/libPxrPlatform.so", "lib/arm64-v8a/libOVRPlugin.so":
			if file.UncompressedSize64 == 0 {
				return apkInfo{}, badManifest
			}
			if file.Name == "lib/arm64-v8a/libPxrPlatform.so" {
				info.pxr++
			} else {
				info.ovr++
			}
		}
	}
	data, err := readManifestEntry(manifest)
	if err != nil {
		return apkInfo{}, err
	}
	info.packageVersion, err = readManifest(data)
	if err != nil {
		return apkInfo{}, err
	}
	if info.pkg != config.DefaultAppID {
		if _, err := readProviderManifest(data); err == nil {
			return apkInfo{}, ErrProviderAPK
		}
		return apkInfo{}, errors.New("该文件不是 ABPlayer 主程序，请选择对应头显的 ABPlayer 安装包")
	}
	if info.checkPlatform(info.pxr == 1) != nil {
		return apkInfo{}, errors.New("无法确认安装包适用于 Quest 还是 PICO，请重新选择正式版 APK")
	}
	return info, nil
}

func readAPKManifestBytes(path string) ([]byte, error) {
	z, err := zip.OpenReader(path)
	if err != nil {
		return nil, err
	}
	defer z.Close()
	var manifest *zip.File
	for _, file := range z.File {
		if file.Name == "AndroidManifest.xml" {
			if manifest != nil {
				return nil, badManifest
			}
			manifest = file
		}
	}
	return readManifestEntry(manifest)
}

// InspectProviderAPK reads AndroidManifest.xml from an APK and ensures it declares
// at least one exported, enabled <service> handling com.abplayer.action.MEDIA_PROVIDER.
func InspectProviderAPK(path string) (ProviderAPKInfo, error) {
	data, err := readAPKManifestBytes(path)
	if err != nil {
		return ProviderAPKInfo{}, err
	}
	return readProviderManifest(data)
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

func readProviderManifest(data []byte) (ProviderAPKInfo, error) {
	v, err := readManifest(data)
	if err != nil {
		return ProviderAPKInfo{}, err
	}
	if IsReservedAppPackage(v.pkg) {
		return ProviderAPKInfo{}, errors.New("选中的是 ABPlayer 主程序，请在「头显」的「安装头显应用」中安装。")
	}
	type serviceState struct {
		name         string
		exported     bool
		enabled      bool
		hasAction    bool
		serviceLabel string
		metaLabel    string
		metaDialect  string
	}
	var pool []byte
	var stack []string
	var cur *serviceState
	inApp := false
	inFilter := false
	var appLabel string

	for rem := data[8:]; len(rem) >= 8; {
		header, size := u16(rem[2:]), u32(rem[4:])
		if header < 8 || size < header || size > len(rem) {
			break
		}
		chunk := rem[:size]
		rem = rem[size:]
		switch u16(chunk) {
		case 1:
			if pool == nil && header >= 28 {
				pool = chunk
			}
		case 0x102: // START_ELEMENT
			if header != 16 || size < 36 || pool == nil {
				return ProviderAPKInfo{}, badManifest
			}
			tag := poolString(pool, u32(chunk[20:]))
			if tag == "" || len(stack) > 64 {
				return ProviderAPKInfo{}, badManifest
			}
			off, stride, count := 16+u16(chunk[24:]), u16(chunk[26:]), u16(chunk[28:])
			if off < 36 || stride < 20 || count > 256 || off+stride*count > size {
				return ProviderAPKInfo{}, badManifest
			}
			depth := len(stack)
			stack = append(stack, tag)
			if depth == 1 && stack[0] == "manifest" && tag == "application" {
				inApp = true
				for i := 0; i < count; i++ {
					a := chunk[off+i*stride:]
					if poolString(pool, u32(a)) == androidManifestNS && poolString(pool, u32(a[4:])) == "label" && a[15] == 3 {
						appLabel = strings.TrimSpace(poolString(pool, u32(a[16:])))
					}
				}
			} else if inApp && depth == 2 && tag == "service" {
				st := &serviceState{enabled: true}
				for i := 0; i < count; i++ {
					a := chunk[off+i*stride:]
					if poolString(pool, u32(a)) != androidManifestNS {
						continue
					}
					key, kind, val := poolString(pool, u32(a[4:])), a[15], u32(a[16:])
					switch key {
					case "name":
						if kind == 3 {
							st.name = strings.TrimSpace(poolString(pool, val))
						}
					case "label":
						if kind == 3 {
							st.serviceLabel = strings.TrimSpace(poolString(pool, val))
						}
					case "exported":
						if kind == 0x12 {
							st.exported = val != 0
						}
					case "enabled":
						if kind == 0x12 {
							st.enabled = val != 0
						}
					}
				}
				cur = st
				inFilter = false
			} else if cur != nil && depth == 3 && tag == "intent-filter" {
				inFilter = true
			} else if cur != nil && inFilter && depth == 4 && tag == "action" {
				for i := 0; i < count; i++ {
					a := chunk[off+i*stride:]
					if poolString(pool, u32(a)) == androidManifestNS && poolString(pool, u32(a[4:])) == "name" && a[15] == 3 {
						if strings.TrimSpace(poolString(pool, u32(a[16:]))) == MediaProviderAction {
							cur.hasAction = true
						}
					}
				}
			} else if cur != nil && depth == 3 && tag == "meta-data" {
				var mName, mVal string
				for i := 0; i < count; i++ {
					a := chunk[off+i*stride:]
					if poolString(pool, u32(a)) != androidManifestNS || a[15] != 3 {
						continue
					}
					switch poolString(pool, u32(a[4:])) {
					case "name":
						mName = strings.TrimSpace(poolString(pool, u32(a[16:])))
					case "value":
						mVal = strings.TrimSpace(poolString(pool, u32(a[16:])))
					}
				}
				if mName == ProviderMetaLabel && mVal != "" {
					cur.metaLabel = mVal
				} else if mName == ProviderMetaDialect && mVal != "" {
					cur.metaDialect = strings.ToLower(mVal)
				}
			}
		case 0x103: // END_ELEMENT
			if len(stack) == 0 {
				return ProviderAPKInfo{}, badManifest
			}
			tag := stack[len(stack)-1]
			depth := len(stack) - 1
			stack = stack[:depth]
			if depth == 3 && tag == "intent-filter" {
				inFilter = false
			} else if depth == 2 && tag == "service" {
				if cur != nil && cur.hasAction && cur.exported && cur.enabled && cur.name != "" {
					svcName := cur.name
					if strings.HasPrefix(svcName, ".") {
						svcName = v.pkg + svcName
					} else if !strings.Contains(svcName, ".") {
						svcName = v.pkg + "." + svcName
					}
					label := cur.metaLabel
					if label == "" {
						label = cur.serviceLabel
					}
					if label == "" {
						label = appLabel
					}
					if label == "" {
						label = v.pkg
					}
					dialect := cur.metaDialect
					if dialect == "" {
						dialect = "tvcore-1"
					}
					return ProviderAPKInfo{
						Package:     v.pkg,
						VersionName: v.name,
						VersionCode: v.code,
						ServiceName: svcName,
						Label:       label,
						Dialect:     dialect,
					}, nil
				}
				cur = nil
				inFilter = false
			} else if depth == 1 && tag == "application" {
				inApp = false
				cur = nil
				inFilter = false
			}
		}
	}
	return ProviderAPKInfo{}, missingProvider
}
