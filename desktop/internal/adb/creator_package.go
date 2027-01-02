package adb

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"unicode"
	"unicode/utf8"
)

// ABPSC001 | uint32 LE JSON length | SHA-256(JSON) | UTF-8 JSON | UnityFS.
// The manifest describes the original UnityFS bytes, including on legacy hosts.
const (
	creatorMagic    = "ABPSC001"
	creatorPrefix   = len(creatorMagic) + 4 + sha256.Size
	maxCreatorProbe = creatorPrefix + maxCreatorManifestBytes + 8
)

type creatorPackage struct {
	spec       creatorManifest
	manifest   []byte
	fileDigest string
}

func (p *creatorPackage) offset() int64 { return int64(creatorPrefix + len(p.manifest)) }

// A bounded probe is sufficient to identify a package; never read a whole
// AssetBundle into memory to populate the scene picker.
func parseCreatorHeader(probe []byte, size int64, unity string) (*creatorPackage, error) {
	if len(probe) < creatorPrefix || string(probe[:8]) != creatorMagic {
		return nil, errors.New("无效的单文件场景包头")
	}
	n := binary.LittleEndian.Uint32(probe[8:12])
	if n == 0 || n > maxCreatorManifestBytes || len(probe) < creatorPrefix+int(n)+len(unityFSMagic) {
		return nil, errors.New("场景包内清单长度无效或文件不完整")
	}
	end := creatorPrefix + int(n)
	raw := probe[creatorPrefix:end]
	sum := sha256.Sum256(raw)
	if !bytes.Equal(probe[12:creatorPrefix], sum[:]) || !bytes.HasPrefix(probe[end:], unityFSMagic) {
		return nil, errors.New("场景包内清单校验失败或缺少 Unity 资源")
	}
	spec, err := parseCreatorManifest(raw, "", unity)
	if err != nil {
		return nil, err
	}
	if size != int64(end)+spec.Bytes {
		return nil, errors.New("场景资源大小与内嵌清单不符")
	}
	return &creatorPackage{spec: spec, manifest: raw}, nil
}

// A nil package indicates a raw UnityFS file (official or legacy creator).
func inspectScene(path, unity string) (digest string, size int64, packed *creatorPackage, err error) {
	f, err := os.Open(path)
	if err != nil {
		return "", 0, nil, err
	}
	defer f.Close()
	st, err := f.Stat()
	if err != nil {
		return "", 0, nil, err
	}
	size = st.Size()
	if !st.Mode().IsRegular() || size < 8 || size > int64(maxSceneBytes+creatorPrefix+maxCreatorManifestBytes) {
		return "", 0, nil, errors.New("场景包大小无效，请选择正确的 .abscene 文件")
	}
	probe := make([]byte, min(size, int64(maxCreatorProbe)))
	if _, err = io.ReadFull(f, probe); err != nil {
		return "", 0, nil, err
	}
	var offset int64
	payload := sha256.New()
	var dst io.Writer = payload
	whole := sha256.New()
	switch string(probe[:8]) {
	case creatorMagic:
		packed, err = parseCreatorHeader(probe, size, unity)
		if err != nil {
			return "", 0, nil, err
		}
		offset = packed.offset()
		whole.Write(probe[:offset])
		dst = io.MultiWriter(whole, payload)
	case string(unityFSMagic):
		if size > maxSceneBytes {
			return "", 0, nil, errors.New("Unity 场景资源过大")
		}
	default:
		return "", 0, nil, errors.New("无法识别场景包格式（.abscene）")
	}
	if _, err = io.Copy(dst, io.MultiReader(bytes.NewReader(probe[offset:]), f)); err != nil {
		return "", 0, nil, err
	}
	digest = hex.EncodeToString(payload.Sum(nil))
	if packed != nil {
		if packed.spec.SHA256 != digest {
			return "", 0, nil, errors.New("场景资源与内嵌清单的校验值不一致")
		}
		packed.fileDigest = hex.EncodeToString(whole.Sum(nil))
	}
	return digest, size - offset, packed, nil
}

// The device listing uses base64 to keep spaces, Chinese punctuation and
// other UTF-8 characters out of the line protocol. Only allow a basename.
func decodeSceneFilename(encoded string) string {
	if len(encoded) > base64.StdEncoding.EncodedLen(255) {
		return ""
	}
	data, err := base64.StdEncoding.DecodeString(encoded)
	name := string(data)
	if err != nil || !localizedSceneFile(name) {
		return ""
	}
	return name
}

func localizedSceneFile(name string) bool {
	return utf8.ValidString(name) && len(name) <= 255 && strings.HasSuffix(name, ".abscene") &&
		!strings.ContainsAny(name, "/\\:") && validCreatorText(name) &&
		strings.IndexFunc(name, func(r rune) bool { return unicode.Is(unicode.Han, r) }) >= 0
}

// decodeRelativeScenePath validates a base64-encoded relative path under ABPlayerScenes/
// returned by flexible headsets. Accepts Chinese, English, or mixed names in any subfolder
// up to maxSceneScanDepth while blocking traversal, hidden entries, and unsafe characters.
func decodeRelativeScenePath(encoded string) string {
	if len(encoded) > base64.StdEncoding.EncodedLen(512) {
		return ""
	}
	data, err := base64.StdEncoding.DecodeString(encoded)
	if err != nil {
		return ""
	}
	rel := string(data)
	if !validRelativeScenePath(rel) {
		return ""
	}
	return rel
}

func validRelativeScenePath(rel string) bool {
	if !utf8.ValidString(rel) || len(rel) == 0 || len(rel) > 512 {
		return false
	}
	if strings.HasPrefix(rel, "/") || strings.HasSuffix(rel, "/") || strings.ContainsAny(rel, "\\:") {
		return false
	}
	if !strings.HasSuffix(strings.ToLower(rel), ".abscene") {
		return false
	}
	parts := strings.Split(rel, "/")
	if len(parts)-1 > maxSceneScanDepth {
		return false
	}
	for _, seg := range parts {
		if seg == "" || seg == "." || seg == ".." || strings.HasPrefix(seg, ".") ||
			strings.EqualFold(seg, "__MACOSX") || !validCreatorText(seg) {
			return false
		}
	}
	return true
}

func (s Scene) shellPath() string {
	if s.devicePath != "" {
		return shellQuote("./" + s.devicePath)
	}
	if s.deviceFile != "" {
		if !s.Creator || s.rootCopy {
			return shellQuote("./" + s.deviceFile)
		}
		return shellQuote(creatorFolder + "/" + s.deviceFile)
	}
	if !s.Creator {
		return s.ID + ".abscene"
	}
	return creatorFolder + "/" + s.ID + ".abscene"
}

func (st sceneStore) packedStatus(item Scene, sizeText, header, unity string) Scene {
	item.Damaged = true
	size, err := strconv.ParseInt(sizeText, 10, 64)
	if err != nil || len(header) > base64.StdEncoding.EncodedLen(maxCreatorProbe) {
		return item
	}
	raw, err := base64.StdEncoding.DecodeString(header)
	if err != nil {
		return item
	}
	p, err := parseCreatorHeader(raw, size, unity)
	if err != nil || (item.ID != "" && p.spec.ID != item.ID) {
		return item
	}
	item.ID = p.spec.ID
	item.Title = p.spec.Title
	item.Bytes = p.spec.Bytes
	// The offset and ID are validated locally before use in the device command.
	out, err := st.shell(fmt.Sprintf("tail -c +%d %s | sha256sum", p.offset()+1, item.shellPath()))
	fields := strings.Fields(out)
	if err == nil && len(fields) > 0 && fields[0] == p.spec.SHA256 {
		item.SHA256 = p.spec.SHA256
		item.Installed = true
		item.Damaged = false
	}
	return item
}

func (st sceneStore) installPacked(item importPlanItem, native bool) error {
	p := item.packed
	if !native {
		// Only old APKs need a split pair. Use private staging, never write
		// beside the user's original package or reserialize the manifest.
		dir, err := os.MkdirTemp("", "abplayer-scene-")
		if err != nil {
			return err
		}
		defer os.RemoveAll(dir)
		src, err := os.Open(item.bundlePath)
		if err != nil {
			return err
		}
		defer src.Close()
		item.bundlePath = filepath.Join(dir, "bundle.abscene")
		item.manifestPath = filepath.Join(dir, "manifest.json")
		dst, err := os.OpenFile(item.bundlePath, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
		if err != nil {
			return err
		}
		_, copyErr := io.CopyN(dst, io.NewSectionReader(src, p.offset(), p.spec.Bytes), p.spec.Bytes)
		closeErr := dst.Close()
		if copyErr != nil {
			return copyErr
		}
		if closeErr != nil {
			return closeErr
		}
		if err = os.WriteFile(item.manifestPath, p.manifest, 0600); err != nil {
			return err
		}
		sum := sha256.Sum256(p.manifest)
		item.manifestDigest = hex.EncodeToString(sum[:])
		return st.installCreator(item)
	}
	if _, err := st.shell("mkdir -p Creators"); err != nil {
		return err
	}
	base := "Creators/" + item.target.ID
	part := base + ".part"
	err := st.push(item.bundlePath, part)
	if err == nil {
		// Publish atomically after the complete USB transfer has been verified.
		publish := "sum=$(sha256sum " + part + ") && [ \"${sum%% *}\" = " + p.fileDigest + " ] && touch " + part + " && mv -f " + part + " " + item.target.shellPath()
		if item.target.deviceFile == "" && (item.target.devicePath == "" || item.target.devicePath == base+".abscene") {
			publish += " && rm -f " + base + ".json"
		}
		_, err = st.shell(publish)
	}
	if err != nil {
		_, _ = st.shell("rm -f " + part)
		return fmt.Errorf("传输或校验「%s」失败，请重新导入（%w）", item.target.Title, err)
	}
	return nil
}
